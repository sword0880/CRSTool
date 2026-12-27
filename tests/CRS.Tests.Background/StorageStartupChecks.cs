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
                """);
            using (provider.OpenRepository(root,key)) { }
            Check(Read("SELECT id FROM task_latest WHERE job='job-1'")=="retained","已有摘要不被裁剪后的历史替换");
            Check(Read("SELECT id||result FROM task_latest WHERE job='job-2'")=="id-592Interrupted",
                "并列时间按行号选择且中断恢复更新摘要");
            Check(Read("SELECT id FROM task_latest WHERE job='job-3'")=="id-3","先归一历史时区再回填");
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
