using CRS.Plugins.XueqiuWatch.Core;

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

    private WatchLoginStatus ReadLoginStatus() => new(
        Scalar("SELECT updated FROM login_session WHERE id=1") is long time ? BeijingTime(time) : null,
        AccessRestrictedUntil(WatchProtocol.BeijingNow));

    private DateTimeOffset? AccessRestrictedUntil(DateTimeOffset now) =>
        ApiPause(now) is { Status: 405, Until: var until } ? until : null;

    private WatchReply SaveLogin(WatchRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Operation == "login-clear")
            Execute("DELETE FROM login_session WHERE id=1", null);
        else
        {
            var cookie = XueqiuLoginCookie.Normalize(request.Login?.Cookie);
            Execute("""
                INSERT INTO login_session(id,cookie,updated) VALUES(1,$cookie,$updated)
                ON CONFLICT(id) DO UPDATE SET cookie=excluded.cookie,updated=excluded.updated WHERE cookie<>excluded.cookie
                """, null, ("$cookie", cookie), ("$updated", WatchProtocol.BeijingNow.ToUnixTimeSeconds()));
        }
        return new() { Login = ReadLoginStatus() };
    }
}
