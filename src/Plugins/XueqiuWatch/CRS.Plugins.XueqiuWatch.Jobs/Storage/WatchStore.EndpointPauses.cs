namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record XueqiuApiPause(DateTimeOffset Until, string Reason, bool IsGlobal);

internal sealed partial class WatchStore
{
    private void InitializeEndpointPauses()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            CREATE TABLE api_endpoint_pause(endpoint INTEGER PRIMARY KEY, until INTEGER NOT NULL, reason TEXT NOT NULL);
            PRAGMA user_version=21;
            """, transaction);
        transaction.Commit();
    }

    internal XueqiuApiPause? ReadEndpointPause(XueqiuEndpoint endpoint, DateTimeOffset now)
    {
        if (ApiPause(now) is { } global) return new(global.Until, $"HTTP {global.Status}", IsGlobal: true);
        using var command = Command("SELECT until,reason FROM api_endpoint_pause WHERE endpoint=$endpoint AND until>$now",
            null, ("$endpoint", (int)endpoint), ("$now", now.ToUnixTimeSeconds()));
        using var row = command.ExecuteReader();
        return row.Read() ? new(BeijingTime(row.GetInt64(0)), row.GetString(1), IsGlobal: false) : null;
    }

    internal void PauseEndpoint(XueqiuEndpoint endpoint, DateTimeOffset until, XueqiuApiFailure failure) =>
        Execute("""
            INSERT INTO api_endpoint_pause(endpoint,until,reason) VALUES($endpoint,$until,$reason)
            ON CONFLICT(endpoint) DO UPDATE SET until=excluded.until,reason=excluded.reason
            WHERE excluded.until>api_endpoint_pause.until
            """, null, ("$endpoint", (int)endpoint), ("$until", until.ToUnixTimeSeconds()), ("$reason", failure.Describe()));
}
