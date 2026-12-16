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

    internal string? ReadLoginCookie() => Scalar("SELECT cookie FROM login_session WHERE id=1") as string;

    private WatchLoginStatus ReadLoginStatus() => ReadLoginStatus(WatchProtocol.BeijingNow);

    private WatchLoginStatus ReadLoginStatus(DateTimeOffset now)
    {
        var saved = Scalar("SELECT updated FROM login_session WHERE id=1") as long?;
        var updated = saved is { } timestamp ? BeijingTime(timestamp) : (DateTimeOffset?)null;
        if (ApiPause(now) is { } pause) return new(updated, pause.Until) { HttpStatus = pause.Status };

        var status = Scalar("""
            SELECT http_status FROM api_login_status
            WHERE observed>=$updated AND http_status>=400 ORDER BY observed DESC,endpoint LIMIT 1
            """, null, ("$updated", saved ?? 0L));
        return new(updated, null) { HttpStatus = status is long code ? (int)code : null };
    }

    private void RecordLoginHttpStatus(XueqiuEndpoint endpoint, DateTimeOffset observed, int? status, SqliteTransaction transaction)
    {
        if (status is not { } code) return;
        Execute("""
            INSERT INTO api_login_status(endpoint,observed,http_status) VALUES($endpoint,$observed,$status)
            ON CONFLICT(endpoint) DO UPDATE SET observed=excluded.observed,http_status=excluded.http_status
            """, transaction, ("$endpoint", (int)endpoint), ("$observed", observed.ToUnixTimeSeconds()), ("$status", code));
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
        if (Convert.ToInt32(Scalar("SELECT changes()", transaction)) > 0)
            Execute("DELETE FROM api_login_status", transaction);
        transaction.Commit();
        return new() { Login = ReadLoginStatus() };
    }
}
