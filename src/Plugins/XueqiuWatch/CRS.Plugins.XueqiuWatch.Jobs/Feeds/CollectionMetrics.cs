using System.Diagnostics;

namespace CRS.Plugins.XueqiuWatch.Jobs;

// 每轮独立统计，只记录耗时和数量。沿用任务历史的清理策略，不额外写逐帖日志。
internal sealed class CollectionMetrics
{
    internal sealed class Timer
    {
        private TimeSpan elapsed;
        internal int Count { get; private set; }
        internal long Milliseconds => (long)elapsed.TotalMilliseconds;
        internal long Slowest { get; private set; }
        internal Sample Measure() => new(this, Stopwatch.GetTimestamp());
        internal readonly struct Sample(Timer owner, long start) : IDisposable
        {
            public void Dispose()
            {
                var duration = Stopwatch.GetElapsedTime(start);
                owner.elapsed += duration;
                owner.Count++;
                owner.Slowest = Math.Max(owner.Slowest, (long)duration.TotalMilliseconds);
            }
        }
    }

    private readonly long started = Stopwatch.GetTimestamp();
    internal Timer Live { get; } = new();
    internal Timer Original { get; } = new();
    internal Timer History { get; } = new();
    internal Timer HistoricalBody { get; } = new();
    internal Timer Wait { get; } = new();
    internal Timer Save { get; } = new();
    internal int? Due { get; set; }
    internal int? Pending { get; set; }
    internal int? HighDue { get; set; }
    internal int HighAttempted { get; set; }

    internal string Append(string summary, TimeSpan? next)
    {
        var total = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var other = Math.Max(0, total - Live.Milliseconds - Original.Milliseconds - History.Milliseconds
            - HistoricalBody.Milliseconds - Wait.Milliseconds - Save.Milliseconds);
        var counts = Due.HasValue ? $"到期{Due}，重点检查{HighAttempted}/{HighDue}，待续{Pending}。" : "";
        var retry = next is { } delay ? $" 下次等待{Math.Ceiling(delay.TotalSeconds)}秒。" : "";
        var metrics = $" {counts}耗时(ms) 总计{total}，动态{Live.Milliseconds}/{Live.Count}页，正文{Original.Milliseconds}/{Original.Count}条，"
            + $"历史分页{History.Milliseconds}/{History.Count}页，历史正文{HistoricalBody.Milliseconds}/{HistoricalBody.Count}条，"
            + $"最慢请求{Math.Max(Math.Max(Live.Slowest, Original.Slowest), Math.Max(History.Slowest, HistoricalBody.Slowest))}，"
            + $"主动间隔{Wait.Milliseconds}，写库{Save.Milliseconds}，其他{other}。{retry}";
        // 摘要放前面、性能数据放后面。超出 1024 字符时先截短摘要，保住本轮耗时和退避信息。
        // 旧版 Worker 会把超长摘要整轮改判为失败，所以插件侧仍自行控制长度。
        const int limit = 1024;
        if (metrics.Length >= limit) return metrics[..limit];
        var available = limit - metrics.Length;
        return (summary.Length > available ? summary[..Math.Max(0, available - 1)] + "…" : summary) + metrics;
    }
}
