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
internal partial interface IWorkerRepository : ITaskRepository, IFinancialDataSettingsStore, IAnnualExchangeRateStore, IDisposable { }

/// <summary>
/// 替换存储时由提供方负责连接、模式检查、迁移、故障映射和资源释放。
/// 输入为宿主授权的状态目录与密钥，不能由插件或 IPC 传入连接串。
/// </summary>
internal interface IWorkerStorageProvider
{
    IWorkerRepository OpenRepository(string directory, byte[] key, Action<string>? stage = null);
    ISourceBudgetStore OpenBudgets(string directory, byte[] key);
}
