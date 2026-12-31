using System.Text.Json;
using System.Text.Json.Serialization;

// Jobs 可以链接本文件，无需引用 WPF。金额为元，比例为小数，只有年报及 R9 的扣非 ROE 用百分数。
namespace CRS.Plugins.EquityResearch;

internal static class ScreeningProtocol
{
    public const string PluginId = "crs.equity-research";
    public const int Version = 1;
    public const int PageSize = 50;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
}

internal enum Operation { GetCoverage, GetRun, GetRows, GetSecurity, SaveManualCheck, GetPortfolio, RemoveHolding, GetHongKong, QueueFilings, GetFilings, GetHongKongPortfolio }
internal sealed record FilingQueue(int Count);
internal sealed record FilingReview(string RunId, string Code, string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? CheckedAt, FilingFact[] Facts);
internal sealed record FilingFact(string Item, string Result, string Detail, string Title, DateOnly Date, string Url, string Sha256, int Page, string Excerpt);
internal enum RowScope { Eligible, Excluded, All }
internal enum Decision { Pass, Fail, Uncertain }
internal enum CheckItem { Goodwill, Inventory, RestrictedCash, Pledge, Dividend, OneOff, Cycle, Profitability, CashFlow, Receivables, Payout, Liquidity, NetDebt, Valuation }
internal enum Outcome { Pass, Fail, Missing, Flag, NotApplicable, NotCollected }

internal sealed record ScreeningRequest(Operation Operation, string? RunId = null, string? Code = null,
    RowFilter? Filter = null, int Offset = 0, int Limit = ScreeningProtocol.PageSize,
    CheckInput? Check = null, int Version = ScreeningProtocol.Version, RemovalRequest? Removal = null);
internal sealed record RowFilter(RowScope Scope, bool CycleReviewOnly = false, string? FailedRule = null, string? Search = null);
internal sealed record CheckInput(CheckItem Item, Decision Decision, string Note);
internal sealed record Reply<T>(int Version, T? Data = default, string? Error = null);
internal sealed record Coverage(string Dataset, long Rows, int? Missing = null, DateTimeOffset? LastSuccess = null,
    string? Progress = null);
internal sealed record RunSummary(string RunId, DateOnly AsOf, string RuleVersion, int Total, int Eligible,
    int Missing, bool PortfolioBuilt, RuleCount[] Counts, Change[] Changes, Dictionary<string, decimal> Parameters,
    string? PreviewReason = null);
internal sealed record RuleCount(string RuleId, int Failed, int Missing, int NotCollected = 0);
internal sealed record Change(string Code, string Action, string Reason);
internal sealed record RowPage(string RunId, int Offset, int Total, StockRow[] Rows);
internal sealed record StockRow(string Code, string Name, bool IsFinancial, bool Eligible, bool CycleReview,
    string? Industry = null, int? Rank = null, decimal? Discount = null, decimal? DividendYield = null,
    decimal? PeTtm = null, decimal? PbMrq = null, decimal? Payout = null, decimal? TroughYield = null,
    string? Reason = null, decimal? MarketCap = null, decimal? Turnover = null,
    DateTimeOffset? Updated = null, int Reviewed = 0, int Concerns = 0, CheckItem[]? Automated = null);
internal sealed record HongKongStatus(string Status, int Securities, int Processed, DateTimeOffset Attempted,
    RunSummary? Run = null);
internal sealed record Evidence(string RunId, string Code, RuleFact[] Rules, CashEvent[] Events,
    Report[] Reports, ManualCheck[] Checks, decimal? Close = null, DateOnly? ListDate = null);
internal sealed record RuleFact(string RuleId, Outcome Outcome, decimal? Value = null, string? Reason = null);
internal sealed record CashEvent(DateOnly ExDate, decimal DividendPerShare, decimal BonusPerShare);
internal sealed record Report(int FiscalYear, decimal? ParentNetProfit = null, decimal? BasicEps = null,
    decimal? OperatingIncome = null, decimal? AccountsReceivable = null, decimal? OperatingCashFlow = null,
    decimal? CapitalExpenditure = null, decimal? Cash = null, decimal? TotalDebt = null,
    decimal? DeductedRoePercent = null, decimal? DividendInterestCash = null);
internal sealed record ManualCheck(CheckItem Item, Decision Decision, string Note, DateTimeOffset CheckedAt);
internal sealed record SavedCheck(string RunId, string Code, ManualCheck Check);

internal enum ExitReason { RiskWarning, DividendCancelled, DividendCut, MajorFinding }
internal sealed record RemovalRequest(ExitReason Reason, CheckItem Item, DateTimeOffset CheckedAt);
internal sealed record HoldingExit(ExitReason Reason, string Evidence, DateTimeOffset RecordedAt);
internal sealed record Holding(StockRow Stock, HoldingExit? Exit = null);
internal sealed record ShadowPortfolio(string RunId, DateOnly AsOf, Holding[] Holdings);
