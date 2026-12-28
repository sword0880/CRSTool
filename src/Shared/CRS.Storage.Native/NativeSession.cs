global using System.Data.Common;
global using CRS.Storage.Native;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace CRS.Storage.Native;

/// <summary>共用 ADO.NET 会话。宿主注入驱动工厂，业务插件不携带或加载第二套驱动。</summary>
internal static class Relational
{
    internal static DbTransaction BeginTransaction(this DbConnection connection, bool deferred) =>
        connection is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred) :
        connection.BeginTransaction(deferred ? IsolationLevel.RepeatableRead : IsolationLevel.ReadCommitted);

    internal static void Bind(this DbCommand command, string name, object? value)
    {
        var p = command.CreateParameter();
        p.ParameterName = command is NativeCommand ? name.TrimStart('$','@') : name;
        p.Value = value ?? DBNull.Value;
        command.Parameters.Add(p);
    }

    internal static Stream OpenOriginal(DbConnection c, DbTransaction tx, long id)
    {
        if (c is SqliteConnection local) return new SqliteBlob(local,"performance_documents","raw",id,readOnly:true);
        using var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT raw FROM performance_documents WHERE rowid=@id AND length(raw) BETWEEN 1 AND 26214400";
        command.Bind("@id", id);
        return new MemoryStream(command.ExecuteScalar() as byte[] ?? throw new InvalidDataException("绩效原件不可用。"),false);
    }
}

/// <summary>隔离验收入口只接受本机专用的空测试数据库。标识绑定失败时不创建替代库。</summary>
internal sealed class NativeSession : DbConnection
{
    private readonly DbConnection inner;
    private readonly string area;
    private DbCommand? executing;
    internal int Affected { get; set; }
    internal void Interrupt() => Volatile.Read(ref executing)?.Cancel();
    internal void Track(DbCommand? command) => Volatile.Write(ref executing,command);
    private NativeSession(DbConnection inner,string area) { this.inner=inner; this.area=area; }

    internal static NativeSession Connect(Func<DbConnection> factory,string area,byte[]? key=null,bool readOnly=false)
    {
        if (area is not ("ledger" or "watch" or "national" or "sources")) throw new ArgumentException(nameof(area));
        var c=factory();
        try
        {
            if(c.GetType().FullName!="Npgsql.NpgsqlConnection" || c.State!=ConnectionState.Closed ||
               !c.Database.StartsWith("crs_isolated_",StringComparison.Ordinal) ||
               !Guid.TryParseExact(c.Database[13..],"N",out _))
                throw new InvalidOperationException("只允许新建的本机 PostgreSQL 隔离测试库。");
            var options=new DbConnectionStringBuilder { ConnectionString=c.ConnectionString };
            if (!options.TryGetValue("Host",out var host) || !Equals(host,"127.0.0.1"))
                throw new InvalidOperationException("禁止远程数据库。");
            c.Open();
            var schema="crs_"+area;
            var identity=key==null ? "public" : Convert.ToHexString(HMACSHA256.HashData(key,Encoding.UTF8.GetBytes("CRS.Native.v1/"+area)));
            using var tx=c.BeginTransaction();
            using var cmd=c.CreateCommand();
            cmd.Transaction=tx;
            object? Query(string sql) { cmd.CommandText=sql;return cmd.ExecuteScalar(); }
            if (Query("SELECT inet_server_addr()=inet '127.0.0.1' AND current_database() ~ '^crs_isolated_[0-9a-f]{32}$'") is not true)
                throw new InvalidOperationException("隔离实例身份不匹配。");
            Query("SET TIME ZONE 'UTC'; SET lock_timeout='4s'; SET statement_timeout='45s'; SET synchronous_commit=on");
            Query($"SELECT pg_advisory_xact_lock(hashtext('{schema}'))");
            var fresh = Query($"SELECT to_regnamespace('{schema}') IS NULL") is true;
            if(fresh)
            {
                if(readOnly) throw new InvalidDataException("只读会话不能建库。");
                Query($"CREATE SCHEMA {schema}");
            }
            Query($"SET search_path={schema},pg_catalog");
            if(fresh)
            {
                Query(PostgresDialect.Bootstrap);
                cmd.Bind("@binding",identity);
                Query("INSERT INTO crs_meta(id,format,binding) VALUES(1,1,@binding)");
                cmd.Parameters.Clear();
            }
            if(!Equals(Query("SELECT binding FROM crs_meta WHERE id=1 AND format=1"),identity))
                throw new InvalidDataException("数据库所属密钥或格式不一致。");
            if(readOnly) Query("SET default_transaction_read_only=on");
            tx.Commit();
            return new(c,area);
        }
        catch { c.Dispose();throw; }
    }

    internal string Translate(string sql)=>PostgresDialect.Translate(sql,area,Affected);
    internal void TrackChanges()
    {
        using var command=inner.CreateCommand();
        command.CommandText="""
            DO $$ DECLARE t record; BEGIN
            FOR t IN SELECT name FROM crs_catalog WHERE type='table' LOOP
                EXECUTE format('CREATE OR REPLACE TRIGGER crs_revision AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE
                    ON %I FOR EACH STATEMENT EXECUTE FUNCTION crs_changed()',t.name);
            END LOOP; END $$;
            """;
        command.ExecuteNonQuery();
    }

    // 评价副本用独立会话的临时表，导入已冻结的只读事务快照，不改写来源表。
    internal void CopySnapshot(NativeSession source)
    {
        using var export=source.inner.CreateCommand();
        export.CommandText="SELECT pg_export_snapshot()";
        var id=(string)export.ExecuteScalar()!;
        if(id.Any(c=>!char.IsAsciiHexDigit(c)&&c!='-'))throw new InvalidDataException("快照编号无效。");
        using var tx=inner.BeginTransaction(IsolationLevel.RepeatableRead);
        using var copy=inner.CreateCommand();
        copy.Transaction=tx;
        copy.CommandText=$"SET TRANSACTION SNAPSHOT '{id}'";
        copy.ExecuteNonQuery();
        copy.CommandText="""
            DO $$ DECLARE t record; BEGIN
            FOR t IN SELECT name FROM crs_catalog WHERE type='table' LOOP
                EXECUTE format('CREATE TEMPORARY TABLE %I (LIKE crs_national.%I INCLUDING ALL)', t.name,t.name);
                EXECUTE format('INSERT INTO pg_temp.%I OVERRIDING SYSTEM VALUE SELECT * FROM crs_national.%I',t.name,t.name);
            END LOOP; END $$;
            """;
        copy.ExecuteNonQuery();
        tx.Commit();
    }
    public override string DataSource=>inner.DataSource;
    public override string ServerVersion=>inner.ServerVersion;
    public override string Database=>inner.Database;
    [AllowNull] public override string ConnectionString { get=>""; set=>throw new NotSupportedException(); }
    public override ConnectionState State=>inner.State;
    public override void Close()=>inner.Close();
    public override void Open()=>throw new NotSupportedException();
    public override void ChangeDatabase(string name)=>throw new NotSupportedException();
    protected override DbTransaction BeginDbTransaction(IsolationLevel level)=>inner.BeginTransaction(
        level==IsolationLevel.Unspecified?IsolationLevel.ReadCommitted:level);
    protected override DbCommand CreateDbCommand()=>new NativeCommand(this,inner.CreateCommand());
    protected override void Dispose(bool disposing){ if(disposing) inner.Dispose();base.Dispose(disposing); }
}

internal sealed class NativeCommand(NativeSession session, DbCommand command) : DbCommand
{
    [AllowNull] public override string CommandText {get;set;}="";
    public override int CommandTimeout {get=>command.CommandTimeout;set=>command.CommandTimeout=value;}
    public override CommandType CommandType {get=>command.CommandType;set=>command.CommandType=value;}
    public override UpdateRowSource UpdatedRowSource {get=>command.UpdatedRowSource;set=>command.UpdatedRowSource=value;}
    public override bool DesignTimeVisible {get=>command.DesignTimeVisible;set=>command.DesignTimeVisible=value;}
    protected override DbConnection? DbConnection {get=>session;set{if(value!=session)throw new NotSupportedException();}}
    protected override DbParameterCollection DbParameterCollection=>command.Parameters;
    protected override DbTransaction? DbTransaction {get=>command.Transaction;set=>command.Transaction=value;}
    protected override DbParameter CreateDbParameter()=>command.CreateParameter();
    public override void Cancel()=>command.Cancel();
    public override void Prepare(){command.CommandText=session.Translate(CommandText);command.Prepare();}
    private T Run<T>(Func<T> run)
    {
        command.CommandText=session.Translate(CommandText);
        session.Track(command);
        try { return run(); }
        finally { session.Track(null); }
    }
    public override int ExecuteNonQuery()=>session.Affected=Run(command.ExecuteNonQuery);
    public override object? ExecuteScalar()=>Run(command.ExecuteScalar);
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)=>Run(()=>command.ExecuteReader(behavior));
    protected override void Dispose(bool disposing){ if(disposing)command.Dispose();base.Dispose(disposing); }
}
