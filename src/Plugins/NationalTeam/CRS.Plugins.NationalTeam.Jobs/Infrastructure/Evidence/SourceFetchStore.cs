using System.IO;
using CRS.Plugins.NationalTeamWatch.Domain;
namespace CRS.Plugins.NationalTeamWatch.Infrastructure;
internal sealed class SourceFetchStore(IMarketRepositorySession session)
{
    private Action? beforeWrite=>session.BeforeWrite;
    private RawEvidenceStore raw=>session.RawEvidence;
    private string Now=>session.Now;
    private void Execute(string sql,params (string,object?)[] args)=>session.Execute(sql,args);
    public string RecordFetch(string hash, string sourceUrl, string? originalHash = null,string provider="ReviewedNormalizedManualImport",string parserVersion="normalized-csv-v1")
        =>InsertFetch(hash,sourceUrl,originalHash??hash,provider,parserVersion,false);
    public string RecordStructuredMarketFetch(string hash,string sourceUrl,string originalHash,string provider,string parserVersion)
    {
        if(!DailyMarketEvidence.IsSupported(provider,parserVersion)||!DailyMarketEvidence.Enabled(session))
            throw new InvalidDataException("当前来源不允许仅保存结构化数据。");
        if(!CRS.Common.Integrity.ContentFingerprint.IsSha256Hex(hash)||!CRS.Common.Integrity.ContentFingerprint.IsSha256Hex(originalHash))
            throw new InvalidDataException("结构化采集的来源摘要无效。");
        return InsertFetch(hash,sourceUrl,originalHash,provider,parserVersion,true);
    }
    private string InsertFetch(string hash,string sourceUrl,string originalHash,string provider,string parserVersion,bool structured)
    {
        beforeWrite?.Invoke();
        if (!Uri.TryCreate(sourceUrl,UriKind.Absolute,out var uri) || uri.Scheme!="https" || uri.UserInfo.Length!=0 || !uri.IsDefaultPort
            || !(uri.Host=="sse.com.cn" || uri.Host.EndsWith(".sse.com.cn",StringComparison.Ordinal) || uri.Host=="szse.cn" || uri.Host.EndsWith(".szse.cn",StringComparison.Ordinal)
                ||provider=="ReviewedEquityDisclosurePdf"&&OfficialEquityDocuments.IsReviewedIssuer(uri)
                ||AutomaticSource(uri,provider,parserVersion)))
            throw new InvalidDataException("仅接受已登记的官方HTTPS来源；发行人原文须匹配固定证券、报告期及已核验哈希。");
        var withoutOriginal=structured||raw.DiscardsPayloads;
        if(withoutOriginal&&(!CRS.Common.Integrity.ContentFingerprint.IsSha256Hex(hash)||!CRS.Common.Integrity.ContentFingerprint.IsSha256Hex(originalHash)))
            throw new InvalidDataException("结构化采集的来源摘要无效。");
        if (!withoutOriginal&&!raw.Verify(hash)) throw new InvalidDataException("Evidence is missing or damaged.");
        if (!withoutOriginal&&!raw.Verify(originalHash)) throw new InvalidDataException("Original official file evidence is missing or damaged.");
        var id = Guid.NewGuid().ToString("N");
        // 自动响应与人工标准化来源分别登记，历史原件和解析器版本可以追溯。
        Execute("INSERT INTO source_fetch VALUES($id,$provider,$now,NULL,$url,$hash,$original,$status,$parser)",("$id",id),("$provider",provider),("$parser",parserVersion),("$now",Now),("$url",sourceUrl),("$hash",hash),("$original",originalHash),("$status",withoutOriginal?"Parsed":"RawSaved"));
        if(structured)Execute("INSERT INTO structured_market_fetch VALUES($id,$now)",("$id",id),("$now",Now));
        return id;
    }
    // 自动目录及PDF分别绑定唯一来源类型和解析器；不开放其它巨潮页面或附件。
    private static bool AutomaticSource(Uri uri,string provider,string parser)=>provider switch
    {
        "OfficialCninfoSecurityDirectory"=>uri==AutomaticEquitySource.SecuritiesUri&&parser=="cninfo-security-directory-v1",
        "OfficialCninfoAnnouncementIndex"=>uri==AutomaticEquitySource.ReportsUri&&parser=="cninfo-automatic-equity-v1",
        "OfficialCninfoEquityPdf"=>AutomaticEquitySource.IsPdf(uri)&&(parser==AutomaticEquityPdf.Version||parser==AutomaticEquityPdf.Version+"-extract"),
        _=>false
    };
    public void MarkFailed(string fetchId) {beforeWrite?.Invoke();Execute("UPDATE source_fetch SET status='ParseFailed' WHERE fetch_id=$id",("$id",fetchId));}
}
