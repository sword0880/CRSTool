using CRS.ExchangeRates;

namespace CRS.Worker.Service;

/// <summary>年度汇率只关心已确认的快照及历史种子。合并报价和种子去重必须在各自事务内完成。</summary>
public interface IAnnualExchangeRateStore
{
    CentralParitySnapshot? ReadAnnualExchangeRateSnapshot(int year, string origin = "Official", string ownerSid = "");
    CentralParitySnapshot SaveAnnualExchangeRateSnapshot(int year, CentralParitySnapshot snapshot, string origin = "Official", string ownerSid = "");
    void ImportLegacyAnnualRates(IReadOnlyList<LegacyAnnualExchangeRateRecord> rates, string sourceHash);
    LegacyAnnualExchangeRateRecord[] ReadLegacyAnnualRates(int year);
}

// 组合根持有共享会话。各业务服务只接收所需的窄接口，不管理底层连接。
public partial interface IWorkerRepository : ITaskRepositorySession, IFinancialDataSettingsStore, IAnnualExchangeRateStore { }

/// <summary>
/// 替换存储时由提供方负责连接、模式检查、迁移、故障映射和资源释放。
/// 输入为宿主授权的状态目录与密钥，不能由插件或 IPC 传入连接串。
/// </summary>
public interface IWorkerStorageProvider
{
    /// <summary>可选的驱动准备。仅允许预加载本地运行库，不能读取目录、用户数据或密钥。</summary>
    Task PrepareDriverAsync(CancellationToken token) => Task.CompletedTask;

    /// <summary>一次取得两项资源。失败或取消时提供方负责排空并释放，不得在返回后访问密钥。
    /// 成功后调用方分别接管资源。阶段回调可来自不同线程。</summary>
    Task<(IWorkerRepository Repository, ISourceBudgetStore Budgets)> OpenAsync(
        string directory, byte[] key, Action<string>? stage, CancellationToken token)
    {
        // 默认按顺序打开。仅已证明两项资源独立的后端需要重写联合打开策略。
        token.ThrowIfCancellationRequested();
        var repository = OpenRepository(directory, key, stage);
        ISourceBudgetStore? budgets = null;
        try
        {
            stage?.Invoke("SchedulerReady");
            token.ThrowIfCancellationRequested();
            budgets = OpenBudgets(directory, key);
            token.ThrowIfCancellationRequested();
            return Task.FromResult((repository, budgets));
        }
        catch
        {
            try { budgets?.Dispose(); }
            finally { repository.Dispose(); }
            throw;
        }
    }

    IWorkerRepository OpenRepository(string directory, byte[] key, Action<string>? stage = null);
    ISourceBudgetStore OpenBudgets(string directory, byte[] key);
}
