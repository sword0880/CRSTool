using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Domain;
namespace CRS.Plugins.NationalTeamWatch.Infrastructure;

/// <summary>完整原件快照追加登记；读取重新核验原件并重建年度曲线，不混合不同采集批次。</summary>
internal sealed class SouthboundStore(MarketDatabaseSession session)
{
    private sealed record PageReference(string Url,string Hash,DateTimeOffset RetrievedAt);
    private sealed record Manifest(int FormatVersion,DateOnly From,DateOnly Through,IReadOnlyList<PageReference> Pages);
    public void InitializeSchema()=>session.Execute("""
        CREATE TABLE IF NOT EXISTS nt_southbound_net_capture(id TEXT PRIMARY KEY,from_date TEXT NOT NULL,through_date TEXT NOT NULL,registered_at TEXT NOT NULL,manifest TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS nt_southbound_net_command(request TEXT PRIMARY KEY,capture_id TEXT NOT NULL REFERENCES nt_southbound_net_capture(id));
        CREATE TABLE IF NOT EXISTS nt_southbound_net_rows(capture_id TEXT PRIMARY KEY REFERENCES nt_southbound_net_capture(id),payload TEXT NOT NULL,sha256 TEXT NOT NULL);
        """);
    public string? Receipt(Guid id)=>session.Scalar("SELECT capture_id FROM nt_southbound_net_command WHERE request=$id",("$id",id.ToString("N"))) as string;
    public string Save(SouthboundCapture capture,Guid? commandId)
    {
        if(commandId is {} request&&Receipt(request) is {} prior)return prior;
        var now=session.Clock.GetUtcNow();
        if(capture.From!=SouthboundAnnualComparison.SourceFrom||capture.Through>DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).DateTime)||capture.Pages.Any(x=>x.RetrievedAt>now||x.RetrievedAt<now.AddHours(-1)))throw new InvalidDataException("南向采集范围、时间或数据截止日期无效。");
        var rows=SouthboundHistorySource.ParseCapture(capture);
        var refs=capture.Pages.Select(x=>new PageReference(x.Url,session.RawEvidence.Save(x.Content,session.OperationCancellation),x.RetrievedAt)).ToArray();
        var manifest=JsonSerializer.Serialize(new Manifest(SouthboundAnnualComparison.Version,capture.From,capture.Through,refs));var id=Hash(manifest);
        session.BeforeWrite?.Invoke();using var tx=session.Connection.BeginTransaction();
        session.Execute("INSERT OR IGNORE INTO nt_southbound_net_capture VALUES($id,$from,$through,$now,$manifest)",("$id",id),("$from",capture.From.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),("$through",capture.Through.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),("$now",session.Now),("$manifest",manifest));
        if(session.RawEvidence.DiscardsPayloads)SaveRows(id,rows);
        if(commandId is {} command){session.Execute("INSERT INTO nt_southbound_net_command VALUES($request,$id)",("$request",command.ToString("N")),("$id",id));session.RecordCommand(commandId,"southbound-net-sync");}
        session.OperationCancellation.ThrowIfCancellationRequested();tx.Commit();return id;
    }
    public SouthboundAnnualReport Annual(int first,int last)
    {
        var today=DateOnly.FromDateTime(CRS.Timing.BeijingClock.Read(session.Clock).DateTime);SouthboundAnnualComparison.ValidateYears(first,last,today.Year);
        using var cmd=session.Command("""
            SELECT c.id,c.manifest,r.payload,r.sha256 FROM nt_southbound_net_capture c LEFT JOIN nt_southbound_net_rows r ON c.id=r.capture_id
            WHERE $discard=0 OR r.capture_id IS NOT NULL ORDER BY c.registered_at DESC,c.rowid DESC LIMIT 1
            """,("$discard",session.RawEvidence.DiscardsPayloads?1:0));using var reader=cmd.ExecuteReader();
        if(!reader.Read())return SouthboundAnnualComparison.Build(first,last,today,null,null,[]);
        var id=reader.GetString(0);var json=reader.GetString(1);
        if(Hash(json)!=id)throw new InvalidDataException("南向历史快照登记身份损坏。");
        var manifest=JsonSerializer.Deserialize<Manifest>(json)??throw new InvalidDataException("南向历史登记缺失。");
        if(manifest.FormatVersion!=SouthboundAnnualComparison.Version||manifest.From!=SouthboundAnnualComparison.SourceFrom||manifest.Through>today||manifest.Pages.Count is <1 or >5
            ||manifest.Pages.Any(x=>x.RetrievedAt>session.Clock.GetUtcNow()))throw new InvalidDataException("南向历史快照范围或时间无效。");
        var rows=session.RawEvidence.DiscardsPayloads?ReadRows(reader.GetString(2),reader.GetString(3)):ParseOriginals(manifest);
        return SouthboundAnnualComparison.Build(first,last,today,manifest.Pages.Max(x=>x.RetrievedAt),id,rows) with{Through=rows.Max(x=>x.Date)};
    }

    public void PreserveParsedRows()
    {
        var candidates=new List<(string Id,string Manifest)>();
        using(var command=session.Command("SELECT id,manifest FROM nt_southbound_net_capture WHERE id NOT IN (SELECT capture_id FROM nt_southbound_net_rows)"))
        using(var reader=command.ExecuteReader())
            while(reader.Read())candidates.Add((reader.GetString(0),reader.GetString(1)));
        using var transaction=session.Connection.BeginTransaction();
        foreach(var candidate in candidates)
        {
            session.OperationCancellation.ThrowIfCancellationRequested();
            if(Hash(candidate.Manifest)!=candidate.Id)continue;
            try
            {
                var manifest=JsonSerializer.Deserialize<Manifest>(candidate.Manifest);
                if(manifest is not null)SaveRows(candidate.Id,ParseOriginals(manifest));
            }
            catch(Exception error) when(error is IOException or InvalidDataException or JsonException){}
        }
        transaction.Commit();
    }

    private IReadOnlyList<SouthboundFlowObservation> ParseOriginals(Manifest manifest)
    {
        var capture=new SouthboundCapture(manifest.From,manifest.Through,manifest.Pages.Select(x=>new SouthboundCapturedPage(x.Url,session.RawEvidence.ReadVerified(x.Hash,session.OperationCancellation),x.RetrievedAt)).ToArray());
        return SouthboundHistorySource.ParseCapture(capture);
    }
    private void SaveRows(string id,IReadOnlyList<SouthboundFlowObservation> rows)
    {
        var payload=JsonSerializer.Serialize(rows);
        session.Execute("INSERT OR IGNORE INTO nt_southbound_net_rows VALUES($id,$rows,$hash)",("$id",id),("$rows",payload),("$hash",Hash(payload)));
    }
    private static IReadOnlyList<SouthboundFlowObservation> ReadRows(string payload,string hash)
        =>Hash(payload)==hash&&JsonSerializer.Deserialize<SouthboundFlowObservation[]>(payload) is {Length:>0} rows
            ?rows:throw new InvalidDataException("南向结构化记录完整性核对失败。");
    private static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
}
