using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry
{
    internal static bool HistoryWindow(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).Hour < 6;

    private sealed partial class Session
    {
        private sealed record HistoryRun(string Note = "", TimeSpan? RetryAfter = null);

        private async Task<HistoryRun> FillHistoryAsync(IAuthorTimelineReader reader, TimelineRun live,
            CollectionMetrics metrics, CancellationToken token)
        {
            // 实时任务空闲后最多借用八页。复用同一会话、同一批次额度和接口退避。
            var budget = Math.Min(live.SparePages, PagesPerAuthor);
            CollectionFrequency frequency;
            string[] accounts;
            await gate.WaitAsync(token);
            try
            {
                var now = WatchProtocol.BeijingNow;
                if (store is null || store.ReadEndpointPause(XueqiuEndpoint.Timeline, now) is not null ||
                    store.NeedsEndpointRecovery(XueqiuEndpoint.Timeline, now)) return new();
                frequency = store.ReadCollectionFrequency();
                accounts = store.DueHistory(now.AddMinutes(-frequency.ContinueMinutes), budget);
            }
            finally { gate.Release(); }
            var requested = 0;
            var added = 0;
            var finished = 0;
            TimeSpan? retry = null;
            var failure = "";
            foreach (var account in accounts)
            {
                AuthorBackfill? current;
                await gate.WaitAsync(token);
                try { current = store?.PendingBackfill(account); }
                finally { gate.Release(); }
                if (current is null) continue;
                var seeded = live.Seeded?.Contains(account) == true;
                var limit = Math.Min(budget - requested, seeded ? PagesPerAuthor - 1 : PagesPerAuthor);
                if (limit < (seeded || current.Page == 0 ? 1 : 3)) break;
                TimelineScan scan;
                Volatile.Write(ref runningTimelineAccount, account);
                try
                {
                    scan = await ReadBackfillAsync(account, current, limit, frequency.NewAuthorHistoryDays,
                        ReadAsync, token, seeded);
                }
                finally { Volatile.Write(ref runningTimelineAccount, null); }
                await gate.WaitAsync(token);
                try
                {
                    if (store?.IsActiveAuthor(account) != true) continue;
                    using (metrics.Save.Measure()) added += store.SaveTimeline(account, scan, token, historyOnly: true);
                    if (scan.Backfill?.Discovered == true) finished++;
                }
                finally { gate.Release(); }
                if (scan.State is not ("Read" or "Backfilling"))
                {
                    failure = $" 历史分页暂停（{scan.Failure?.Describe() ?? scan.State}）。";
                    if (XueqiuApiFailure.IsGlobalPause(scan.HttpStatus, scan.Failure))
                        retry = scan.RetryAfter ?? (scan.HttpStatus == 567 ? TimeSpan.FromHours(6) : XueqiuApiFailure.EndpointDelay);
                    break;
                }
            }
            if (finished < accounts.Length) retry ??= TimeSpan.FromMinutes(frequency.ContinueMinutes);
            var note = accounts.Length == 0 ? "" : $" 历史回补 {requested} 页，完成 {finished} 位，新增 {added} 条。{failure}";
            return new(note, retry);

            async Task<TimelinePage> ReadAsync(string account, int page, CancellationToken cancellation)
            {
                if (requested > 0 || live.Attempted > 0)
                    using (metrics.Wait.Measure()) await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
                bool pending;
                await gate.WaitAsync(cancellation);
                try
                {
                    if (store == null || !store.IsActiveAuthor(account, out pending)) return new("Removed", []);
                    requested++;
                }
                finally { gate.Release(); }
                using (metrics.History.Measure()) return await ReadNamedTimelineAsync(reader,account,page,pending,cancellation);
            }
        }
    }
}
