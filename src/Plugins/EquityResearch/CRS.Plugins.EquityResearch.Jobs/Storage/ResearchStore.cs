using System.Globalization;
using Microsoft.Data.Sqlite;
using CRS.Plugins.EquityResearch.Jobs.Import;
using Core = CRS.Plugins.EquityResearch.Core;

namespace CRS.Plugins.EquityResearch.Jobs.Storage;

/// <summary>
/// 研究插件私有 SQLCipher 库。只存公开行情、财报和筛选结果，不存个人账户资料。
/// 事实表按业务键覆盖；历史筛选靠 screening_run 里压缩存档的完整输入复现。
/// 所有方法都是同步短操作，调用方负责串行化（见 <see cref="EquityResearchBackgroundEntry"/>）。
/// </summary>
internal sealed partial class ResearchStore : IDisposable
{
    internal const int ApplicationId = 0x45515231; // "EQR1"
    internal const int SchemaVersion = 1;
    /// <summary>
    /// 日线只保留筛选需要的近期窗口。规则只用筛选日收盘价（R3、R7、R15）和近 20 个交易日成交额（R4），
    /// 60 个自然日足够覆盖长假。需要更长历史时可重新下载全量文件。
    /// </summary>
    internal const int BarRetentionDays = 60;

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
            Execute("PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL;");
            var application = Convert.ToInt32(Scalar("PRAGMA application_id"), CultureInfo.InvariantCulture);
            var version = Convert.ToInt32(Scalar("PRAGMA user_version"), CultureInfo.InvariantCulture);
            if (application == 0 && version == 0 && Convert.ToInt32(Scalar("SELECT count(*) FROM sqlite_schema"), CultureInfo.InvariantCulture) == 0)
                Initialize();
            else if (application != ApplicationId || version != SchemaVersion)
                throw new InvalidDataException("研究库存储格式不兼容。");
            // 兼容已有冻结批次，退出记录独立追加，不改写初始建仓结果。
            Execute("""
                CREATE TABLE IF NOT EXISTS filing_review(
                    run_id TEXT NOT NULL, code TEXT NOT NULL, state TEXT NOT NULL, queued INTEGER NOT NULL, review TEXT,
                    PRIMARY KEY(run_id,code), FOREIGN KEY(run_id,code) REFERENCES screening_row(run_id,code)
                );
                -- 仅隔离异常退出时未确认完成的证券。保留旧依据，正常暂停、限流和未领取项仍可续跑。
                UPDATE filing_review SET queued=0,state='上次核实异常中断，需手动重新提交'
                WHERE queued=1 AND state IN ('核实中','上次任务中断，等待续跑');
                CREATE TABLE IF NOT EXISTS hk_status(
                    id INTEGER PRIMARY KEY CHECK(id=1), state TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS hk_fundamental(
                    code TEXT PRIMARY KEY, retrieved_utc TEXT NOT NULL, facts TEXT NOT NULL
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS holding_exit(
                    run_id TEXT NOT NULL, code TEXT NOT NULL, reason TEXT NOT NULL,
                    evidence TEXT NOT NULL, recorded_utc TEXT NOT NULL,
                    PRIMARY KEY(run_id,code), FOREIGN KEY(run_id,code) REFERENCES screening_row(run_id,code)
                ) WITHOUT ROWID;
                """);
            InitializeHongKongPortfolio();
        }
        catch { db.Dispose(); throw; }
    }

    private void Initialize()
    {
        using var transaction = db.BeginTransaction();
        Execute($"""
            CREATE TABLE source_batch(batch_id TEXT PRIMARY KEY, dataset TEXT NOT NULL, retrieved_utc TEXT NOT NULL,
                state TEXT NOT NULL, rows INTEGER NOT NULL, sha256 TEXT);
            CREATE INDEX source_batch_dataset ON source_batch(dataset, retrieved_utc);
            CREATE TABLE security(code TEXT PRIMARY KEY, name TEXT NOT NULL, list_date TEXT, is_financial INTEGER NOT NULL DEFAULT 0,
                industry TEXT, seen_utc TEXT NOT NULL);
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
            CREATE TABLE fetch_attempt(code TEXT NOT NULL, dataset TEXT NOT NULL, fiscal_year INTEGER NOT NULL,
                attempted_utc TEXT NOT NULL, PRIMARY KEY(code, dataset, fiscal_year)) WITHOUT ROWID;
            CREATE TABLE screening_run(run_id TEXT PRIMARY KEY, as_of TEXT NOT NULL, rule_version TEXT NOT NULL,
                created_utc TEXT NOT NULL, input_sha256 TEXT NOT NULL, portfolio_built INTEGER NOT NULL,
                preview_reason TEXT, summary TEXT NOT NULL, input BLOB NOT NULL);
            CREATE INDEX screening_run_created ON screening_run(created_utc);
            CREATE TABLE screening_row(run_id TEXT NOT NULL REFERENCES screening_run(run_id), code TEXT NOT NULL,
                rank INTEGER, eligible INTEGER NOT NULL, cycle_review INTEGER NOT NULL, failed TEXT NOT NULL,
                in_portfolio INTEGER NOT NULL, row TEXT NOT NULL, evidence TEXT NOT NULL, PRIMARY KEY(run_id, code)) WITHOUT ROWID;
            CREATE TABLE manual_check(run_id TEXT NOT NULL REFERENCES screening_run(run_id), code TEXT NOT NULL, item TEXT NOT NULL,
                decision TEXT NOT NULL, note TEXT NOT NULL, checked_utc TEXT NOT NULL, PRIMARY KEY(run_id, code, item));
            PRAGMA application_id={ApplicationId};
            PRAGMA user_version={SchemaVersion};
            """, transaction);
        transaction.Commit();
    }

    // ---- 证券、估值、金融股标记 ----

    public int UpsertSecurities(IReadOnlyList<(string Code, string Name, DateOnly? ListDate)> rows, DateTimeOffset seen)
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
        RecordRiskWarnings(rows, seen, transaction);
        transaction.Commit();
        return rows.Count;
    }

    /// <summary>
    /// 行业和金融股标记整体替换。调用方先确认覆盖率足够；不在映射里的股票行业清空、记为非金融。
    /// </summary>
    public void ReplaceIndustries(IReadOnlyDictionary<string, (string Industry, bool Financial)> members)
    {
        using var transaction = db.BeginTransaction();
        Execute("UPDATE security SET industry=NULL, is_financial=0", transaction);
        using (var command = Command("UPDATE security SET industry=$industry, is_financial=$financial WHERE code=$code", transaction))
            foreach (var (code, (industry, financial)) in members)
            {
                Bind(command, ("$code", code), ("$industry", industry), ("$financial", financial ? 1 : 0));
                command.ExecuteNonQuery();
            }
        transaction.Commit();
    }

    public IReadOnlyList<string> SecurityCodes() => Strings("SELECT code FROM security ORDER BY code");

    public int UpsertValuations(IReadOnlyList<(string Code, decimal? Pe, decimal? Pb)> rows, DateOnly asOf)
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
        return rows.Count;
    }

    // ---- 日线、公司行动 ----

    /// <summary>写入一批日线，同键覆盖。调用方按批次（不超过 5 万行）调用，导入完成后再调 <see cref="PruneBars"/>。</summary>
    public void InsertBars(IReadOnlyList<DumpBar> bars)
    {
        using var transaction = db.BeginTransaction();
        using var command = Command("INSERT OR REPLACE INTO daily_bar VALUES($code,$date,$close,$turnover)", transaction);
        foreach (var bar in bars)
        {
            Bind(command, ("$code", bar.Code), ("$date", Text(bar.Date)), ("$close", Text(bar.Close)), ("$turnover", Text(bar.Turnover)));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void PruneBars(DateOnly keepFrom) => Execute("DELETE FROM daily_bar WHERE date<$from", null, ("$from", Text(keepFrom)));

    public DateOnly? LatestBarDate() => Scalar("SELECT max(date) FROM daily_bar") is string text ? ParseDate(text) : null;

    /// <summary>公司行动文件是全历史，整体替换。</summary>
    public int ReplaceActions(IReadOnlyList<DumpAction> actions)
    {
        using var transaction = db.BeginTransaction();
        Execute("DELETE FROM cash_event", transaction);
        using var command = Command("INSERT OR IGNORE INTO cash_event VALUES($code,$date,$cash,$bonus)", transaction);
        var written = 0;
        foreach (var action in actions)
        {
            Bind(command, ("$code", action.Code), ("$date", Text(action.ExDate)), ("$cash", Text(action.DividendPerShare)), ("$bonus", Text(action.BonusPerShare)));
            written += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return written;
    }

    /// <summary>全市场日线中出现过的日期，作为交易日历。</summary>
    public IReadOnlyList<DateOnly> TradingDays() =>
        Strings("SELECT DISTINCT date FROM daily_bar ORDER BY date").Select(ParseDate).ToArray();

    // ---- 年报、指标、请求记录 ----

    /// <summary>一个批次的报表行在一个事务里写入。逐行提交在 synchronous=FULL 下每行一次 fsync，全市场同步会慢到超时。</summary>
    public void SaveStatements(StatementPart part, IReadOnlyList<(string Code, int Year, DateOnly? Disclosed, IReadOnlyDictionary<string, decimal?> Values)> rows)
    {
        var columns = Columns(part);
        var sets = string.Join(',', columns.Select(c => $"{c}=${c}"));
        using var transaction = db.BeginTransaction();
        using var insert = Command("INSERT OR IGNORE INTO annual_report(code,fiscal_year) VALUES($code,$year)", transaction);
        using var update = Command($"UPDATE annual_report SET {sets}, report_date=coalesce($disclosed,report_date) WHERE code=$code AND fiscal_year=$year", transaction);
        foreach (var row in rows)
        {
            Bind(insert, ("$code", row.Code), ("$year", row.Year));
            insert.ExecuteNonQuery();
            Bind(update, ("$code", row.Code), ("$year", row.Year), ("$disclosed", Text(row.Disclosed)));
            foreach (var column in columns) Bind(update, ("$" + column, Text(row.Values.GetValueOrDefault(column))));
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// 一只股票的若干期扣非 ROE 与请求记录一起写入。Fetched=false 表示网关返回 NotReady，只记录尝试、不写值。
    /// </summary>
    public void SaveIndicators(string code, IReadOnlyList<(int Year, decimal? Value, bool Fetched)> rows, DateTimeOffset at)
    {
        using var transaction = db.BeginTransaction();
        using var upsert = Command("""
            INSERT INTO indicator VALUES($code,$year,$roe)
            ON CONFLICT(code,fiscal_year) DO UPDATE SET deducted_roe_percent=excluded.deducted_roe_percent
            """, transaction);
        foreach (var row in rows.Where(r => r.Fetched))
        {
            Bind(upsert, ("$code", code), ("$year", row.Year), ("$roe", Text(row.Value)));
            upsert.ExecuteNonQuery();
        }
        RecordAttempts([code], "indicators", rows.Select(r => r.Year).ToArray(), at, transaction);
        transaction.Commit();
    }

    internal static string[] Columns(StatementPart part) => part switch
    {
        StatementPart.Income => ["parent_net_profit", "basic_eps", "operating_income"],
        StatementPart.Balance => ["accounts_receivable", "cash", "total_debt"],
        _ => ["operating_cash_flow", "capital_expenditure", "dividend_interest_cash"]
    };

    /// <summary>
    /// 记录已完成的请求。同花顺返回空值或缺年份时也记录，避免每次任务重复请求同一缺口。
    /// 报表批量请求的 fiscal_year 记为请求时预期的最新年度。
    /// </summary>
    public void RecordAttempts(IReadOnlyList<string> codes, string dataset, IReadOnlyList<int> years, DateTimeOffset at,
        SqliteTransaction? outer = null)
    {
        using var transaction = outer is null ? db.BeginTransaction() : null;
        using var command = Command("""
            INSERT INTO fetch_attempt VALUES($code,$dataset,$year,$at)
            ON CONFLICT(code,dataset,fiscal_year) DO UPDATE SET attempted_utc=excluded.attempted_utc
            """, outer ?? transaction);
        foreach (var code in codes)
            foreach (var year in years)
            {
                Bind(command, ("$code", code), ("$dataset", dataset), ("$year", year), ("$at", Text(at)));
                command.ExecuteNonQuery();
            }
        transaction?.Commit();
    }

    /// <summary>某数据集已请求过的（代码, 年度）。一次读出，避免逐只查询。</summary>
    public HashSet<(string Code, int Year)> Attempts(string dataset)
    {
        using var command = Command("SELECT code,fiscal_year FROM fetch_attempt WHERE dataset=$dataset", null, ("$dataset", dataset));
        using var reader = command.ExecuteReader();
        var set = new HashSet<(string, int)>();
        while (reader.Read()) set.Add((reader.GetString(0), reader.GetInt32(1)));
        return set;
    }

    /// <summary>已请求过年报的股票。没有年报的淘汰项在界面上显示为“未请求”，与“已请求但缺失”分开。</summary>
    public HashSet<string> CollectedCodes() => Strings("SELECT DISTINCT code FROM fetch_attempt WHERE dataset='statements'").ToHashSet(StringComparer.Ordinal);

    // ---- 筛选输入 ----

    /// <summary>读取构造 Core 输入所需的全部事实。年报和指标按年度合并，缺失的字段保持 null。</summary>
    public IReadOnlyList<Core.SecurityInput> ReadInputs(DateOnly asOf)
    {
        var bars = Group("SELECT code,date,close,turnover FROM daily_bar WHERE date<=$asOf ORDER BY code,date",
            r => new Core.DailyBar(ParseDate(r.GetString(1)), Number(r, 2)!.Value, Number(r, 3)!.Value), ("$asOf", Text(asOf)));
        var events = Group("SELECT code,ex_date,dividend,bonus FROM cash_event ORDER BY code,ex_date",
            r => new Core.CashEvent(ParseDate(r.GetString(1)), Number(r, 2)!.Value, Number(r, 3)!.Value));
        var roe = new Dictionary<(string, int), decimal?>();
        using (var command = Command("SELECT code,fiscal_year,deducted_roe_percent FROM indicator"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) roe[(reader.GetString(0), reader.GetInt32(1))] = Number(reader, 2);
        var reports = Group("""
            SELECT code,fiscal_year,parent_net_profit,basic_eps,operating_income,accounts_receivable,
                   operating_cash_flow,capital_expenditure,cash,total_debt FROM annual_report ORDER BY code,fiscal_year
            """, r => new Core.AnnualReport(r.GetInt32(1), Number(r, 2), Number(r, 3), Number(r, 4), Number(r, 5),
                Number(r, 6), Number(r, 7), Number(r, 8), Number(r, 9), roe.GetValueOrDefault((r.GetString(0), r.GetInt32(1)))));
        // 只有指标、没有报表行的年度也要带上 ROE，否则排序会把它当作缺失。
        foreach (var ((code, year), value) in roe)
        {
            var list = reports.TryGetValue(code, out var existing) ? existing : reports[code] = [];
            if (list.All(x => x.FiscalYear != year)) list.Add(new(year, null, null, null, null, null, null, null, null, value));
        }

        var result = new List<Core.SecurityInput>();
        using var securities = Command("""
            SELECT s.code,s.name,s.list_date,s.is_financial,s.industry,v.pe_ttm,v.pb_mrq
            FROM security s LEFT JOIN valuation v ON v.code=s.code ORDER BY s.code
            """);
        using var rows = securities.ExecuteReader();
        while (rows.Read())
        {
            var code = rows.GetString(0);
            result.Add(new(new(code, rows.GetString(1), Date(rows, 2), rows.GetInt64(3) != 0, rows.IsDBNull(4) ? null : rows.GetString(4)),
                new(Number(rows, 5), Number(rows, 6)),
                bars.GetValueOrDefault(code) ?? [], events.GetValueOrDefault(code) ?? [], reports.GetValueOrDefault(code) ?? []));
        }
        return result;
    }

    /// <summary>证据卡需要、Core 不使用的原值：现金流量表“分配股利、利润或偿付利息支付的现金”。按代码、年度一次读出。</summary>
    public Dictionary<string, Dictionary<int, decimal?>> ReportExtras()
    {
        var result = new Dictionary<string, Dictionary<int, decimal?>>(StringComparer.Ordinal);
        using var command = Command("SELECT code,fiscal_year,dividend_interest_cash FROM annual_report");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!result.TryGetValue(reader.GetString(0), out var years)) result[reader.GetString(0)] = years = [];
            years[reader.GetInt32(1)] = Number(reader, 2);
        }
        return result;
    }

    // ---- 覆盖率 ----

    public void RecordBatch(string dataset, DateTimeOffset retrieved, string state, int rows, string? sha256 = null)
    {
        Execute("INSERT INTO source_batch VALUES($id,$dataset,$at,$state,$rows,$sha)", null,
            ("$id", Guid.NewGuid().ToString("N")), ("$dataset", dataset), ("$at", Text(retrieved)), ("$state", state), ("$rows", rows), ("$sha", sha256));
        // 批次只用于覆盖率展示，每个数据集保留最近 200 条。
        Execute("""
            DELETE FROM source_batch WHERE dataset=$dataset AND batch_id NOT IN
              (SELECT batch_id FROM source_batch WHERE dataset=$dataset ORDER BY retrieved_utc DESC LIMIT 200)
            """, null, ("$dataset", dataset));
    }

    public DateTimeOffset? LastSuccess(string dataset) =>
        Scalar("SELECT max(retrieved_utc) FROM source_batch WHERE dataset=$dataset AND state='Ok'", null, ("$dataset", dataset)) is string text
            ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null;

    public long FinancialCount() => Convert.ToInt64(Scalar("SELECT count(*) FROM security WHERE is_financial=1"), CultureInfo.InvariantCulture);

    public long Count(string table) => table is "security" or "valuation" or "daily_bar" or "cash_event" or "annual_report" or "indicator"
        ? Convert.ToInt64(Scalar($"SELECT count(*) FROM {table}"), CultureInfo.InvariantCulture)
        : throw new ArgumentOutOfRangeException(nameof(table));

    public void Dispose() => db.Dispose();

    // ---- 工具 ----

    private Dictionary<string, List<T>> Group<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] values)
    {
        var result = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        using var command = Command(sql, null, values);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var code = reader.GetString(0);
            if (!result.TryGetValue(code, out var list)) result[code] = list = [];
            list.Add(read(reader));
        }
        return result;
    }

    private List<string> Strings(string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(sql, null, values);
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
    }

    internal SqliteTransaction Begin() => db.BeginTransaction();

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
    internal static DateOnly ParseDate(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal static decimal? Number(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : decimal.Parse(reader.GetString(column), NumberStyles.Float, CultureInfo.InvariantCulture);
    internal static DateOnly? Date(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : ParseDate(reader.GetString(column));
}

internal enum StatementPart { Income, Balance, CashFlow }
