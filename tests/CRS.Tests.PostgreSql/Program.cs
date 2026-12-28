using System.Security.Cryptography;
using CRS.Worker.Abstractions;
using CRS.Worker.Service;
using CRS.Worker.Storage.PostgreSql;
using Npgsql;
if (args is ["native"]) { await NativeStoreChecks.Run(); return; }

if (args is ["large"]) { LargeOpenChecks.Run(); return; }
if (args is ["large-child"]) { LargeOpenChecks.Sample(); return; }
if (args is ["first"]) { await ColdOpenChecks.RunAsync(first: true); return; }
if (args is ["cold"]) { await ColdOpenChecks.RunAsync(); return; }
if (args is ["cold-child", "warm" or "base" or "serial" or "parallel"]) { await ColdOpenChecks.SampleAsync(args[1]); return; }

// 只连接本机临时实例。每次初始化使用新库，复验模式仅打开指定测试库。
if (args.Length != 2 || args[0] is not ("init" or "reopen") || !Guid.TryParseExact(args[1], "N", out var id))
    throw new ArgumentException("init|reopen <测试 UUID，N 格式>");
var database = "crs_test_" + id.ToString("N");
var cfg = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = 56339, Username = "crstest", Database = "postgres",
    SslMode = SslMode.Disable, Pooling = false, Timeout = 5,
    Password = Environment.GetEnvironmentVariable("CRS_TEST_PG_PASSWORD") ?? throw new ArgumentException("缺少临时实例密码。")
};

void Sql(string sql)
{
    using var admin = new NpgsqlConnection(cfg.ConnectionString);
    admin.Open();
    using var cmd = new NpgsqlCommand(sql, admin);
    cmd.ExecuteNonQuery();
}

var migration = "crs_move_" + id.ToString("N");
var drill = "crs_drill_" + id.ToString("N");
var restore = "crs_restore_" + id.ToString("N");
if (args[0] == "init")
{
    Sql($"CREATE DATABASE {database}");
    Sql($"CREATE DATABASE {migration}");
    Sql($"CREATE DATABASE {restore}");
    Sql($"CREATE DATABASE {drill}");
}
cfg.Database = database;
var dir = Directory.CreateTempSubdirectory("crs-contract-");
var key = RandomNumberGenerator.GetBytes(32);
IWorkerStorageProvider tasks = new SqlCipherWorkerStorage("scheduler-config.db", _ => { });
IWorkerStorageProvider Provider(string scope) => new PostgreSqlBudgetProvider(tasks, cfg.ConnectionString, scope);
ISourceBudgetStore Open(string scope = "fixture") => Provider(scope).OpenBudgets(dir.FullName, key);
const string source = "测试'-$1";
var ticks = new DateTimeOffset(2026, 12, 27, 18, 30, 0, TimeSpan.FromHours(8)).AddTicks(7);
var sentinel = new SourceBudgetState(ticks, DateTimeOffset.MaxValue, 16);
try
{
    TransferChecks.Run(new NpgsqlConnectionStringBuilder(cfg.ConnectionString) { Database = migration }.ConnectionString,
        args[0] == "reopen", key);
    BackupChecks.Run(new NpgsqlConnectionStringBuilder(cfg.ConnectionString) { Database = migration }.ConnectionString,
        new NpgsqlConnectionStringBuilder(cfg.ConnectionString) { Database = restore }.ConnectionString,
        dir.FullName, args[0] == "reopen");
    if (args[0] == "init")
        await DisasterCommandChecks.RunAsync(
            new NpgsqlConnectionStringBuilder(cfg.ConnectionString) { Database = migration }.ConnectionString,
            new NpgsqlConnectionStringBuilder(cfg.ConnectionString) { Database = drill }.ConnectionString, dir.FullName);
    ITaskRepositoryProvider scheduler = new PostgreSqlTaskProvider(cfg.ConnectionString);
    ITaskRepositorySession OpenTasks() => scheduler.OpenTasks(dir.FullName, key);
    if (args[0] == "reopen")
    {
        using var taskStore = OpenTasks();
        Check(taskStore.History().Count == 2 && taskStore.Plans().Single().LastResult == "Interrupted", "数据库重启后任务事实仍在");
        using var reopened = Open();
        Check(reopened.Read(source) == sentinel, "服务重启后保留 UTC 百纳秒和失败次数");
        return;
    }
    Expect<InvalidDataException>(() => Open().Dispose(), "缺失模式");
    Sql(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "budget-v1.sql")));
    Sql("UPDATE crs_budget.schema_version SET version=2");
    Expect<InvalidDataException>(() => Open().Dispose(), "未来版本");
    Sql("UPDATE crs_budget.schema_version SET version=1");
    Expect<InvalidDataException>(() => OpenTasks().Dispose(), "缺失任务模式");
    Sql(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "tasks-v1.sql")));
    Sql("UPDATE crs_tasks.schema_version SET version=2");
    Expect<InvalidDataException>(() => OpenTasks().Dispose(), "任务未来版本");
    Sql("UPDATE crs_tasks.schema_version SET version=1");
    StorageProviderContractChecks.VerifyTasks(scheduler, dir.FullName, key, true);
    Sql("""
        UPDATE crs_tasks.execution SET started=CASE WHEN result='Interrupted'
            THEN '2026-10-21T18:00:00.0000000+00:00' ELSE '2026-10-22T01:30:00.0000000+08:00' END
        """);
    using (var mixed = OpenTasks())
        Check(mixed.History().First().Result == "Interrupted", "混合时区按实际时间点倒序");
    // 低频计划的最新摘要不能因历史裁剪而消失。
    Sql("BEGIN; DELETE FROM crs_tasks.execution; DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM crs_tasks.task_latest WHERE result='Interrupted') THEN RAISE EXCEPTION 'latest lost'; END IF; END $$; ROLLBACK;");
    Console.WriteLine("PASS 历史裁剪保留任务摘要");
    await StorageProviderContractChecks.VerifyAsync(Provider("contract"), dir.FullName, key);
    Check(!File.Exists(Path.Combine(dir.FullName, "source-budgets.db")), "未创建本地预算文件");
    using (var a = Open())
    using (var b = Open("other"))
    {
        Expect<IOException>(() => Open().Dispose(), "同一作用域独占");
        a.Save(source, new(DateTimeOffset.MinValue, ticks, 0));
        Check(a.Read(source) == new SourceBudgetState(DateTimeOffset.MinValue, ticks, 0), "最小时间及精度");
        a.Save(source, sentinel);
        Check(a.Read(source) == sentinel && b.Read(source) == new SourceBudgetState(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0), "覆盖、参数绑定及作用域隔离");
        Expect<InvalidDataException>(() => a.Save(source, sentinel with { Failures = 17 }), "拒绝非法写入");
    }
    using (var lost = OpenTasks())
    using (var broken = Open())
    {
        Sql("SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND backend_type='client backend'");
        Expect<IOException>(() => lost.Plans(), "任务断线读取");
        Expect<IOException>(() => lost.History(), "失效任务会话拒绝后续读写");
        Expect<IOException>(() => broken.Read(source), "断线读取");
        Expect<IOException>(() => broken.Save(source, sentinel), "失效会话禁止写入");
    }
    using var healthy = Open();
    Check(healthy.Read(source) == sentinel, "故障后重新取得锁并恢复已提交记录");
}
finally
{
    CryptographicOperations.ZeroMemory(key);
    dir.Delete(true);
}

static void Expect<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { Console.WriteLine("PASS " + name); return; }
    throw new Exception(name);
}

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}
