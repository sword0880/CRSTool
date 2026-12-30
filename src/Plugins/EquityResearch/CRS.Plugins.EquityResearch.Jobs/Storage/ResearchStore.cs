using System.Globalization;
using Microsoft.Data.Sqlite;
using CRS.Plugins.EquityResearch.Core;
using CRS.Plugins.EquityResearch.Jobs.Import;

namespace CRS.Plugins.EquityResearch.Jobs.Storage;

/// <summary>
/// 研究插件私有 SQLCipher 库。只存公开行情、财报和筛选结果，不存个人账户资料。
/// 事实表按业务键覆盖；历史筛选靠 screening_run 里压缩存档的完整输入复现。
/// </summary>
internal sealed partial class ResearchStore : IDisposable
{
    internal const int ApplicationId = 0x45515231; // "EQR1"
    internal const int SchemaVersion = 1;
    /// <summary>日线只保留筛选需要的近期窗口。R4 用 20 个交易日，R7 用 12 个月收盘价当日值。</summary>
    internal const int BarRetentionDays = 400;

    private readonly SqliteConnection db;

    public ResearchStore(string directory, byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("插件存储密钥无效。", nameof(key));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "research.db");
        var existing = File.Exists(path);
        SQLitePCL.Batteries_V2.Init();
        db = CRS.Storage.WorkerCipherConnection.Open(path, key, existing);
        try
        {
            if (string.IsNullOrEmpty(Scalar("PRAGMA cipher_version")?.ToString())) throw new InvalidDataException("未能启用研究库加密。");
            Execute("PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL; PRAGMA journal_mode=WAL;");
            var application = Convert.ToInt32(Scalar("PRAGMA application_id"), CultureInfo.InvariantCulture);
            var version = Convert.ToInt32(Scalar("PRAGMA user_version"), CultureInfo.InvariantCulture);
            if (application == 0 && version == 0 && Convert.ToInt32(Scalar("SELECT count(*) FROM sqlite_schema"), CultureInfo.InvariantCulture) == 0)
                Initialize();
            else if (application != ApplicationId || version != SchemaVersion)
                throw new InvalidDataException("研究库存储格式不兼容。");
        }
        catch { db.Dispose(); throw; }
    }

    private void Initialize()
    {
        using var transaction = db.BeginTransaction();
        Execute($"""
            CREATE TABLE source_batch(batch_id TEXT PRIMARY KEY, dataset TEXT NOT NULL, retrieved_utc TEXT NOT NULL,
                state TEXT NOT NULL, rows INTEGER NOT NULL, sha256 TEXT);
            CREATE TABLE security(code TEXT PRIMARY KEY, name TEXT NOT NULL, list_date TEXT, is_financial INTEGER NOT NULL DEFAULT 0,
                industry TEXT, seen_utc TEXT NOT NULL);
            CREATE TABLE industry_member(index_code TEXT NOT NULL, index_name TEXT NOT NULL, code TEXT NOT NULL,
                PRIMARY KEY(index_code, code));
            CREATE TABLE daily_bar(code TEXT NOT NULL, date TEXT NOT NULL, close TEXT NOT NULL, turnover TEXT NOT NULL,
                PRIMARY KEY(code, date)) WITHOUT ROWID;
            CREATE INDEX daily_bar_date ON daily_bar(date);
            CREATE TABLE cash_event(code TEXT NOT NULL, ex_date TEXT NOT NULL, dividend TEXT NOT NULL, bonus TEXT NOT NULL,
                PRIMARY KEY(code, ex_date, dividend, bonus)) WITHOUT ROWID;
            CREATE TABLE valuation(code TEXT PRIMARY KEY, as_of TEXT NOT NULL, pe_ttm TEXT, pb_mrq TEXT);
            CREATE TABLE annual_report(code TEXT NOT NULL, fiscal_year INTEGER NOT NULL, report_date TEXT,
                parent_net_profit TEXT, basic_eps TEXT, operating_income TEXT, accounts_receivable TEXT,
                operating_cash_flow TEXT, capital_expenditure TEXT, cash TEXT, total_debt TEXT, dividend_interest_cash TEXT,
                PRIMARY KEY(code, fiscal_year)) WITHOUT ROWID;
            CREATE TABLE indicator(code TEXT NOT NULL, fiscal_year INTEGER NOT NULL, deducted_roe_percent TEXT,
                PRIMARY KEY(code, fiscal_year)) WITHOUT ROWID;
            CREATE TABLE sync_cursor(job TEXT NOT NULL, dataset TEXT NOT NULL, cursor TEXT NOT NULL, updated_utc TEXT NOT NULL,
                PRIMARY KEY(job, dataset));
            CREATE TABLE screening_run(run_id TEXT PRIMARY KEY, as_of TEXT NOT NULL, rule_version TEXT NOT NULL,
                created_utc TEXT NOT NULL, input_sha256 TEXT NOT NULL, portfolio_built INTEGER NOT NULL,
                preview_reason TEXT, parameters TEXT NOT NULL, input BLOB NOT NULL);
            CREATE TABLE screening_row(run_id TEXT NOT NULL REFERENCES screening_run(run_id), code TEXT NOT NULL,
                name TEXT NOT NULL, is_financial INTEGER NOT NULL, industry TEXT, eligible INTEGER NOT NULL,
                cycle_review INTEGER NOT NULL, rank INTEGER, discount TEXT, dividend_yield TEXT, rules TEXT NOT NULL,
                collected INTEGER NOT NULL, PRIMARY KEY(run_id, code)) WITHOUT ROWID;
            CREATE INDEX screening_row_rank ON screening_row(run_id, rank);
            CREATE TABLE portfolio_change(run_id TEXT NOT NULL REFERENCES screening_run(run_id), seq INTEGER NOT NULL,
                code TEXT NOT NULL, action TEXT NOT NULL, reason TEXT NOT NULL, PRIMARY KEY(run_id, seq));
            CREATE TABLE manual_check(run_id TEXT NOT NULL REFERENCES screening_run(run_id), code TEXT NOT NULL, item TEXT NOT NULL,
                decision TEXT NOT NULL, note TEXT NOT NULL, checked_utc TEXT NOT NULL, PRIMARY KEY(run_id, code, item));
            PRAGMA application_id={ApplicationId};
            PRAGMA user_version={SchemaVersion};
            """, transaction);
        transaction.Commit();
    }

    // ---- 证券、估值 ----

    public void UpsertSecurities(IEnumerable<(string Code, string Name, DateOnly? ListDate)> rows, DateTimeOffset seen)
    {
        using var transaction = db.BeginTransaction();
        using var command = Command("""
            INSERT INTO security(code,name,list_date,seen_utc) VALUES($code,$name,$list,$seen)
            ON CONFLICT(code) DO UPDATE SET name=excluded.name, list_date=excluded.list_date, seen_utc=excluded.seen_utc
            """, transaction);
        foreach (var row in rows)
        {
            Bind(command, ("$code", row.Code), ("$name", row.Name), ("$list", Text(row.ListDate)), ("$seen", Text(seen)));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>行业成分整体替换。金融股按行业指数名称识别，见 <see cref="Financial"/>。</summary>
    public void ReplaceIndustries(IReadOnlyList<(string IndexCode, string IndexName, string Code)> members)
    {
        using var transaction = db.BeginTransaction();
        Execute("DELETE FROM industry_member", transaction);
        using (var insert = Command("INSERT OR IGNORE INTO industry_member VALUES($index,$name,$code)", transaction))
            foreach (var m in members)
            {
                Bind(insert, ("$index", m.IndexCode), ("$name", m.IndexName), ("$code", m.Code));
                insert.ExecuteNonQuery();
            }
        // 一只股票可能属于多个行业指数。按指数代码取最小的一个作为行业键，保证结果稳定。
        Execute("""
            UPDATE security SET
              industry=(SELECT index_name FROM industry_member m WHERE m.code=security.code ORDER BY index_code LIMIT 1),
              is_financial=EXISTS(SELECT 1 FROM industry_member m WHERE m.code=security.code AND
                (m.index_name LIKE '%银行%' OR m.index_name LIKE '%保险%' OR m.index_name LIKE '%证券%'
                 OR m.index_name LIKE '%多元金融%' OR m.index_name LIKE '%非银金融%'))
            """, transaction);
        transaction.Commit();
    }

    public IReadOnlyList<string> SecurityCodes()
    {
        using var command = Command("SELECT code FROM security ORDER BY code");
        using var reader = command.ExecuteReader();
        var codes = new List<string>();
        while (reader.Read()) codes.Add(reader.GetString(0));
        return codes;
    }

    public void UpsertValuations(IEnumerable<(string Code, decimal? Pe, decimal? Pb)> rows, DateOnly asOf)
    {
        using var transaction = db.BeginTransaction();
        using var command = Command("""
            INSERT INTO valuation VALUES($code,$as_of,$pe,$pb)
            ON CONFLICT(code) DO UPDATE SET as_of=excluded.as_of, pe_ttm=excluded.pe_ttm, pb_mrq=excluded.pb_mrq
            """, transaction);
        foreach (var row in rows)
        {
            Bind(command, ("$code", row.Code), ("$as_of", Text(asOf)), ("$pe", Text(row.Pe)), ("$pb", Text(row.Pb)));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // ---- 日线、公司行动 ----

    /// <summary>导入一个全市场日线文件。同键覆盖，并删除早于保留窗口的行。返回写入行数。</summary>
    public async Task<int> ImportBarsAsync(IAsyncEnumerable<DumpBar> bars, DateOnly keepFrom, CancellationToken token)
    {
        var written = 0;
        await using var enumerator = bars.GetAsyncEnumerator(token);
        while (true)
        {
            using var transaction = db.BeginTransaction();
            using var command = Command("INSERT OR REPLACE INTO daily_bar VALUES($code,$date,$close,$turnover)", transaction);
            var batch = 0;
            while (batch < 50_000 && await enumerator.MoveNextAsync())
            {
                var bar = enumerator.Current;
                Bind(command, ("$code", bar.Code), ("$date", Text(bar.Date)), ("$close", Text(bar.Close)), ("$turnover", Text(bar.Turnover)));
                command.ExecuteNonQuery();
                batch++;
            }
            transaction.Commit();
            written += batch;
            if (batch < 50_000) break;
        }
        using (var transaction = db.BeginTransaction())
        {
            Execute("DELETE FROM daily_bar WHERE date<$from", transaction, ("$from", Text(keepFrom)));
            transaction.Commit();
        }
        return written;
    }

    /// <summary>公司行动文件是全历史，整体替换。</summary>
    public async Task<int> ReplaceActionsAsync(IAsyncEnumerable<DumpAction> actions, CancellationToken token)
    {
        using var transaction = db.BeginTransaction();
        Execute("DELETE FROM cash_event", transaction);
        using var command = Command("INSERT OR IGNORE INTO cash_event VALUES($code,$date,$cash,$bonus)", transaction);
        var written = 0;
        await foreach (var action in actions.WithCancellation(token))
        {
            Bind(command, ("$code", action.Code), ("$date", Text(action.ExDate)), ("$cash", Text(action.DividendPerShare)), ("$bonus", Text(action.BonusPerShare)));
            written += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return written;
    }

    /// <summary>全市场日线中出现过的日期，作为交易日历。</summary>
    public IReadOnlyList<DateOnly> TradingDays()
    {
        using var command = Command("SELECT DISTINCT date FROM daily_bar ORDER BY date");
        using var reader = command.ExecuteReader();
        var days = new List<DateOnly>();
        while (reader.Read()) days.Add(DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture));
        return days;
    }

    // ---- 年报、指标 ----

    public void UpsertReports(IEnumerable<(string Code, int Year, DateOnly? Disclosed, StatementPart Part, IReadOnlyDictionary<string, decimal?> Values)> rows)
    {
        using var transaction = db.BeginTransaction();
        foreach (var row in rows)
        {
            Execute("INSERT OR IGNORE INTO annual_report(code,fiscal_year) VALUES($code,$year)", transaction, ("$code", row.Code), ("$year", row.Year));
            var columns = row.Part switch
            {
                StatementPart.Income => new[] { "parent_net_profit", "basic_eps", "operating_income" },
                StatementPart.Balance => new[] { "accounts_receivable", "cash", "total_debt" },
                _ => new[] { "operating_cash_flow", "capital_expenditure", "dividend_interest_cash" }
            };
            var sets = string.Join(',', columns.Select(c => $"{c}=${c}"));
            using var command = Command($"UPDATE annual_report SET {sets}, report_date=coalesce($disclosed,report_date) WHERE code=$code AND fiscal_year=$year", transaction);
            Bind(command, ("$code", row.Code), ("$year", row.Year), ("$disclosed", Text(row.Disclosed)));
            foreach (var column in columns) Bind(command, ("$" + column, Text(row.Values.GetValueOrDefault(column))));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void UpsertIndicator(string code, int year, decimal? deductedRoePercent)
    {
        Execute("""
            INSERT INTO indicator VALUES($code,$year,$roe)
            ON CONFLICT(code,fiscal_year) DO UPDATE SET deducted_roe_percent=excluded.deducted_roe_percent
            """, null, ("$code", code), ("$year", year), ("$roe", Text(deductedRoePercent)));
    }

    /// <summary>已有扣非 ROE 的年度，用于跳过重复请求。null 值也算已取得：表示同花顺确认缺失。</summary>
    public HashSet<int> IndicatorYears(string code)
    {
        using var command = Command("SELECT fiscal_year FROM indicator WHERE code=$code", null, ("$code", code));
        using var reader = command.ExecuteReader();
        var years = new HashSet<int>();
        while (reader.Read()) years.Add(reader.GetInt32(0));
        return years;
    }

    public HashSet<int> ReportYears(string code)
    {
        using var command = Command("SELECT fiscal_year FROM annual_report WHERE code=$code AND basic_eps IS NOT NULL AND cash IS NOT NULL AND operating_cash_flow IS NOT NULL", null, ("$code", code));
        using var reader = command.ExecuteReader();
        var years = new HashSet<int>();
        while (reader.Read()) years.Add(reader.GetInt32(0));
        return years;
    }

    // ---- 游标、批次 ----

    public string? ReadCursor(string job, string dataset) =>
        Scalar("SELECT cursor FROM sync_cursor WHERE job=$job AND dataset=$dataset", null, ("$job", job), ("$dataset", dataset)) as string;

    public void SaveCursor(string job, string dataset, string? cursor, DateTimeOffset now)
    {
        if (cursor is null) Execute("DELETE FROM sync_cursor WHERE job=$job AND dataset=$dataset", null, ("$job", job), ("$dataset", dataset));
        else Execute("""
            INSERT INTO sync_cursor VALUES($job,$dataset,$cursor,$now)
            ON CONFLICT(job,dataset) DO UPDATE SET cursor=excluded.cursor, updated_utc=excluded.updated_utc
            """, null, ("$job", job), ("$dataset", dataset), ("$cursor", cursor), ("$now", Text(now)));
    }

    public void RecordBatch(string dataset, DateTimeOffset retrieved, string state, int rows, string? sha256)
    {
        Execute("INSERT INTO source_batch VALUES($id,$dataset,$at,$state,$rows,$sha)", null,
            ("$id", Guid.NewGuid().ToString("N")), ("$dataset", dataset), ("$at", Text(retrieved)), ("$state", state), ("$rows", rows), ("$sha", sha256));
        // 批次只用于覆盖率展示，每个数据集保留最近 200 条。
        Execute("""
            DELETE FROM source_batch WHERE dataset=$dataset AND batch_id NOT IN
              (SELECT batch_id FROM source_batch WHERE dataset=$dataset ORDER BY retrieved_utc DESC LIMIT 200)
            """, null, ("$dataset", dataset));
    }

    public void Dispose() => db.Dispose();

    // ---- 工具 ----

    internal SqliteCommand Command(string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        Bind(command, values);
        return command;
    }

    internal static void Bind(SqliteCommand command, params (string Name, object? Value)[] values)
    {
        foreach (var (name, value) in values)
        {
            if (command.Parameters.Contains(name)) command.Parameters[name].Value = value ?? DBNull.Value;
            else command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
    }

    internal void Execute(string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] values)
    {
        using var command = Command(sql, transaction, values);
        command.ExecuteNonQuery();
    }

    internal object? Scalar(string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] values)
    {
        using var command = Command(sql, transaction, values);
        var result = command.ExecuteScalar();
        return result is DBNull ? null : result;
    }

    // 金额和比率按 decimal 的不变文化字符串保存，避免 SQLite REAL 的二进制误差。
    internal static string? Text(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);
    internal static string? Text(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal static string Text(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal static string Text(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    internal static decimal? Number(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : decimal.Parse(reader.GetString(column), NumberStyles.Float, CultureInfo.InvariantCulture);
    internal static DateOnly? Date(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : DateOnly.ParseExact(reader.GetString(column), "yyyy-MM-dd", CultureInfo.InvariantCulture);
}

internal enum StatementPart { Income, Balance, CashFlow }
