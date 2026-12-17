namespace CRS.Plugins.NationalTeamWatch.Application;

internal sealed record MarketPayloadCleanup(int Records,int DeletedFiles,long DeletedBytes,int DeferredFiles);

internal interface IStructuredMarketStorage
{
    bool StructuredMarketStorageEnabled { get; }
    string RecordStructuredMarketFetch(string hash,string sourceUrl,string originalHash,string provider,string parserVersion);
    MarketPayloadCleanup CompactDailyMarketEvidence(bool enable);
    (int Files,long Bytes) DiscardOriginals(bool activate);
}
