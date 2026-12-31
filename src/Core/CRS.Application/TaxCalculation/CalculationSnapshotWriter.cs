using CRS.Application.Abstractions;
using System.Text;
using System.Text.Json;

namespace CRS.Application;

/// <summary>与规范化输入读取器共用快照契约。按原字段顺序序列化，维持输入摘要。</summary>
internal sealed class CalculationSnapshotWriter(ICalculationEvidence evidence)
{
    internal (string Json, string Digest) WriteInput(ImportData data, string[] files, string? openingXml,
        bool openingZero, bool scopeConfirmed, CarryDocument? carry, CostLot[] rawOpeningLots,
        RoundingState[] rawOpeningRounding, bool saveCanonicalSnapshot, string? canonicalInputOverride)
    {
        // 规范化快照同时保存排序后的领域记录，使历史结果在原文件暂时不可用时仍可重放审计。
        // 指纹采用解析器返回的冻结来源，不在计算结束后重新打开可能已被替换的原件。
        string SourceHash(string path,bool opening)
        {
            var hashes=data.Sources.Where(s=>s.File==Path.GetFileName(path) && s.Opening==opening)
                .Select(s=>s.Sha256.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
            if(hashes.Length!=1 || string.IsNullOrWhiteSpace(hashes[0]))
                throw new CrsException("解析来源缺少唯一内容摘要，不能生成可信输入快照。");
            return hashes[0];
        }
        var fileRefs = files.Select(path => new { name = Path.GetFileName(path), sha256 = SourceHash(path,false) })
            .OrderBy(x => x.name, StringComparer.Ordinal).ThenBy(x => x.sha256, StringComparer.Ordinal).ToArray();
        var openingRef = openingXml is null ? null : new { name = Path.GetFileName(openingXml), sha256 = SourceHash(openingXml,true) };
        object canonicalValue = saveCanonicalSnapshot ? new
        {
            schema = "CRS.CanonicalInput.v2", files = fileRefs, opening = openingRef, carry,
            broker = data.Broker, annualIncome = StableRows(data.AnnualIncome), fundMovements = StableRows(data.FundMovements),
            tradeAmountChecks = StableRows(data.TradeAmountChecks), securityMovements = StableRows(data.SecurityMovements), beginningPositions = StableRows(data.BeginningPositions),
            trades = FifoOrdering.Trades(data.Trades),
            reportedSales = FifoOrdering.Trades(data.ReportedSales),
            cash = StableRows(data.Cash),
            openingLots = rawOpeningLots,
            positions = StableRows(data.Positions), sources = StableRows(data.Sources),
            openingRounding = StableRows(rawOpeningRounding), cashChecks = StableRows(data.CashChecks),
            warnings = data.Warnings.Order(StringComparer.Ordinal), issues = StableRows(data.Issues),
            confirmations = new { openingZero, scopeConfirmed, taxpayerScopeId = "LOCAL_USER" }
        } : new
        {
            schema = "CRS.InputReferences.v1", files = fileRefs, opening = openingRef,
            confirmations = new { openingZero, scopeConfirmed, taxpayerScopeId = "LOCAL_USER" }
        };
        var canonical = canonicalInputOverride ?? JsonSerializer.Serialize(canonicalValue);
        if(canonicalInputOverride is null && data.AccountPeriods.Count>0)
        {
            // 新契约显式保存期间依据；不能向旧 v2／引用 v1 快照偷偷添加字段。
            var node=System.Text.Json.Nodes.JsonNode.Parse(canonical)!.AsObject();
            node["schema"]=saveCanonicalSnapshot?"CRS.CanonicalInput.v3":"CRS.InputReferences.v2";
            node["accountPeriods"]=JsonSerializer.SerializeToNode(data.AccountPeriods.OrderBy(p=>p.Account,StringComparer.Ordinal));
            canonical=node.ToJsonString();
        }
        return (canonical, evidence.Hash(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>快照其他集合以完整记录的序列化键稳定排序，避免相同局部键仍依赖文件选择顺序。</summary>
    private static IEnumerable<T> StableRows<T>(IEnumerable<T> rows) => rows.OrderBy(row => JsonSerializer.Serialize(row), StringComparer.Ordinal);

    internal void AttachAudit(CalculationResult result, TimeProvider clock, ReplayExecutionContext? replayContext,
        IExchangeRateProvider rates, CarryDocument? carry, bool saveCanonicalSnapshot)
    {
        result.SnapshotId = Guid.NewGuid().ToString("N");
        // 快照保留实际输入指纹和口径，服务令牌从不进入计算模型。
        result.SnapshotJson = JsonSerializer.Serialize(new { result.SnapshotId, year = result.Year, createdUtc = CRS.Timing.BeijingClock.Read(clock),
            policy = TaxEngine.PolicyVersion, algorithm = ReplayExecutionContext.SupportedAlgorithm, version = typeof(CalculationService).Assembly.GetName().Version?.ToString(),
            configuration = replayContext?.Configuration ?? rates.Fingerprint, sources = result.Sources, rates = result.Rates,
            openingZero = result.OpeningZero, scopeConfirmed = result.ScopeConfirmed,
            calculationStatus = result.CalculationStatus, dataCompleteness = result.DataCompleteness, reconciliationStatus = result.ReconciliationStatus,
            usageLabel = result.UsageLabel, taxpayerScopeId = result.TaxpayerScopeId, coveredAccounts = result.CoveredAccounts,
            inputRecoveryMode = result.InputRecoveryMode, canonicalInputDigest = result.CanonicalInputDigest, isReplayable = result.IsReplayable,
            carry = carry?.SourceSnapshotId, carryFingerprint = carry is null ? null : evidence.HashJson(carry),
            coreAssembly = evidence.FileHash(typeof(FifoEngine).Assembly.Location),
            infrastructureAssembly = evidence.InfrastructureAssemblyHash, result.Complete, summary = result.Summary });
        // 新生成的快照也遵守相同契约，超限或结构错误不得先保存为不可读取的历史任务。
        using var validatedInput=CanonicalInputReader.Read(result,saveCanonicalSnapshot);
    }
}
