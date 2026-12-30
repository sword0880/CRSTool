namespace CRS.Worker.Ipc;

// 仅限本机管理管道。引用及游标是短期随机值，不能传递账户号或指定上游路径。
public sealed record FutuAccountRead(string Dataset, string? Reference = null, string? Cursor = null,
    DateOnly? From = null, DateOnly? To = null, string? OrderKey = null)
{
    public override string ToString() => "FutuAccountRead";
}
public sealed record FutuAccountChoice(string Reference, string Label, string[] Markets,
    string? AccountKey = null, long Revision = 0);
public sealed record FutuAccountRow(string Symbol, string Kind, string Currency, decimal? Quantity = null,
    decimal? Price = null, decimal? Value = null, decimal? Cost = null, string? Time = null, string? EventKey = null,
    string? OrderKey = null)
{
    public override string ToString() => "FutuAccountRow";
}
public sealed record FutuFeeItem(string Kind, decimal Amount)
{
    public override string ToString() => "FutuFeeItem";
}
public sealed record FutuOrderFee(string OrderKey, string Currency, decimal Total, FutuFeeItem[] Items)
{
    public override string ToString() => "FutuOrderFee";
}
public sealed record FutuAccountPage(string Status, FutuAccountChoice[]? Accounts = null, FutuAccountRow[]? Rows = null,
    string? Cursor = null, string? AccountKey = null, DateTimeOffset? AsOf = null,
    DateOnly? From = null, DateOnly? To = null, FutuOrderFee? Fee = null);
