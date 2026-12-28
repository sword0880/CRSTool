using CRS.Plugins.XueqiuWatch.Core;
using System.Security.Cryptography;
using System.Text;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class WatchStore
{
    private void InitializeLoginSession()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            CREATE TABLE login_session(id INTEGER PRIMARY KEY CHECK(id=1), cookie TEXT NOT NULL, updated INTEGER NOT NULL);
            PRAGMA user_version=20;
            """, transaction);
        transaction.Commit();
    }

    private void InitializeApiLoginStatusScope()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            ALTER TABLE api_login_status ADD COLUMN from_session INTEGER NOT NULL DEFAULT 0;
            PRAGMA user_version=26;
            """, transaction);
        transaction.Commit();
    }

    internal string? ReadLoginCookie() => ReadLoginCookie(null);
    private string? ReadLoginCookie(DbTransaction? tx)
    {
        var stored=Scalar("SELECT cookie FROM login_session WHERE id=1",tx) as string;
        if(stored==null || cookieKey==null)return stored;
        var bytes=Convert.FromBase64String(stored);
        if(bytes.Length<28)throw new InvalidDataException("登录会话密文不完整。");
        using var aes=new AesGcm(cookieKey,16);
        var plain=new byte[bytes.Length-28];
        try
        {
            aes.Decrypt(bytes.AsSpan(0,12),bytes.AsSpan(28),bytes.AsSpan(12,16),plain);
            return Encoding.UTF8.GetString(plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private string ProtectCookie(string value)
    {
        if(cookieKey==null)return value;
        using var aes=new AesGcm(cookieKey,16);
        var plain=Encoding.UTF8.GetBytes(value);
        try
        {
            var bytes=new byte[plain.Length+28];
            RandomNumberGenerator.Fill(bytes.AsSpan(0,12));
            aes.Encrypt(bytes.AsSpan(0,12),plain,bytes.AsSpan(28),bytes.AsSpan(12,16));
            return Convert.ToBase64String(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private WatchLoginStatus ReadLoginStatus() => ReadLoginStatus(WatchProtocol.BeijingNow);

    private WatchLoginStatus ReadLoginStatus(DateTimeOffset now)
    {
        var saved = Scalar("SELECT updated FROM login_session WHERE id=1") as long?;
        var updated = saved is { } timestamp ? BeijingTime(timestamp) : (DateTimeOffset?)null;
        var globalPause = ApiPause(now);
        return new(updated, globalPause?.Until)
        {
            HttpStatus = globalPause?.Status,
            TimelineHttpStatus = ReadEndpointHttpStatus(XueqiuEndpoint.Timeline, saved),
            TimelineRestrictedUntil = ReadLocalEndpointPause(XueqiuEndpoint.Timeline, now),
            OriginalHttpStatus = ReadEndpointHttpStatus(XueqiuEndpoint.Original, saved),
            OriginalRestrictedUntil = ReadLocalEndpointPause(XueqiuEndpoint.Original, now)
        };
    }

    private int? ReadEndpointHttpStatus(XueqiuEndpoint endpoint, long? saved)
    {
        var status = Scalar("""
            SELECT http_status FROM api_login_status
            WHERE endpoint=$endpoint AND observed>=$updated
            """, null, ("$endpoint", (int)endpoint), ("$updated", saved ?? 0L));
        return status is long code ? (int)code : null;
    }

    private DateTimeOffset? ReadLocalEndpointPause(XueqiuEndpoint endpoint, DateTimeOffset now)
    {
        var until = Scalar("""
            SELECT until FROM api_endpoint_pause
            WHERE endpoint=$endpoint AND until>$now
            """, null, ("$endpoint", (int)endpoint), ("$now", now.ToUnixTimeSeconds()));
        return until is long timestamp ? BeijingTime(timestamp) : null;
    }

    private void RecordLoginHttpStatus(XueqiuEndpoint endpoint, DateTimeOffset observed, int? status,
        DbTransaction transaction, bool fromSession = false)
    {
        if (status is not { } code) return;
        Execute("""
            INSERT INTO api_login_status(endpoint,observed,http_status,from_session)
            VALUES($endpoint,$observed,$status,$fromSession)
            ON CONFLICT(endpoint) DO UPDATE SET observed=excluded.observed,http_status=excluded.http_status,
                from_session=excluded.from_session
            """, transaction, ("$endpoint", (int)endpoint), ("$observed", observed.ToUnixTimeSeconds()),
            ("$status", code), ("$fromSession", fromSession ? 1 : 0));
    }

    private WatchReply SaveLogin(WatchRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var transaction = db.BeginTransaction();
        if (request.Operation == "login-clear")
            Execute("DELETE FROM login_session WHERE id=1", transaction);
        else
        {
            var cookie = XueqiuLoginCookie.Normalize(request.Login?.Cookie);
            if(cookieKey!=null && cookie==ReadLoginCookie(transaction))
            {
                transaction.Commit();
                return new() { Login = ReadLoginStatus() };
            }
            Execute("""
                INSERT INTO login_session(id,cookie,updated) VALUES(1,$cookie,$updated)
                ON CONFLICT(id) DO UPDATE SET cookie=excluded.cookie,updated=excluded.updated WHERE cookie<>excluded.cookie
                """, transaction, ("$cookie", ProtectCookie(cookie)), ("$updated", WatchProtocol.BeijingNow.ToUnixTimeSeconds()));
        }
        if (request.Operation == "login-save" &&
            Convert.ToInt32(Scalar("SELECT changes()", transaction)) > 0)
            Execute("DELETE FROM api_login_status", transaction);
        transaction.Commit();
        return new() { Login = ReadLoginStatus() };
    }
}
