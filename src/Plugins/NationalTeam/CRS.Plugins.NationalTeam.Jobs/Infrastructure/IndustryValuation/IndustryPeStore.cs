using System.Globalization;
using CRS.Common.Integrity;
using System.Text.Json;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Domain;
namespace CRS.Plugins.NationalTeamWatch.Infrastructure;

internal sealed class IndustryPeStore
{
    private readonly IMarketRepositorySession _session;
    public IndustryPeStore(IMarketRepositorySession session)=>_session=session;
    private static string IndustryTime(DateTimeOffset value)=>value.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture);
    public void InitializeSchema()
    {
        var version=_session.Scalar("SELECT version FROM feature_schema_migration WHERE feature='industry-pe'");
        if(version is not null&&Convert.ToInt32(version)!=1)throw new InvalidDataException("行业PE存储版本不受支持。");
        // 已声明初始化的表缺失属于数据损坏，不能CREATE IF NOT EXISTS后冒充从未采集的空库。
        var existingTables=Convert.ToInt32(_session.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN('nt_industry_capture','nt_industry_revision','nt_industry_event','nt_industry_command')"));
        if(version is not null&&existingTables!=4||version is null&&existingTables!=0)throw new InvalidDataException("行业PE存储表与迁移记录不一致，拒绝重建为空库。");
        _session.BeforeWrite?.Invoke();using var transaction=_session.Connection.BeginTransaction();
        _session.Execute("""
            CREATE TABLE IF NOT EXISTS nt_industry_capture(id TEXT PRIMARY KEY,fetch_id TEXT NOT NULL REFERENCES source_fetch(fetch_id),trade_date TEXT NOT NULL,registered_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS nt_industry_revision(id TEXT PRIMARY KEY,trade_date TEXT NOT NULL,sector TEXT NOT NULL,values_json TEXT NOT NULL,revision_no INTEGER NOT NULL,first_seen TEXT NOT NULL,capture_id TEXT NOT NULL REFERENCES nt_industry_capture(id),UNIQUE(trade_date,sector,revision_no));
            CREATE TABLE IF NOT EXISTS nt_industry_event(sequence INTEGER PRIMARY KEY AUTOINCREMENT,revision_id TEXT NOT NULL REFERENCES nt_industry_revision(id),state TEXT NOT NULL CHECK(state IN('Accepted','NeedsReview','Rejected','Superseded')),recorded_at TEXT NOT NULL,reviewer TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_nt_industry_date ON nt_industry_revision(trade_date,sector);
            CREATE INDEX IF NOT EXISTS ix_nt_industry_event ON nt_industry_event(revision_id,recorded_at,sequence);
            CREATE TABLE IF NOT EXISTS nt_industry_command(id TEXT PRIMARY KEY,operation TEXT NOT NULL,payload_hash TEXT NOT NULL,result_json TEXT NOT NULL,completed_at TEXT NOT NULL);
            """);
        _session.Execute("INSERT OR IGNORE INTO feature_schema_migration VALUES('industry-pe',1,$at)",("$at",IndustryTime(_session.Clock.GetUtcNow())));transaction.Commit();
    }
    /// <summary>重试先核对双回执；半份回执或操作冲突不能重新联网后覆盖原命令。</summary>
    public IndustryPeImportOutcome? IndustryPeReceipt(Guid commandId)
    {
        var value=IndustryReplay(commandId,"industry-pe-import",null);
        return value is null?null:JsonSerializer.Deserialize<IndustryPeImportOutcome>(value)??throw new InvalidDataException("行业PE回执损坏。");
    }
    public IndustryPeImportOutcome ImportIndustryPe(CapturedIndustryPeDocument document,Guid? commandId=null)
    {
        _session.OperationCancellation.ThrowIfCancellationRequested();document=document with{Content=document.Content.ToArray()};
        var values=OfficialIndustryPeSource.Parse(document,_session.Clock.GetUtcNow());
        var payload=ExitAlertEvaluator.Hash(document.Url+"|"+document.Sha256+"|"+IndustryTime(document.RetrievedAt));
        if(IndustryReplay(commandId,"industry-pe-import",payload) is {} replay)return JsonSerializer.Deserialize<IndustryPeImportOutcome>(replay)??throw new InvalidDataException("行业PE回执损坏。");
        _session.BeforeWrite?.Invoke();using var transaction=_session.Connection.BeginTransaction();var now=IndustryWriteAt();
        // 原件可先落地而事务失败，最多留下未引用原件；取消或SQL失败不能留下半天的行业事实。
        var hash=_session.RawEvidence.Save(document.Content);var capture=ExitAlertEvaluator.Hash(payload);var fetch=Guid.NewGuid().ToString("N");
        var existing=IndustryPeRevisions(document.Date,document.Date,now);
        if(existing.Any(x=>x.QualityBlocked))
        {
            if(commandId is null)throw new InvalidDataException("行业原件复核需要持久命令身份。");
            ReverifyBlockedDay(document,values,existing,now);
            var restored=new IndustryPeImportOutcome(existing[0].CaptureId,0,values.Count,0,now);
            // 旧来源地址和首见时间不变，在本次命令中单独留存复核来源、获取时间与实际摘要。
            var receipt=new{restored.CaptureId,restored.Added,restored.Duplicates,restored.Pending,restored.RegisteredAt,
                Reverification=new{document.Url,document.RetrievedAt,document.Sha256}};
            RecordIndustryCommand(commandId,"industry-pe-import",payload,JsonSerializer.Serialize(receipt),now);
            _session.OperationCancellation.ThrowIfCancellationRequested();transaction.Commit();return restored;
        }
        if(existing.Any(x=>(x.State is "Accepted" or "NeedsReview")&&!x.EvidenceHealthy))throw new InvalidDataException("已有行业PE原件不健康，不能用重复导入掩盖。");
        if(_session.Scalar("SELECT registered_at FROM nt_industry_capture WHERE id=$id",("$id",capture)) is string registered)
        {
            var duplicate=new IndustryPeImportOutcome(capture,0,values.Count,existing.Count(x=>x.State=="NeedsReview"),DateTimeOffset.Parse(registered,CultureInfo.InvariantCulture));
            RecordIndustryCommand(commandId,"industry-pe-import",payload,JsonSerializer.Serialize(duplicate),now);_session.OperationCancellation.ThrowIfCancellationRequested();transaction.Commit();return duplicate;
        }
        _session.Execute("INSERT INTO source_fetch VALUES($id,'OfficialCnindexIndustryPe',$retrieved,NULL,$url,$hash,$hash,'Accepted',$parser)",("$id",fetch),("$retrieved",IndustryTime(document.RetrievedAt)),("$url",document.Url),("$hash",hash),("$parser",OfficialIndustryPeSource.ParserVersion));
        _session.Execute("INSERT INTO nt_industry_capture VALUES($id,$fetch,$date,$at)",("$id",capture),("$fetch",fetch),("$date",Day(document.Date)),("$at",IndustryTime(now)));
        var added=0;var duplicates=0;var pending=0;
        foreach(var value in values)
        {
            _session.OperationCancellation.ThrowIfCancellationRequested();var prior=existing.Where(x=>x.Values.Code==value.Code).ToArray();
            if(prior.Any(x=>x.Values==value)){duplicates++;continue;}
            var id=Guid.NewGuid().ToString("N");var state=prior.Length==0?"Accepted":"NeedsReview";
            _session.Execute("INSERT INTO nt_industry_revision VALUES($id,$date,$sector,$json,$revision,$at,$capture)",("$id",id),("$date",Day(document.Date)),("$sector",value.Code),("$json",JsonSerializer.Serialize(value)),("$revision",prior.Length==0?1:prior.Max(x=>x.Revision)+1),("$at",IndustryTime(now)),("$capture",capture));
            IndustryEvent(id,state,"official-parser:"+OfficialIndustryPeSource.ParserVersion,now);added++;if(state=="NeedsReview")pending++;
        }
        var outcome=new IndustryPeImportOutcome(capture,added,duplicates,pending,now);
        RecordIndustryCommand(commandId,"industry-pe-import",payload,JsonSerializer.Serialize(outcome),now);
        _session.OperationCancellation.ThrowIfCancellationRequested();transaction.Commit();return outcome;
    }
    // 关闭原件留存时，只允许用重新取得的同一份官网原件核验既有事实，禁止补写或替换历史数值。
    private void ReverifyBlockedDay(CapturedIndustryPeDocument document,IReadOnlyList<IndustryPeValues> values,
        IReadOnlyList<IndustryPeRevision> existing,DateTimeOffset now)
    {
        if(!_session.RawEvidence.DiscardsPayloads||existing.Count!=11||
            existing.Any(x=>!x.QualityBlocked||x.State!="Accepted"||x.Revision!=1)||
            existing.Select(x=>x.CaptureId).Distinct().Count()!=1||
            !existing.Select(x=>x.Values).OrderBy(x=>x.Code,StringComparer.Ordinal)
                .SequenceEqual(values.OrderBy(x=>x.Code,StringComparer.Ordinal)))
            throw new InvalidDataException("原行业修订不唯一或与官网复核值不符，保留原件质量问题。");

        // 地址、日期、解析版本、来源状态和登记摘要已由 IndustryPeRevisions 核对。
        // 只接受实际巡检登记的标准 Q15。重放旧内容、其他日期或不同字节均不能解除问题。
        var fetch=_session.Scalar("""
            SELECT c.fetch_id FROM nt_industry_capture c JOIN source_fetch f ON f.fetch_id=c.fetch_id
            JOIN quality_issue q ON q.id='raw-'||c.fetch_id AND q.evidence_id=c.fetch_id AND q.target_id=c.fetch_id
            WHERE c.id=$capture AND c.trade_date=$day AND f.sha256=$hash AND f.original_sha256=$hash
            AND q.rule_id='Q15' AND q.rule_version='1' AND q.status='Open' AND q.severity='Critical'
            AND (SELECT e.event FROM evidence_integrity_event e WHERE e.fetch_id=c.fetch_id
                 ORDER BY julianday(e.checked_at) DESC,e.rowid DESC LIMIT 1)='Damaged'
            AND julianday($retrieved)>=(SELECT max(julianday(e.checked_at)) FROM evidence_integrity_event e WHERE e.fetch_id=c.fetch_id)
            AND NOT EXISTS(SELECT 1 FROM quality_issue other WHERE other.evidence_id=c.fetch_id
                AND other.rule_id='Q15' AND other.status='Open' AND other.id<>q.id)
            """,("$capture",existing[0].CaptureId),("$day",Day(document.Date)),
            ("$hash",document.Sha256),("$retrieved",IndustryTime(document.RetrievedAt))) as string
            ??throw new InvalidDataException("未找到与官网原件完全一致的历史损坏登记。");
        _session.Execute("INSERT INTO evidence_integrity_event VALUES($event,$id,'RestoredOriginalHash',$at)",
            ("$event",Guid.NewGuid().ToString("N")),("$id",fetch),("$at",IndustryTime(now)));
        _session.Execute("UPDATE quality_issue SET status='Resolved',reviewer='CNINDEX-SHA256-reverified',decision_time=$at WHERE id=$issue AND status='Open'",
            ("$at",IndustryTime(now)),("$issue","raw-"+fetch));
    }

    public IReadOnlyList<IndustryPeRevision> IndustryPeRevisions(DateOnly from,DateOnly through,DateTimeOffset cutoff)
    {
        if(from>through||through.DayNumber-from.DayNumber>400||cutoff==default||cutoff>_session.Clock.GetUtcNow())throw new InvalidDataException("行业PE查询范围或知识时点无效。");
        var rows=new List<IndustryPeRevision>();
        using(var command=_session.Command("""
            SELECT r.id,r.trade_date,r.values_json,r.revision_no,e.state,r.first_seen,e.recorded_at,r.capture_id
            FROM nt_industry_revision r JOIN nt_industry_event e ON e.sequence=(SELECT max(sequence) FROM nt_industry_event x WHERE x.revision_id=r.id AND x.recorded_at<=$at)
            WHERE r.trade_date>=$from AND r.trade_date<=$through AND r.first_seen<=$at ORDER BY r.trade_date,r.sector,r.revision_no
            """,("$at",IndustryTime(cutoff)),("$from",Day(from)),("$through",Day(through))))
        using(var reader=command.ExecuteReader())while(reader.Read())
        {
            _session.CheckReadLimit(rows.Count+1);
            rows.Add(new(reader.GetString(0),DateOnly.ParseExact(reader.GetString(1),"yyyy-MM-dd",CultureInfo.InvariantCulture),JsonSerializer.Deserialize<IndustryPeValues>(reader.GetString(2))??throw new InvalidDataException("行业PE数值记录损坏。"),reader.GetInt32(3),reader.GetString(4),DateTimeOffset.Parse(reader.GetString(5),CultureInfo.InvariantCulture),DateTimeOffset.Parse(reader.GetString(6),CultureInfo.InvariantCulture),reader.GetString(7),false));
        }
        // 同一只读快照批量取得所需来源身份，并在本次操作内去重核验原件；不逐日启动并行任务，也不跨查询缓存健康结果。
        var wanted=rows.Select(x=>x.CaptureId).ToHashSet(StringComparer.Ordinal);
        var captures=new Dictionary<string,(string Hash,string Original,string Day,bool Valid,bool Blocked)>(StringComparer.Ordinal);
        using(var command=_session.Command("""
            SELECT c.id,f.sha256,f.original_sha256,f.source_url,c.trade_date,
            f.status='Accepted' AND f.provider='OfficialCnindexIndustryPe' AND f.parser_version=$parser AND f.retrieved_utc<=c.registered_at,
            EXISTS(SELECT 1 FROM quality_issue q WHERE q.evidence_id=f.fetch_id AND q.rule_id='Q15' AND (q.status='Open' OR (q.status='Resolved' AND q.reviewer='CNINDEX-SHA256-reverified' AND q.decision_time>$at)))
            FROM nt_industry_capture c JOIN source_fetch f ON f.fetch_id=c.fetch_id WHERE c.trade_date>=$from AND c.trade_date<=$through
            """,("$parser",OfficialIndustryPeSource.ParserVersion),("$at",IndustryTime(cutoff)),("$from",Day(from)),("$through",Day(through))))
        using(var reader=command.ExecuteReader())while(reader.Read())
        {
            _session.OperationCancellation.ThrowIfCancellationRequested();
            var id=reader.GetString(0);if(!wanted.Contains(id))continue;_session.CheckReadLimit(captures.Count+1);
            var expectedDay=DateOnly.ParseExact(reader.GetString(4),"yyyy-MM-dd",CultureInfo.InvariantCulture);
            captures.Add(id,(reader.GetString(1),reader.GetString(2),reader.GetString(4),reader.GetInt32(5)==1&&OfficialIndustryPeSource.Matches(reader.GetString(3),expectedDay),reader.GetInt32(6)==1));
        }
        // 禁用留存并非原件通过验证。仍检查官方来源、日期、解析版本、时间、质量问题与登记摘要。
        var structuredOnly=_session.RawEvidence.DiscardsPayloads;
        var health=structuredOnly?null:_session.RawEvidence.VerifyMany(captures.Values.SelectMany(x=>new[]{x.Hash,x.Original}),_session.OperationCancellation);
        return rows.Select(x=>
        {
            if(!captures.TryGetValue(x.CaptureId,out var evidence)||!evidence.Valid||evidence.Day!=Day(x.Date)||
                !ContentFingerprint.IsSha256Hex(evidence.Hash)||evidence.Hash!=evidence.Original)return x;
            // 已登记的严重问题不能随留存策略消失。仅结构化查询可将受阻日期作为缺口返回。
            if(evidence.Blocked)return x with{QualityBlocked=structuredOnly};
            return x with{EvidenceHealthy=!structuredOnly&&health![evidence.Hash],StructuredOnly=structuredOnly};
        }).ToArray();
    }
    /// <summary>同一事务内替换旧接受版本并追加新状态；知识截止前仍能读到当时版本，不能重写历史事件。</summary>
    public void ReviewIndustryPe(string revision,bool accept,string reviewer,Guid? commandId=null)
    {
        if(string.IsNullOrWhiteSpace(reviewer)||reviewer.Length>120||reviewer.Any(char.IsControl))throw new InvalidDataException("行业PE审核人无效。");
        var payload=ExitAlertEvaluator.Hash(JsonSerializer.Serialize(new{revision,accept,reviewer}));if(IndustryReplay(commandId,"industry-pe-review",payload) is not null)return;
        _session.BeforeWrite?.Invoke();using var transaction=_session.Connection.BeginTransaction();var now=IndustryWriteAt();
        using var identity=_session.Command("SELECT trade_date FROM nt_industry_revision WHERE id=$id",("$id",revision));var day=identity.ExecuteScalar() as string??throw new InvalidDataException("行业PE修订不存在。");
        var date=DateOnly.ParseExact(day,"yyyy-MM-dd",CultureInfo.InvariantCulture);var all=IndustryPeRevisions(date,date,now);var target=all.Single(x=>x.Id==revision);
        if(target.State!="NeedsReview"||!target.EvidenceHealthy)throw new InvalidDataException("行业PE目标不处于可审核状态或原件不健康。");
        if(accept)foreach(var prior in all.Where(x=>x.Values.Code==target.Values.Code&&x.State=="Accepted"))IndustryEvent(prior.Id,"Superseded",reviewer,now);
        IndustryEvent(target.Id,accept?"Accepted":"Rejected",reviewer,now);RecordIndustryCommand(commandId,"industry-pe-review",payload,"true",now);
        _session.OperationCancellation.ThrowIfCancellationRequested();transaction.Commit();
    }
    private static string Day(DateOnly day)=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    private DateTimeOffset IndustryWriteAt()
    {
        var now=_session.Clock.GetUtcNow();var latest=_session.Scalar("SELECT max(at) FROM (SELECT max(registered_at) AS at FROM nt_industry_capture UNION ALL SELECT max(recorded_at) AS at FROM nt_industry_event UNION ALL SELECT max(completed_at) AS at FROM nt_industry_command UNION ALL SELECT applied_at AS at FROM feature_schema_migration WHERE feature='industry-pe')") as string;
        if(latest is not null&&now<DateTimeOffset.Parse(latest,CultureInfo.InvariantCulture))throw new InvalidDataException("系统时间倒退，停止行业PE写入以保护知识时间线。");return now;
    }
    private void IndustryEvent(string id,string state,string reviewer,DateTimeOffset at)=>_session.Execute("INSERT INTO nt_industry_event(revision_id,state,recorded_at,reviewer) VALUES($id,$state,$at,$who)",("$id",id),("$state",state),("$at",IndustryTime(at)),("$who",reviewer));
    private string? IndustryReplay(Guid? id,string operation,string? payload)
    {
        if(id is not {} value)return null;var prior=_session.Scalar("SELECT operation FROM worker_business_command WHERE request=$id",("$id",value.ToString("N"))) as string;
        using var command=_session.Command("SELECT operation,payload_hash,result_json FROM nt_industry_command WHERE id=$id",("$id",value.ToString("N")));using var reader=command.ExecuteReader();
        if(!reader.Read())return prior is null?null:throw new InvalidDataException("行业PE命令双回执缺损。");
        if(prior!=operation||reader.GetString(0)!=operation||payload is not null&&reader.GetString(1)!=payload)throw new InvalidDataException("行业PE命令不能更换操作或负载。");return reader.GetString(2);
    }
    private void RecordIndustryCommand(Guid? id,string operation,string payload,string result,DateTimeOffset at)
    {
        if(id is not {} value)return;_session.Execute("INSERT INTO nt_industry_command VALUES($id,$op,$payload,$json,$at)",("$id",value.ToString("N")),("$op",operation),("$payload",payload),("$json",result),("$at",IndustryTime(at)));_session.RecordCommand(id,operation);
    }
}
