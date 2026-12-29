using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class WatchStore
{
    // Optional additive settings table: older v26 readers ignore it, so rolling back the
    // plugin does not make the existing opinions database unreadable.
    private void InitializeCollectionFrequency() => Execute("""
        CREATE TABLE IF NOT EXISTS collection_frequency(id INTEGER PRIMARY KEY CHECK(id=1), body TEXT NOT NULL);
        """, null);

    internal CollectionFrequency ReadCollectionFrequency(DbTransaction? transaction = null)
    {
        var body = Scalar("SELECT body FROM collection_frequency WHERE id=1", transaction) as string;
        var settings = body is null ? CollectionFrequency.Default : WatchProtocol.Decode<CollectionFrequency>(body);
        settings.Validate();
        return settings;
    }

    private void SaveCollectionFrequency(CollectionFrequency? settings, DbTransaction transaction)
    {
        if (settings is null) throw new ArgumentException("缺少后台采集频率设置。");
        settings.Validate();
        var current = ReadCollectionFrequency(transaction);
        if (settings.Revision != current.Revision) throw new ArgumentException("采集频率已被修改，请重新打开设置后保存。");
        Execute("""
            INSERT INTO collection_frequency(id,body) VALUES(1,$body)
            ON CONFLICT(id) DO UPDATE SET body=excluded.body
            """, transaction, ("$body", WatchProtocol.Encode(settings with
            {
                Revision = checked(current.Revision + 1),
                // 旧版桌面不认识此字段，保存时缺省为 null；保留已有速率，避免被静默改回默认。
                TimelinePagesPerHour = settings.TimelinePagesPerHour ?? current.TimelinePagesPerHour
            })));
    }
}
