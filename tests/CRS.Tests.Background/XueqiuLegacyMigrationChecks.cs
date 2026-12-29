using System.Text.Json;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;
using Microsoft.Data.Sqlite;

internal static class XueqiuLegacyMigrationChecks
{
    public static Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CRS.XueqiuLegacyMigration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "opinions.db");
        var key = new byte[32];
        SQLitePCL.Batteries_V2.Init();

        using (var connection = Open(database, key))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE authors(account TEXT PRIMARY KEY, body TEXT NOT NULL);
                CREATE TABLE google_alerts(account TEXT PRIMARY KEY, body TEXT NOT NULL);
                CREATE TABLE google_alert_connection(id INTEGER PRIMARY KEY, account TEXT NOT NULL);
                CREATE TABLE rss_proxy(id INTEGER PRIMARY KEY, address TEXT NOT NULL);
                CREATE TABLE full_text_coverage(account TEXT PRIMARY KEY, state TEXT NOT NULL, added INTEGER NOT NULL);
                CREATE TABLE lead_coverage(account TEXT PRIMARY KEY, state TEXT NOT NULL, observed INTEGER NOT NULL);
                CREATE TABLE post_leads(account TEXT NOT NULL, url TEXT NOT NULL, timeline_published INTEGER,
                    PRIMARY KEY(account,url));
                CREATE TABLE author_timeline(account TEXT PRIMARY KEY REFERENCES authors(account), state TEXT NOT NULL,
                    observed INTEGER NOT NULL, matches INTEGER NOT NULL, pages INTEGER NOT NULL,
                    completed INTEGER, retry INTEGER, http_status INTEGER);
                CREATE TABLE original_page_checks(account TEXT NOT NULL, url TEXT NOT NULL, state TEXT NOT NULL,
                    checked INTEGER NOT NULL, retry INTEGER NOT NULL, published INTEGER, http_status INTEGER,
                    PRIMARY KEY(account,url));
                INSERT INTO authors(account,body) VALUES
                    ('1556808774',
                     '{"account":"1556808774","name":"旧作者","note":"保留备注","active":true,"archived":false,"revision":7,"feedUrl":"https://example.com/old.xml","fullTextFeedUrl":"https://example.com/full.xml","alertState":2,"googleAlertVerifiedAt":"2026-11-25T10:00:00+08:00"}'),
                    ('8790885129',
                     '{"account":"8790885129","name":"超级鹿鼎公","note":"","active":true,"archived":false,"revision":1}'),
                    ('1760673340',
                     '{"account":"1760673340","name":"HIS1963","note":"","active":true,"archived":false,"revision":1}');
                INSERT INTO author_timeline VALUES('1556808774','Partial',1764000000,160,8,1763900000,NULL,NULL);
                INSERT INTO original_page_checks VALUES('1556808774','https://xueqiu.com/1556808774/1',
                    'Unavailable',1764000000,1764003600,NULL,403);
                PRAGMA application_id=1481723735;
                PRAGMA user_version=17;
                """;
            command.ExecuteNonQuery();
        }

        using (new WatchStore(directory, key)) { }

        using (var connection = Open(database, key))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            Require(Convert.ToInt32(command.ExecuteScalar()) == 26, "旧版数据库升级到 v26");
            command.CommandText = """
                SELECT count(*) FROM author_timeline WHERE account='1556808774' AND state='Partial'
                    AND completed=1763900000 AND succeeded=1763900000 AND pages=8 AND continuation IS NULL
                """;
            Require(Convert.ToInt32(command.ExecuteScalar()) == 1, "旧版部分采集记录和已完成基准完整保留");
            command.CommandText = "SELECT count(*) FROM api_login_status WHERE endpoint=2 AND http_status=403 AND from_session=0";
            Require(Convert.ToInt32(command.ExecuteScalar()) == 1, "保留旧版最近 HTTP 错误且不推定来自共享会话");
            command.CommandText = """
                SELECT count(*) FROM sqlite_schema
                WHERE type='table' AND name IN
                    ('google_alerts','google_alert_connection','rss_proxy','full_text_coverage','lead_coverage')
                """;
            Require(Convert.ToInt32(command.ExecuteScalar()) == 0, "旧 Google / RSS 表已清理");
            command.CommandText = "SELECT body FROM authors WHERE account='1556808774'";
            var body = Convert.ToString(command.ExecuteScalar()) ?? throw new InvalidDataException("旧作者资料未保留。");
            var author = WatchProtocol.Decode<Author>(body);
            Require(author.Name == "旧作者" && author.Note == "保留备注" && author.Active && author.Revision == 7,
                "旧作者资料在移除 Feed 字段后完整保留");
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            Require(!root.TryGetProperty("feedUrl", out _) && !root.TryGetProperty("fullTextFeedUrl", out _) &&
                !root.TryGetProperty("alertState", out _) && !root.TryGetProperty("googleAlertVerifiedAt", out _),
                "旧作者 JSON 中的 Google / RSS 配置已清除");

            command.CommandText = "SELECT body FROM authors WHERE account='8790885129'";
            var oldSeedBody = Convert.ToString(command.ExecuteScalar()) ?? throw new InvalidDataException("旧默认作者资料未保留。");
            var oldSeed = WatchProtocol.Decode<Author>(oldSeedBody);
            Require(oldSeed is { Name: "超级鹿鼎公", Active: false, Archived: true, Revision: 2 },
                "升级时只归档未被用户修改的旧默认作者");

            command.CommandText = "SELECT body FROM authors WHERE account='1760673340'";
            var hisBody = Convert.ToString(command.ExecuteScalar()) ?? throw new InvalidDataException("HIS1963 默认作者未保留。");
            var his = WatchProtocol.Decode<Author>(hisBody);
            Require(his is { Name: "HIS1963", Active: true, Archived: false },
                "升级后 HIS1963 仍是唯一保留的默认观察作者");
        }

        var freshDirectory = Path.Combine(Path.GetTempPath(), "CRS.XueqiuDefaults", Guid.NewGuid().ToString("N"));
        using (var fresh = new WatchStore(freshDirectory, key))
        {
            var defaults = fresh.Access(new("authors"), WatchProtocol.Encode(new WatchRequest("authors")), CancellationToken.None).Authors!;
            Require(defaults is [{ Account: "1760673340", Name: "HIS1963", Active: true, Archived: false }] &&
                WatchProtocol.InitialAuthors.Count == 1,
                "全新数据库默认只初始化 HIS1963 一位作者");
        }

        Console.WriteLine("PASS 雪球观点追踪：v17 数据库升级到 v26，保留用户资料和采集状态，并仅初始化 HIS1963。");
        return Task.CompletedTask;
    }

    private static SqliteConnection Open(string path, byte[] key)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Password = Convert.ToHexString(key), Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void Require(bool success, string check)
    {
        if (!success) throw new InvalidOperationException($"雪球数据库迁移验证失败：{check}");
    }
}
