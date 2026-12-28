using System.Diagnostics;
using System.Security.Cryptography;
using CRS.Worker.Service;
using CRS.ExchangeRates;
using CRS.Worker.Ipc;
using Microsoft.Data.Sqlite;

internal static class StorageStartupChecks
{
    public static void Run()
    {
        using var temporary = new TestDirectory();
        var root = temporary.Path;
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            // 用非数据库实现走相同的迁移和查询路径，避免业务入口暗中创建 SQLCipher 连接。
            var memory = new MemoryRates();
            var rates = new WorkerAnnualExchangeRates(memory, root, key);
            try
            {
                var response = rates.LegacyQuery(new(WorkerProtocol.Version, Guid.NewGuid(),
                    WorkerProtocol.GetLegacyAnnualExchangeRates, Payload:"2025"), default);
                Check(response.Code=="Ok" && response.Payload is { Length: > 2 } && !Directory.EnumerateFiles(root,"*.db").Any(),
                    "内存汇率适配器可独立完成种子导入及读取");
            }
            finally { rates.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            IWorkerStorageProvider provider = new SqlCipherWorkerStorage("scheduler-config.db", StorageSecurity.RejectLinks);
            provider.PrepareDriverAsync(default).GetAwaiter().GetResult();
            Check(!Directory.EnumerateFiles(root,"*.db").Any(),"预热不打开业务库");
            var cached = provider.PrepareDriverAsync(default);
            Check(cached.IsCompletedSuccessfully && ReferenceEquals(cached,
                new SqlCipherWorkerStorage("other.db", _ => { }).PrepareDriverAsync(default)), "进程内复用已完成的无密钥预热");
            var config = Path.Combine(root, "storage-provider.json");
            File.WriteAllText(config, "{}");
            try
            {
                WorkerStorageSelection.OpenAsync(provider,root,key,StorageSecurity.RejectLinks,null,default).GetAwaiter().GetResult();
                throw new Exception("默认发行不能静默忽略外部配置");
            }
            catch (InvalidDataException) { Check(!Directory.EnumerateFiles(root,"*.db").Any(),"缺少外部驱动时不创建本地空库"); }
            finally { File.Delete(config); }
            try
            {
                provider.PrepareDriverAsync(new CancellationToken(true)).GetAwaiter().GetResult();
                throw new Exception("驱动准备未取消");
            }
            catch (OperationCanceledException) { }
            foreach (var backend in new IWorkerStorageProvider[] { provider, new StorageProviderContractChecks.MemoryBudgets(provider) })
            {
                using var fixture = new TestDirectory();
                if (backend is ITaskRepositoryProvider tasks)
                {
                    using var isolated = new TestDirectory();
                    StorageProviderContractChecks.VerifyTasks(tasks, isolated.Path, key, false);
                }
                StorageProviderContractChecks.VerifyAsync(backend,fixture.Path,key).GetAwaiter().GetResult();
                if (backend is StorageProviderContractChecks.MemoryBudgets)
                    Check(!File.Exists(Path.Combine(fixture.Path,"source-budgets.db")),"替换预算实现无需创建预算库");
            }
            var phases = new List<string>();
            using (provider.OpenRepository(root, key, phases.Add)) { }
            Check(phases.SequenceEqual(new[] { "SchedulerConnected", "SchedulerOpened", "IntegrityChecked", "SchemaReady", "TimesChecked", "LatestChecked" }),
                "新库依次验证身份、完整性、模式及历史");
            using (provider.OpenBudgets(root, key)) { }
            VerifyCipherCompatibility(root, key);
            VerifyFirstOpen(provider,key).GetAwaiter().GetResult();
            VerifyPairedOpen(provider,root,key).GetAwaiter().GetResult();
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource=System.IO.Path.Combine(root,"scheduler-config.db"),Password=Convert.ToHexString(key),Pooling=false }.ToString());
            db.Open();
            string Read(string sql)
            {
                using var query = db.CreateCommand();
                query.CommandText = sql;
                return query.ExecuteScalar()?.ToString() ?? throw new InvalidOperationException("缺少验证行");
            }
            void Execute(string sql)
            {
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
            Check(Read("PRAGMA user_version")=="3" && Read("PRAGMA application_id")=="1129468738","初始模式及数据库标识");
            Execute("""
                WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<600)
                INSERT INTO execution SELECT printf('id-%d',i),'test',printf('job-%d',i%10),
                    '2026-01-01T00:00:00+08:00','2026-01-01T00:00:00+08:00',NULL,'Succeeded',NULL,1 FROM seq;
                UPDATE task_latest SET id='retained' WHERE job='job-1';
                DELETE FROM task_latest WHERE job IN ('job-2','job-3');
                UPDATE execution SET started='2026-01-02T00:00:00+00:00' WHERE id='id-3';
                UPDATE execution SET result='Running' WHERE id='id-592';
                INSERT INTO command_request VALUES('legacy','owner','RunNow','{}','test','job-2','Running',
                    'CancellationRequested',NULL,'2026-01-01T16:00:00.0000000+00:00');
                INSERT INTO execution_progress VALUES('id-592',1,'2026-01-01T16:00:00.0000000+00:00','{}');
                DROP INDEX pending_command_time;
                DROP INDEX pending_progress_time;
                DROP INDEX running_manual_recovery;
                """);
            using (provider.OpenRepository(root,key)) { }
            Check(Read("SELECT id FROM task_latest WHERE job='job-1'")=="retained","已有摘要不被裁剪后的历史替换");
            Check(Read("SELECT id||result FROM task_latest WHERE job='job-2'")=="id-592Interrupted",
                "并列时间按行号选择且中断恢复更新摘要");
            Check(Read("SELECT id FROM task_latest WHERE job='job-3'")=="id-3","先归一历史时区再回填");
            Check(Read("SELECT created||state||code FROM command_request WHERE request='legacy'") ==
                "2026-01-02T00:00:00.0000000+08:00CompletedInterrupted", "补索引后仍转换旧命令且不重放已取消任务");
            Check(Read("SELECT utc FROM execution_progress WHERE execution='id-592'") ==
                "2026-01-02T00:00:00.0000000+08:00", "补索引后仍归一进度时间");
            Check(Read("SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('pending_command_time','pending_progress_time','running_manual_recovery')") == "3",
                "旧库重开自动补齐三个部分索引");
            var before=Read("PRAGMA data_version");
            using (provider.OpenRepository(root,key)) { }
            Check(before==Read("PRAGMA data_version"),"无待恢复状态的重复打开不提交数据库写入");

            // 同一连接、同一热缓存比较。输出耗时供评审，不使用绝对耗时作为断言。
            const string previous = """
                INSERT OR IGNORE INTO task_latest
                SELECT e.plugin,e.job,e.id,e.started,e.result FROM execution e
                WHERE e.rowid=(SELECT x.rowid FROM execution x WHERE x.plugin=e.plugin AND x.job=e.job ORDER BY x.started DESC,x.rowid DESC LIMIT 1);
                """;
            static double Median(double[] values) => values.Order().ElementAt(values.Length/2);
            double Measure(string sql)
            {
                var watch=Stopwatch.StartNew();
                Execute(sql);
                return watch.Elapsed.TotalMilliseconds;
            }
            double[] old=new double[5], current=new double[5];
            for(int i=0;i<old.Length;i++)
            {
                if (i%2==0) old[i]=Measure(previous);
                current[i]=Measure(EncryptedTaskRepository.BackfillLatest);
                if (i%2==1) old[i]=Measure(previous);
            }
            Console.WriteLine(FormattableString.Invariant($"600 条历史摘要检查中位耗时，原查询 {Median(old):F2} ms，新查询 {Median(current):F2} ms"));
            Check(Read("SELECT count(*) FROM task_latest")=="10","重复回填幂等");
            foreach(var scheduler in new[]{true,false})
            {
                try
                {
                    using IDisposable unexpected = scheduler ? provider.OpenRepository(root,new byte[32]) : provider.OpenBudgets(root,new byte[32]);
                    throw new Exception("错误密钥未拒绝");
                }
                catch(IOException error) when(error.InnerException is SqliteException) { }
            }
            Check(Read("SELECT count(*) FROM execution")=="600","错误密钥拒绝且未重建调度库");
            Execute("PRAGMA user_version=4");
            try { using var invalid=provider.OpenRepository(root,key); throw new Exception("接受了未来数据库"); }
            catch(InvalidDataException) { }
            Check(Read("PRAGMA user_version")=="4","过新模式保持原样");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void VerifyCipherCompatibility(string root, byte[] key)
    {
        var budgetKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "CRS.Worker.SourceBudget/v1"u8.ToArray());
        try
        {
            var path = Path.Combine(root, "source-budgets.db");
            var options = new SqliteConnectionStringBuilder
                { DataSource = path, Password = Convert.ToHexString(budgetKey), Pooling = false, Mode = SqliteOpenMode.ReadWrite };
            var salt = File.ReadAllBytes(path)[..16];
            for (var i = 0; i < 3; i++)
            {
                var watch = Stopwatch.StartNew();
                using (var current = SqliteSourceBudgetStore.Connect(root, key, true))
                {
                    var elapsed = watch.Elapsed.TotalMilliseconds;
                    using var write = current.CreateCommand();
                    write.CommandText = $"CREATE TABLE IF NOT EXISTS compatibility(n INTEGER); INSERT INTO compatibility VALUES({i})";
                    write.ExecuteNonQuery();
                    Console.WriteLine(FormattableString.Invariant($"budget current open={elapsed:F2}ms"));
                }
                using var legacy = new SqliteConnection(options.ToString());
                watch.Restart();
                legacy.Open();
                Console.WriteLine(FormattableString.Invariant($"budget legacy open={watch.Elapsed.TotalMilliseconds:F2}ms"));
                using var read = legacy.CreateCommand();
                read.CommandText = "SELECT count(*) FROM compatibility";
                Check(Convert.ToInt32(read.ExecuteScalar()) == i+1, "旧版口令连接可回读新连接写入的数据");
                if (i == 2) { read.CommandText = "DROP TABLE compatibility"; read.ExecuteNonQuery(); }
            }
            Check(salt.SequenceEqual(File.ReadAllBytes(path)[..16]), "双向重开保留原盐");
        }
        finally { CryptographicOperations.ZeroMemory(budgetKey); }
    }

    private static async Task VerifyFirstOpen(IWorkerStorageProvider provider, byte[] key)
    {
        using var dir = new TestDirectory();
        var phases = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var master = Path.Combine(dir.Path, "scheduler-config.db");
        var budgets = Path.Combine(dir.Path, "source-budgets.db");
        File.WriteAllText(budgets + "-wal", "retained");
        try
        {
            await provider.OpenAsync(dir.Path, key, null, default);
            throw new Exception("接受孤立日志");
        }
        catch (InvalidDataException)
        {
            Check(!File.Exists(master) && File.ReadAllText(budgets + "-wal") == "retained", "孤立日志存在时禁止创建双库");
        }
        File.Delete(budgets + "-wal");
        var fresh = await provider.OpenAsync(dir.Path, key, phases.Enqueue, default);
        using (fresh.Repository)
        using (fresh.Budgets)
        {
            var trace = phases.ToList();
            Check(trace.IndexOf("IntegrityChecked") >= 0 && trace.IndexOf("ParallelCreate") > trace.IndexOf("IntegrityChecked")
                && trace.Contains("BudgetCreated"), "主库身份和完整性确认后才启动预算建库");
            fresh.Budgets.Save("SSE", new(DateTimeOffset.Now, DateTimeOffset.Now, 2));
        }
        using (var other = new TestDirectory())
        {
            using (provider.OpenBudgets(other.Path, key)) { }
            var salt = File.ReadAllBytes(budgets)[..16];
            Check(!salt.SequenceEqual(File.ReadAllBytes(master)[..16]) &&
                !salt.SequenceEqual(File.ReadAllBytes(Path.Combine(other.Path, "source-budgets.db"))[..16]),
                "独立新库不复用盐，同密钥首次创建不同文件也各自随机");
            VerifyCipherCompatibility(dir.Path, key);
        }
        using (var reopened = provider.OpenBudgets(dir.Path, key))
            Check(reopened.Read("SSE").Failures == 2, "首次并行建库后冷却状态可重开");

        foreach (var fault in new[] { "SchedulerReady", "BudgetCreated" })
        {
            using var temp = new TestDirectory();
            try
            {
                await provider.OpenAsync(temp.Path, key, phase => { if (phase == fault) throw new IOException(fault); }, default);
                throw new Exception("未传播首次建库故障");
            }
            catch (IOException error) when (error.Message == fault) { }
            foreach (var file in Directory.GetFiles(temp.Path, "*.db"))
                using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            var retry = await provider.OpenAsync(temp.Path, key, null, default);
            using (retry.Repository)
            using (retry.Budgets)
                Check(retry.Repository.Plans().Count == 0, fault + " 故障后释放并可重试");
        }

        using var early = new TestDirectory();
        using var cancellation = new CancellationTokenSource();
        try
        {
            await provider.OpenAsync(early.Path, key, phase =>
            {
                if (phase == "IntegrityChecked") cancellation.Cancel();
            }, cancellation.Token);
            throw new Exception("首次核验后未响应取消");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        var orphan = Path.Combine(early.Path, "source-budgets.db-journal");
        File.WriteAllText(orphan, "retained");
        try
        {
            await provider.OpenAsync(early.Path, key, null, default);
            throw new Exception("单库缺失仍接受孤立日志");
        }
        catch (InvalidDataException) { Check(File.ReadAllText(orphan) == "retained", "缺少预算库时保留孤立日志"); }
        File.Delete(orphan);
        var recovered = await provider.OpenAsync(early.Path, key, null, default);
        using (recovered.Repository)
        using (recovered.Budgets)
            Check(recovered.Repository.Plans().Count == 0, "首次核验后取消仍可安全重启");

        using var bad = new TestDirectory();
        File.WriteAllText(Path.Combine(bad.Path, "scheduler-config.db"), "invalid");
        try
        {
            await provider.OpenAsync(bad.Path, key, null, default);
            throw new Exception("接受损坏主库");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            Check(!File.Exists(Path.Combine(bad.Path, "source-budgets.db")), "已有主库异常不能触发预算创建");
        }
        using var stop = new CancellationTokenSource();
        using var cancelled = new TestDirectory();
        try
        {
            await provider.OpenAsync(cancelled.Path, key, phase => { if (phase == "BudgetCreated") stop.Cancel(); }, stop.Token);
            throw new Exception("首次建库未响应取消");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        foreach (var file in Directory.GetFiles(cancelled.Path, "*.db"))
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Check(true, "首次建库取消时排空后台连接");
    }

    private static async Task VerifyPairedOpen(IWorkerStorageProvider provider, string root, byte[] key)
    {
        var phases = new System.Collections.Concurrent.ConcurrentQueue<string>();
        async Task<double> Measure(bool paired)
        {
            var watch = Stopwatch.StartNew();
            if (paired)
            {
                var opened = await provider.OpenAsync(root, key, phases.Enqueue, default);
                using var repository = opened.Repository;
                using var budgets = opened.Budgets;
                Check(repository.Plans().Count == 0 && budgets.Read("SSE").Failures == 0, "联合打开可读计划及来源预算");
            }
            else
            {
                using var repository = provider.OpenRepository(root,key);
                using var budgets = provider.OpenBudgets(root,key);
                _ = repository.Plans();
                _ = budgets.Read("SSE");
            }
            return watch.Elapsed.TotalMilliseconds;
        }
        // 同一对加密文件交替开关，关闭连接池，包含密钥验证、初始化、读取及释放。
        double[] serial = new double[3], parallel = new double[3];
        for (var i=0; i<3; i++)
        {
            if (i%2==0) serial[i] = await Measure(false);
            parallel[i] = await Measure(true);
            if (i%2==1) serial[i] = await Measure(false);
        }
        Console.WriteLine(FormattableString.Invariant($"双库实测中位数：顺序 {serial.Order().ElementAt(1):F2} ms，联合 {parallel.Order().ElementAt(1):F2} ms"));
        Check(phases.Count(x=>x=="ParallelOpen")==3 && phases.Count(x=>x=="BudgetConnected")==3,"既有库均走联合打开");

        // 由真实文件独占句柄检查失败分支，没有使用强制 GC 掩盖泄漏。
        void CheckReleased(string name)
        {
            foreach(var file in new[]{"scheduler-config.db","source-budgets.db"})
                using (File.Open(Path.Combine(root,file), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            Check(true,name);
        }
        foreach (var fault in new[]{"SchedulerConnected","BudgetConnected"})
        {
            try
            {
                await provider.OpenAsync(root,key,phase=>{if (phase==fault)throw new IOException(fault);},default);
                throw new Exception("联合打开吞掉故障");
            }
            catch(IOException e) when(e.Message==fault) { }
            CheckReleased(fault+" 故障时两库均释放");
        }
        foreach (var phase in new[]{"ParallelOpen","SchedulerConnected","IntegrityChecked","BudgetConnected"})
        {
            using var stop = new CancellationTokenSource();
            try
            {
                await provider.OpenAsync(root,key,p=>{ if (p==phase) stop.Cancel(); },stop.Token);
                throw new Exception("取消后仍返回存储会话");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            CheckReleased(phase+" 取消后独占重开");
        }
        using var cancel=new CancellationTokenSource();
        try
        {
            await provider.OpenAsync(root,key,phase=>{if (phase=="SchedulerReady")cancel.Cancel();},cancel.Token);
            throw new Exception("联合打开未响应取消");
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested) { }
        CheckReleased("启动中取消排空两路资源");
        try
        {
            await provider.OpenAsync(root,new byte[32],null,default);
            throw new Exception("联合打开接受错误密钥");
        }
        catch(IOException e) when(e.InnerException is SqliteException) { }
        CheckReleased("两库同时失败保留原故障并释放");
    }

    private static void Check(bool result,string name)
    {
        if(!result) throw new Exception(name);
        Console.WriteLine("PASS 存储启动："+name);
    }

    private sealed class MemoryRates : IAnnualExchangeRateStore
    {
        private LegacyAnnualExchangeRateRecord[] rows = [];
        public void ImportLegacyAnnualRates(IReadOnlyList<LegacyAnnualExchangeRateRecord> rates, string sourceHash) => rows = rates.ToArray();
        public LegacyAnnualExchangeRateRecord[] ReadLegacyAnnualRates(int year) => rows.Where(row => row.Year==year).ToArray();
        public CentralParitySnapshot? ReadAnnualExchangeRateSnapshot(int year, string origin, string ownerSid) => null;
        public CentralParitySnapshot SaveAnnualExchangeRateSnapshot(int year, CentralParitySnapshot snapshot, string origin, string ownerSid) =>
            throw new NotSupportedException();
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("CRS.StorageStartup-");
        public string Path => folder.FullName;
        public void Dispose() => folder.Delete(true);
    }
}
