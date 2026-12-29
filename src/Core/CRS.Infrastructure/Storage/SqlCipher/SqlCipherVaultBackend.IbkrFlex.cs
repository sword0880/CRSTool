// IBKR Flex 访问令牌只保存在加密保险库内，随加密备份恢复；不写配置文件，不交给 Worker。
using CRS.Application.Abstractions;
using Dapper;

namespace CRS.Infrastructure;

internal sealed partial class SqlCipherVaultBackend
{
    private const string FlexTable = "ibkr_flex_settings";

    public IbkrFlexCredential? IbkrFlexCredential
    {
        get {lock(gate)
        {
            if(session is null) return null;
            using var c=Required().Open();
            if(c.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@FlexTable",new{FlexTable})==0) return null;
            var row=c.QuerySingleOrDefault<(string QueryId,string Token,string? Expiry,long UpdatedAt)>(
                $"SELECT query_id AS QueryId,token AS Token,declared_expiry AS Expiry,updated_at AS UpdatedAt FROM {FlexTable} WHERE id=1");
            if(row.QueryId is null) return null;
            return new(row.QueryId,row.Token,row.Expiry is null?null:DateOnly.ParseExact(row.Expiry,"yyyy-MM-dd"),
                DateTimeOffset.FromUnixTimeSeconds(row.UpdatedAt));
        }}
    }

    public Task SaveIbkrFlexAsync(IbkrFlexEdit edit)
    {
        VaultSession expected;lock(gate)expected=Required();
        return Task.Run(()=> {lock(gate)
        {
            if(!ReferenceEquals(session,expected)) throw new CrsException("原安全会话已失效。");
            using var c=Required().Open();using var tx=c.BeginTransaction();
            c.Execute($"""
                CREATE TABLE IF NOT EXISTS {FlexTable}(id INTEGER PRIMARY KEY CHECK(id=1),
                  query_id TEXT NOT NULL CHECK(length(query_id) BETWEEN 1 AND 20),
                  token TEXT NOT NULL CHECK(length(token) BETWEEN 8 AND 128),
                  declared_expiry TEXT NULL, updated_at INTEGER NOT NULL)
                """,transaction:tx);
            string result;
            if(edit.Clear)
            {
                c.Execute($"DELETE FROM {FlexTable} WHERE id=1",transaction:tx);
                result="IbkrFlexCleared";
            }
            else
            {
                var queryId=IbkrFlexEdit.ValidQueryId(edit.QueryId);
                var token=string.IsNullOrWhiteSpace(edit.Token)
                    ? c.ExecuteScalar<string?>($"SELECT token FROM {FlexTable} WHERE id=1",transaction:tx)
                      ?? throw new CrsException("请填写 IBKR 门户生成的服务令牌。")
                    : IbkrFlexEdit.ValidToken(edit.Token);
                c.Execute($"""
                    INSERT INTO {FlexTable}(id,query_id,token,declared_expiry,updated_at) VALUES(1,@queryId,@token,@expiry,@now)
                    ON CONFLICT(id) DO UPDATE SET query_id=excluded.query_id,token=excluded.token,
                      declared_expiry=excluded.declared_expiry,updated_at=excluded.updated_at
                    """,new{queryId,token,expiry=edit.DeclaredExpiry?.ToString("yyyy-MM-dd"),now=Now()},tx);
                result="IbkrFlexSaved";
            }
            // 审计只记事件类型，不记令牌或查询 ID。
            VaultAuthenticationStore.Event(c,tx,envelope!,result,"Success",Now());tx.Commit();
        }});
    }
}
