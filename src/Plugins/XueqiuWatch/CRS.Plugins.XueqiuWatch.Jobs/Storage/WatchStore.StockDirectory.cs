using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class WatchStore
{
    private sealed record DirectorySnapshot(Security[] Current, Security[] PreviousNames);
    private StockNameMatcher stockNames = StockNameMatcher.Empty;

    private void InitializeStockDirectory()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            CREATE TABLE IF NOT EXISTS stock_directory(id INTEGER PRIMARY KEY CHECK(id=1), stocks TEXT NOT NULL, observed INTEGER NOT NULL);
            PRAGMA user_version=19;
            """, transaction);
        transaction.Commit();
    }

    internal bool NameIndexReady => stockNames.IndexReady;

    private void LoadStockDirectory()
    {
        if (Scalar("SELECT stocks FROM stock_directory WHERE id=1") is string content)
        {
            var snapshot = WatchProtocol.Decode<DirectorySnapshot>(content);
            stockNames = new(snapshot.Current, snapshot.PreviousNames);
        }
    }

    internal bool HasStockDirectory(DateTimeOffset day) =>
        Scalar("SELECT observed FROM stock_directory WHERE id=1") is long observed && BeijingTime(observed).Date >= day.Date;

    internal int SaveStockDirectory(Security[] stocks, DateTimeOffset now, CancellationToken token)
    {
        using var transaction = db.BeginTransaction();
        var prior = Scalar("SELECT stocks FROM stock_directory WHERE id=1", transaction) as string;
        var previous = prior is null ? new DirectorySnapshot([], []) : WatchProtocol.Decode<DirectorySnapshot>(prior);
        var current = stocks.ToDictionary(stock => stock.Key, StringComparer.Ordinal);
        var previousNames = previous.PreviousNames.Concat(previous.Current)
            .Where(stock => current.TryGetValue(stock.Key, out var listed) && listed.Name != stock.Name)
            .DistinctBy(stock => (stock.Key, stock.Name))
            .OrderBy(stock => stock.Key, StringComparer.Ordinal).ThenBy(stock => stock.Name, StringComparer.Ordinal).ToArray();
        var content = WatchProtocol.Encode(new DirectorySnapshot(
            stocks.OrderBy(stock => stock.Key, StringComparer.Ordinal).ToArray(), previousNames));
        var count = 0;
        var matcher = stockNames;
        if (prior != content)
        {
            matcher = new(stocks, previousNames);
            Execute("DELETE FROM lead_stocks", transaction);
            using var command = Command(MentionSources, transaction);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                IndexStockMentions(rows, transaction, matcher);
                count++;
            }
        }
        Execute("""
            INSERT INTO stock_directory(id,stocks,observed) VALUES(1,$stocks,$observed)
            ON CONFLICT(id) DO UPDATE SET stocks=excluded.stocks,observed=excluded.observed
            """, transaction, ("$stocks", content), ("$observed", now.ToUnixTimeSeconds()));
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        stockNames = matcher;
        return count;
    }
}
