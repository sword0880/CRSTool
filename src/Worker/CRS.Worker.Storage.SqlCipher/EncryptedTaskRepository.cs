using System.Globalization;
using System.Security.Cryptography;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CRS.Worker.Service;

/// <summary>SQLCipher 是计划唯一权威；运行态只保存 RAMJobStore，可由此库重建。</summary>
public sealed partial class EncryptedTaskRepository : RelationalTaskRepository, IWorkerRepository
{
    private readonly SqliteConnection db;
    protected override string StartedInstantSql => "julianday(started)";
    protected override string CreatedInstantSql => "julianday(created)";
    protected override System.Data.Common.DbConnection TaskConnection => db;
    protected override Exception TranslateFailure(System.Data.Common.DbException error) => new IOException("任务仓储持久化失败。", error);
    private readonly byte[] key;
    private readonly bool auxiliaryOnly;
    private const int LocalId = 1129468738;
    private const int ExternalId = 1129468739;

    // 仅在外部两套租约和迁移身份已验证后调用。v4 永久禁止按本地任务库重开，
    // 包括仍只识别 v3 的旧版程序。该事务必须先于远端中断恢复。
    internal void FenceLocalTasks()
    {
        if (!auxiliaryOnly) throw new InvalidOperationException("只能封存已核验的外部配置库。");
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            if (Convert.ToInt32(Scalar("PRAGMA user_version")) == 3)
                Execute($"PRAGMA application_id={ExternalId}; PRAGMA user_version=4;");
            if (Convert.ToInt32(Scalar("PRAGMA user_version")) != 4 ||
                Convert.ToInt32(Scalar("PRAGMA application_id")) != ExternalId)
                throw new InvalidDataException("本地调度封存失败。");
            tx.Commit();
        }
    }
    public EncryptedTaskRepository(string path, byte[] encryptionKey) : this(path, encryptionKey, null) { }

    internal EncryptedTaskRepository(string path, byte[] encryptionKey, Action<string>? stage, bool auxiliary = false, CancellationToken token = default, Action? newStoreReady = null)
    {
        var existed = File.Exists(path);
        if (newStoreReady != null)
        {
            using var reservation = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        auxiliaryOnly = auxiliary;
        key = encryptionKey.ToArray();
        try
        {
            SqlCipherRuntime.Initialize();
            db = Open(path, key, stage, existingOnly: existed || auxiliary || newStoreReady != null);
            token.ThrowIfCancellationRequested();
            stage?.Invoke("SchedulerOpened");
            var version = Convert.ToInt32(Scalar("PRAGMA user_version"));
            var identity = existed ? Convert.ToInt32(Scalar("PRAGMA application_id")) : 0;
            if (identity == ExternalId && !auxiliary)
                throw new InvalidDataException("已切至外部任务库，禁止重新调度本地历史。");
            var external = auxiliary && identity == ExternalId && version == 4;
            if (existed && identity != LocalId && !external)
                throw new InvalidDataException("数据库不属于此后台服务，拒绝改写。");
            if (version > 3 && !external) throw new InvalidDataException("调度库版本过新。");
            if (!string.Equals(Scalar("PRAGMA quick_check")?.ToString(), "ok", StringComparison.Ordinal)) throw new InvalidDataException("调度库完整性核验失败。");
            stage?.Invoke("IntegrityChecked");
            token.ThrowIfCancellationRequested();
            if (auxiliary)
            {
                // 外部任务库启用后，只校验本地配置表，不回填、迁移或恢复旧调度事实。
                if (!existed || version is not (3 or 4) || Convert.ToInt32(Scalar("""
                    SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN
                    ('futu_settings','financial_data_settings','exchange_rate_snapshot','exchange_rate_quote',
                     'legacy_annual_exchange_rate','exchange_rate_migration')
                    """)) != 6) throw new InvalidDataException("缺少完整的本地配置和汇率库。");
                Execute("PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
                return;
            }
            // 新库首次加密写入发生在建表阶段。此时主库身份与完整性已经核验完毕。
            if (!existed) newStoreReady?.Invoke();
            if (existed && version is > 0 and < 3)
            {
                // 在 Schema 迁移前取得含 WAL 的加密快照；旧程序见新版本会拒绝打开，禁止隐式降级。
                var backup = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "backup"); Directory.CreateDirectory(backup);
                if ((File.GetAttributes(backup) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("迁移快照目录不可为链接。");
                var prefix = Path.GetFileName(path) + ".schema" + version.ToString(CultureInfo.InvariantCulture) + "-";
                if (Directory.EnumerateFiles(backup, prefix + "*.db").Count() >= 3) throw new InvalidDataException("迁移重试快照已达上限，需要人工核验。");
                var destination = Path.Combine(backup, prefix + Guid.NewGuid().ToString("N") + ".db");
                using var snapshot = Open(destination, key); db.BackupDatabase(snapshot);
            }
            Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
            using var migration = db.BeginTransaction();
            Execute("""
                CREATE TABLE IF NOT EXISTS futu_settings(id INTEGER PRIMARY KEY CHECK(id=1),enabled INTEGER NOT NULL,app_key TEXT NOT NULL,private_key BLOB NOT NULL,public_key TEXT NOT NULL,revision INTEGER NOT NULL,status TEXT NOT NULL,last_success TEXT);
                CREATE TABLE IF NOT EXISTS financial_data_settings(id INTEGER PRIMARY KEY CHECK(id=1),enabled INTEGER NOT NULL,api_key TEXT NOT NULL,revision INTEGER NOT NULL,status TEXT NOT NULL,last_success TEXT);
                CREATE TABLE IF NOT EXISTS task(plugin TEXT NOT NULL,job TEXT NOT NULL,name TEXT NOT NULL,cron TEXT NOT NULL,zone TEXT NOT NULL,enabled INTEGER NOT NULL,revision INTEGER NOT NULL,reconcile INTEGER NOT NULL,not_before TEXT,failures INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(plugin,job));
                CREATE TABLE IF NOT EXISTS task_vpn(plugin TEXT NOT NULL,job TEXT NOT NULL,node TEXT NOT NULL,PRIMARY KEY(plugin,job),FOREIGN KEY(plugin,job) REFERENCES task(plugin,job) ON DELETE CASCADE);
                CREATE TABLE IF NOT EXISTS execution(id TEXT PRIMARY KEY,plugin TEXT NOT NULL,job TEXT NOT NULL,scheduled TEXT NOT NULL,started TEXT NOT NULL,ended TEXT,result TEXT NOT NULL,checkpoint TEXT,attempt INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS execution_progress(execution TEXT NOT NULL,sequence INTEGER NOT NULL,utc TEXT NOT NULL,detail TEXT NOT NULL,PRIMARY KEY(execution,sequence),FOREIGN KEY(execution) REFERENCES execution(id) ON DELETE CASCADE);
                CREATE TABLE IF NOT EXISTS audit(id INTEGER PRIMARY KEY,utc TEXT NOT NULL,sid TEXT NOT NULL,request TEXT NOT NULL,command TEXT NOT NULL,result TEXT NOT NULL);
                DROP INDEX IF EXISTS audit_request;
                CREATE TABLE IF NOT EXISTS command_request(request TEXT PRIMARY KEY,sid TEXT NOT NULL,command TEXT NOT NULL,payload TEXT NOT NULL,plugin TEXT,job TEXT,state TEXT NOT NULL,code TEXT NOT NULL,execution TEXT,created TEXT NOT NULL);
                CREATE UNIQUE INDEX IF NOT EXISTS one_pending_manual ON command_request(plugin,job) WHERE command='RunNow' AND state IN ('Pending','Running');
                -- 只索引需要归一或恢复的异常行，避免每次重开扫描全部进度和历史命令。
                CREATE INDEX IF NOT EXISTS pending_command_time ON command_request(created)
                    WHERE created IS NOT NULL AND substr(created,-6)<>'+08:00';
                CREATE INDEX IF NOT EXISTS pending_progress_time ON execution_progress(utc)
                    WHERE utc IS NOT NULL AND substr(utc,-6)<>'+08:00';
                CREATE INDEX IF NOT EXISTS running_manual_recovery ON command_request(state)
                    WHERE state='Running' AND command='RunNow';
                CREATE TABLE IF NOT EXISTS task_latest(plugin TEXT NOT NULL,job TEXT NOT NULL,id TEXT NOT NULL,started TEXT NOT NULL,result TEXT NOT NULL,PRIMARY KEY(plugin,job));
                CREATE TABLE IF NOT EXISTS task_failure_notice(id TEXT PRIMARY KEY,plugin TEXT NOT NULL,job TEXT NOT NULL,result TEXT NOT NULL,utc TEXT NOT NULL,attempted TEXT NOT NULL DEFAULT '[]');
                CREATE TRIGGER IF NOT EXISTS task_latest_begin AFTER INSERT ON execution BEGIN
                    INSERT INTO task_latest VALUES(NEW.plugin,NEW.job,NEW.id,NEW.started,NEW.result)
                    ON CONFLICT(plugin,job) DO UPDATE SET id=NEW.id,started=NEW.started,result=NEW.result;
                END;
                CREATE TRIGGER IF NOT EXISTS task_latest_end AFTER UPDATE OF result ON execution BEGIN
                    UPDATE task_latest SET result=NEW.result WHERE plugin=NEW.plugin AND job=NEW.job AND id=NEW.id;
                END;
                CREATE TABLE IF NOT EXISTS exchange_rate_snapshot(
                    year INTEGER NOT NULL CHECK(year BETWEEN 2000 AND 2100),
                    origin TEXT NOT NULL CHECK(origin IN ('Official','DesktopLegacy')),
                    owner_sid TEXT NOT NULL DEFAULT '',
                    version INTEGER NOT NULL CHECK(version=1),
                    from_date TEXT NOT NULL,
                    through_date TEXT NOT NULL,
                    fetched_at TEXT NOT NULL,
                    PRIMARY KEY(year,origin,owner_sid),
                    CHECK(from_date<=through_date),
                    CHECK(length(owner_sid)<=256),
                    CHECK((origin='Official' AND owner_sid='') OR (origin='DesktopLegacy' AND length(owner_sid)>0)));
                CREATE TABLE IF NOT EXISTS exchange_rate_quote(
                    year INTEGER NOT NULL,
                    origin TEXT NOT NULL,
                    owner_sid TEXT NOT NULL DEFAULT '',
                    quote_date TEXT NOT NULL,
                    usd TEXT NOT NULL,
                    hkd TEXT NOT NULL,
                    PRIMARY KEY(year,origin,owner_sid,quote_date),
                    FOREIGN KEY(year,origin,owner_sid) REFERENCES exchange_rate_snapshot(year,origin,owner_sid) ON DELETE RESTRICT);
                CREATE TABLE IF NOT EXISTS legacy_annual_exchange_rate(
                    year INTEGER NOT NULL CHECK(year BETWEEN 2000 AND 2100),
                    currency TEXT NOT NULL CHECK(length(currency)=3),
                    value TEXT NOT NULL,
                    source TEXT NOT NULL,
                    source_url TEXT NOT NULL,
                    method TEXT NOT NULL,
                    start_date TEXT,
                    end_date TEXT,
                    provisional INTEGER NOT NULL CHECK(provisional IN (0,1)),
                    source_confirmed INTEGER NOT NULL CHECK(source_confirmed IN (0,1)),
                    first_observation TEXT,
                    observation_count INTEGER,
                    usd_sum TEXT,
                    hkd_sum TEXT,
                    PRIMARY KEY(year,currency));
                CREATE TABLE IF NOT EXISTS exchange_rate_migration(
                    migration_id TEXT PRIMARY KEY,
                    source_hash TEXT NOT NULL,
                    imported_utc TEXT NOT NULL,
                    imported_rows INTEGER NOT NULL CHECK(imported_rows>=0));
                """);
            // 重写相同的页头也会产生 WAL 和持久化开销。仅在创建或实际迁移时写版本。
            if (!existed) Execute($"PRAGMA application_id={LocalId}");
            if (version != 3) Execute("PRAGMA user_version=3");
            stage?.Invoke("SchemaReady");
            NormalizeStoredTimes();
            stage?.Invoke("TimesChecked");
            // 只为缺失摘要的任务排序。已有摘要可能指向已裁剪的历史，不能被旧记录覆盖。
            Execute(BackfillLatest);
            stage?.Invoke("LatestChecked");
            RecoverTasks(migration);
            migration.Commit();
        }
        catch { db?.Dispose(); CryptographicOperations.ZeroMemory(key); throw; }
    }
    internal const string BackfillLatest = """
        INSERT INTO task_latest(plugin,job,id,started,result)
        SELECT plugin,job,id,started,result FROM (
            SELECT e.plugin,e.job,e.id,e.started,e.result,
                ROW_NUMBER() OVER (PARTITION BY e.plugin,e.job ORDER BY e.started DESC,e.rowid DESC) AS position
            FROM execution e
            WHERE NOT EXISTS (SELECT 1 FROM task_latest t WHERE t.plugin=e.plugin AND t.job=e.job)
        ) WHERE position=1;
        """;

    private static SqliteConnection Open(string path, byte[] key, Action<string>? stage = null, bool existingOnly = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Password = Convert.ToHexString(key), Pooling = false,
                Mode = existingOnly ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate
            }.ToString());
        try
        {
            connection.Open();
            stage?.Invoke("SchedulerConnected");
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA cipher_version";
            if (string.IsNullOrWhiteSpace(command.ExecuteScalar()?.ToString())) throw new InvalidOperationException("必须使用 SQLCipher 原生提供器。");
            command.CommandText = "SELECT count(*) FROM sqlite_master"; command.ExecuteScalar();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
    // 提供方异常只在适配器内识别；调用方依据稳定的IO故障语义失败关闭。
    // 外层转换发生在using释放事务之后，不能改变原提交/回滚时序。
    private static T Persist<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (SqliteException error) { throw new IOException("任务仓储持久化失败。", error); }
    }
    private static void Persist(Action operation) => Persist(() => { operation(); return 0; });
    private static string Now => CRS.Timing.BeijingClock.Now.ToString("O");
    // 与启动恢复共用事务；只改时间的偏移表示，保留实际时间点和历史结果。
    private void NormalizeStoredTimes()
    {
        foreach (var (table, column) in new[] { ("execution", "scheduled"), ("execution", "started"), ("execution", "ended"),
            ("execution_progress", "utc"), ("audit", "utc"), ("task", "not_before"), ("command_request", "created") })
        {
            var rows = new List<(long Id, string Time)>();
            using (var command = Command($"SELECT rowid,{column} FROM {table} WHERE {column} IS NOT NULL AND substr({column},-6)<>'+08:00'"))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) rows.Add((reader.GetInt64(0), CRS.Timing.BeijingClock.Serialize(CRS.Timing.BeijingClock.Parse(reader.GetString(1)))));
            foreach (var row in rows) Execute($"UPDATE {table} SET {column}=$time WHERE rowid=$id", ("$time", row.Time), ("$id", row.Id));
        }
    }
    private SqliteCommand Command(string sql, params (string, object?)[] args)
    {
        var command = db.CreateCommand(); command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    private void Execute(string sql, params (string, object?)[] args) { using var command = Command(sql, args); command.ExecuteNonQuery(); }
    private object? Scalar(string sql) { using var command = Command(sql); return command.ExecuteScalar(); }
    public void Snapshot(string destination)
    {
        Persist(() =>
        {
            lock (gate)
            {
                if (File.Exists(destination)) throw new IOException("备份目标已存在。");
                // SQLCipher 两端先设置独立服务密钥；Backup API 将 WAL 已提交内容一并纳入一致快照。
                using var target = Open(destination, key); db.BackupDatabase(target);
            }
        });
    }
    public override void Dispose()
    {
        lock (gate)
        {
            try { db.Dispose(); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }
}
