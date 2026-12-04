using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry
{
    private sealed partial class Session
    {
        private sealed record TimelineRun(int Attempted, int Completed, int PartiallyRead, TimeSpan? RetryAfter, string Note);
        private sealed record TimelineRecovery(TimelinePage? Page = null, TimeSpan? RetryAfter = null, string Note = "",
            bool Attempted = false);

        private async Task<TimelineRun> DiscoverTimelinesAsync(IAuthorTimelineReader reader,
            (Author Author, DateTimeOffset? LastComplete, AuthorBackfill? Backfill)[] authors, CancellationToken token)
        {
            var added = 0;
            var completed = 0;
            var partiallyRead = 0;
            var consecutiveFailures = 0;
            var repeatedRestrictions = 0;
            XueqiuApiFailure? previousRestriction = null;
            var failures = new Dictionary<(XueqiuApiFailure Failure, int? Page), int>();
            TimeSpan? retry = null;
            var pause = "";
            var sentRequest = false;
            var remainingBackfillPages = 24;
            var probeAuthor = authors.OrderByDescending(author => author.LastComplete).First().Author.Account;
            var recovery = await CheckTimelineRecoveryAsync(probeAuthor, FetchAsync, token);
            if (recovery.RetryAfter is { } wait)
            {
                var checkedAuthors = recovery.Attempted ? 1 : 0;
                return new(checkedAuthors, 0, 0, wait,
                    $"雪球动态 API 检查 {checkedAuthors}/{authors.Length} 位作者，新增 0 条。{recovery.Note}");
            }

            var attempted = new HashSet<string>(StringComparer.Ordinal);
            if (recovery.Attempted) attempted.Add(probeAuthor);
            var verifiedPage = recovery.Page;
            foreach (var (author, lastComplete, backfill) in authors.OrderByDescending(author => author.Backfill is not null))
            {
                if (backfill is not null && remainingBackfillPages == 0)
                {
                    continue;
                }
                await gate.WaitAsync(token);
                try
                {
                    var now = WatchProtocol.BeijingNow;
                    if (store?.ReadEndpointPause(XueqiuEndpoint.Timeline, now) is { } blocked)
                    {
                        retry = blocked.Until - now;
                        pause = $" 雪球动态 API（{blocked.Reason}）暂停至 {blocked.Until:yyyy-MM-dd HH:mm}。";
                        break;
                    }
                }
                finally { gate.Release(); }

                var scan = backfill is null
                    ? await ScanAuthorAsync(author.Account, lastComplete, ReadPageAsync, token)
                    : await ReadBackfillAsync(author.Account, backfill, Math.Min(8, remainingBackfillPages), ReadPageAsync, token);
                if (backfill is not null) remainingBackfillPages -= Math.Max(scan.Pages, 1);
                attempted.Add(author.Account);
                if (scan.State == "Read") completed++;
                if (scan.State != "Read" && scan.Pages > 0) partiallyRead++;
                if (scan.Failure is { } failure)
                {
                    var key = (failure, scan.FailedPage);
                    failures[key] = failures.GetValueOrDefault(key) + 1;
                }
                var firstPageRestriction = scan is { State: "AccessRestricted", FailedPage: 1 } ? scan.Failure : null;
                repeatedRestrictions = firstPageRestriction is null ? 0
                    : firstPageRestriction == previousRestriction ? repeatedRestrictions + 1 : 1;
                previousRestriction = firstPageRestriction;
                await gate.WaitAsync(token);
                try
                {
                    added += store?.SaveTimeline(author.Account, scan, token) ?? 0;
                    if (repeatedRestrictions >= 3 && firstPageRestriction is not null && !XueqiuApiFailure.IsGlobalPause(scan.HttpStatus))
                        store?.PauseEndpoint(XueqiuEndpoint.Timeline, WatchProtocol.BeijingNow.Add(XueqiuApiFailure.EndpointDelay), firstPageRestriction);
                }
                finally { gate.Release(); }

                // 30 天回补按批次执行，当前批次结束但仍有后续页时主动续跑。
                if (scan.State == "Backfilling" && retry is null)
                    retry = TimeSpan.FromMinutes(1);

                if (XueqiuApiFailure.IsGlobalPause(scan.HttpStatus))
                {
                    retry = scan.RetryAfter ?? (scan.HttpStatus == 567 ? TimeSpan.FromHours(6) : null);
                    pause = $" 雪球动态 API（HTTP {scan.HttpStatus}）暂停，剩余作者本轮跳过。";
                    break;
                }
                if (repeatedRestrictions >= 3)
                {
                    retry = XueqiuApiFailure.EndpointDelay;
                    pause = " 多位作者首页返回同类错误，暂停动态读取 30 分钟。";
                    break;
                }
                consecutiveFailures = scan is { State: "Unavailable", Pages: 0 } ? consecutiveFailures + 1 : 0;
                if (consecutiveFailures >= 3)
                {
                    pause = " 雪球 API 连续读取失败，停止本轮后续作者读取。";
                    break;
                }
            }
            var reasons = string.Join("、", failures.OrderByDescending(pair => pair.Value).Take(3).Select(pair =>
                $"第 {pair.Key.Page} 页 {pair.Key.Failure.Describe()} ×{pair.Value}"));
            var details = failures.Count == 0 ? "" : $" 动态失败记录：{reasons}。";
            return new(attempted.Count, completed, partiallyRead, retry,
                $"雪球动态 API 检查 {attempted.Count}/{authors.Length} 位作者，完成 {completed} 位，部分读取 {partiallyRead} 位，新增 {added} 条。{recovery.Note}{details}{pause}");

            Task<TimelinePage> ReadPageAsync(string account, int page, CancellationToken cancellation)
            {
                if (account != probeAuthor || page != 1 || verifiedPage is not { } cached)
                    return FetchAsync(account, page, cancellation);
                verifiedPage = null;
                return Task.FromResult(cached);
            }

            async Task<TimelinePage> FetchAsync(string account, int page, CancellationToken cancellation)
            {
                if (sentRequest) await Task.Delay(TimeSpan.FromSeconds(1), cancellation);
                sentRequest = true;
                return await reader.ReadTimelineAsync(account, page, cancellation);
            }
        }

        private async Task<TimelineRecovery> CheckTimelineRecoveryAsync(string account,
            Func<string, int, CancellationToken, Task<TimelinePage>> read, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try
            {
                var now = WatchProtocol.BeijingNow;
                if (store?.ReadEndpointPause(XueqiuEndpoint.Timeline, now) is { } pause)
                    return new(RetryAfter: pause.Until - now, Note: $" 雪球动态 API（{pause.Reason}）暂停至 {pause.Until:yyyy-MM-dd HH:mm}。");
                if (store?.NeedsEndpointRecovery(XueqiuEndpoint.Timeline, now) != true) return new();
            }
            finally { gate.Release(); }

            var page = await read(account, 1, token);
            var verified = page.State == "Read" && page.Posts.Length == page.Returned &&
                (page.Returned > 0 || page.LastPage is 0 or 1);
            var failure = page.Failure ?? new(XueqiuFailureKind.InvalidResponse, page.HttpStatus);
            var delay = page.RetryAfter ?? (page.HttpStatus == 567 ? TimeSpan.FromHours(6) : XueqiuApiFailure.EndpointDelay);
            var checkedAt = WatchProtocol.BeijingNow;
            await gate.WaitAsync(token);
            try
            {
                if (verified)
                {
                    store?.CompleteEndpointRecovery(XueqiuEndpoint.Timeline, checkedAt);
                    return new(page, Note: " 首页恢复检查通过，继续批量读取。", Attempted: true);
                }
                // 探测失败不推进已保存的增量基准或回补页码。全局状态码仍由原有退避覆盖两接口。
                var state = page.State == "Read" ? "Unavailable" : page.State;
                store?.SaveTimeline(account, new(state, checkedAt, [], 0, delay, page.HttpStatus,
                    Failure: failure, FailedPage: 1), token);
                store?.PauseEndpoint(XueqiuEndpoint.Timeline, checkedAt.Add(delay), failure);
            }
            finally { gate.Release(); }
            return new(RetryAfter: delay, Note: $" 第 1 页恢复检查未通过：{failure.Describe()}，暂停至 {checkedAt.Add(delay):yyyy-MM-dd HH:mm}。",
                Attempted: true);
        }

        private static async Task<TimelineScan> ReadBackfillAsync(string account, AuthorBackfill current, int batchSize,
            Func<string, int, CancellationToken, Task<TimelinePage>> read, CancellationToken token)
        {
            var end = current.WindowEnd ?? WatchProtocol.BeijingNow;
            var cutoff = end.AddDays(-WatchProtocol.NewAuthorHistoryDays);
            var saved = current with { WindowEnd = end };
            var joined = current.Page == 0;
            var first = Math.Max(1, current.Page - 1);
            var posts = new Dictionary<string, TimelinePost>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pages = 0;
            for (var page = first; page < first + batchSize; page++)
            {
                var result = await read(account, page, token);
                if (result.State != "Read")
                    return new(result.State, end, posts.Values.ToArray(), pages, result.RetryAfter, result.HttpStatus,
                        saved, result.Failure, page);

                pages++;
                var hasNewId = false;
                foreach (var post in result.Posts)
                {
                    hasNewId |= seen.Add(post.Id);
                    if (post.Published >= cutoff && post.Published <= end) posts.TryAdd(post.Id, post);
                }

                var terminal = result.LastPage is > 0 && page >= result.LastPage;
                var empty = result.Returned == 0;
                if (result.Posts.Length != result.Returned || (empty && !terminal && result.LastPage is > 0))
                    return Result("Partial");
                var pastCutoff = page > 1 && !empty && result.Posts.All(post => post.Published < cutoff);
                joined |= result.Posts.Any(post => current.Anchors.Contains(post.Id, StringComparer.Ordinal));
                if (!joined)
                {
                    if (terminal || empty || pastCutoff) break;
                    continue;
                }

                if (!empty && !hasNewId && !pastCutoff) return Result("Partial");
                if (terminal || empty || pastCutoff)
                {
                    saved = saved with { Discovered = true };
                    return Result("Read");
                }

                // 续页先重读锚点附近。页码因新帖、删帖移动时，必须找到重叠的已存帖子才能继续推进。
                var anchors = result.Posts.TakeLast(3).Select(post => post.Id).Distinct(StringComparer.Ordinal).ToArray();
                if (page >= saved.Page)
                    saved = saved with { Page = page, Anchors = anchors };
            }
            if (joined) return Result("Backfilling");
            saved = saved with { Page = 0, Anchors = [] };
            return Result("Partial");

            TimelineScan Result(string state) => new(state, end, posts.Values.ToArray(), pages, Backfill: saved);
        }

        private static async Task<TimelineScan> ScanAuthorAsync(string account, DateTimeOffset? lastComplete,
            Func<string, int, CancellationToken, Task<TimelinePage>> read, CancellationToken token)
        {
            var started = WatchProtocol.BeijingNow;
            var cutoff = lastComplete?.AddHours(-12);
            var limit = cutoff is null ? 2 : 8;
            var found = new Dictionary<string, TimelinePost>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pages = 0;
            var invalidEntries = false;
            for (var page = 1; page <= limit; page++)
            {
                var result = await read(account, page, token);
                if (result.State != "Read")
                    return new(result.State, started, found.Values.ToArray(), pages, result.RetryAfter, result.HttpStatus,
                        Failure: result.Failure, FailedPage: page);

                pages++;
                var hasNewId = false;
                foreach (var post in result.Posts)
                {
                    hasNewId |= seen.Add(post.Id);
                    if (cutoff is null || post.Published >= cutoff) found.TryAdd(post.Id, post);
                }
                invalidEntries |= result.Posts.Length != result.Returned;
                var terminal = result.LastPage is > 0 && page >= result.LastPage;
                if (result.Returned == 0)
                    return Finish((result.LastPage is null or 0 || terminal) && !invalidEntries);
                if (!hasNewId && !terminal) return Finish(false);
                // 短页后仍可能有帖子。整页都早于回查边界才结束，避免置顶旧帖造成提前停止。
                if (terminal || (cutoff is { } boundary && result.Posts.All(post => post.Published < boundary)))
                    return Finish(!invalidEntries);
            }
            return Finish(cutoff is null && !invalidEntries);

            TimelineScan Finish(bool complete) => new(complete ? "Read" : "Partial", started, found.Values.ToArray(), pages);
        }
    }
}
