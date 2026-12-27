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
