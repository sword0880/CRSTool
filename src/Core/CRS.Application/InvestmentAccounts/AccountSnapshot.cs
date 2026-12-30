namespace CRS.Application;

// 金额原币展示，缺失值不补零。不同券商或不同账期的事实不进入税务及绩效仓储。
public sealed record AccountLine(string Section, string Symbol, string Kind, string Currency,
    decimal? Quantity = null, decimal? Price = null, decimal? Value = null, decimal? Cost = null,
    string? Time = null, decimal? Commission = null, string? CommissionCurrency = null, string? EventKey = null,
    string? Market = null, string? Origin = null, string? OrderKey = null, TransactionWindow? FillWindow = null,
    TradeEvidence? Evidence = null)
{
    public override string ToString() => Section;
}

// 只保存报表实际列出的净额。税费沿用报表符号，年报总费用已含各分项。
public sealed record TradeEvidence(string Asset,decimal? Multiplier,decimal? Taxes,decimal? ReportedNet,
    bool MissingFee=false,bool GrossMismatch=false)
{
    public override string ToString() => "TradeEvidence";
}

public sealed record OrderFeeItem(string Kind,decimal Amount)
{
    public override string ToString() => "OrderFeeItem";
}

// 一份订单费用可以对应多笔成交。分项只用于核对，不参与汇总。
public sealed record OrderFee(string OrderKey,string Currency,decimal Total,OrderFeeItem[] Items,DateTimeOffset Checked)
{
    public override string ToString() => "OrderFee";
}

public sealed record AccountSnapshot(string Key, string Label, string Source, DateOnly From, DateOnly To,
    string Currency, decimal? NetAssets, AccountLine[] Lines, string Coverage, DateTimeOffset Received,
    InvestmentRate[]? Rates = null, int[]? FileYears = null, int[]? CashYears = null, bool HistoryOnly = false,
    TransactionCoverage? Sync = null, bool ExecutionSection = false, OrderFee[]? OrderFees = null)
{
    public override string ToString() => Label;
}
