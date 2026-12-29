namespace CRS.Application;

// 金额原币展示，缺失值不补零。不同券商或不同账期的事实不进入税务及绩效仓储。
public sealed record AccountLine(string Section, string Symbol, string Kind, string Currency,
    decimal? Quantity = null, decimal? Price = null, decimal? Value = null, decimal? Cost = null,
    string? Time = null, decimal? Commission = null, string? CommissionCurrency = null, string? EventKey = null,
    string? Market = null, string? Origin = null)
{
    public override string ToString() => Section;
}

public sealed record AccountSnapshot(string Key, string Label, string Source, DateOnly From, DateOnly To,
    string Currency, decimal? NetAssets, AccountLine[] Lines, string Coverage, DateTimeOffset Received,
    InvestmentRate[]? Rates = null, int[]? FileYears = null, int[]? CashYears = null, bool HistoryOnly = false,
    TransactionCoverage? Sync = null, bool ExecutionSection = false)
{
    public override string ToString() => Label;
}
