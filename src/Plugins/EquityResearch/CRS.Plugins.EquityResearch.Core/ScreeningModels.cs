namespace CRS.Plugins.EquityResearch.Core;

public sealed record SecurityFact(string Code, string Name, DateOnly? ListDate, bool IsFinancial, string? Industry);
public sealed record DailyBar(DateOnly Date, decimal Close, decimal Turnover);
public sealed record CashEvent(DateOnly ExDate, decimal DividendPerShare, decimal BonusPerShare);
public sealed record AnnualReport(int FiscalYear, decimal? ParentNetProfit, decimal? BasicEps,
    decimal? OperatingIncome, decimal? AccountsReceivable, decimal? OperatingCashFlow,
    decimal? CapitalExpenditure, decimal? Cash, decimal? TotalDebt, decimal? DeductedRoePercent);
public sealed record ValuationFact(decimal? PeTtm, decimal? PbMrq);
public sealed record SecurityInput(SecurityFact Security, ValuationFact Valuation,
    IReadOnlyList<DailyBar> Bars, IReadOnlyList<CashEvent> Events, IReadOnlyList<AnnualReport> Reports);

public sealed record ScreeningParameters(
    decimal MinMarketCap = 5_000_000_000m, decimal MinTurnover = 30_000_000m,
    decimal MaxPe = 15m, decimal MaxPb = 1.5m, decimal MinYield = 0.04m,
    decimal MinPayout = 0.50m, decimal MinPayoutFinancial = 0.30m, decimal MaxReceivableGap = 0.20m,
    decimal TroughYieldFlag = 0.03m, decimal RoeCap = 0.25m,
    int PortfolioSize = 30, int MinPortfolioSize = 20, int MaxPerIndustry = 6,
    int KeepRank = 45, decimal SwapGap = 0.15m);

public sealed record ScreeningInput(DateOnly AsOf, string RuleVersion, ScreeningParameters Parameters,
    IReadOnlyList<DateOnly> TradingDays, IReadOnlyList<SecurityInput> Securities,
    IReadOnlyList<string> CurrentHoldings);

public enum RuleOutcome { Pass, Fail, Missing, Flag, NotApplicable }
public sealed record RuleResult(string RuleId, RuleOutcome Outcome, decimal? Value, string? Reason);
public sealed record SecurityResult(string Code, IReadOnlyList<RuleResult> Rules, bool Eligible,
    decimal? Discount, decimal? DividendYield, int? Rank, bool CycleReview);
public sealed record PortfolioChange(string Code, string Action, string Reason);
public sealed record ScreeningResult(DateOnly AsOf, string RuleVersion, string InputSha256,
    IReadOnlyList<SecurityResult> Securities, IReadOnlyList<string> Portfolio,
    IReadOnlyList<PortfolioChange> Changes, bool PortfolioBuilt);
