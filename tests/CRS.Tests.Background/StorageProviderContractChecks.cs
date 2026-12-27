using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Worker.Service;

internal static class StorageProviderContractChecks
{
    // 只经端口读写，不使用底层 SQL、文件名、连接对象或特定游标编码。
    internal static async Task VerifyAsync(IWorkerStorageProvider provider, string directory, byte[] key)
    {
        var id = Guid.NewGuid();
        const string owner = "contract-test";
        var request = new BackgroundRequest(WorkerProtocol.Version,id,"RunNow","fixture","task",Payload:"{}");
        var scheduled = new DateTimeOffset(2026,12,20,10,0,0,TimeSpan.FromHours(8));
        var budget = new SourceBudgetState(scheduled,scheduled.AddHours(1),2);
        string first, second;
        {
            var opened = await provider.OpenAsync(directory,key,null,default);
            using var db = opened.Repository;
            using var budgets = opened.Budgets;
            var task = new BackgroundJobDescriptor("task","契约测试","0 0 1 * * ?","China Standard Time",true);
            db.RegisterDefault("fixture",task);
            db.RegisterDefault("fixture",task);
            var plan = db.Plans().Single();
            db.Save(plan,plan.Revision);
            bool conflict = false;
            try { db.Save(plan,plan.Revision); }
            catch(InvalidOperationException) { conflict = true; }
            var saved = db.Plans().Single();
            Check(conflict && saved.Revision==plan.Revision+1,"默认计划去重、乐观并发");
            db.AcceptCommand(request,owner);
            db.AcceptCommand(request,owner);
            try { db.AcceptCommand(request,"other"); throw new Exception("命令跨身份复用"); }
            catch(ArgumentException) { }
            Check(db.PendingRuns().Single().RequestId==id,"命令幂等及身份隔离");
            first = db.Begin(saved,scheduled,id);
            db.End(first,saved,BackgroundJobResult.Success("verified"),id);
            budgets.Save("SSE",budget);
            second = db.Begin(saved,scheduled.AddMinutes(1));
        }
        {
            var reopened = await provider.OpenAsync(directory,key,null,default);
            using var db = reopened.Repository;
            using var budgets = reopened.Budgets;
            Check(budgets.Read("SSE")==budget,"重新打开后来源冷却及失败次数保留");
            Check(db.FindCommand(id,owner) is {State:"Completed",ExecutionId:var execution} && execution==first
                && db.ReadCommand(id).Payload=="{}" && db.PendingRuns().Count==0,"执行、回执、原命令关联");
            var page = db.HistoryPage(null,1);
            Check(page.Rows.Single() is {Result:"Interrupted"} latest && latest.ExecutionId==second
                && page.NextCursor is not null,"中断恢复和历史倒序");
            var next = db.HistoryPage(page.NextCursor,1);
            Check(next.NextCursor is null && next.Rows.Single().ExecutionId==first
                && db.FindExecution(first)?.Checkpoint=="verified","不透明游标续页与结果回读");
        }
    }

    internal static void VerifyTasks(ITaskRepositoryProvider provider, string directory, byte[] key, bool exclusive)
    {
        ITaskRepositorySession Open() => provider.OpenTasks(directory, key);
        var id = Guid.NewGuid();
        var request = new BackgroundRequest(WorkerProtocol.Version, id, "RunNow", "fixture", "task", Payload: "{}");
        var when = CRS.Timing.BeijingClock.Now;
        string first, second;
        using (var db = Open())
        {
            var task = new BackgroundJobDescriptor("task","测试","0 0 1 * * ?","China Standard Time",true);
            db.RegisterDefault("fixture", task);
            db.RegisterDefault("fixture", task);
            var plan = db.Plans().Single();
            db.Save(plan with { VpnNode = "test" }, plan.Revision);
            try { db.Save(plan, plan.Revision); throw new Exception("未拒绝过期修订"); }
            catch (InvalidOperationException) { }
            var saved = db.Plans().Single();
            Check(saved.Revision == plan.Revision + 1 && saved.VpnNode == "test", "任务并发修订和节点原子保存");
            Check(db.AddPlan(saved, Guid.NewGuid()) == "PlanAlreadyExists", "重复计划不覆盖");
            db.AcceptCommand(request, "owner");
            db.AcceptCommand(request, "owner");
            try { db.AcceptCommand(request, "other"); throw new Exception("跨身份复用"); }
            catch (ArgumentException) { }
            Check(db.PendingRuns().Single().RequestId == id && db.FindCommand(id,"other") is null, "任务幂等与身份隔离");
            first = db.Begin(saved, when, id);
            db.AppendProgress(first, new BackgroundProgress("RangeStarted"));
            db.Audit("owner", id, "RunNow", "Accepted");
            db.End(first, saved, BackgroundJobResult.Success("saved"), id);
            try { db.Begin(saved, when, id); throw new Exception("已完成命令再次认领"); }
            catch (InvalidOperationException) { }
            Check(db.History().Count == 1 && db.FindExecution(first)?.Progress?.Count() == 1, "认领失败回滚执行和进度");
            var cancelled = request with { RequestId = Guid.NewGuid() };
            db.AcceptCommand(cancelled, "owner");
            db.Save(saved with { Enabled = false }, saved.Revision);
            Check(db.ReadCommandState(cancelled.RequestId)?.Code == "Cancelled" && db.PendingRuns().Count == 0, "禁用计划取消待执行命令");
            db.QueueFailureNotice(first, "fixture", "task", "Failed");
            var notice = db.NextFailureNotice()!;
            db.MarkFailureChannel(notice, "test");
            Check(db.NextFailureNotice()?.Attempted.Single() == "test", "通知回执");
            db.CompleteFailureNotice(first);
            second = db.Begin(saved, when.AddMinutes(1));
            if (exclusive)
            {
                try { using var duplicate = Open(); throw new Exception("第二个写入者未拒绝"); }
                catch (IOException) { }
                Check(db.FindExecution(second)?.Result == "Running", "并发写入者不能触发中断恢复");
            }
        }
        using var recovered = Open();
        Check(recovered.ReadCommand(id).Payload == "{}" && recovered.FindCommand(id, "owner")?.ExecutionId == first, "命令与原执行关联");
        var page = recovered.HistoryPage(null, 1);
        Check(page.Rows.Single().ExecutionId == second && page.NextCursor is not null &&
            recovered.HistoryPage(page.NextCursor, 1).Rows.Single().ExecutionId == first, "稳定游标续页");
        Check(recovered.HistoryPage(null, 1, "fixture", "task", "Issues", DateOnly.FromDateTime(when.Date)).Rows.Single().Result == "Interrupted"
            && recovered.Plans().Single().LastResult == "Interrupted", "中断恢复及筛选分页");
    }

    private static void Check(bool ok,string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS 存储契约："+name);
    }

    // 替换一个存储端口，另一个继续委托给传入的提供方。内存实例只模拟本进程内重新打开。
    internal sealed class MemoryBudgets(IWorkerStorageProvider tasks) : IWorkerStorageProvider
    {
        private readonly Dictionary<string,SourceBudgetState> states = new(StringComparer.Ordinal);
        public IWorkerRepository OpenRepository(string directory,byte[] key,Action<string>? stage=null) =>
            tasks.OpenRepository(directory,key,stage);
        public ISourceBudgetStore OpenBudgets(string directory,byte[] key) => new Session(states);
        private sealed class Session(Dictionary<string,SourceBudgetState> states) : ISourceBudgetStore
        {
            public SourceBudgetState Read(string source) =>
                states.GetValueOrDefault(source) ?? new(DateTimeOffset.MinValue,DateTimeOffset.MinValue,0);
            public void Save(string source,SourceBudgetState state) => states[source]=state;
            public void Dispose() { }
        }
    }
}
