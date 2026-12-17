using CRS.Plugins.XueqiuWatch.Core;
using Microsoft.Data.Sqlite;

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

    internal string? ReadLoginCookie() => Scalar("SELECT cookie FROM login_session WHERE id=1") as string;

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
        SqliteTransaction transaction, bool fromSession = false)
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
            Execute("""
                INSERT INTO login_session(id,cookie,updated) VALUES(1,$cookie,$updated)
                ON CONFLICT(id) DO UPDATE SET cookie=excluded.cookie,updated=excluded.updated WHERE cookie<>excluded.cookie
                """, transaction, ("$cookie", cookie), ("$updated", WatchProtocol.BeijingNow.ToUnixTimeSeconds()));
        }
        if (request.Operation == "login-save" &&
            Convert.ToInt32(Scalar("SELECT changes()", transaction)) > 0)
            Execute("DELETE FROM api_login_status", transaction);
        transaction.Commit();
        return new() { Login = ReadLoginStatus() };
    }
}
