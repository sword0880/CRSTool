namespace CRS.Worker.Ipc;

// 仅限本机管理管道。引用及游标是短期随机值，不能传递账户号或指定上游路径。
public sealed record FutuAccountRead(string Dataset, string? Reference = null, string? Cursor = null,
    DateOnly? From = null, DateOnly? To = null);
public sealed record FutuAccountChoice(string Reference, string Label, string[] Markets,
    string? AccountKey = null, long Revision = 0);
public sealed record FutuAccountRow(string Symbol, string Kind, string Currency, decimal? Quantity = null,
    decimal? Price = null, decimal? Value = null, decimal? Cost = null, string? Time = null, string? EventKey = null)
{
    public override string ToString() => "FutuAccountRow";
}
public sealed record FutuAccountPage(string Status, FutuAccountChoice[]? Accounts = null, FutuAccountRow[]? Rows = null,
    string? Cursor = null, string? AccountKey = null, DateTimeOffset? AsOf = null,
    DateOnly? From = null, DateOnly? To = null);
