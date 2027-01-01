using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

/// <summary>两个关系型适配器共用任务事务与状态机。连接、结构迁移和故障分类归具体提供方。</summary>
public abstract partial class RelationalTaskRepository : ITaskRepositorySession
{
    protected readonly object gate = new();
    protected abstract DbConnection TaskConnection { get; }

    // 历史数据可能混合 UTC 和北京偏移。排序与保留策略必须按时间点比较，不能按文本比较。
    protected abstract string StartedInstantSql { get; }
    protected abstract string CreatedInstantSql { get; }
    protected abstract Exception TranslateFailure(DbException error);
    public abstract void Dispose();

    // 两个提供方共用事务和命令状态机。差异由各自的表结构与模式迁移处理。
    private static string InsertPlanSql => "INSERT INTO task VALUES(@p,@j,@n,@c,@z,@e,1,1,NULL,0) ON CONFLICT(plugin,job) DO NOTHING";
    private static string SaveVpnSql => """
            INSERT INTO task_vpn(plugin,job,node) VALUES(@p,@j,@n)
            ON CONFLICT(plugin,job) DO UPDATE SET node=excluded.node
            """;
    private string TrimHistorySql => $"DELETE FROM execution WHERE result<>'Running' AND ((plugin='crs.heartbeat' AND id NOT IN (SELECT id FROM execution WHERE plugin='crs.heartbeat' ORDER BY {StartedInstantSql} DESC,rowid DESC LIMIT 100)) OR (plugin<>'crs.heartbeat' AND id NOT IN (SELECT id FROM execution WHERE plugin<>'crs.heartbeat' ORDER BY {StartedInstantSql} DESC,rowid DESC LIMIT 500)))";
    private static string TrimAuditSql => "DELETE FROM audit WHERE id NOT IN (SELECT id FROM audit ORDER BY id DESC LIMIT 2000)";
    private static string TrimProgressSql => "DELETE FROM execution_progress WHERE execution=@id AND sequence<=(SELECT max(sequence)-512 FROM execution_progress WHERE execution=@id)";
    private static string InsertNoticeSql => "INSERT INTO task_failure_notice(id,plugin,job,result,utc) VALUES(@id,@p,@j,@r,@utc) ON CONFLICT(id) DO NOTHING";

    private DbTransaction? current;
    private WriteScope BeginWrite()
    {
        if (current is not null) throw new InvalidOperationException("任务事务不允许嵌套。");
        current = TaskConnection.BeginTransaction();
        return new WriteScope(this, current);
    }

    private sealed class WriteScope(RelationalTaskRepository owner, DbTransaction transaction) : IDisposable
    {
        public void Commit() => transaction.Commit();
        public void Dispose()
        {
            owner.current = null;
            transaction.Dispose();
        }
    }

    private T Persist<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (DbException error) { throw TranslateFailure(error); }
    }
    private void Persist(Action operation) => Persist(() => { operation(); return 0; });

    private static string Now => CRS.Timing.BeijingClock.Now.ToString("O");
    private DbCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        var command = TaskConnection.CreateCommand();
        if (current is not null) command.Transaction = current;
        command.CommandText = sql;
        foreach (var (name, value) in args)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            // 可空过滤条件和检查点均为文本，避免提供方需要从 NULL 猜测参数类型。
            if (value is null) parameter.DbType = System.Data.DbType.String;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return command;
    }
    private void Execute(string sql, params (string, object?)[] args)
    {
        using var command = Command(sql, args);
        command.ExecuteNonQuery();
    }
    private object? Scalar(string sql)
    {
        using var command = Command(sql);
        return command.ExecuteScalar();
    }

    // 仅在取得单写者所有权并完成模式校验后，由适配器在启动事务内调用。
    protected void RecoverTasks(DbTransaction? startup = null)
    {
        current = startup;
        try
        {
            Execute("UPDATE task SET zone=@zone,revision=revision+1,reconcile=1 WHERE zone<>@zone", ("@zone", CRS.Timing.BeijingClock.ZoneId));
            Execute("UPDATE execution SET ended=@now,result='Interrupted' WHERE result='Running'", ("@now", Now));
            // 已请求取消但尚未确认业务结果的运行，重启后保留中断事实，禁止自动重放。
            Execute("UPDATE command_request SET state='Completed',code='Interrupted' WHERE state='Running' AND command='RunNow' AND code='CancellationRequested'");
            Execute("UPDATE command_request SET state='Pending',code=CASE WHEN code='RetryDeferred' THEN code ELSE 'Accepted' END WHERE state='Running' AND command='RunNow'");
        }
        finally { current = null; }
    }

    public void RegisterDefault(string plugin, BackgroundJobDescriptor descriptor)
    {
        Persist(() =>
        {
            lock (gate) Execute(InsertPlanSql,
                ("@p", plugin), ("@j", descriptor.JobId), ("@n", descriptor.Name), ("@c", descriptor.DefaultCron), ("@z", CRS.Timing.BeijingClock.ZoneId), ("@e", descriptor.EnabledByDefault));
        });
    }
    public string AddPlan(TaskDefinition plan, Guid requestId)
    {
        return Persist(() =>
        {
            lock (gate)
            {
                using var tx = BeginWrite();
                using var insert = Command(InsertPlanSql, ("@p", plan.PluginId), ("@j", plan.JobId), ("@n", plan.Name), ("@c", plan.Cron),
                    ("@z", CRS.Timing.BeijingClock.ZoneId), ("@e", plan.Enabled));
                var code = insert.ExecuteNonQuery() == 1 ? "Ok" : "PlanAlreadyExists";
                if (code == "Ok") SaveVpnNode(plan);
                CompleteCommand(requestId, code);
                tx.Commit();
                return code;
            }
        });
    }
    public List<TaskDefinition> Plans()
    {
        return Persist<List<TaskDefinition>>(() =>
        {
            lock (gate)
            {
                using var command = Command("SELECT t.*,e.started,e.result,v.node FROM task t LEFT JOIN task_latest e ON e.plugin=t.plugin AND e.job=t.job LEFT JOIN task_vpn v ON v.plugin=t.plugin AND v.job=t.job ORDER BY t.plugin,t.job"); using var reader = command.ExecuteReader();
                var list = new List<TaskDefinition>();
                while (reader.Read()) list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), Convert.ToBoolean(reader.GetValue(5), CultureInfo.InvariantCulture), reader.GetInt64(6), Convert.ToBoolean(reader.GetValue(7), CultureInfo.InvariantCulture), reader.IsDBNull(8) ? null : CRS.Timing.BeijingClock.Parse(reader.GetString(8)), reader.GetInt32(9))
                {LastStartedAt=reader.IsDBNull(10)?null:CRS.Timing.BeijingClock.Parse(reader.GetString(10)),LastResult=reader.IsDBNull(11)?null:reader.GetString(11),VpnNode=reader.IsDBNull(12)?null:reader.GetString(12)});
                return list;
            }
        });
    }
    public void Save(TaskDefinition plan, long expectedRevision, Guid? requestId = null)
    {
        Persist(() =>
        {
            lock (gate)
            {
                using var tx = BeginWrite();
                using var command = Command("UPDATE task SET cron=@c,zone=@z,enabled=@e,revision=revision+1,reconcile=1 WHERE plugin=@p AND job=@j AND revision=@r",
                    ("@c", plan.Cron), ("@z", CRS.Timing.BeijingClock.ZoneId), ("@e", plan.Enabled), ("@p", plan.PluginId), ("@j", plan.JobId), ("@r", expectedRevision));
                if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("计划已改变，请重新读取后编辑。");
                SaveVpnNode(plan);
                if (!plan.Enabled) CancelPending(plan.PluginId, plan.JobId);
                if (requestId is { } request) CompleteCommand(request, "Ok");
                tx.Commit();
            }
        });
    }
    private void SaveVpnNode(TaskDefinition plan)
    {
        // null 保留既有线路设置，空字符串明确保存直连。随任务计划一起提交。
        if (plan.VpnNode is null) return;
        Execute(SaveVpnSql, ("@p", plan.PluginId), ("@j", plan.JobId), ("@n", plan.VpnNode));
    }
    public void Reconciled(TaskDefinition plan)
    {
        Persist(() =>
        {
            lock (gate) Execute("UPDATE task SET reconcile=0 WHERE plugin=@p AND job=@j AND revision=@r", ("@p", plan.PluginId), ("@j", plan.JobId), ("@r", plan.Revision));
        });
    }
    public string Begin(TaskDefinition plan, DateTimeOffset scheduled, Guid? requestId = null)
    {
        return Persist<string>(() =>
        {
            lock (gate)
            {
                using var tx = BeginWrite();
                var id = Guid.NewGuid().ToString("N");
                Execute("INSERT INTO execution(id,plugin,job,scheduled,started,ended,result,checkpoint,attempt) VALUES(@id,@p,@j,@scheduled,@now,NULL,'Running',NULL,@a)", ("@id", id), ("@p", plan.PluginId), ("@j", plan.JobId), ("@scheduled", CRS.Timing.BeijingClock.Serialize(scheduled)), ("@now", Now), ("@a", plan.Failures + 1));
                if (requestId is { } request)
                {
                    using var claim = Command("UPDATE command_request SET state='Running',execution=@id WHERE request=@r AND state IN ('Pending','Queued')", ("@id", id), ("@r", request.ToString("N")));
                    if (claim.ExecuteNonQuery() != 1) throw new InvalidOperationException("待执行命令已取消或执行。");
                }
                tx.Commit();
                return id;
            }
        });
    }
    public void End(string id, TaskDefinition plan, BackgroundJobResult result, Guid? requestId = null)
    {
        Persist(() =>
        {
            lock (gate)
            {
                // 执行结果和退避一次提交；进程中断后不会丢失已接受的失败分类。
                using var tx = BeginWrite();
                var cancellationRequested=requestId is {} cancelled && ReadCommandState(cancelled)?.Code=="CancellationRequested";
                if(cancellationRequested && result.Status=="RetryDeferred")
                    result=new("Cancelled");
                Execute("UPDATE execution SET ended=@now,result=@result,checkpoint=@checkpoint WHERE id=@id", ("@now", Now), ("@result", result.Status), ("@checkpoint", result.Checkpoint), ("@id", id));
                var decision = TaskRetryPolicy.Decide(plan, result, cancellationRequested, CRS.Timing.BeijingClock.Now);
                Execute("UPDATE task SET failures=@f,not_before=@n WHERE plugin=@p AND job=@j",
                    ("@f", decision.Failures), ("@n", decision.NotBefore?.ToString("O")), ("@p", plan.PluginId), ("@j", plan.JobId));
                if (decision.QueueNotice)
                    QueueFailureNotice(id,plan.PluginId,plan.JobId,result.Status);
                // 延后重试仍是同一持久命令；保留原参数，不能退化为无参数的自动任务。
                if (requestId is { } request)
                {
                    if(decision.RetryCommand)Execute("UPDATE command_request SET state='Pending',code='RetryDeferred',execution=NULL WHERE request=@r",("@r",request.ToString("N")));
                    else CompleteCommand(request, result.Status);
                }
                // 高频诊断心跳单独保留100条，不能消耗500条业务历史额度；运行中执行不参与清理。
                Execute(TrimHistorySql);
                tx.Commit();
            }
        });
    }
    public List<ExecutionRecord> History()
    {
        return Persist<List<ExecutionRecord>>(() =>
        {
            lock (gate)
            {
                using var command = Command($"SELECT id,plugin,job,scheduled,started,ended,result,checkpoint,attempt FROM execution ORDER BY {StartedInstantSql} DESC,rowid DESC LIMIT 100"); using var reader = command.ExecuteReader();
                var rows = new List<ExecutionRecord>();
                while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), CRS.Timing.BeijingClock.Parse(reader.GetString(3)), CRS.Timing.BeijingClock.Parse(reader.GetString(4)), reader.IsDBNull(5) ? null : CRS.Timing.BeijingClock.Parse(reader.GetString(5)), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt32(8)));
                return rows;
            }
        });
    }
    /// <summary>按稳定执行标识查询单条持久记录，不受最近历史分页或新任务插入影响。</summary>
    public ExecutionRecord? FindExecution(string id)
    {
        return Persist<ExecutionRecord?>(() =>
        {
            lock(gate)
            {
                using var command=Command("SELECT id,plugin,job,scheduled,started,ended,result,checkpoint,attempt FROM execution WHERE id=@id",("@id",id));
                using var reader=command.ExecuteReader();
                ExecutionRecord? record=reader.Read()?new(reader.GetString(0),reader.GetString(1),reader.GetString(2),CRS.Timing.BeijingClock.Parse(reader.GetString(3)),CRS.Timing.BeijingClock.Parse(reader.GetString(4)),reader.IsDBNull(5)?null:CRS.Timing.BeijingClock.Parse(reader.GetString(5)),reader.GetString(6),reader.IsDBNull(7)?null:reader.GetString(7),reader.GetInt32(8)):null;
                reader.Close();if(record is null)return null;
                // 单条IPC只取最近128阶段，控制消息大小；序号可明确提示更早日志未在本页返回。
                using var stages=Command("SELECT sequence,utc,detail FROM execution_progress WHERE execution=@id ORDER BY sequence DESC LIMIT 128",("@id",id));
                using var values=stages.ExecuteReader();var events=new List<ExecutionProgressEvent>();
                while(values.Read())events.Add(new(values.GetInt64(0),CRS.Timing.BeijingClock.Parse(values.GetString(1)),JsonSerializer.Deserialize<BackgroundProgress>(values.GetString(2))!));
                events.Reverse();return events.Count==0?record:record with{Progress=events};
            }
        });
    }
    /// <summary>写入正在执行的阶段并保留最近512条；时间和顺序由宿主生成，强杀后仍可读取。</summary>
    public void AppendProgress(string id,BackgroundProgress progress)
    {
        Persist(() =>
        {
            progress.Work?.Validate();
            if(progress.Stage is not ("RangeStarted" or "DayStarted" or "SourceStarted" or "SourceParsed" or "SourceFailed" or "RequestStarted" or "ResponseReceived" or "RequestFailed" or "RequestTimedOut" or "RateWait" or "Cooldown" or "DayCommitted" or "RangeCompleted" or "ReportIndexPage" or "ReportIndexCommitted"
                    or "MarketClosed" or "MarketReused" or "MarketNoData" or "MarketDayCompleted" or "MarketRangeCompleted")
                || progress.Market is not (null or "SSE" or "SZSE") || progress.Received<0 || progress.Added<0 || progress.Duplicates<0 || progress.Pending<0 || progress.HttpStatus is <100 or >599
                || progress.Reused<0 || progress.Closed<0 || progress.Empty<0 || progress.Deferred<0 || progress.Issues<0
                || (progress.Stage is "MarketDayCompleted" or "MarketRangeCompleted") && (progress.Reused is null || progress.Closed is null || progress.Empty is null || progress.Deferred is null || progress.Issues is null))throw new ArgumentException("进度格式无效。");
            lock(gate)
            {
                using var transaction=BeginWrite();
                using var active=Command("SELECT count(*) FROM execution WHERE id=@id AND result='Running'",("@id",id));
                if(Convert.ToInt64(active.ExecuteScalar())==0)return;
                Execute("INSERT INTO execution_progress SELECT @id,coalesce(max(sequence),0)+1,@utc,@detail FROM execution_progress WHERE execution=@id",("@id",id),("@utc",Now),("@detail",JsonSerializer.Serialize(progress)));
                Execute(TrimProgressSql,("@id",id));
                transaction.Commit();
            }
        });
    }
    public void Audit(string sid, Guid request, string command, string result)
    {
        Persist(() =>
        {
            lock (gate)
            {
                Execute("INSERT INTO audit(utc,sid,request,command,result) VALUES(@utc,@sid,@id,@command,@result)", ("@utc", Now), ("@sid", sid), ("@id", request.ToString("N")), ("@command", command), ("@result", result));
                Execute(TrimAuditSql);
            }
        });
    }
    public CommandReceipt? FindCommand(Guid request, string sid)
    {
        return Persist<CommandReceipt?>(() =>
        {
            lock (gate)
            {
                using var query = Command("SELECT state,code,execution FROM command_request WHERE request=@r AND sid=@s", ("@r", request.ToString("N")), ("@s", sid));
                using var row = query.ExecuteReader();
                return row.Read() ? new(request, ReceiptState(row.GetString(0)), row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2)) : null;
            }
        });
    }
    /// <summary>只供执行器读取已接受命令参数，客户端不能借此读取其他调用者的命令。</summary>
    public BackgroundRequest ReadCommand(Guid request)
    {
        return Persist<BackgroundRequest>(() =>
        {
            lock(gate)
            {
                using var query=Command("SELECT payload FROM command_request WHERE request=@r",("@r",request.ToString("N")));
                return JsonSerializer.Deserialize<BackgroundRequest>((string)(query.ExecuteScalar()??throw new InvalidDataException("执行命令缺失。")))
                    ??throw new InvalidDataException("执行命令损坏。");
            }
        });
    }
    public CommandReceipt? ReadCommandState(Guid request)=>Persist<CommandReceipt?>(()=>
    {
        lock(gate)
        {
            using var query=Command("SELECT state,code,execution FROM command_request WHERE request=@r",("@r",request.ToString("N")));
            using var row=query.ExecuteReader();
            return row.Read()?new(request,ReceiptState(row.GetString(0)),row.GetString(1),row.IsDBNull(2)?null:row.GetString(2)):null;
        }
    });
    private static string ReceiptState(string state) => state == "Queued" ? "Pending" : state;

    public CommandReceipt AcceptCommand(BackgroundRequest request, string sid)
    {
        return Persist<CommandReceipt>(() =>
        {
            lock (gate)
            {
                var payload = JsonSerializer.Serialize(request);
                using (var query = Command("SELECT sid,payload FROM command_request WHERE request=@r", ("@r", request.RequestId.ToString("N"))))
                using (var row = query.ExecuteReader())
                    if (row.Read())
                    {
                        if (row.GetString(0) != sid || row.GetString(1) != payload) throw new ArgumentException("请求标识已用于不同调用者或参数。");
                        row.Close();
                        return FindCommand(request.RequestId, sid)!;
                    }
                if (Convert.ToInt64(Scalar("SELECT count(*) FROM command_request")) >= 100000) throw new InvalidOperationException("命令记录容量已满，需要维护归档。");
                var state = "Pending"; var code = request.Command == "RunNow" ? "Accepted" : "Processing";
                if (request.Command == "RunNow")
                {
                    using var active = Command("""
                        SELECT state FROM command_request
                        WHERE plugin=@p AND job=@j AND command='RunNow' AND state IN ('Pending','Queued','Running')
                        ORDER BY (state='Running') LIMIT 1
                        """, ("@p", request.PluginId), ("@j", request.JobId));
                    if (active.ExecuteScalar() is string existing)
                    {
                        // 保留在途命令的唯一约束和退避重试，后续命令单独排队。
                        if (request.QueueIfRunning && existing == "Running")
                            state = "Queued";
                        else
                        {
                            state = "Completed";
                            code = request.QueueIfRunning ? "AlreadyQueued" : "AlreadyRunning";
                        }
                    }
                }
                Execute("INSERT INTO command_request VALUES(@r,@s,@c,@payload,@p,@j,@state,@code,NULL,@now)", ("@r", request.RequestId.ToString("N")), ("@s", sid), ("@c", request.Command), ("@payload", payload), ("@p", request.PluginId), ("@j", request.JobId), ("@state", state), ("@code", code), ("@now", Now));
                return new(request.RequestId, ReceiptState(state), code, null);
            }
        });
    }
    public void CompleteCommand(Guid request, string code)
    {
        Persist(() =>
        {
            lock (gate) Execute("UPDATE command_request SET state='Completed',code=@c WHERE request=@r", ("@r", request.ToString("N")), ("@c", code));
        });
    }
    public List<(Guid RequestId, string PluginId, string JobId)> PendingRuns()
    {
        return Persist<List<(Guid RequestId, string PluginId, string JobId)>>(() =>
        {
            lock (gate)
            {
                // 重启恢复与延期重试的原命令应先于后续执行认领同一个任务。
                using var query = Command($"""
                    SELECT request,plugin,job FROM command_request
                    WHERE command='RunNow' AND state IN ('Pending','Queued')
                    ORDER BY (state='Queued'),{CreatedInstantSql},request
                    """);
                using var row = query.ExecuteReader(); var result = new List<(Guid, string, string)>();
                while (row.Read()) result.Add((Guid.ParseExact(row.GetString(0), "N"), row.GetString(1), row.GetString(2)));
                return result;
            }
        });
    }
    public void CancelPending(string plugin, string job)
    {
        Persist(() =>
        {
            lock (gate) Execute("""
                UPDATE command_request
                SET code=CASE WHEN state IN ('Pending','Queued') THEN 'Cancelled' ELSE 'CancellationRequested' END,
                    state=CASE WHEN state IN ('Pending','Queued') THEN 'Completed' ELSE state END
                WHERE plugin=@p AND job=@j AND command='RunNow' AND state IN ('Pending','Queued','Running')
                """, ("@p", plugin), ("@j", job));
        });
    }
    // 插件及任务条件先于游标分页，查询值全部参数化。
    public (List<ExecutionRecord> Rows, string? NextCursor) HistoryPage(string? cursor, int pageSize,string? plugin=null,string? job=null,string? resultFilter=null,DateOnly? date=null)
    {
        return Persist<(List<ExecutionRecord> Rows, string? NextCursor)>(() =>
        {
            if (pageSize < 1 || pageSize > (date is null?10:50) || resultFilter is not (null or "Issues") || (cursor is not null && (!long.TryParse(cursor, out var sequence) || sequence <= 0))) throw new ArgumentException("历史日期、分页或结果筛选参数无效。");
            lock (gate)
            {
                // 结果筛选必须在分页 SQL 前执行；不得对当前可见10条做客户端筛选，避免翻页漏掉历史异常。
                using var query = Command("SELECT rowid,id,plugin,job,scheduled,started,ended,result,checkpoint,attempt FROM execution WHERE rowid<@before AND (@plugin IS NULL OR plugin=@plugin) AND (@job IS NULL OR job=@job) AND (@issues=0 OR result NOT IN ('Succeeded','NotPublished','Running','Cancelled')) AND (@date IS NULL OR substr(started,1,10)=@date) ORDER BY rowid DESC LIMIT @limit", ("@before", cursor is null ? long.MaxValue : long.Parse(cursor, CultureInfo.InvariantCulture)), ("@limit", pageSize + 1),("@plugin",plugin),("@job",job),("@issues",resultFilter=="Issues"?1:0),("@date",date?.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)));
                using var reader = query.ExecuteReader(); var rows = new List<ExecutionRecord>(); string? last = null; var more = false;
                while (reader.Read())
                {
                    if (rows.Count == pageSize) { more = true; break; }
                    last = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture);
                    rows.Add(new(reader.GetString(1), reader.GetString(2), reader.GetString(3), CRS.Timing.BeijingClock.Parse(reader.GetString(4)), CRS.Timing.BeijingClock.Parse(reader.GetString(5)), reader.IsDBNull(6) ? null : CRS.Timing.BeijingClock.Parse(reader.GetString(6)), reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetInt32(9)));
                }
                return (rows, more ? last : null);
            }
        });
    }
}
