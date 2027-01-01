using System.Diagnostics;
using CRS.Worker.Abstractions;
using System.Security.Cryptography;
using System.Text;
using CRS.Plugins.XueqiuWatch.Core;
using Dapper;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class WatchStore : IDisposable
{
    private const int ApplicationId = 1481723735;
    private readonly DbConnection db;
    private readonly byte[]? cookieKey;

    public WatchStore(string directory, byte[] key, IBackgroundStartupDiagnostics? diagnostics = null, Func<DbConnection>? native = null)
    {
        var started = Stopwatch.GetTimestamp();
        void Mark(BackgroundStartupPhase phase)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            diagnostics?.ReportStartup(phase, (long)elapsed.TotalMilliseconds);
            started = Stopwatch.GetTimestamp();
        }
        if (key.Length != 32) throw new ArgumentException("插件存储密钥无效。", nameof(key));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "opinions.db");
        var existing = File.Exists(path);
        if(native!=null && existing) throw new InvalidDataException("禁止对已有观点库启用隔离提供方。");
        if (native == null) SQLitePCL.Batteries_V2.Init();
        Mark(BackgroundStartupPhase.StorageDriver);
        db = native == null ? CRS.Storage.WorkerCipherConnection.Open(path, key, existing) : NativeSession.Connect(native,"watch",key);
        try
        {
            if (native != null) cookieKey=HKDF.DeriveKey(HashAlgorithmName.SHA256,key,32,info:"CRS.Watch.Login.v1"u8.ToArray());
            Mark(BackgroundStartupPhase.StorageOpen);
            if (native == null && string.IsNullOrEmpty(Scalar("PRAGMA cipher_version")?.ToString()))
                throw new InvalidDataException("未能启用观点库加密。");
            Execute("PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL; PRAGMA cache_size=-24576;");
            var application = Convert.ToInt32(Scalar("PRAGMA application_id"));
            var version = Convert.ToInt32(Scalar("PRAGMA user_version"));
            // SQLite 首次建库事务在提交前中断时，可安全恢复空库。
            if (application == 0 && version == 0 && Convert.ToInt32(Scalar("SELECT count(*) FROM sqlite_schema")) == 0)
            {
                Initialize();
                version = 1;
            }
            else if (application != ApplicationId || version is < 1 or > 26)
                throw new InvalidDataException("观点库存储格式不兼容。");
            Mark(BackgroundStartupPhase.StorageIdentity);
            if (version < 26) Migrate(version);
            // v26 后新增的表没有提升版本号。只在对象不齐时走原有幂等建表事务。
            var complete = Convert.ToInt32(Scalar("""
                SELECT count(*) FROM sqlite_schema
                WHERE (type='table' AND name IN ('collection_frequency','portfolio','portfolio_event',
                    'portfolio_history','portfolio_draft','portfolio_nav','portfolio_snapshot','backfill_attempt'))
                    OR (type='index' AND name='portfolio_time' AND tbl_name='portfolio_event')
                    OR (type='index' AND name='post_leads_activity' AND tbl_name='post_leads')
                """)) == 10;
            if (!complete)
            {
                InitializeCollectionFrequency();
                InitializePortfolios();
                Execute("""
                    CREATE TABLE IF NOT EXISTS backfill_attempt(
                        account TEXT PRIMARY KEY REFERENCES authors(account), observed INTEGER NOT NULL,
                        global_until INTEGER, http_status INTEGER);
                    CREATE INDEX IF NOT EXISTS post_leads_activity ON post_leads(account,timeline_published DESC);
                    """);
            }
            Mark(complete && version == 26 ? BackgroundStartupPhase.StorageReady : BackgroundStartupPhase.StorageMigration);
            LoadStockDirectory(Mark);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Migrate(int version)
    {
        if (version == 1) InitializeLeads();
        if (version < 3) InitializeLeadScope();
        if (version < 4) InitializeAuthorFeeds();
        if (version < 5) InitializeLeadArticleMetadata();
        if (version < 6) InitializeTrackedAuthors();
        if (version < 7) InitializeGoogleAlerts();
        if (version < 8) InitializeRssProxy();
        if (version < 9) InitializePostBodies();
        if (version < 10) InitializeFullTextFeeds();
        if (version < 11) InitializeGoogleConnection();
        if (version < 12) InitializeOriginalPages();
        if (version < 13) InitializeOriginalPageDetails();
        if (version < 14) InitializeTimelines();
        if (version < 15) InitializeBackfill();
        if (version < 16) InitializeStockMentions();
        if (version < 17) InitializeHiddenStocks();
        if (version < 18) InitializeRemoveLegacyFeeds();
        if (version < 19) InitializeStockDirectory();
        if (version < 20) InitializeLoginSession();
        if (version < 21) InitializeEndpointPauses();
        if (version < 22) InitializeTimelineBatch();
        if (version < 23) InitializeDefaultAuthors();
        if (version < 24) InitializeTimelineContinuation();
        if (version < 25) InitializeTimelineSuccessTime();
        if (version < 26) InitializeApiLoginStatusScope();
    }

    private void Initialize()
    {
        using var transaction = db.BeginTransaction();
        Execute($"""
            CREATE TABLE authors(account TEXT PRIMARY KEY, body TEXT NOT NULL);
            CREATE TABLE securities(market TEXT NOT NULL, code TEXT NOT NULL, body TEXT NOT NULL,
                PRIMARY KEY(market,code));
            CREATE TABLE opinions(id TEXT PRIMARY KEY, account TEXT NOT NULL REFERENCES authors(account),
                market TEXT NOT NULL, code TEXT NOT NULL, posted INTEGER NOT NULL, source TEXT NOT NULL, body TEXT NOT NULL,
                UNIQUE(account,market,code,source));
            CREATE INDEX opinions_by_posted ON opinions(posted);
            CREATE INDEX opinions_by_stock ON opinions(market,code,posted);
            CREATE TABLE changes(id TEXT PRIMARY KEY, fingerprint TEXT NOT NULL);
            PRAGMA application_id={ApplicationId};
            PRAGMA user_version=1;
            """, transaction);
        foreach (var author in WatchProtocol.InitialAuthors)
            Execute("INSERT INTO authors VALUES($account,$body)", transaction,
                ("$account", author.Account), ("$body", WatchProtocol.Encode(author with { Revision = 1 })));
        transaction.Commit();
    }

    public WatchReply Access(WatchRequest request, string payload, CancellationToken token, string? runningAccount = null)
    {
        token.ThrowIfCancellationRequested();
        return request.Operation switch
        {
            "authors" => new(Authors: Authors()),
            "author-directory" => new() { AuthorDirectory = ReadAuthorDirectory(ValidateFilter(request.Filter)) },
            "mention-index" => new() { MentionIndex = ReadMentionIndex(request.Filter, token) },
            "mention-authors" => new() { Mentions = StockMentions(ValidateFilter(request.Filter), countsOnly: true) },
            "catalog" => new(Securities: Catalog(request.Filter?.Search)),
            "overview" => new(Overview: Overview(ValidateFilter(request.Filter), token)),
            "detail" => new(Detail: Details(ValidateFilter(request.Filter), token)),
            "mentions" => new() { Mentions = StockMentions(ValidateFilter(request.Filter)) },
            "hidden-stocks" => new() { HiddenStocks = ReadHiddenStocks(ValidateFilter(request.Filter).Offset) },
            "stock-visibility" => new() { StockVisibility = ReadStockVisibility(ValidateFilter(request.Filter), token) },
            "leads" => new() { Leads = ReadLeads(ValidateFilter(request.Filter)) },
            "post-body-info" => new() { Body = ReadPostBodyInfo(request.Body) },
            "post-body-read" => ReadPostBodyChunk(request.Body),
            "portfolio" => PortfolioAccess(request.Portfolio),
            "login-status" => new() { Login = ReadLoginStatus() },
            "collection-frequency" => new() { Frequency = ReadCollectionFrequency() },
            "collection-monitor" => new() { Monitor = ReadCollectionMonitor(request.MonitorFilter, runningAccount) },
            "browser-cookie" => new()
            {
                BrowserSession = ReadLoginCookie() is { } cookie ? new() { Cookie = cookie } : null
            },
            "login-save" or "login-clear" => SaveLogin(request, token),
            "author-save" or "opinion-save" or "stock-visibility-save" or "collection-frequency-save" => Save(request, payload, token),
            _ => throw new ArgumentException("未知的观点追踪操作。")
        };
    }

    private WatchReply Save(WatchRequest request, string payload, CancellationToken token)
    {
        if (request.ChangeId == Guid.Empty) throw new ArgumentException("保存请求缺少标识。");
        using var transaction = db.BeginTransaction();
        var id = request.ChangeId.ToString("N");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        if (Scalar("SELECT fingerprint FROM changes WHERE id=$id", transaction, ("$id", id)) is string prior)
        {
            if (prior != hash) throw new ArgumentException("保存参数已改变，请重新提交。");
            return new();
        }
        switch (request.Operation)
        {
            case "author-save": SaveAuthor(request.Author, transaction); break;
            case "opinion-save": SaveOpinion(request.Opinion, transaction); break;
            case "stock-visibility-save": SaveStockVisibility(request.StockVisibility, transaction); break;
            case "collection-frequency-save": SaveCollectionFrequency(request.Frequency, transaction); break;
        }
        Execute("INSERT INTO changes VALUES($id,$hash)", transaction, ("$id", id), ("$hash", hash));
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return new();
    }

    // 后台动态已读取的公开用户资料可用于补名。再次读取当前记录，防止覆盖人工更名或已归档作者。
    internal bool CompleteNickname(string account, string nickname)
    {
        using var transaction=db.BeginTransaction();
        var body=Scalar("SELECT body FROM authors WHERE account=$a",transaction,("$a",account)) as string;
        if(body==null) return false;
        var current=WatchProtocol.Decode<Author>(body);
        if(!current.AwaitingNickname || current.Archived || current.Name!=account || !current.Active) return false;
        SaveAuthor(current with {Name=nickname,AwaitingNickname=false},transaction);
        transaction.Commit();
        return true;
    }

    private void SaveAuthor(Author? input, DbTransaction transaction)
    {
        if (input is null) throw new ArgumentException("请填写作者资料。");
        var account = WatchInput.AccountId(input.Account);
        var existing = Scalar("SELECT body FROM authors WHERE account=$account", transaction, ("$account", account)) as string;
        var old = existing is null ? null : WatchProtocol.Decode<Author>(existing);
        if (input.Revision != (old?.Revision ?? 0))
            throw new ArgumentException("此账号已存在或刚刚被修改，请刷新观察名单。");

        var name = WatchInput.Text(input.Name, 40, true);
        var note = WatchInput.Text(input.Note, 80);
        var group = WatchInput.Text(input.Group ?? old?.Group, WatchProtocol.AuthorGroupMaxLength);
        if (input.Priority is { } priority && !Enum.IsDefined(priority)) throw new ArgumentException("作者采集优先级无效。");
        var saved = new Author(account, name, note, input.Active && !input.Archived,
            input.Archived, input.Revision + 1) { Group = group.Length == 0 ? null : group, Priority = input.Priority ?? old?.Priority,
                AwaitingNickname = input.AwaitingNickname && name==account && (old==null || old.AwaitingNickname) };
        Execute("""
            INSERT INTO authors(account,body) VALUES($account,$body)
            ON CONFLICT(account) DO UPDATE SET body=excluded.body
            """, transaction, ("$account", account), ("$body", WatchProtocol.Encode(saved)));
        if (old is null) EnqueueBackfill(saved, transaction);
    }

    private void SaveOpinion(Opinion? input, DbTransaction transaction)
    {
        if (input is null) throw new ArgumentException("请填写观点资料。");
        WatchInput.CheckOpinion(input);
        var account = WatchInput.AccountId(input.Account);
        if (Scalar("SELECT 1 FROM authors WHERE account=$a", transaction, ("$a", account)) is null)
            throw new ArgumentException("请先在观察名单登记作者。");
        var id = input.Id.ToString("N");
        var previous = Scalar("SELECT body FROM opinions WHERE id=$id", transaction, ("$id", id)) as string;
        var old = previous is null ? null : WatchProtocol.Decode<Opinion>(previous);
        if (input.Revision != (old?.Revision ?? 0))
            throw new ArgumentException("此记录刚刚被修改，请刷新后再编辑。");

        var security = input.Security is null ? null : WatchInput.CheckSecurity(input.Security);
        var published = input.PublishedAt.ToOffset(TimeSpan.FromHours(8));
        var url = WatchInput.SourceLink(input.Url);
        if (input.Attribution == Attribution.Author && url.Length > 0 &&
            !url.StartsWith($"https://xueqiu.com/{account}/", StringComparison.Ordinal))
            throw new ArgumentException("原帖链接的作者 ID 与选定作者不同，请核对归属。");
        if (input.PostBodyRevision != 0 && ReadPostBodyInfo(
            new(Account: account, Url: url, Revision: input.PostBodyRevision), transaction) is null)
            throw new ArgumentException("当前原帖的正文版本不存在。");
        var content = WatchInput.Text(input.Content, 700, true);
        var evidence = WatchInput.Text(input.Evidence, 700);
        var saved = new Opinion(input.Id, account, security, published, input.Stance,
            input.Attribution, content, evidence, url, WatchInput.Text(input.Question, 180),
            WatchInput.Text(input.Finding, 180), input.Revision + 1, old?.RecordedAt ?? WatchProtocol.BeijingNow,
            input.PostBodyRevision);
        // 对未附原帖的笔记，后续编辑正文或摘录时继续使用首次录入的指纹。
        var source = old is { Url.Length: 0 } && url.Length == 0
            ? (string)Scalar("SELECT source FROM opinions WHERE id=$id", transaction, ("$id", id))!
            : SourceKey(saved);
        var market = security?.Market ?? "";
        var code = security?.Code ?? "";

        if (Scalar("""
            SELECT 1 FROM opinions WHERE account=$a AND market=$m AND code=$c AND source=$s AND id<>$id
            """, transaction, ("$a", account), ("$m", market), ("$c", code), ("$s", source), ("$id", id)) is not null)
            throw new ArgumentException("此发言已记录在该股票下，请打开现有记录编辑。");

        if (security is not null)
            Execute("""
                INSERT INTO securities VALUES($m,$c,$body)
                ON CONFLICT(market,code) DO UPDATE SET body=excluded.body
                """, transaction, ("$m", market), ("$c", code), ("$body", WatchProtocol.Encode(security)));
        Execute("""
            INSERT INTO opinions VALUES($id,$a,$m,$c,$published,$s,$body)
            ON CONFLICT(id) DO UPDATE SET account=excluded.account,market=excluded.market,code=excluded.code,
                posted=excluded.posted,source=excluded.source,body=excluded.body
            """, transaction,
            ("$id", id), ("$a", account), ("$m", market), ("$c", code), ("$published", published.ToUnixTimeSeconds()),
            ("$s", source), ("$body", WatchProtocol.Encode(saved)));
    }

    private static string SourceKey(Opinion record)
    {
        if (record.Url.Length != 0) return record.Url;
        var text = record.Evidence.Length == 0 ? record.Content : record.Evidence;
        var value = $"{record.PublishedAt.ToUnixTimeSeconds()}\n{text}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private object? Scalar(string sql, DbTransaction? transaction = null, params (string Name, object Value)[] parameters)
    {
        return db.ExecuteScalar(Relational.Statement(sql, parameters, transaction));
    }

    private void Execute(string sql, DbTransaction? transaction = null, params (string Name, object Value)[] parameters)
    {
        db.Execute(Relational.Statement(sql, parameters, transaction));
    }

    private DbCommand Command(string sql, DbTransaction? transaction, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
            command.Bind(name, value);
        return command;
    }

    public void Dispose()
    {
        if (cookieKey!=null) CryptographicOperations.ZeroMemory(cookieKey);
        db.Dispose();
    }
}
