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

        private async Task<BackgroundJobResult> ExecuteCoreAsync(string jobId, IWebProxy? proxy, CancellationToken token)
        {
            if (jobId == StockDirectoryJobId) return await RefreshStockDirectoryAsync(token);
            if (jobId == PortfolioProbeJobId) return await ExecutePortfolioProbeAsync(proxy, token);
            if (jobId != WatchProtocol.LeadJobId) return new("Rejected");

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

            var timeline = await DiscoverTimelinesAsync(reader, sources, token);
            var originals = await ReadOriginalPagesAsync(api, timeline.OriginalLimit, token);
            var retries = new[] { timeline.RetryAfter, originals.RetryAfter }
                .OfType<TimeSpan>().ToArray();
            var checkpoint = timeline.Note + (originals.Note ?? " 原帖补全无待处理记录。");
            if (retries.Length > 0)
                return new("RetryDeferred", checkpoint, retries.Max());
            if (timeline.Completed == 0 && timeline.PartiallyRead == 0)
                return new("Failed", checkpoint + " 本轮未取得完整或部分可用的作者动态，已保留历史线索。");
            return BackgroundJobResult.Success(checkpoint);
        }
        private async Task<BackgroundJobResult> ExecutePortfolioProbeAsync(IWebProxy? proxy, CancellationToken token)
        {
            string? loginCookie;
            await gate.WaitAsync(token);
            try
            {
                var current = store ?? throw new InvalidOperationException("观点追踪尚未启动。");
                loginCookie = current.ReadLoginCookie();
            }
            finally { gate.Release(); }

            await using var api = XueqiuPortfolioApi.Open(proxy, loginCookie);
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", token);
            var detail = string.Join("；", result.Endpoints.Select(item =>
                $"{item.Name}: {item.State}, HTTP {item.HttpStatus?.ToString() ?? "N/A"}, " +
                $"records {item.RecordCount?.ToString() ?? "N/A"}, {item.ElapsedMilliseconds}ms" +
                (item.BusinessCode is { } code ? $", code {code}" : "") +
                (item.Detail is { Length: > 0 } message ? $", {message}" : "")));
            var blocked = result.HasBlocked;
            var retry = result.Endpoints.Where(item => item.RetryAfterSeconds.HasValue)
                .Select(item => TimeSpan.FromSeconds(item.RetryAfterSeconds!.Value)).DefaultIfEmpty().Max();
            if (blocked)
                return new BackgroundJobResult("RetryDeferred", result.Summary + " " + detail,
                    retry > TimeSpan.Zero ? retry : TimeSpan.FromMinutes(30));
            if (!result.IsComplete)
                return new BackgroundJobResult("Failed", result.Summary + " " + detail);
            return BackgroundJobResult.Success(result.Summary + " " + detail);
        }

    }
}


