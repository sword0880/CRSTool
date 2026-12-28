using System.IO;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal enum PortfolioState { Abnormal, Backfill, Waiting, Normal, Preview, Paused }

internal sealed record PortfolioMonitorRow(PortfolioHeader Header)
{
    public string Id => Header.Symbol;
    public string Name => Header.Name.Length == 0 ? "待获取名称" : Header.Name;
    public string Category => Header.Group is { Length: > 0 } group ? group : "未分组";
    public int Count => Header.Events;
    public string SucceededTime => Time(Header.Synced);
    public string AttemptTime => Time(Header.Attempted);
    public string EligibleTime => Time(Header.Due);
    public PortfolioState State => Header switch
    {
        { State: "已暂停" } => PortfolioState.Paused,
        { Issue: not null } => PortfolioState.Abnormal,
        { State: "预览" } => PortfolioState.Preview,
        { Backfilling: true } => PortfolioState.Backfill,
        { Queued: true } or { Synced: null } or { State: "待预览" } => PortfolioState.Waiting,
        _ => PortfolioState.Normal
    };
    public string StateLabel => Label(State);
    internal static string Label(PortfolioState state) => state switch
    {
        PortfolioState.Abnormal => "采集异常", PortfolioState.Backfill => "回补/续采",
        PortfolioState.Waiting => "等待采集", PortfolioState.Normal => "采集正常",
        PortfolioState.Preview => "待确认", _ => "已暂停"
    };
    internal static string Time(DateTimeOffset? time) => time?.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm") ?? "—";
    internal string Details => string.Join(" · ", new[]
    {
        Id, Name, Header.Manager, Header.State, Header.Queued ? "已排队" : null, Header.Issue,
        Header.History is { } history ? $"历史核对 {history.Scanned}/{history.Total} 条" : null,
        Header.Coverage
    }.Where(value => !string.IsNullOrWhiteSpace(value)));
}

internal sealed record PortfolioMonitor(PortfolioMonitorRow[] Rows, DateTimeOffset SnapshotAt, DateTimeOffset? RestrictedUntil)
{
    internal int Normal => Rows.Count(row => row.State == PortfolioState.Normal);
    internal int Active => Rows.Count(row => row.State is not (PortfolioState.Paused or PortfolioState.Preview));
    internal DateTimeOffset? LastSucceeded => Rows.Max(row => row.Header.Synced);

    // 后台组合列表按页返回，打开窗口及刷新时读取全部未归档组合，窗口内筛选和翻页复用同一份数据。
    internal static async Task<PortfolioMonitor> ReadAsync(
        Func<PortfolioCommand, CancellationToken, Task<PortfolioPage>> read, CancellationToken token)
    {
        var rows = new Dictionary<string, PortfolioMonitorRow>(StringComparer.Ordinal);
        var offset = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var page = await read(new("", Offset: offset), token);
            foreach (var header in page.Items) rows[header.Symbol] = new(header);
            offset += page.Items.Length;
            if (offset >= page.Total && rows.Count == page.Total)
                return new(rows.Values.OrderBy(row => row.State).ThenBy(row => row.Name).ToArray(),
                    WatchProtocol.BeijingNow, page.RestrictedUntil);
            if (offset >= page.Total || page.Items.Length == 0)
                throw new InvalidDataException("组合列表已变化，请刷新采集状态。");
        }
    }

    internal PortfolioMonitorRow[] Filter(string search, PortfolioState? state) =>
        Rows.Where(row => (state == null || row.State == state) &&
            $"{row.Id} {row.Name} {row.Header.Manager} {row.Category}".Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
}
