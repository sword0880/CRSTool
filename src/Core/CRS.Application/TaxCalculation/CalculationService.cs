using CRS.Application.Abstractions;

namespace CRS.Application;

/// <summary>通过经校验的汇率配置创建计算编排服务。</summary>
public sealed class CalculationService(IExchangeRateProvider rates, IBrokerImporter importer,
    ICarryValidator carryValidator, ICalculationEvidence evidence, Action<string>? operationLog = null,
    TimeProvider? timeProvider = null)
{
    /// <summary>执行年度导入、FIFO、税额及三项对账，并生成不可混用的来源快照。</summary>
    public CalculationResult Calculate(string[] files, int year, bool openingZero, bool scopeConfirmed,
        string? openingXml = null, CarryDocument? carry = null, CancellationToken cancellation = default,
        bool saveCanonicalSnapshot = false, IReadOnlyList<AccountPeriodEvidence>? accountPeriods = null,
        string? recalculatedFromSnapshotId = null)
    {
        if (year is < 2000 or > 2100) throw new CrsException("年度必须在 2000 至 2100 之间。");
        if ((openingXml is not null || carry is not null) && openingZero || openingXml is not null && carry is not null)
            throw new CrsException("期初 XML、结转和期初无持仓确认只能选择一种。");
        // 固定本次文件选择；同名来源不能通过目录不同绕过快照追溯。
        files = files.ToArray();
        if (files.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Any(g => g.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            || openingXml is not null && files.Any(p => string.Equals(Path.GetFileName(p), Path.GetFileName(openingXml), StringComparison.OrdinalIgnoreCase)))
            throw new CrsException("源文件名重复，请保留唯一文件名以便追溯活动报告和期初资料。");
        operationLog?.Invoke($"开始计算；文件数量={files.Length}，年度={year}");
        cancellation.ThrowIfCancellationRequested();
        var data = importer.Parse(files, openingXml, cancellation);
        if (accountPeriods is not null) data.AccountPeriods.AddRange(accountPeriods);
        scopeConfirmed = scopeConfirmed || FutuAnnualEvidence.HasAnnualScope(data, year);
        // IBKR 允许重复选择同一原件，解析器只读取一次，引用清单也只记录一次。
        files = files.DistinctBy(Path.GetFullPath, StringComparer.OrdinalIgnoreCase).ToArray();
        var result = CalculateParsed(data, files, year, openingZero, scopeConfirmed, openingXml, carry, cancellation,
            saveCanonicalSnapshot: saveCanonicalSnapshot, recalculatedFromSnapshotId: recalculatedFromSnapshotId);
        result.SealForPersistence(evidence.InfrastructureAssemblyHash);
        return result.Freeze();
    }

    /// <summary>使用已经规范化的领域输入执行统一计算，供原始导入和本地快照重放共用。</summary>
    private CalculationResult CalculateParsed(ImportData data, string[] files, int year, bool openingZero, bool scopeConfirmed,
        string? openingXml, CarryDocument? carry, CancellationToken cancellation, ReplayExecutionContext? replayContext = null,
        string? canonicalInputOverride = null, bool saveCanonicalSnapshot = false, string? recalculatedFromSnapshotId = null)
    {
        // 保存合入结转前的原始期初记录；完整快照另外保存结转，重放只合入一次。
        var rawOpeningLots = FifoOrdering.Lots(data.OpeningLots).Select(l => l.Copy()).ToArray();
        var rawOpeningRounding = data.OpeningRounding.ToArray();
        var prepared = new AnnualInputPreparation(carryValidator).Prepare(
            data, year, openingZero, scopeConfirmed, carry, cancellation);
        var end = prepared.End;
        var accounts = prepared.Accounts;
        var issues = prepared.Issues;
        var positionReconciled = prepared.PositionReconciled;
        var used = new Dictionary<string, AppliedRate>();
        // 查找汇率并登记实际使用值，未使用的币种不进入底稿。
        decimal Rate(int y, string c)
        {
            var r = replayContext is null ? rates.Get(y, c) : replayContext.GetRate(y, c);
            used[c] = r;
            return r.Value;
        }
        var engine = new FifoEngine();
        var accountTransfers = FutuAccountTransfers.MatchUpgrades(data, year, scopeConfirmed, carry is not null, issues);
        FutuHistoricalPositions.Check(data, year, accountTransfers, issues, cancellation);
        var matches = engine.Calculate(data.Trades, data.OpeningLots, data.OpeningRounding, issues, year, Rate, cancellation, accountTransfers);
        issues.AddRange(engine.Issues);
        positionReconciled = AnnualReconciliation.CheckPositions(data, end, accounts, engine, issues, positionReconciled, cancellation);
        var tax = AnnualTaxCalculation.Calculate(data, year, matches, issues, Rate);
        var checks = AnnualReconciliation.CheckSalesAndCash(data, year, prepared, matches, cancellation);
        foreach (var r in used.Values.Where(r => !r.SourceConfirmed))
            issues.Add(new("RATE_SOURCE", "实际使用的汇率尚未登记来源。", Currency: r.Currency));
        var clock = timeProvider ?? TimeProvider.System;
        // 业务年度固定使用北京时间；宿主时区不能改变同一时刻的临时结果状态。
        var provisional = replayContext?.Provisional ?? (year >= CRS.Timing.BeijingClock.Read(clock).Year || used.Values.Any(r => r.Provisional));
        var writer = new CalculationSnapshotWriter(evidence);
        var input = writer.WriteInput(data, files, openingXml, openingZero, scopeConfirmed,
            carry, rawOpeningLots, rawOpeningRounding, saveCanonicalSnapshot, canonicalInputOverride);
        var replayable = canonicalInputOverride is not null || saveCanonicalSnapshot;
        var builder = new AnnualResultBuilder(data, prepared, year, openingZero, scopeConfirmed, recalculatedFromSnapshotId);
        var result = builder.Build(engine, matches, tax, checks, used.Values,
            positionReconciled, provisional, input, replayable);
        writer.AttachAudit(result, clock, replayContext, rates, carry, saveCanonicalSnapshot);
        operationLog?.Invoke($"计算结束；匹配批次数={matches.Count}，待复核数={result.Issues.Count}");
        return result;
    }

    /// <summary>从完整规范化快照重放计算，使用历史汇率快照而不是当前配置。</summary>
    public CalculationResult Replay(CalculationResult snapshot, CancellationToken cancellation = default)
    {
        var replay = new SnapshotReplay(snapshot, evidence);
        var (data, confirmations, carry, context) = replay.Prepare(cancellation);
        var result = CalculateParsed(data, [], snapshot.Year, confirmations.OpeningZero,
            confirmations.ScopeConfirmed, null, carry, cancellation, context,
            canonicalInputOverride: snapshot.CanonicalInputJson, saveCanonicalSnapshot: true);
        return replay.Complete(result);
    }

    /// <summary>按历史规范化快照校验重新选择的原始文件，防止用错年度或被修改的报告。</summary>
    public void VerifyOriginalFiles(CalculationResult snapshot, IEnumerable<string> files, string? opening = null) =>
        new OriginalFileVerifier(evidence).Verify(snapshot, files, opening);
}
