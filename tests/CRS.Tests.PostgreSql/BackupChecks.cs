using System.Security.Cryptography;
using CRS.Storage.Transfer;
using CRS.Worker.Service;
using CRS.Worker.Storage.PostgreSql;
using Npgsql;

internal static class BackupChecks
{
    private const string Scope = "隔离'-$1";

    internal static void Run(string source, string destination, string root, bool reopen)
    {
        object? Sql(string connection, string sql)
        {
            using var pg = new NpgsqlConnection(connection);
            pg.Open();
            using var cmd = new NpgsqlCommand(sql, pg);
            return cmd.ExecuteScalar();
        }
        var sourceId = (Guid)Sql(source, "SELECT binding FROM crs_tasks.storage_binding")!;
        if (reopen)
        {
            var restoredId = (Guid)Sql(destination, "SELECT binding FROM crs_tasks.storage_binding")!;
            Check(restoredId != sourceId, "数据库重启后恢复库保持独立身份");
            using var tasks = new PostgreSqlTaskProvider(destination).OpenTasks(root, []);
            using var budgets = new PostgreSqlBudgetProvider(new SqlCipherWorkerStorage("unused", _ => { }),
                destination, Scope).OpenBudgets(root, []);
            var plan = tasks.Plans().Single();
            Check(tasks.History().Single().Checkpoint == "已迁移" && budgets.Read("测试").Failures == 3 &&
                tasks.NextFailureNotice()?.Attempted.Single() == "email", "重启后恢复库经适配器读回任务、告警与预算");
            var id = tasks.Begin(plan, DateTimeOffset.UtcNow);
            tasks.End(id, plan, CRS.Worker.Abstractions.BackgroundJobResult.Success("restore"));
            Check(Sql(destination, "SELECT max(rowid) FROM crs_tasks.execution") is 101L, "序列空号保持且恢复库可续写");
            return;
        }

        foreach (var file in new[] { "tasks-v1.sql", "budget-v1.sql" })
            Sql(destination, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file)));
        Sql(source, """
            ALTER TABLE crs_tasks.execution ALTER COLUMN rowid RESTART WITH 101;
            UPDATE crs_tasks.command_request SET payload=repeat('TEST_PRIVATE_MARKER_',19000);
            INSERT INTO crs_tasks.task_latest VALUES ('trimmed','test','old','2026-01-01T00:00:00+08:00','Succeeded')
            """);
        var fileName = Path.Combine(root, "backup.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            BackupReceipt Export() => PostgreSqlBackup.Create(source, sourceId, Scope, fileName, key);
            using (new PostgreSqlTaskProvider(source).OpenTasks(root, []))
                Reject<IOException>(() => Export(), "持有任务会话时拒绝备份");
            using (new PostgreSqlBudgetProvider(new SqlCipherWorkerStorage("unused", _ => { }), source, Scope).OpenBudgets(root, []))
                Reject<IOException>(() => Export(), "持有预算会话时拒绝备份");
            Reject<InvalidDataException>(() => PostgreSqlBackup.Create(source, sourceId, "other", fileName, key),
                "拒绝错误的备份作用域");
            Check(!File.Exists(fileName) && !Directory.EnumerateFiles(root, "*.partial").Any(), "失败不发布残缺备份");
            var receipt = Export();
            Reject<IOException>(() => Export(), "禁止覆盖上一份归档");
            Check(File.ReadAllBytes(fileName).AsSpan().IndexOf("TEST_PRIVATE_MARKER_"u8) < 0, "归档不包含已知明文标记");
            void Restore(bool commit) => PostgreSqlBackup.Restore(destination, receipt, fileName, key, commit);
            Reject<Microsoft.Data.Sqlite.SqliteException>(() => PostgreSqlBackup.Restore(destination, receipt,
                fileName, new byte[32], true), "错误备份密钥拒绝恢复");
            Reject<InvalidDataException>(() => PostgreSqlBackup.Restore(destination, receipt with { Scope = "other" },
                fileName, key, true), "回执与备份作用域不一致拒绝恢复");
            var bad = Path.Combine(root, "modified.db");
            File.Copy(fileName, bad);
            using (var stream = File.OpenWrite(bad)) stream.SetLength(stream.Length - 1);
            Reject<InvalidDataException>(() => PostgreSqlBackup.Restore(destination, receipt, bad, key, true), "截断文件拒绝恢复");
            Restore(false);
            void Empty(string message) => Check(Sql(destination, """
                SELECT NOT EXISTS(SELECT 1 FROM crs_tasks.task) AND NOT EXISTS(SELECT 1 FROM crs_budget.source_budget)
                    AND NOT EXISTS(SELECT 1 FROM crs_tasks.storage_binding)
                    AND (SELECT last_value=1 AND NOT is_called FROM crs_tasks.execution_rowid_seq)
                """) is true, message);
            Empty("默认恢复演练回滚数据和序列");
            Sql(destination, """
                CREATE FUNCTION change_fixture() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN NEW.failures=0; RETURN NEW; END $$;
                CREATE TRIGGER change_fixture BEFORE INSERT ON crs_budget.source_budget
                FOR EACH ROW EXECUTE FUNCTION change_fixture()
                """);
            Reject<InvalidDataException>(() => Restore(true), "末表静默改值时回读发现不一致");
            Empty("异常回滚不留下数据或序列");
            Sql(destination, "DROP TRIGGER change_fixture ON crs_budget.source_budget; DROP FUNCTION change_fixture()");
            Restore(true);
            Reject<InvalidDataException>(() => Restore(true), "非空库禁止覆盖恢复");
            Check(Sql(destination, """
                SELECT NOT EXISTS(SELECT 1 FROM crs_tasks.storage_binding)
                    AND (SELECT count(*)=1 FROM crs_budget.source_budget)
                    AND EXISTS (SELECT 1 FROM crs_tasks.task_latest WHERE plugin='trimmed')
                    AND EXISTS (SELECT 1 FROM crs_tasks.command_request WHERE length(payload)>300000)
                """) is true, "保留裁剪摘要及跨块载荷，排除其他预算域且默认不启用");
            var targetId = Guid.NewGuid();
            void Verify(Guid? id) => PostgreSqlBackup.VerifyRestored(destination, receipt, fileName, key, id);
            Reject<ArgumentException>(() => Verify(sourceId), "恢复库不能继承原绑定");
            Sql(destination, "UPDATE crs_tasks.task SET name='drift'");
            Reject<InvalidDataException>(() => Verify(targetId), "提交后漂移禁止启用");
            Sql(destination, "UPDATE crs_tasks.task SET name='计划'");
            Verify(null);
            Verify(targetId);
            Verify(targetId);
            Reject<InvalidDataException>(() => Verify(Guid.NewGuid()), "已核验目标禁止另行改绑");
            Check(Sql(source, "SELECT binding FROM crs_tasks.storage_binding") is Guid id && id == sourceId,
                "源库保持原绑定，恢复不改写源端");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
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
