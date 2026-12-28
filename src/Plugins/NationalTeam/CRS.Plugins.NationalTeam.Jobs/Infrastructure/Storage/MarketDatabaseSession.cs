using System.IO;
using Microsoft.Data.Sqlite;
using Dapper;
using CRS.Plugins.NationalTeamWatch.Domain;

namespace CRS.Plugins.NationalTeamWatch.Infrastructure;

/// <summary>独立拥有公开研究库连接、只读快照及取消作用域；不引用聚合仓储或业务页面。</summary>
internal sealed class MarketDatabaseSession : IMarketRepositorySession,IDisposable
{
    private readonly string path;
    private readonly SourceFetchStore fetches;
    private EvidenceIntegrityStore? integrity;
    private int disposed;
    private readonly MarketDatabaseSession evaluationOwner;
    private SqliteConnection? evaluationMonitor;
    internal object EvaluationOwner=>evaluationOwner;
    internal Action<string,(string,object?)[]>? RecordEvaluationMutation {get;set;}
    public DbConnection Connection {get;}
    public RawEvidenceStore RawEvidence {get;}
    public Action? BeforeWrite {get;}
    public TimeProvider Clock {get;}
    public CancellationToken OperationCancellation {get;private set;}
    public bool IsReadSnapshot {get;private set;}
    public DateTimeOffset? ReadSnapshotCutoff {get;private set;}
    public string Now=>CRS.Timing.BeijingClock.Read(Clock).ToString("O");
    private readonly Func<DbConnection>? native;
    private MarketDatabaseSession(string path,RawEvidenceStore raw,Action? beforeWrite,TimeProvider clock,bool readOnly,MarketDatabaseSession? evaluationOwner=null,Func<DbConnection>? native=null)
    {
        this.evaluationOwner=evaluationOwner??this;
        this.path=path;RawEvidence=raw;Clock=clock;
        BeforeWrite=readOnly?()=>throw new InvalidOperationException("只读查询不允许写入。"):beforeWrite;
        this.native=native;
        if(native!=null && File.Exists(path)) throw new InvalidDataException("禁止对已有市场库启用隔离提供方。");
        Connection=native==null ? PublicResearchSqlite.Open(path,readOnly) : NativeSession.Connect(native,"national",readOnly:readOnly);
        fetches=new(this);
        try{Execute(readOnly?"PRAGMA query_only=ON; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;"
            :"PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;");}
        catch{Connection.Dispose();throw;}
    }
    public static MarketDatabaseSession OpenWriter(string directory,RawEvidenceStore raw,Action? beforeWrite,TimeProvider clock,Func<DbConnection>? native=null)
    {Directory.CreateDirectory(directory);return new(Path.Combine(directory,"market.db"),raw,beforeWrite,clock,false,native:native);}
    public MarketDatabaseSession OpenReader()
    {ThrowIfDisposed();return new(path,RawEvidence,null,Clock,true,evaluationOwner,native);}
    public void AttachIntegrity(EvidenceIntegrityStore value)
    {
        if(integrity is not null)throw new InvalidOperationException("完整性模块不可重复装配。");
        integrity=value??throw new ArgumentNullException(nameof(value));
    }
    public IReadOnlyDictionary<string,bool> ValidateEvidence(EtfKey? shareKey=null,bool includeCalendar=false,bool activityOnly=false,bool dashboardOnly=false,bool includeAttempts=false)
        =>(integrity??throw new InvalidOperationException("完整性模块尚未装配。")).Validate(shareKey,includeCalendar,activityOnly,dashboardOnly,includeAttempts);
    public DbCommand Command(string sql,params (string,object?)[] args)
    {
        ThrowIfDisposed();OperationCancellation.ThrowIfCancellationRequested();
        var command=Connection.CreateCommand();command.CommandText=sql;
        foreach(var (name,value) in args)command.Bind(name,value??DBNull.Value);
        return command;
    }
    public void Execute(string sql,params (string,object?)[] args)
    {
        ThrowIfDisposed(); OperationCancellation.ThrowIfCancellationRequested();
        Connection.Execute(Relational.Statement(sql,args,token:OperationCancellation));
        RecordEvaluationMutation?.Invoke(sql,args);
    }
    public object? Scalar(string sql,params (string,object?)[] args)
    {
        ThrowIfDisposed(); OperationCancellation.ThrowIfCancellationRequested();
        return Connection.ExecuteScalar(Relational.Statement(sql,args,token:OperationCancellation));
    }
    public bool Committed(Guid? id)=>id is {} value&&Convert.ToInt64(Scalar("SELECT count(*) FROM worker_business_command WHERE request=$r",("$r",value.ToString("N"))))>0;
    public void RecordCommand(Guid? id,string operation)
    {if(id is {} value)Execute("INSERT INTO worker_business_command VALUES($r,$o,$now)",("$r",value.ToString("N")),("$o",operation),("$now",Now));}
    public string RecordFetch(string hash,string sourceUrl,string? originalHash=null,string provider="ReviewedNormalizedManualImport",string parserVersion="normalized-csv-v1")
        =>fetches.RecordFetch(hash,sourceUrl,originalHash,provider,parserVersion);
    public string RecordStructuredMarketFetch(string hash,string sourceUrl,string originalHash,string provider,string parserVersion)
        =>fetches.RecordStructuredMarketFetch(hash,sourceUrl,originalHash,provider,parserVersion);
    public void MarkFetchFailed(string fetchId)=>fetches.MarkFailed(fetchId);
    public void CheckReadLimit(int count)
    {
        if(IsReadSnapshot&&count>10000)throw new InvalidDataException("查询依赖集合超过10000项，请缩小查询范围。");
        OperationCancellation.ThrowIfCancellationRequested();
    }
    public T ExecuteOperation<T>(Func<T> work,CancellationToken token)
    {
        ThrowIfDisposed();token.ThrowIfCancellationRequested();
        var previous=OperationCancellation;OperationCancellation=token;
        using var interrupt=token.Register(()=>
        {
            if(Connection is NativeSession pg) pg.Interrupt();
            else SQLitePCL.raw.sqlite3_interrupt(((SqliteConnection)Connection).Handle);
        });
        try{token.ThrowIfCancellationRequested();var result=work();token.ThrowIfCancellationRequested();return result;}
        catch(DbException error) when(token.IsCancellationRequested)
        {throw new OperationCanceledException("市场查询已取消。",error,token);}
        catch(DbException error){throw new IOException("插件市场仓储操作失败。",error);}
        finally{OperationCancellation=previous;}
    }
    public T ReadSnapshot<T>(Func<T> query,CancellationToken token)=>ExecuteOperation(()=>
    {
        var cutoff=Clock.GetUtcNow();using var transaction=Connection.BeginTransaction(deferred:true);IsReadSnapshot=true;ReadSnapshotCutoff=cutoff;
        try
        {
            _=Scalar("SELECT count(*) FROM plugin_schema_migration");
            var result=query();token.ThrowIfCancellationRequested();transaction.Commit();return result;
        }
        finally{IsReadSnapshot=false;ReadSnapshotCutoff=null;}
    },token);
    public void Snapshot(string target)
    {
        ThrowIfDisposed();
        if(Connection is not SqliteConnection local) throw new NotSupportedException("PostgreSQL 请使用独立数据库备份。");
        using var destination=PublicResearchSqlite.Open(target);
        local.BackupDatabase(destination);
        using var check=destination.CreateCommand();check.CommandText="PRAGMA integrity_check";
        if(check.ExecuteScalar() as string!="ok")throw new InvalidDataException("Snapshot integrity failure.");
    }
    private void ThrowIfDisposed()=>ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0,this);
    internal long EvaluationVersion()
    {
        ThrowIfDisposed();if(!ReferenceEquals(this,evaluationOwner))throw new InvalidOperationException("只有写会话能签发和核对评价版本。");
        if(Connection is NativeSession) return Convert.ToInt64(Scalar("SELECT revision FROM crs_meta WHERE id=1 FOR UPDATE"));
        evaluationMonitor??=PublicResearchSqlite.Open(path,true);
        using var command=evaluationMonitor.CreateCommand();command.CommandText="PRAGMA data_version";command.CommandTimeout=1;
        return Convert.ToInt64(command.ExecuteScalar());
    }
    internal MarketDatabaseSession CopyForEvaluation()
    {
        ThrowIfDisposed();OperationCancellation.ThrowIfCancellationRequested();
        // 只允许已经冻结的公开研究读事务；评价副本由当前连接独占。
        if(!IsReadSnapshot)throw new InvalidOperationException("评价副本必须来自独立只读快照。");
        var pages=Convert.ToInt64(Scalar("PRAGMA page_count"));var pageBytes=Convert.ToInt64(Scalar("PRAGMA page_size"));
        const long memoryLimit=256L*1024*1024, snapshotLimit=1024L*1024*1024;
        if(pages>snapshotLimit/pageBytes)throw new InvalidDataException("评价数据库快照超过1GiB，请先调整研究资料范围。");
        // SQLite 的空文件名创建连接关闭后自动清理的临时数据库，让大库使用有界的页缓存。
        var useTemporaryFile=pages>memoryLimit/pageBytes;
        var copy=new MarketDatabaseSession(useTemporaryFile?"":":memory:",RawEvidence,null,Clock,false,evaluationOwner,native);
        try
        {
            if(Connection is NativeSession source)
            {
                ((NativeSession)copy.Connection).CopySnapshot(source);
                return copy;
            }
            if(useTemporaryFile)copy.Execute("PRAGMA temp_store=FILE; PRAGMA cache_size=-16384;");
            ((SqliteConnection)Connection).BackupDatabase((SqliteConnection)copy.Connection);
            // 副本结构校验由连接所有者完成，聚合仓储不再直接查询SQLite元数据。
            if(Convert.ToInt64(copy.Scalar("SELECT count(*) FROM sqlite_master WHERE type='trigger'"))!=0)
                throw new InvalidDataException("评价副本包含未声明的触发器，拒绝准备不可复核的提交结果。");
            OperationCancellation.ThrowIfCancellationRequested();return copy;
        }
        catch{copy.Dispose();throw;}
    }
    public void Dispose(){if(Interlocked.Exchange(ref disposed,1)==0){evaluationMonitor?.Dispose();Connection.Dispose();}}
}
