using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry
{
    private sealed partial class Session
    {
        private sealed record OriginalRun(string? Note = null, TimeSpan? RetryAfter = null, int Spare = 0);

        private async Task<OriginalRun> ReadOriginalPagesAsync(IOriginalPageReader reader, int limit,
            CollectionMetrics metrics, CancellationToken token, bool historyOnly = false)
        {
            if (limit == 0) return new(" 等待下一批再继续核对原帖。");
            // 在存储锁内取出待查线索，释放锁再请求 API，避免阻塞界面查询和补录。
            OriginalPageLead[] queue;
            await gate.WaitAsync(token);
            try
            {
                var now = WatchProtocol.BeijingNow;
                if (store?.ReadEndpointPause(XueqiuEndpoint.Original, now) is { } pause)
                    return new($" 雪球原帖 API（{pause.Reason}）暂停读取至 {pause.Until:yyyy-MM-dd HH:mm}。",
                        pause.IsGlobal ? pause.Until - now : null);
                queue = store?.OriginalPageQueue(now, limit, historyOnly) ?? [];
            }
            finally { gate.Release(); }
            if (queue.Length == 0) return new(Spare: limit);

            var read = 0;
            var saved = 0;
            var incomplete = 0;
            var unavailable = 0;
            OriginalPageRead? restricted = null;
            XueqiuApiFailure? lastFailure = null;
            var consecutiveFailures = 0;
            TimeSpan? retry = null;
            foreach (var post in queue)
            {
                // 首条立即处理，后续逐条等待 1 到 4 秒。取消任务时立即结束等待。
                if (read > 0 || historyOnly)
                    using (metrics.Wait.Measure()) await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(1, 5)), token);
                if (historyOnly && !HistoryWindow(WatchProtocol.BeijingNow)) break;
                await gate.WaitAsync(token);
                bool active;
                try { active = store?.IsActiveAuthor(post.Account) == true; }
                finally { gate.Release(); }
                if (!active) continue; // 作者可能在队列建立后被移出，不能再请求其原帖。
                OriginalPageRead result;
                using ((historyOnly ? metrics.HistoricalBody : metrics.Original).Measure())
                    result = await reader.ReadAsync(post, token);
                read++;
                var localRestriction = result.State == "AccessRestricted" && result.Failure is not null &&
                    !XueqiuApiFailure.IsGlobalPause(result.HttpStatus, result.Failure);
                bool stillActive;
                await gate.WaitAsync(token);
                try
                {
                    stillActive = store?.IsActiveAuthor(post.Account) == true;
                    using var save = metrics.Save.Measure();
                    if (stillActive && store?.SaveOriginalPage(post, result, WatchProtocol.BeijingNow, token) == true) saved++;
                    if (stillActive && localRestriction)
                        store?.PauseEndpoint(XueqiuEndpoint.Original, WatchProtocol.BeijingNow.Add(XueqiuApiFailure.EndpointDelay), result.Failure!);
                }
                finally { gate.Release(); }
                if (!stillActive) continue;
                if (result.State == "BodyUnavailable") incomplete++;
                if (result.State is "Unavailable" or "AccessRestricted" or "RateLimited") unavailable++;
                lastFailure = result.Failure ?? lastFailure;
                // 每条结果单独落库。后续请求限流、访问受限或连续连接失败时，已取得的结果仍可查询。
                // Endpoint-local restrictions stop only this detail pass. Only shared
                // 429/567 restrictions defer the whole collection job.
                retry = XueqiuApiFailure.IsGlobalPause(result.HttpStatus, result.Failure)
                    ? result.RetryAfter ?? (result.HttpStatus == 567 ? TimeSpan.FromHours(6) : null)
                    : null;
                restricted = result.State == "AccessRestricted" ? result : null;
                consecutiveFailures = result.State == "Unavailable" ? consecutiveFailures + 1 : 0;
                if (retry is not null || restricted is not null || consecutiveFailures >= 3) break;
            }
            var note = $" API 核对原帖 {read} 条，取得全文 {saved} 条，正文不完整 {incomplete} 条，读取失败 {unavailable} 条。";
            if (restricted?.HttpStatus == 405)
                note += " 雪球原帖 API 访问受限（HTTP 405），本轮停止读取原帖。";
            else if (restricted?.HttpStatus == 567)
                note += " 雪球原帖 API 访问受限（HTTP 567），暂停原帖读取 6 小时。";
            else if (restricted?.Failure is not null) note += " 原帖接口暂停 30 分钟。";
            else if (restricted is not null) note += " 雪球原帖 API 访问受限，本轮停止读取原帖。";
            else if (retry is not null) note += " 雪球原帖 API 限流（HTTP 429），本轮停止读取原帖。";
            if (consecutiveFailures >= 3) note += " 原帖连续连接失败，本轮停止读取原帖。";
            if (lastFailure is not null) note += $" 最近一次原帖错误：{lastFailure.Describe()}。";
            return new(note, retry, restricted is null && retry is null && consecutiveFailures < 3 ? limit - read : 0);
        }
    }
}
