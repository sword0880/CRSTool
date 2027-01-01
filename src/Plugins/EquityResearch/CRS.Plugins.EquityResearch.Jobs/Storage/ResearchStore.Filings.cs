using System.Text.Json;

namespace CRS.Plugins.EquityResearch.Jobs.Storage;

internal sealed partial class ResearchStore
{
    // 单股允许从未筛选目录发起，整批严格限本批入选股。重试或中断保留上次完成的依据。
    public FilingQueue? QueueFilings(string run, string? code)
    {
        if (!RunExists(run)) return null;
        using var transaction = Begin();
        Execute("""
            INSERT INTO filing_review(run_id,code,state,queued)
            SELECT run_id,code,'等待核实',1 FROM screening_row
            WHERE run_id=$id AND (($code IS NULL AND eligible=1) OR code=$code)
            ON CONFLICT(run_id,code) DO UPDATE SET state='等待核实',queued=1 WHERE queued=0
            """,transaction,("$id",run),("$code",code));
        var count=Convert.ToInt32(Scalar("SELECT count(*) FROM filing_review WHERE run_id=$id AND queued=1 AND ($code IS NULL OR code=$code)",
            transaction,("$id",run),("$code",code)));
        transaction.Commit();
        return new(count);
    }

    public int PendingFilingCount() =>
        Convert.ToInt32(Scalar("SELECT count(*) FROM filing_review WHERE queued=1"));

    public (string Run, string Code)? NextFiling()
    {
        using var command=Command("SELECT run_id,code FROM filing_review WHERE queued=1 ORDER BY rowid LIMIT 1",null);
        using var reader=command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0),reader.GetString(1)) : null;
    }

    public void FilingState(string run,string code,string state,bool pending,FilingReview? value=null)
    {
        Execute("""
            UPDATE filing_review SET state=$s,queued=$q,review=coalesce($data,review) WHERE run_id=$r AND code=$c
            """,null,("$r",run),("$c",code),("$s",state),("$q",pending?1:0),
            ("$data",value is null ? null : JsonSerializer.Serialize(value,ScreeningProtocol.Json)));
    }

    public FilingReview? FilingResults(string run,string code)
    {
        using var command=Command("""
            SELECT f.state,f.review FROM screening_row r LEFT JOIN filing_review f USING(run_id,code)
            WHERE r.run_id=$id AND r.code=$code
            """,null,("$id",run),("$code",code));
        using var reader=command.ExecuteReader();
        if (!reader.Read()) return null;
        var state=reader.IsDBNull(0)?"未核实":reader.GetString(0);
        return reader.IsDBNull(1) ? new(run,code,state,null,[])
            : JsonSerializer.Deserialize<FilingReview>(reader.GetString(1),ScreeningProtocol.Json)! with { State=state };
    }
}
