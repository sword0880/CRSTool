namespace CRS.Worker.Service;

/// <summary>SQLCipher 文件布局和伴随文件的检查集中在适配器中。宿主仍先验证目录、租约和升级状态。</summary>
public sealed class SqlCipherWorkerStorage(string schedulerFile, Action<string> rejectLinks) : IWorkerStorageProvider, ITaskRepositoryProvider
{
    // 在宿主核验升级快照和 ACL 时预热驱动。只打开私有内存库，绝不提前打开持久库。
    private static readonly object PreparationGate = new();
    private static Task? preparation;

    public Task PrepareDriverAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled(token);
        // 同一进程共享一次无密钥预热。取消只影响当前等待者，失败后允许重新准备。
        lock (PreparationGate)
        {
            if (preparation is null || preparation.IsFaulted || preparation.IsCanceled)
                preparation = Task.Run(PrepareDriver);
            return preparation.WaitAsync(token);
        }
    }

    private static void PrepareDriver()
    {
        SqlCipherRuntime.Initialize();
        using var warmup = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:;Pooling=False");
        warmup.Open();
        using var check = warmup.CreateCommand();
        check.CommandText = "PRAGMA cipher_version";
        if (check.ExecuteScalar() is not string { Length: > 0 }) throw new InvalidDataException("缺少加密存储驱动。");
    }

    public IWorkerRepository OpenAuxiliary(string directory, byte[] key, Action<string>? stage = null) =>
        Open(() => new EncryptedTaskRepository(Guard(directory, schedulerFile), key, stage, auxiliary: true));

    public ITaskRepositorySession OpenTasks(string directory, byte[] key, Action<string>? stage = null) =>
        OpenRepository(directory, key, stage);

    private string Guard(string directory, string file)
    {
        var path = Path.Combine(directory, file);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            rejectLinks(path + suffix);
        return path;
    }

    public IWorkerRepository OpenRepository(string directory, byte[] key, Action<string>? stage = null) =>
        Open(() => new EncryptedTaskRepository(Guard(directory, schedulerFile), key, stage));

    public ISourceBudgetStore OpenBudgets(string directory, byte[] key) => Open(() =>
    {
        Guard(directory, "source-budgets.db");
        return new SqliteSourceBudgetStore(directory, key);
    });

    public async Task<(IWorkerRepository Repository, ISourceBudgetStore Budgets)> OpenAsync(
        string directory, byte[] key, Action<string>? stage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scheduler = Guard(directory, schedulerFile);
        var budgets = Guard(directory, "source-budgets.db");
        IWorkerRepository? repository = null;
        ISourceBudgetStore? store = null;
        try
        {
            if (File.Exists(scheduler) && File.Exists(budgets))
            {
                // 仅两个既有文件允许并发。连接各自独占，等待两路完成后才交出所有权。
                // 调度库被拒绝时不新建预算库、不执行其模式迁移。
                stage?.Invoke("ParallelOpen");
                token.ThrowIfCancellationRequested();
                var pending = Task.Run(() =>
                {
                    var connection = Open(() => SqliteSourceBudgetStore.Connect(directory, key, existingOnly: true));
                    try { stage?.Invoke("BudgetConnected"); return connection; }
                    catch { connection.Dispose(); throw; }
                }, token);
                try
                {
                    repository = Open(() => new EncryptedTaskRepository(scheduler, key, stage, token: token));
                    stage?.Invoke("SchedulerReady");
                }
                catch
                {
                    // 保留主库原始异常，同时观察次库故障并释放已打开的连接。
                    try { (await pending.ConfigureAwait(false)).Dispose(); }
                    catch (Exception) when (!pending.IsCompletedSuccessfully) { }
                    throw;
                }
                var connection = await pending.ConfigureAwait(false);
                if (token.IsCancellationRequested)
                {
                    connection.Dispose();
                    token.ThrowIfCancellationRequested();
                }
                store = Open(() => new SqliteSourceBudgetStore(connection));
            }
            else
            {
                repository = Open(() => new EncryptedTaskRepository(scheduler, key, stage, token: token));
                stage?.Invoke("SchedulerReady");
                token.ThrowIfCancellationRequested();
                store = OpenBudgets(directory, key);
            }
            token.ThrowIfCancellationRequested();
            return (repository, store);
        }
        catch
        {
            try { store?.Dispose(); }
            finally { repository?.Dispose(); }
            throw;
        }
    }

    private static T Open<T>(Func<T> create)
    {
        try { return create(); }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            throw new IOException("无法打开后台存储，保留已有数据。", error);
        }
    }
}

// CLR 类型初始化锁确保两路首次打开不会并发设置原生驱动。
internal static class SqlCipherRuntime
{
    static SqlCipherRuntime() => SQLitePCL.Batteries_V2.Init();
    internal static void Initialize() { }
}
