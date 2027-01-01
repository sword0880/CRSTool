using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry
{
    private sealed partial class Session
    {
        // Large watchlists need a wider page budget: at 10 pages, an 8-page backfill
        // can process only one author every continuation interval.
        private const int PagesPerBatch = 30;
        private const int PagesPerAuthor = 8;
        private sealed record TimelineRun(int Attempted, int Completed, int PartiallyRead, TimeSpan? RetryAfter, string Note,
            int OriginalLimit = 20, int SparePages = 0, HashSet<string>? Seeded = null);
        private sealed record TimelineRecovery(TimelinePage? Page = null, TimeSpan? RetryAfter = null, string Note = "",
            bool Attempted = false);

        private async Task<TimelineRun> DiscoverTimelinesAsync(IAuthorTimelineReader reader,
            (Author Author, DateTimeOffset? LastComplete, AuthorBackfill? Backfill)[] authors, CollectionMetrics metrics, CancellationToken token)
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
            var requestedPages = 0;
            var seeded = new HashSet<string>(StringComparer.Ordinal);
            var byAccount = authors.ToDictionary(item => item.Author.Account, StringComparer.Ordinal);
            TimelineBatch? batch;
            CollectionFrequency frequency;
            bool priorityScheduling;
            Dictionary<string, TimeSpan>? automatic = null;
            var now = WatchProtocol.BeijingNow;
            await gate.WaitAsync(token);
            Dictionary<string, DateTimeOffset> attemptedAt = new(StringComparer.Ordinal);
            try
            {
                frequency = store?.ReadCollectionFrequency() ?? CollectionFrequency.Default;
                priorityScheduling = LargeAuthorSchedule.Applies(authors.Length, frequency);
                batch = store?.ReadTimelineBatch();
                if (priorityScheduling)
                {
                    attemptedAt = store?.TimelineAttempts() ?? attemptedAt;
                    automatic = store?.AutomaticIntervals(now, frequency);
                }
            }
            finally { gate.Release(); }
            var batchInterval = TimeSpan.FromMinutes(frequency.ContinueMinutes);
            var batchClock = System.Diagnostics.Stopwatch.StartNew();
            if (batch?.ResumeAt is { } when && when > now)
                return new(0, 0, 0, when - now, $" 动态分批间隔，暂停至 {when:yyyy-MM-dd HH:mm}。", OriginalLimit: 0);

            var pending = new Queue<string>(priorityScheduling
                ? LargeAuthorSchedule.Due(authors, attemptedAt, batch?.PendingAccounts ?? [], now, frequency, automatic)
                : (batch?.PendingAccounts.Where(byAccount.ContainsKey) ?? authors.Select(author => author.Author.Account))
                    .OrderBy(account => LargeAuthorSchedule.Rank(byAccount[account].Author.Priority)));
            // A manual run before the configured continuation time must not discard unfinished pages.
            var dueAccounts = pending.ToHashSet(StringComparer.Ordinal);
            metrics.Due = metrics.Pending = pending.Count;
            metrics.HighDue = pending.Count(account => byAccount[account].Author.Priority == AuthorPriority.High);
            var deferredPending = priorityScheduling
                ? (batch?.PendingAccounts ?? []).Where(account => byAccount.ContainsKey(account) && !dueAccounts.Contains(account)).ToArray()
                : [];
            // 续查只进入持久化的下一批队列，不能在本批剩余额度内再次读取同一作者。
            var continuations = new List<string>();
            if (pending.Count == 0)
            {
                await SaveBatchAsync();
                return new(0, 0, 0, batchInterval, priorityScheduling ? $" 暂无到期作者，{frequency.ContinueMinutes} 分钟后复查。" : " 上轮待查作者已移除，稍后按最新观察名单开始新一轮。", OriginalLimit: priorityScheduling ? 10 : 20, SparePages: PagesPerBatch);
            }
            // Persist the recalculated queue before any network call; a crash cannot lose pending work.
            if (priorityScheduling) await SaveBatchAsync();
            var originalLimit = batch is null ? 20 : 10;
            var probeAuthor = pending.OrderByDescending(account => byAccount[account].LastComplete).First();
            var recovery = await CheckTimelineRecoveryAsync(probeAuthor, FetchAsync, token);
            if (recovery.RetryAfter is { } wait)
            {
                var checkedAuthors = recovery.Attempted ? 1 : 0;
                if (byAccount[probeAuthor].Author.Priority == AuthorPriority.High) metrics.HighAttempted = checkedAuthors;
                return new(checkedAuthors, 0, 0, wait,
                    $"雪球动态 API 检查 {checkedAuthors}/{authors.Length} 位作者，新增 0 条。{recovery.Note}", originalLimit);
            }

            var attempted = new HashSet<string>(StringComparer.Ordinal);
            if (recovery.Attempted) attempted.Add(probeAuthor);
            var verifiedPage = recovery.Page;
            while (pending.TryPeek(out var account))
            {
                var (_, lastComplete, backfill) = byAccount[account];
                var seed = backfill is not null && lastComplete is null;
                var remaining = PagesPerBatch - requestedPages;
                var continuation = seed ? null : await ReadContinuationAsync(account);
                // 新作者只需首页。旧续页至少要有两页重叠和一页前进空间。
                var minimum = seed ? 1 : continuation is not null ? 3 : lastComplete is null ? 2 : 1;
                if (remaining < minimum)
                {
                    // 额度用完后按每小时页数补足平均间隔，不再固定等待续采分钟数。
                    var paced = RateWait(requestedPages, frequency.PagesPerHour, batchClock.Elapsed);
                    retry = paced;
                    originalLimit = 10;
                    await SaveBatchAsync(WatchProtocol.BeijingNow.Add(paced));
                    pause = $" 本批已请求 {requestedPages}/{PagesPerBatch} 页。剩余 {pending.Count} 位将在 {Math.Ceiling(paced.TotalSeconds)} 秒后续查（每小时 {frequency.PagesPerHour} 页）。";
                    break;
                }

                TimelineScan scan;
                Volatile.Write(ref runningTimelineAccount, account);
                try
                {
                    if (seed)
                    {
                        scan = await SeedAuthorAsync(account, backfill!, frequency.NewAuthorHistoryDays, ReadPageAsync, token);
                        if (backfill!.Page == 0 && scan is { State: "Read", Backfill: { Page: 1, Discovered: false } }) seeded.Add(account);
                    }
                    else
                        scan = await ScanAuthorAsync(account, lastComplete, continuation, remaining, ReadPageAsync, token);
                }
                finally { Volatile.Write(ref runningTimelineAccount, null); }
                var needsContinuation = scan.Continuation is not null || scan.RestartFromFirstPage;
                attempted.Add(account);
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
                    using var save = metrics.Save.Measure();
                    added += store?.SaveTimeline(account, scan, token) ?? 0;
                    pending.Dequeue();
                    if (needsContinuation)
                        continuations.Add(account);
                    SavePending(pending.Count == 0 && continuations.Count > 0
                        ? WatchProtocol.BeijingNow.Add(batchInterval) : null);
                    if (repeatedRestrictions >= 3 && firstPageRestriction is not null && !XueqiuApiFailure.IsGlobalPause(scan.HttpStatus, scan.Failure))
                        store?.PauseEndpoint(XueqiuEndpoint.Timeline, WatchProtocol.BeijingNow.Add(XueqiuApiFailure.EndpointDelay), firstPageRestriction);
                }
                finally { gate.Release(); }

                if (needsContinuation && retry is null)
                    retry = batchInterval;

                if (XueqiuApiFailure.IsGlobalPause(scan.HttpStatus, scan.Failure))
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
            metrics.HighAttempted = attempted.Count(account => byAccount[account].Author.Priority == AuthorPriority.High);
            metrics.Pending = pending.Count + continuations.Count;
            var idle = retry is null && pending.Count == 0 && continuations.Count == 0 && failures.Count == 0;
            if (priorityScheduling && retry is null) retry = batchInterval;
            var reasons = string.Join("、", failures.OrderByDescending(pair => pair.Value).Take(3).Select(pair =>
                $"第 {pair.Key.Page} 页 {pair.Key.Failure.Describe()} ×{pair.Value}"));
            var details = failures.Count == 0 ? "" : $" 动态失败记录：{reasons}。";
            return new(attempted.Count, completed, partiallyRead, retry,
                $"雪球动态 API 检查 {attempted.Count}/{authors.Length} 位作者，完成 {completed} 位，部分读取 {partiallyRead} 位，新增 {added} 条。{recovery.Note}{details}{pause}",
                originalLimit, idle ? PagesPerBatch - requestedPages : 0, seeded);

            void SavePending(DateTimeOffset? resume) =>
                store?.SaveTimelineBatch(new Queue<string>(pending.Concat(continuations).Concat(deferredPending)), resume);

            async Task SaveBatchAsync(DateTimeOffset? resume = null)
            {
                await gate.WaitAsync(token);
                try { SavePending(resume); }
                finally { gate.Release(); }
            }

            async Task<TimelineContinuation?> ReadContinuationAsync(string account)
            {
                await gate.WaitAsync(token);
                try { return store?.ReadTimelineContinuation(account); }
                finally { gate.Release(); }
            }

            async Task<TimelinePage> ReadPageAsync(string account, int page, CancellationToken cancellation)
            {
                if (account == probeAuthor && page == 1 && verifiedPage is { } cached)
                {
                    if (!await IsAuthorActiveAsync(account, cancellation))
                        return new TimelinePage("Removed", []);
                    verifiedPage = null;
                    return cached;
                }
                return await FetchAsync(account, page, cancellation);
            }

            async Task<TimelinePage> FetchAsync(string account, int page, CancellationToken cancellation)
            {
                if (requestedPages > 0)
                    using (metrics.Wait.Measure()) await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
                bool pending;
                await gate.WaitAsync(cancellation);
                try
                {
                    // 作者可能在上一页请求或分批等待期间被移出名单；请求下一页前重新核验。
                    if (store == null || !store.IsActiveAuthor(account, out pending))
                        return new TimelinePage("Removed", []);
                    requestedPages++;
                }
                finally { gate.Release(); }
                using (metrics.Live.Measure()) return await ReadNamedTimelineAsync(reader,account,page,pending,cancellation);
            }

            async Task<bool> IsAuthorActiveAsync(string account, CancellationToken cancellation)
            {
                await gate.WaitAsync(cancellation);
                try { return store?.IsActiveAuthor(account) == true; }
                finally { gate.Release(); }
            }
        }

        /// <summary>
        /// 本批 N 页按每小时额度折算的总时长，扣除本批已用时间后为下次等待。
        /// 下限 30 秒与 Worker 的 RetryDeferred 最短间隔一致；批内仍保持每页 2 秒的最小间隔。
        /// </summary>
        internal static TimeSpan RateWait(int pages, int pagesPerHour, TimeSpan elapsed)
        {
            var target = TimeSpan.FromSeconds(3600.0 * pages / Math.Max(1, pagesPerHour));
            var wait = target - elapsed;
            return wait < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds));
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
                if (store?.IsActiveAuthor(account) != true)
                    return new(Note: " 作者已移出观察名单，跳过后续动态请求。", Attempted: true);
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

        private static async Task<TimelineScan> SeedAuthorAsync(string account, AuthorBackfill current, int historyDays,
            Func<string, int, CancellationToken, Task<TimelinePage>> read, CancellationToken token)
        {
            // 首次导入可能排队数小时。保留关注后的新帖，按关注时刻建立增量边界，
            // 让下次增量仍能查到排队期间被挤到第二页的帖子。旧版未完成的历史锚点原样保留。
            var end = current.WindowEnd ?? WatchProtocol.BeijingNow;
            var result = await read(account, 1, token);
            if (result.State != "Read")
                return new(result.State, end, [], 0, result.RetryAfter, result.HttpStatus, Failure: result.Failure, FailedPage: 1);
            var posts = result.Posts.Where(p => p.Published >= end.AddDays(-historyDays)).ToArray();
            if (result.Posts.Length != result.Returned || (result.Returned == 0 && result.LastPage is > 1))
                return new("Partial", end, posts, 1);
            var progress = current.Page > 0 ? current : new AuthorBackfill(end, 1,
                result.Posts.TakeLast(3).Select(p => p.Id).ToArray(), result.LastPage == 1 || result.Returned == 0);
            return new("Read", end, posts, 1, Backfill: progress);
        }

        private static async Task<TimelineScan> ReadBackfillAsync(string account, AuthorBackfill current, int batchSize,
            int historyDays, Func<string, int, CancellationToken, Task<TimelinePage>> read, CancellationToken token,
            bool justSeeded = false)
        {
            var end = current.WindowEnd ?? WatchProtocol.BeijingNow;
            var cutoff = end.AddDays(-historyDays);
            var saved = current with { WindowEnd = end };
            var joined = current.Page == 0 || justSeeded;
            var first = justSeeded ? 2 : Math.Max(1, current.Page - 1);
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

        private static async Task<TimelineScan> ScanAuthorAsync(string account, DateTimeOffset? lastComplete, TimelineContinuation? continuation, int remaining,
            Func<string, int, CancellationToken, Task<TimelinePage>> read, CancellationToken token)
        {
            // 只有同一轮从首页接回旧边界后，才能推进到该轮启动时点。
            var started = continuation?.Started ?? WatchProtocol.BeijingNow;
            var cutoff = lastComplete?.AddHours(-12);
            var limit = cutoff is null ? 2 : Math.Min(remaining, PagesPerAuthor);
            var first = continuation is null ? 1 : Math.Max(1, continuation.Page - 1);
            var joined = continuation is null;
            var found = new Dictionary<string, TimelinePost>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pages = 0;
            var invalidEntries = false;
            for (var page = first; page < first + limit; page++)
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
                var pastCutoff = cutoff is { } boundary && result.Posts.Length > 0 &&
                    result.Posts.All(post => post.Published < boundary);
                if (!joined)
                {
                    // 新帖和删帖会改变页码。先找到上批的尾部动态，再认可本批查到了旧边界。
                    joined = result.Posts.Any(post => continuation!.Anchors.Contains(post.Id, StringComparer.Ordinal));
                    if (!joined)
                    {
                        if (terminal || result.Returned == 0 || pastCutoff)
                            return Finish(false, restart: true);
                        continue;
                    }
                }
                if (result.Returned == 0)
                    return Finish((result.LastPage is null or 0 || terminal) && !invalidEntries);
                if (!hasNewId && !terminal) return Finish(false);
                // 短页后仍可能有帖子。整页都早于回查边界才结束，避免置顶旧帖造成提前停止。
                if (terminal || pastCutoff)
                    return Finish(!invalidEntries);
                if (page == first + limit - 1 && cutoff is not null && !invalidEntries)
                {
                    var next = new TimelineContinuation(started, page, result.Posts.TakeLast(3).Select(post => post.Id).ToArray());
                    return new("Partial", started, found.Values.ToArray(), pages, Continuation: next);
                }
            }
            if (!joined) return Finish(false, restart: true);
            return Finish(cutoff is null && !invalidEntries);

            TimelineScan Finish(bool complete, bool restart = false) =>
                new(complete ? "Read" : "Partial", started, found.Values.ToArray(), pages, RestartFromFirstPage: restart);
        }
    }
}
