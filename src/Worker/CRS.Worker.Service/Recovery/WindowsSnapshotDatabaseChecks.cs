using System.Security.Cryptography;
using System.Text;
using CRS.Common.Integrity;
using CRS.IO;
using Microsoft.Data.Sqlite;
using static CRS.Worker.Service.WindowsSnapshotFormat;

namespace CRS.Worker.Service;

internal sealed record WindowsSnapshotFacts(long TaskPlans, long EnabledPlans, long ExecutionRows, long CommandReceipts,
    long PendingCommands, long InterruptedOrRunningExecutions, long VpnSelections, long BudgetRows, long Authors, long Opinions,
    long PostLeads, long MarketFetches, int UnresolvedEvidenceHashes, long MarketSourcePolicyRows);

internal static class WindowsSnapshotDatabaseChecks
{
    internal static WindowsSnapshotFacts Read(string data, IReadOnlyDictionary<string, string> files, byte[] key, CancellationToken token,
        string schedulerName = Scheduler)
    {
        SQLitePCL.Batteries_V2.Init();
        var schedule = ReadScheduler(data, schedulerName, key, token);
        var budgets = WithDerivedKey(HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: Encoding.UTF8.GetBytes("CRS.Worker.SourceBudget/v1")),
            budgetKey => Inspect(data, Budgets, budgetKey, 1, null, token, db => Query(db, "SELECT count(*) FROM source_budget")));
        var watch = WithDerivedKey(new WorkerPluginContext("crs.xueqiu-watch", data, key).OpenDataKey(), watchKey =>
            Inspect(data, Watch, watchKey, 26, 1481723735, token, db =>
            {
                if (Query(db, "SELECT count(*) FROM login_session") != 0)
                    throw new InvalidDataException("恢复包仍包含雪球登录配置，请从源端的独立迁移副本移除。");
                return (Authors: Query(db, "SELECT count(*) FROM authors"), Opinions: Query(db, "SELECT count(*) FROM opinions"),
                    PostLeads: Query(db, "SELECT count(*) FROM post_leads"));
            }, minimumVersion: 23));
        var market = Inspect(data, Market, null, 2, null, token, db => ReadEvidence(db, files, token));
        var policy = Inspect(data, SourcePolicy, null, 1, null, token, db => Query(db, "SELECT count(*) FROM source_policy"));
        return new(schedule.Plans, schedule.Enabled, schedule.Executions, schedule.Receipts, schedule.Pending,
            schedule.InterruptedOrRunning, schedule.Vpn, budgets, watch.Authors, watch.Opinions, watch.PostLeads, market.Fetches, market.Missing, policy);
    }

    private static (long Plans, long Enabled, long Executions, long Receipts, long Pending, long InterruptedOrRunning, long Vpn)
        ReadScheduler(string data, string schedulerName, byte[] key, CancellationToken token) => Inspect(data, schedulerName, key, 3, 1129468738, token, db =>
        (
            Query(db, "SELECT count(*) FROM task"),
            Query(db, "SELECT count(*) FROM task WHERE enabled=1"),
            Query(db, "SELECT count(*) FROM execution"),
            Query(db, "SELECT count(*) FROM command_request"),
            Query(db, "SELECT count(*) FROM command_request WHERE state IN ('Pending','Queued','Running')"),
            Query(db, "SELECT count(*) FROM execution WHERE result IN ('Running','Interrupted')"),
            Query(db, "SELECT count(*) FROM task_vpn")
        ));

    private static (long Fetches, int Missing) ReadEvidence(SqliteConnection db, IReadOnlyDictionary<string, string> files, CancellationToken token)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT sha256 FROM source_fetch UNION SELECT original_sha256 FROM source_fetch";
        using var reader = command.ExecuteReader();
        var missing = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var hash = reader.GetString(0);
            if (!ContentFingerprint.IsSha256Hex(hash)) throw new InvalidDataException("国家队资料库含无效原件摘要。");
            if (!files.ContainsKey($"{RawDirectory}/{hash}.raw")) missing++;
        }
        reader.Close();
        return (Query(db, "SELECT count(*) FROM source_fetch"), missing);
    }

    private static T WithDerivedKey<T>(byte[] key, Func<byte[], T> check)
    {
        try { return check(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static T Inspect<T>(string data, string relative, byte[]? key, int version, int? application, CancellationToken token,
        Func<SqliteConnection, T> inspect, int? minimumVersion = null)
    {
        token.ThrowIfCancellationRequested();
        var path = PhysicalPathGuard.Child(data, relative);
        var connection = new SqliteConnectionStringBuilder
        {
            // 只接收已排空并完成 checkpoint 的快照，immutable 避免 SQLite 生成 WAL/SHM 文件。
            DataSource = new Uri(path).AbsoluteUri + "?immutable=1", Mode = SqliteOpenMode.ReadOnly, Pooling = false
        };
        if (key is not null) connection.Password = Convert.ToHexString(key);
        using var db = new SqliteConnection(connection.ToString());
        db.Open();
        using var cancellation = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
        command.ExecuteNonQuery();
        try
        {
            var schema = Query(db, "PRAGMA user_version");
            if (key is not null && Scalar(db, "PRAGMA cipher_version") is not string { Length: > 0 } ||
                (schema < (minimumVersion ?? version) || schema > version) || (application is { } id && Query(db, "PRAGMA application_id") != id) ||
                Scalar(db, "PRAGMA integrity_check") is not "ok" || Scalar(db, "PRAGMA foreign_key_check") is not null)
                throw new InvalidDataException("恢复包内数据库完整性或 Schema 校验失败。");
            return inspect(db);
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 9 && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private static long Query(SqliteConnection db, string sql) => Convert.ToInt64(Scalar(db, sql));

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
