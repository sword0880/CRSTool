using CRS.Plugins.NationalTeamWatch.Application;

namespace CRS.Plugins.NationalTeamWatch.Infrastructure;

internal sealed class DailyMarketEvidence(IMarketRepositorySession session,Action markAlertPending)
{
    internal static bool Enabled(IMarketRepositorySession session)=>session.Scalar("SELECT 1 FROM daily_market_storage WHERE id=1") is not null;
    internal static bool IsSupported(string provider,string parser)=>(provider,parser) is
        ("OfficialSseEtfJson","sse-etf-json-v1") or ("OfficialSzseEtfJson","szse-etf-json-v1") or ("OfficialMarketActivity","market-activity-v1");

    public MarketPayloadCleanup Compact(bool enable)
    {
        var alreadyEnabled=Enabled(session);
        if(!enable&&!alreadyEnabled)return new(0,0,0,0);
        var token=session.OperationCancellation;
        var sources=new List<(string Id,string Hash,string Original)>();
        using(var command=session.Command("""
            SELECT f.fetch_id,f.sha256,f.original_sha256,f.provider,f.parser_version FROM source_fetch f
            WHERE f.provider IN ('OfficialSseEtfJson','OfficialSzseEtfJson','OfficialMarketActivity')
            AND NOT EXISTS(SELECT 1 FROM structured_market_fetch s WHERE s.fetch_id=f.fetch_id)
            AND NOT EXISTS(SELECT 1 FROM quality_issue q WHERE q.evidence_id=f.fetch_id AND q.rule_id='Q15' AND q.status='Open')
            AND NOT EXISTS(SELECT 1 FROM exchange_calendar_day c WHERE c.fetch_id=f.fetch_id)
            AND NOT EXISTS(SELECT 1 FROM trading_day c WHERE c.fetch_id=f.fetch_id)
            """))
        using(var reader=command.ExecuteReader())while(reader.Read())
            if(IsSupported(reader.GetString(3),reader.GetString(4)))sources.Add((reader.GetString(0),reader.GetString(1),reader.GetString(2)));
        var checkedHashes=session.RawEvidence.VerifyMany(sources.SelectMany(x=>new[]{x.Hash,x.Original}),token);
        var verified=sources.Where(x=>checkedHashes[x.Hash]&&checkedHashes[x.Original]).ToArray();
        session.BeforeWrite?.Invoke();
        using(var transaction=session.Connection.BeginTransaction())
        {
            session.Execute("INSERT OR IGNORE INTO daily_market_storage VALUES(1,$now)",("$now",session.Now));
            foreach(var item in verified)
            {
                token.ThrowIfCancellationRequested();
                session.Execute("INSERT INTO structured_market_fetch VALUES($id,$at)",("$id",item.Id),("$at",session.Now));
                session.Execute("INSERT OR IGNORE INTO retired_market_payload VALUES($hash),($original)",("$hash",item.Hash),("$original",item.Original));
            }
            if(!alreadyEnabled||verified.Length>0)markAlertPending();
            transaction.Commit();
        }

        var removable=new List<string>();
        // 文件可由不同功能共享。排除仍需要文件的来源，以及不经 source_fetch 登记的原件引用。
        using(var command=session.Command("""
            SELECT r.hash FROM retired_market_payload r
            EXCEPT SELECT upper(hash) FROM worker_retained_raw_hash_v1
            """))
        using(var reader=command.ExecuteReader())while(reader.Read())removable.Add(reader.GetString(0));
        var removed=0;var deferred=0;long bytes=0;
        foreach(var hash in removable)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if(session.RawEvidence.DeleteVerifiedPayload(hash,token) is {} length){bytes+=length;removed++;}
                session.Execute("DELETE FROM retired_market_payload WHERE hash=$hash",("$hash",hash));
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException){deferred++;}
        }
        return new(verified.Length,removed,bytes,deferred);
    }
}

public sealed partial class MarketRepository:IStructuredMarketStorage
{
    bool IStructuredMarketStorage.StructuredMarketStorageEnabled=>DailyMarketEvidence.Enabled(database);
    string IStructuredMarketStorage.RecordStructuredMarketFetch(string hash,string sourceUrl,string originalHash,string provider,string parserVersion)
        =>database.RecordStructuredMarketFetch(hash,sourceUrl,originalHash,provider,parserVersion);
    MarketPayloadCleanup IStructuredMarketStorage.CompactDailyMarketEvidence(bool enable)=>new DailyMarketEvidence(database,alertStore.MarkAlertPending).Compact(enable);
    (int Files,long Bytes) IStructuredMarketStorage.DiscardOriginals(bool activate)
    {
        if(activate&&!raw.DiscardsPayloads)
        {
            beforeWrite?.Invoke();
            stores.Southbound.PreserveParsedRows();
            database.Execute("INSERT OR IGNORE INTO daily_market_storage VALUES(1,$now)",("$now",Now));
            alertStore.MarkAlertPending();
            raw.DisableRetention();
        }
        return raw.RemoveRetainedFiles(operationCancellation);
    }
}
