using System.Text.RegularExpressions;

namespace CRS.Plugins.XueqiuWatch.Core;

public sealed record PortfolioCommand(string Symbol, string Action = "list", Guid Revision = default, int Offset = 0,
    string? Search = null, string? Filter = null, string? Cursor = null)
{
    public const string SyncJob = "sync-portfolios";
    public static string Normalize(string? raw)
    {
        var text = raw?.Trim() ?? "";
        if (text.Length > 512) throw new ArgumentException("组合链接过长。");
        if (Uri.TryCreate(text, UriKind.Absolute, out var url))
        {
            if (url.Scheme != "https" || url.Host is not ("xueqiu.com" or "www.xueqiu.com") ||
                url.UserInfo.Length != 0 || !url.IsDefaultPort || !url.AbsolutePath.StartsWith("/P/", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请使用雪球组合链接 https://xueqiu.com/P/ZHxxxxxx。");
            text = url.AbsolutePath[3..].TrimEnd('/');
        }
        text = text.ToUpperInvariant();
        if (!Regex.IsMatch(text, @"^ZH[0-9]{6}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("请输入 ZH 加 6 位数字，或雪球组合链接。");
        return text;
    }
}

public sealed record PortfolioHeader(string Symbol, Guid Revision, string Name = "", string Manager = "",
    string State = "待预览", bool Pinned = false, int Unread = 0, DateTimeOffset? Latest = null,
    DateTimeOffset? Synced = null, DateTimeOffset? Attempted = null, string? Issue = null,
    DateTimeOffset? Due = null, bool Queued = false, string? Coverage = null, int Events = 0);

public sealed record PortfolioStock(string Code, string Name, decimal? Weight, decimal? Before = null);
public sealed record PortfolioEvent(string Id, DateTimeOffset Time, PortfolioStock[] Rows,
    bool HasDetail = false, bool Draft = false, bool Revised = false);
public sealed record PortfolioNav(DateOnly Day, decimal Value);
public sealed record PortfolioSnapshot(PortfolioStock[] Holdings, decimal? Cash, DateTimeOffset? AsOf,
    PortfolioNav[] Nav, string? Source = null);
public sealed record PortfolioPage(PortfolioHeader[] Items, int Total = 0, PortfolioSnapshot? Snapshot = null,
    PortfolioEvent[]? Events = null, string? Next = null, int All = 0, int New = 0, int Errors = 0, int Paused = 0,
    DateTimeOffset? RestrictedUntil = null);
