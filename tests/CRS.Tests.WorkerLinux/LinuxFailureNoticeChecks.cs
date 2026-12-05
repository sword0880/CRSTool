using System.Text.Json;
using CRS.Worker.Ipc;
using CRS.Worker.Service;
using CRS.Worker.Service.Linux;

internal static class LinuxFailureNoticeChecks
{
    internal static async Task RunAsync(string workspace, CancellationToken token)
    {
        var database = Path.Combine(workspace, "failure-notices.db");
        using var key = new TestKey();
        string first;
        string last;
        using (var repository = new EncryptedTaskRepository(database, key.Bytes))
        {
            repository.RegisterDefault("fixture", new("collect", "采集", "0 0 0 * * ?", "China Standard Time", false));
            var plan = repository.Plans().Single();
            var waiting = repository.Begin(plan, DateTimeOffset.UtcNow);
            repository.End(waiting, plan, new("RetryDeferred", "fixture-private-checkpoint"));
            Require(repository.NextFailureNotice() is null, "延期重试进入了终态失败通知队列。");

            var exhausted = plan with { Failures = TaskRetryPolicy.MaximumRetries };
            first = repository.Begin(exhausted, DateTimeOffset.UtcNow);
            repository.End(first, exhausted, new("AccessBlocked", "fixture-private-checkpoint"));
            last = repository.Begin(exhausted, DateTimeOffset.UtcNow);
            repository.End(last, exhausted, new("Failed"));
            repository.MarkFailureChannel(repository.NextFailureNotice()!, "fixture-private-channel");
        }

        using (var reopened = new EncryptedTaskRepository(database, key.Bytes))
        {
            var control = new LinuxFailureNoticeControl(new UnexpectedForward(), reopened);
            var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), LinuxWorkerControlPolicy.GetFailureNotices, PageSize: 1);
            var root = new BackgroundCaller("uid:0", CanManage: true);
            Require((await control.HandleAsync(request, root with { CanManage = false }, token)).Code == "Forbidden" &&
                (await control.HandleAsync(request, new("uid:1001", CanManage: true), token)).Code == "Forbidden",
                "非 root 调用者可以读取失败通知。");
            Require((await control.HandleAsync(request with { Cursor = "-1" }, root, token)).Code == "InvalidRequest" &&
                (await control.HandleAsync(request with { PageSize = 11 }, root, token)).Code == "InvalidRequest",
                "失败通知接受了越界分页。");
            var newest = await control.HandleAsync(request, root, token);
            Require(newest is { Code: "Ok", NextCursor: not null } && Entries(newest) is [{ Result: "Failed" } recent] &&
                recent.ExecutionId == last && recent.At.Offset == TimeSpan.FromHours(8), "重启后未回读最新失败或未返回分页游标。");
            var older = await control.HandleAsync(request with { Cursor = newest.NextCursor }, root, token);
            Require(older is { Code: "Ok", NextCursor: null } && Entries(older) is [{ Result: "AccessBlocked" } restricted] &&
                restricted.ExecutionId == first, "分页丢失访问受限通知或结果分类。");
            Require(older.Payload is not null && !older.Payload.Contains("fixture-private", StringComparison.Ordinal) &&
                reopened.NextFailureNotice() is { } persisted && persisted.Id == first && persisted.Attempted.SequenceEqual(["fixture-private-channel"]),
                "读取泄露了渠道或执行细节，或修改了待处理通知。");
        }
        Console.WriteLine("失败通知回读通过：持久重开、分页、授权和保持未处理队列。");
    }

    private static LinuxFailureNotice[] Entries(BackgroundResponse response) =>
        JsonSerializer.Deserialize<LinuxFailureNotice[]>(response.Payload!) ?? throw new InvalidDataException("失败通知响应为空。");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class UnexpectedForward : IBackgroundControl
    {
        public Task<BackgroundResponse> HandleAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token) =>
            throw new InvalidOperationException("失败通知查询被转发到通用运行时。");
    }
}
