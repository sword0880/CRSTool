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

    public static void FenceLocalTasks(IWorkerRepository auxiliary) =>
        Open(() =>
        {
            if (auxiliary is not EncryptedTaskRepository repository) throw new ArgumentException("本地配置库类型不匹配。");
            repository.FenceLocalTasks();
            return true;
        });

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
        if (key.Length != 32) throw new ArgumentException("存储密钥必须为 32 字节。", nameof(key));
        var scheduler = Guard(directory, schedulerFile);
        var budgets = Guard(directory, "source-budgets.db");
        IWorkerRepository? repository = null;
        ISourceBudgetStore? store = null;
        try
        {
            if (File.Exists(scheduler) && File.Exists(budgets))
            {
                // 两个既有库并发解锁。连接各自独占，等待两路完成后才交出所有权。
                // 调度库被拒绝时不新建预算库、不执行其模式迁移。
                stage?.Invoke("ParallelOpen");
                token.ThrowIfCancellationRequested();
                var pending = StartConnection(() =>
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
                    await DrainAsync(pending).ConfigureAwait(false);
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
                // 只有两个文件均不存在且无日志残留时，才允许两次首次加密写入重叠。
                // 已有主库缺预算仍按顺序打开，主库被拒绝时绝不创建预算。
                Task<ISourceBudgetStore>? creating = null;
                void StartBudget()
                {
                    // 首次建库一旦开始，允许主库提交身份后再响应取消，避免遗留无身份的空文件。
                    if (token.IsCancellationRequested) return;
                    stage?.Invoke("ParallelCreate");
                    creating = StartConnection(() =>
                    {
                        Guard(directory, "source-budgets.db");
                        RequireCleanPath(budgets);
                        using (File.Open(budgets, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                        var budget = Open(() => new SqliteSourceBudgetStore(
                            SqliteSourceBudgetStore.Connect(directory, key, existingOnly: true)));
                        try { stage?.Invoke("BudgetCreated"); return (ISourceBudgetStore)budget; }
                        catch { budget.Dispose(); throw; }
                    }, token);
                }

                var newScheduler = !File.Exists(scheduler);
                var newBudget = !File.Exists(budgets);
                if (newScheduler) RequireCleanPath(scheduler);
                if (newBudget) RequireCleanPath(budgets);
                var fresh = newScheduler && newBudget;
                token.ThrowIfCancellationRequested();
                try
                {
                    repository = Open(() => new EncryptedTaskRepository(scheduler, key, stage,
                        token: fresh ? CancellationToken.None : token, newStoreReady: fresh ? StartBudget : null));
                    stage?.Invoke("SchedulerReady");
                }
                catch
                {
                    // 和既有库路径相同，完成后才能交还调用方密钥，不能覆盖先发生的主库故障。
                    if (creating != null) await DrainAsync(creating).ConfigureAwait(false);
                    throw;
                }
                if (creating != null) store = await creating.ConfigureAwait(false);
                else
                {
                    token.ThrowIfCancellationRequested();
                    store = OpenBudgets(directory, key);
                }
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

    // 打开连接会同步占用线程。每个宿主只启动一条额外连接，不依赖繁忙的线程池扩容。
    private static Task<T> StartConnection<T>(Func<T> open, CancellationToken token) =>
        Task.Factory.StartNew(open, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static async Task DrainAsync<T>(Task<T> pending) where T : IDisposable
    {
        try { (await pending.ConfigureAwait(false)).Dispose(); }
        catch (Exception) when (!pending.IsCompletedSuccessfully) { }
    }

    private static void RequireCleanPath(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (Path.Exists(path + suffix)) throw new InvalidDataException("新建存储发现已有文件或日志，需人工核验。");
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
