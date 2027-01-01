using System.Net;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry
{
    private sealed partial class Session
    {
        public Task<BackgroundJobResult> ExecuteAsync(string jobId, CancellationToken token) =>
            ExecuteCoreAsync(jobId, null, token);

        public Task<BackgroundJobResult> ExecuteViaProxyAsync(string jobId, IWebProxy? proxy, CancellationToken token) =>
            ExecuteCoreAsync(jobId, proxy, token);

        public Task<BackgroundJobResult> ExecuteViaProxyWithProgressAsync(string jobId, IWebProxy? proxy,
            Func<BackgroundProgress,Task> report, CancellationToken token) =>
            ExecuteCoreAsync(jobId,proxy,token,report);

        public Task<BackgroundJobResult> ExecuteWithProgressAsync(string jobId, string? payload,
            Func<BackgroundProgress,Task> report, CancellationToken token, Guid? commandId=null) =>
            ExecuteCoreAsync(jobId,null,token,report);

        private async Task<BackgroundJobResult> ExecuteCoreAsync(string jobId, IWebProxy? proxy, CancellationToken token,
            Func<BackgroundProgress,Task>? report=null)
        {
            Task Stage(WorkPhase phase) => report?.Invoke(new("SourceStarted"){Work=new(phase,0,null,null)})
                ?? Task.CompletedTask;
            if (jobId == PortfolioCommand.SyncJob) await Stage(WorkPhase.Portfolio);
            if (jobId == StockDirectoryJobId) await Stage(WorkPhase.StockDirectory);
            if (jobId == PortfolioCommand.SyncJob) return await SyncPortfolioAsync(proxy, token);
            if (jobId == StockDirectoryJobId) return await RefreshStockDirectoryAsync(token);
            if (jobId is PortfolioProbeJobId or AnonymousProbeJobId) return await ExecutePortfolioProbeAsync(jobId == AnonymousProbeJobId, proxy, token);
            if (jobId != WatchProtocol.LeadJobId) return new("Rejected");

            await using var routeLease=await EnterTimelineAsync(token);
            var metrics = new CollectionMetrics();
            (Author Author, DateTimeOffset? LastComplete, AuthorBackfill? Backfill)[] sources;
            string? loginCookie;
            await gate.WaitAsync(token);
            try
            {
                var current = store ?? throw new InvalidOperationException("观点追踪尚未启动。");
                sources = current.TimelineSources();
                if (sources.Length == 0) return BackgroundJobResult.Success("观察名单里没有启用的作者。");
                loginCookie = current.ReadLoginCookie();
            }
            finally { gate.Release(); }

            await using var api = openOriginalPages?.Invoke(proxy, loginCookie);
            if (api is not IAuthorTimelineReader reader)
                return new("Rejected", "当前 Worker 未提供雪球作者动态 API。");

            await Stage(WorkPhase.Timeline);
            var timeline = await DiscoverTimelinesAsync(reader, sources, metrics, token);
            if (timeline.OriginalLimit > 0) await Stage(WorkPhase.OriginalPages);
            var originals = await ReadOriginalPagesAsync(api, timeline.OriginalLimit, metrics, token);
            if (timeline.SparePages > 0 && originals.RetryAfter is null) await Stage(WorkPhase.HistoryPages);
            var history = timeline.SparePages > 0 && originals.RetryAfter is null
                ? await FillHistoryAsync(reader, timeline, metrics, token) : new HistoryRun();
            var historicalBodies = originals.Spare > 0 && HistoryWindow(WatchProtocol.BeijingNow) && history.RetryAfter is null
                ? await ReadOriginalPagesAsync(api, originals.Spare, metrics, token, historyOnly: true) : new OriginalRun();
            var retries = new[] { timeline.RetryAfter, originals.RetryAfter, history.RetryAfter, historicalBodies.RetryAfter }
                .OfType<TimeSpan>().ToArray();
            var checkpoint = timeline.Note + (originals.Note ?? " 近期原帖无待处理记录。") + history.Note
                + (historicalBodies.Note is { } details ? " 历史正文：" + details : "");
            if (retries.Length > 0)
                return new("RetryDeferred", metrics.Append(checkpoint, retries.Max()), retries.Max());
            if (timeline.Completed == 0 && timeline.PartiallyRead == 0)
                return new("Failed", metrics.Append(checkpoint + " 本轮未取得完整或部分可用的作者动态，已保留历史线索。", null));
            return BackgroundJobResult.Success(metrics.Append(checkpoint, null));
        }

        private int probingPortfolio;

        private async Task<BackgroundJobResult> ExecutePortfolioProbeAsync(bool anonymous, IWebProxy? proxy, CancellationToken token)
        {
            if (Interlocked.Exchange(ref probingPortfolio, 1) != 0)
                return new("Rejected", "已有组合诊断正在执行。");
            try { return await RunPortfolioProbeAsync(anonymous, proxy, token); }
            finally { Volatile.Write(ref probingPortfolio, 0); }
        }

        private async Task<BackgroundJobResult> RunPortfolioProbeAsync(bool anonymous, IWebProxy? proxy, CancellationToken token)
        {
            string? loginCookie;
            await gate.WaitAsync(token);
            try
            {
                var current = store ?? throw new InvalidOperationException("观点追踪尚未启动。");
                if (current.ReadEndpointPause(XueqiuEndpoint.Portfolio, WatchProtocol.BeijingNow) is { } pause)
                    return new("Rejected", $"组合访问冷却至 {pause.Until:yyyy-MM-dd HH:mm:ss zzz}，未发送请求。{pause.Reason}");
                loginCookie = anonymous ? null : current.ReadLoginCookie();
                if (!anonymous && string.IsNullOrWhiteSpace(loginCookie)) return new("Rejected", "没有可用的雪球登录会话，未发送请求。");
            }
            finally { gate.Release(); }

            await using var api = (openPortfolio ?? XueqiuPortfolioApi.Open)(proxy, loginCookie);
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", token);
            // 两种模式共用组合专属的暂停记录。收到限制后即使取消，也先记下冷却截止时间。
            if (result.HasBlocked)
            {
                await gate.WaitAsync(CancellationToken.None);
                try { result.SavePause(store ?? throw new InvalidOperationException("观点追踪已停止。")); }
                finally { gate.Release(); }
            }
            var report = result.Report(anonymous);
            return result.CanBrowse ? BackgroundJobResult.Success(report) : new("Rejected", report);
        }

    }
}


