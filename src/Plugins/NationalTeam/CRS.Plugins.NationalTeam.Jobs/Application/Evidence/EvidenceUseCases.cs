namespace CRS.Plugins.NationalTeamWatch.Application;

/// <summary>协调证据核验与质量状态提交；不在数据库写门槛内读取原件。</summary>
public sealed class EvidenceUseCases : MarketUseCaseScope
{
    private readonly IRawEvidenceStore raw;
    private readonly SemaphoreSlim integrityGate=new(1,1);
    internal EvidenceUseCases(MarketApplicationSession session,IRawEvidenceStore raw):base(session)=>this.raw=raw;
    internal Task<bool> StructuredMarketStorageEnabledAsync(CancellationToken token)
        =>ReadPortAsync((IMarketRepository repository)=>repository is IStructuredMarketStorage {StructuredMarketStorageEnabled:true},token);
    internal Task<MarketPayloadCleanup> CompactDailyMarketEvidenceAsync(bool enable,CancellationToken token)
        =>RunAsync((IStructuredMarketStorage repository)=>repository.CompactDailyMarketEvidence(enable),token);
    internal Task<(int Files,long Bytes)> DiscardOriginalsAsync(bool activate,CancellationToken token)
        =>RunAsync((IStructuredMarketStorage repository)=>repository.DiscardOriginals(activate),token);
    public async Task ReconcileEvidenceIntegrityAsync(CancellationToken token)
    {
        await integrityGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if(raw is not IRawEvidenceVerifier verifier)
            {await RunAsync((IEvidenceMaintenanceRepository r)=>{r.ReconcileEvidenceIntegrity();return true;},token);return;}
            var snapshot=await ReadPortAsync((IEvidenceIntegrityRepository r)=>r.CaptureIntegrityEvidence(),token);
            var verified=await Task.Run(()=>verifier.VerifyMany(snapshot.SelectMany(x=>new[]{x.Hash,x.OriginalHash}),token),token);
            await RunAsync((IEvidenceIntegrityRepository r)=>{r.ApplyIntegrityEvidence(snapshot,verified);return true;},token);
        }
        finally{integrityGate.Release();}
    }
}
