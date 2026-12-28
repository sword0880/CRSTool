using System.Globalization;
using System.IO;
using CRS.Plugins.NationalTeamWatch.Application;
using Microsoft.Data.Sqlite;

namespace CRS.Plugins.NationalTeam.Jobs;

/// <summary>来源限速和退避存入普通SQLite，重启不能清除交易所拒绝状态。</summary>
public sealed class SourceRequestPolicy : ISourceRequestPolicy
{
    private readonly DbConnection db;
    private bool failed;
    public SourceRequestPolicy(string directory, Func<DbConnection>? native=null)
    {
        Directory.CreateDirectory(directory);
        if(native!=null && File.Exists(Path.Combine(directory,"source-policy.db")))
            throw new InvalidDataException("禁止对已有来源策略库启用隔离提供方。");
        db = native==null ? CRS.Plugins.NationalTeamWatch.Infrastructure.PublicResearchSqlite.Open(Path.Combine(directory,"source-policy.db"))
            : NativeSession.Connect(native,"sources");
        try
        {
            using (var version = db.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version";
                var schema=Convert.ToInt32(version.ExecuteScalar());
                if (schema is not (0 or 1)) throw new InvalidDataException("来源策略库版本不受支持。");
                if(schema==1)
                {
                    version.CommandText="SELECT count(*) FROM sqlite_master WHERE type='table' AND name='source_policy'";
                    if(Convert.ToInt32(version.ExecuteScalar())!=1)throw new InvalidDataException("已初始化的来源策略库缺少状态表。");
                }
            }
            using var command = db.CreateCommand();
            command.CommandText = """
                PRAGMA busy_timeout=5000;
                PRAGMA synchronous=FULL;
                CREATE TABLE IF NOT EXISTS source_policy(source TEXT PRIMARY KEY,next_utc TEXT NOT NULL,blocked_utc TEXT NOT NULL,failures INTEGER NOT NULL);
                PRAGMA user_version=1;
                """;
            command.ExecuteNonQuery();
            foreach(var host in new[]{"www.sse.com.cn","www.szse.cn","www.chinacnd.com","v.icbc.com.cn","www.abchina.com","gnstaticcdn.gongniukaiguan.net","www.efunds.com.cn","www.cnindex.com.cn","datacenter-web.eastmoney.com","static.cninfo.com.cn"})_=Read(host);
        }
        catch { db.Dispose(); throw; }
    }

    // 上交所多个公开域名共用额度，避免切换域名绕过拒绝；深交所使用独立额度。
    private static string Source(string host) => host switch
    {
        "www.sse.com.cn" or "query.sse.com.cn" or "etf.sse.com.cn" or "static.sse.com.cn" => "SSE",
        "www.szse.cn" or "disc.static.szse.cn" => "SZSE",
        "www.chinacnd.com" => "ISSUER-600153",
        // 工行发行人原文有独立预算；不能重置或借用SSE冷却，精确路径由网关白名单另行约束。
        "v.icbc.com.cn" => "ISSUER-601398",
        // 仅精确白名单原件使用此发行人预算；不把未知域名或ZIP当作允许的报告。
        "www.abchina.com" => "ISSUER-601288",
        // 同一发行人的网站/CDN沿同一持久来源身份；重启或更换域名不能清除既有失败和冷却。
        "www.gongniu.cn" or "gnstaticcdn.gongniukaiguan.net" => "ISSUER-603195",
        "www.efunds.com.cn" or "cdn.efunds.com.cn" => "EFUNDS",
        // 国证独立持久预算，不借用深交所额度；限定请求路径仍由网关负责。
        // 官网与其行情域名共用CNINDEX预算和冷却，不能借行情子域名绕过网站拒绝。
        "www.cnindex.com.cn" or "hq.cnindex.com.cn" => "CNINDEX",
        // 第三方南向历史成交使用独立预算；路径和字段仍由固定数据合同限制。
        "datacenter-web.eastmoney.com" => "EASTMONEY-SOUTHBOUND",
        // 披露平台页面与原文共用持久预算；允许文件仍由精确原件目录限制。
        "www.cninfo.com.cn" or "static.cninfo.com.cn" => "CNINFO",
        _ => throw new ArgumentException("不支持的来源。")
    };

    private T Guard<T>(Func<T> action)
    {
        if(failed)throw new InvalidDataException("插件来源策略存储已故障，须重启核验后恢复。");
        try{return action();}
        catch(DbException error){failed=true;throw new IOException("插件来源策略持久化失败。",error);}
        catch(Exception error) when(error is IOException or InvalidDataException or FormatException or UnauthorizedAccessException)
        {failed=true;throw;}
    }
    public (DateTimeOffset Next, DateTimeOffset Blocked, int Failures) Read(string host)=>Guard(()=>ReadCore(host));
    private (DateTimeOffset Next,DateTimeOffset Blocked,int Failures) ReadCore(string host)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT next_utc,blocked_utc,failures,typeof(failures) FROM source_policy WHERE source=$s";
        command.Bind("$s", Source(host));
        using var reader = command.ExecuteReader();
        if(!reader.Read())return (DateTimeOffset.MinValue,DateTimeOffset.MinValue,0);
        if(reader.GetString(3)!="integer")throw new InvalidDataException("插件来源失败计数类型损坏。");
        var failures=reader.GetInt64(2);
        if(failures is <0 or >16)throw new InvalidDataException("插件来源失败计数损坏。");
        return (DateTimeOffset.ParseExact(reader.GetString(0),"O",CultureInfo.InvariantCulture),DateTimeOffset.ParseExact(reader.GetString(1),"O",CultureInfo.InvariantCulture),(int)failures);
    }

    /// <summary>先持久登记请求间隔，再发起网络请求；写失败时不访问官网。</summary>
    public void Reserve(string host, DateTimeOffset now)
    {
        var state = Read(host);
        Save(host, now.AddSeconds(3), state.Blocked, state.Failures);
    }

    public void Success(string host) => Save(host, Read(host).Next, DateTimeOffset.MinValue, 0);

    /// <summary>拒绝至少冷却六小时；临时故障指数退避，服务器Retry-After可以延长等待。</summary>
    public void Failure(string host, DateTimeOffset now, int status, DateTimeOffset? retryAfter = null)
    {
        var state = Read(host);
        var failures = Math.Min(state.Failures + 1, 16);
        var seconds = status is 403 or 429 or 446 ? 21600 : Math.Min(21600, 300 * Math.Pow(2, Math.Min(failures - 1, 7)));
        var until = now.AddSeconds(seconds * (1 + Random.Shared.NextDouble() * .2));
        if (retryAfter > until) until = retryAfter.Value;
        if (state.Blocked > until) until = state.Blocked;
        Save(host, state.Next, until, failures);
    }

    private void Save(string host,DateTimeOffset next,DateTimeOffset blocked,int failures)
    {
        Guard(()=>{SaveCore(host,next,blocked,failures);return 0;});
    }
    private void SaveCore(string host, DateTimeOffset next, DateTimeOffset blocked, int failures)
    {
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO source_policy VALUES($s,$n,$b,$f) ON CONFLICT(source) DO UPDATE SET next_utc=$n,blocked_utc=$b,failures=$f";
        command.Bind("$s", Source(host));
        command.Bind("$n", next.ToString("O"));
        command.Bind("$b", blocked.ToString("O"));
        command.Bind("$f", failures);
        command.ExecuteNonQuery();
    }

    public void Dispose() => db.Dispose();
}
