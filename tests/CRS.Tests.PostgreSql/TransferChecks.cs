using System.Security.Cryptography;
using CRS.Storage.Transfer;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Worker.Service;
using CRS.Worker.Storage.PostgreSql;
using Microsoft.Data.Sqlite;
using Npgsql;

internal static class TransferChecks
{
    public static void Run(string connection, bool reopen, byte[] key)
    {
        var temp = Directory.CreateTempSubdirectory("crs-offline-");
        try { Verify(temp.FullName, connection, reopen, key); }
        finally { temp.Delete(true); }
    }

    private static void Verify(string dir, string connection, bool reopen, byte[] key)
    {
        const string scope = "隔离'-$1";
        var local = new SqlCipherWorkerStorage("scheduler-config.db", _ => { });
        var provider = new PostgreSqlTaskProvider(connection);
        var budgets = new PostgreSqlBudgetProvider(local, connection, scope);
        var instant = new DateTimeOffset(2026, 12, 27, 18, 30, 0, TimeSpan.FromHours(8)).AddTicks(7);
        var state = new SourceBudgetState(instant, instant.AddHours(1), 3);
        var request = Guid.Parse("64a72c41-8d5f-4613-8efa-e485bc4dfb01");
        ITaskRepositorySession Tasks() => provider.OpenTasks(dir, key);
        ISourceBudgetStore Budgets() => budgets.OpenBudgets(dir, key);
        TransferResult Import(bool commit = false) => OfflineTransfer.Import(dir, key, connection, scope, commit);
        void Sql(string sql)
        {
            using var db = new NpgsqlConnection(connection);
            db.Open();
            using var command = new NpgsqlCommand(sql, db);
            command.ExecuteNonQuery();
        }
        void VerifyResult()
        {
            using var db = Tasks();
            using var store = Budgets();
            var plan = db.Plans().Single();
            Check(plan.VpnNode == "节点甲" && db.History().Single().Checkpoint == "已迁移" &&
                db.FindCommand(request, "owner")?.ExecutionId == db.History().Single().ExecutionId &&
                db.NextFailureNotice()?.Attempted.Single() == "email" && store.Read("测试") == state,
                "任务、命令、告警和预算经适配器回读");
            if (reopen)
            {
                db.Audit("owner", request, "test", "ok");
                var id = db.Begin(plan, instant.AddHours(2));
                db.End(id, plan, BackgroundJobResult.Success("新增"));
                db.QueueFailureNotice(id, "fixture", "task", "Failed");
                Check(db.History().Count == 2 && db.History().First().Checkpoint == "新增",
                    "重启后执行、审计与告警自增列可续写");
            }
        }
        if (reopen) { VerifyResult(); return; }

        Sql(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "tasks-v1.sql")));
        Sql(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "budget-v1.sql")));
        using (var db = local.OpenTasks(dir, key))
        using (var store = local.OpenBudgets(dir, key))
        {
            db.RegisterDefault("fixture", new BackgroundJobDescriptor("task", "计划", "0 0 1 * * ?", "China Standard Time", true));
            var plan = db.Plans().Single();
            db.Save(plan with { VpnNode = "节点甲" }, plan.Revision);
            db.AcceptCommand(new BackgroundRequest(WorkerProtocol.Version, request, "RunNow", "fixture", "task", Payload: "{}"), "owner");
            var id = db.Begin(db.Plans().Single(), instant, request);
            db.AppendProgress(id, new BackgroundProgress("RangeStarted"));
            db.End(id, db.Plans().Single(), BackgroundJobResult.Success("已迁移"), request);
            db.Audit("owner", request, "RunNow", "Ok");
            db.QueueFailureNotice(id, "fixture", "task", "Failed");
            db.MarkFailureChannel(db.NextFailureNotice()!, "email");
            store.Save("测试", state);
        }
        string Fingerprint() => string.Join(",", Directory.GetFiles(dir).Order().Select(p =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))));
        var before = Fingerprint();
        var sidecar = Path.Combine(dir, "source-budgets.db-wal");
        using (File.Open(sidecar, FileMode.CreateNew)) { }
        Reject<InvalidDataException>(() => Import(true), "拒绝未合并日志");
        File.Delete(sidecar);
        Reject<SqliteException>(() => OfflineTransfer.Import(dir, new byte[32], connection, scope, true), "拒绝错误密钥");
        using (Tasks()) Reject<IOException>(() => Import(true), "拒绝占用中的任务仓储");
        using (Budgets()) Reject<IOException>(() => Import(true), "拒绝占用中的预算");
        Sql("INSERT INTO crs_budget.source_budget VALUES ('other','测试',1,2,0)");
        var dry = Import();
        Check(!dry.Committed && dry.Rows.Count == 9 && dry.Rows.Values.All(n => n > 0), "九表演练并逐字段核验");
        void Empty() => Sql("""
            DO $$ BEGIN IF EXISTS (SELECT FROM crs_tasks.task) OR EXISTS (SELECT FROM crs_tasks.execution)
                OR (SELECT count(*) FROM crs_budget.source_budget) <> 1
                OR (SELECT is_called OR last_value<>1 FROM crs_tasks.execution_rowid_seq)
                THEN RAISE EXCEPTION 'rollback incomplete'; END IF; END $$;
            """);
        Empty();
        Sql("ALTER TABLE crs_budget.source_budget ADD CONSTRAINT fixture_failure CHECK (failures=0)");
        Reject<PostgresException>(() => Import(true), "最后一表写入失败时整体回滚");
        Empty();
        Sql("ALTER TABLE crs_budget.source_budget DROP CONSTRAINT fixture_failure");
        Sql("""
            CREATE FUNCTION corrupt_fixture() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN NEW.failures=0; RETURN NEW; END $$;
            CREATE TRIGGER corrupt_fixture BEFORE INSERT ON crs_budget.source_budget
            FOR EACH ROW EXECUTE FUNCTION corrupt_fixture()
            """);
        Reject<InvalidDataException>(() => Import(true), "目标触发器静默改值时核对失败并回滚");
        Empty();
        Sql("DROP TRIGGER corrupt_fixture ON crs_budget.source_budget; DROP FUNCTION corrupt_fixture()");
        Check(Import(true).Committed, "显式提交");
        Reject<InvalidDataException>(() => Import(true), "禁止重复覆盖");
        Check(before == Fingerprint(), "源文件内容及文件集合未改变");
        var binding = Guid.NewGuid();
        TransferResult Compare(Guid? id = null) => OfflineTransfer.Reconcile(dir, key, connection, scope, id);
        var report = Compare();
        Check(!report.Committed && report.Rows.SequenceEqual(dry.Rows), "独立重连对账九表且默认不绑定");
        Sql("UPDATE crs_tasks.task SET name='变动'");
        Reject<InvalidDataException>(() => Compare(binding), "行数相同但字段变化时拒绝绑定");
        Sql("UPDATE crs_tasks.task SET name='计划'; ALTER TABLE crs_tasks.execution ALTER COLUMN rowid RESTART WITH 99");
        Reject<InvalidDataException>(() => Compare(binding), "标识序列漂移时拒绝绑定");
        Sql("ALTER TABLE crs_tasks.execution ALTER COLUMN rowid RESTART WITH 2");
        Reject<InvalidDataException>(() => OfflineTransfer.Reconcile(dir, key, connection, "other", binding), "预算作用域不匹配");
        var cfg = new NpgsqlConnectionStringBuilder(connection);
        var endpoint = new PostgreSqlEndpoint("127.0.0.1", cfg.Port, cfg.Database!, cfg.Username!, scope, binding);
        var password = Environment.GetEnvironmentVariable("PGPASSWORD");
        try
        {
            Environment.SetEnvironmentVariable("PGPASSWORD", cfg.Password);
            Reject<InvalidDataException>(() => endpoint.Open(() => throw new Exception("提前启用"), null, default),
                "未绑定库不得恢复任务");
            Check(Compare(binding).Committed && Compare(binding).Committed, "显式绑定成功且同一标识幂等");
            Reject<InvalidDataException>(() => Compare(Guid.NewGuid()), "拒绝覆盖已有绑定");
            Check(before == Fingerprint(), "重连对账不更改快照");
            // 启用只作用于运行目录副本，保持原始离线证据完整。
            var runtime = Directory.CreateDirectory(Path.Combine(dir, "runtime")).FullName;
            foreach (var name in new[] { "scheduler-config.db", "source-budgets.db" })
                File.Copy(Path.Combine(dir, name), Path.Combine(runtime, name));
            var config = Path.Combine(runtime, "storage-provider.json");
            var marker = Path.Combine(runtime, "storage-provider.active");
            void Configure(PostgreSqlEndpoint e) => File.WriteAllText(config, System.Text.Json.JsonSerializer.Serialize(e));
            (IWorkerRepository Local, ITaskRepositorySession? Remote, ISourceBudgetStore Budgets) OpenSelected() =>
                WorkerStorageSelection.OpenAsync(local, runtime, key, _ => { }, null, default).GetAwaiter().GetResult();

            Configure(endpoint with { Binding = Guid.NewGuid() });
            Reject<InvalidDataException>(() => OpenSelected(), "错误迁移身份拒绝启动");
            Check(!File.Exists(marker), "未授权连接不留下激活标记");
            Configure(endpoint);
            var budgetPath = Path.Combine(runtime, "source-budgets.db");
            using (File.Open(budgetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var session = OpenSelected();
                using var aux = session.Local;
                using var db = session.Remote!;
                using var activeBudgets = session.Budgets;
                Check(db.History().Single().Checkpoint == "已迁移" && activeBudgets.Read("测试") == state &&
                    aux.ReadAnnualExchangeRateSnapshot(2026) == null, "按配置装配任务、预算和本地汇率，不打开本地预算");
                Reject<IOException>(() => OpenSelected(), "外部写会话独占");
            }
            File.Delete(config);
            Reject<InvalidDataException>(() => OpenSelected(), "丢失配置时禁止自动切回本地");
            var activeBytes = File.ReadAllBytes(marker);
            File.Delete(marker);
            Reject<InvalidDataException>(() => OpenSelected(), "两份配置同时丢失时加密库仍阻止本地调度");
            Reject<InvalidDataException>(() => local.OpenTasks(runtime, key), "绕过宿主直接打开也拒绝封存库");
            File.WriteAllBytes(marker, activeBytes);
            Configure(endpoint with { Scope = "other" });
            Reject<InvalidDataException>(() => OpenSelected(), "配置漂移时拒绝改绑");
            Configure(endpoint);
            var again = OpenSelected();
            using var reopenedLocal = again.Local;
            using var reopenedTasks = again.Remote!;
            using var reopenedBudgets = again.Budgets;
            Check(reopenedTasks.Plans().Single().Name == "计划" && reopenedBudgets.Read("测试") == state,
                "释放后按同一绑定重新取得双会话");
        }
        finally { Environment.SetEnvironmentVariable("PGPASSWORD", password); }
        VerifyResult();
        using var original = local.OpenTasks(dir, key);
        using var source = local.OpenBudgets(dir, key);
        Check(original.History().Single().Checkpoint == "已迁移" && source.Read("测试") == state, "原库仍可重开");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS " + label); return; }
        throw new InvalidOperationException(label);
    }
}
