using CRS.Application.Abstractions;
using CRS.Application.Performance;

namespace CRS.Infrastructure;

/// <summary>整套保险库存储适配器，包含认证、计算/绩效仓储、会话门闩及安全备份恢复。
/// 不暴露连接或SQL；切换实现时这些能力必须作为同一族提供，不能回退到另一提供方。
/// </summary>
public interface IVaultStorageBackend : IVaultService
{
    ICalculationRepository Repository { get; }
    IPerformanceUseCases CreatePerformanceUseCases(bool online=true);
    // 允许组合根注入 Worker 汇率只读 Provider，供绩效估值读取同一汇率事实源。
    IPerformanceUseCases CreatePerformanceUseCases(bool online, OfficialAnnualExchangeRates? annualRates, CRS.Common.Net.IFinancialDataGateway? financialData=null);
    Action<Action> CaptureGuard();
    void Execute(Action action);
    IReadOnlySet<string> ArchivedOriginalHashes(string[] hashes, Action<Action> originalSession, CancellationToken token);
    FrozenInput? ReadArchivedOriginal(string name, string hash, Action<Action> originalSession, CancellationToken token);
    PerformanceDocument PrepareSharedPerformance(FrozenInput input,string broker,CancellationToken cancellation,
        Action<Action> originalSession,BrokerSourceDocument? sourceFacts=null);
    void CommitCalculation(CalculationResult result,IReadOnlyList<PerformanceDocument> documents,FrozenInput? incomeOriginal,
        Action<Action> originalSession,CancellationToken token,bool allowDuplicate);
}
