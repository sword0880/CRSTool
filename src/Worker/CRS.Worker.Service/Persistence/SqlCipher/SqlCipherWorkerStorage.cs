namespace CRS.Worker.Service;

/// <summary>SQLCipher 文件布局和伴随文件的检查集中在适配器中。宿主仍先验证目录、租约和升级状态。</summary>
internal sealed class SqlCipherWorkerStorage(string schedulerFile) : IWorkerStorageProvider
{
    internal static readonly IWorkerStorageProvider Windows = new SqlCipherWorkerStorage("scheduler-config.db");

    private static string Guard(string directory, string file)
    {
        var path = Path.Combine(directory, file);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            StorageSecurity.RejectLinks(path + suffix);
        return path;
    }

    public IWorkerRepository OpenRepository(string directory, byte[] key, Action<string>? stage = null) =>
        Open(() => new EncryptedTaskRepository(Guard(directory, schedulerFile), key, stage));

    public ISourceBudgetStore OpenBudgets(string directory, byte[] key) => Open(() =>
    {
        Guard(directory, "source-budgets.db");
        return new SqliteSourceBudgetStore(directory, key);
    });

    private static T Open<T>(Func<T> create)
    {
        try { return create(); }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            throw new IOException("无法打开后台存储，保留已有数据。", error);
        }
    }
}
