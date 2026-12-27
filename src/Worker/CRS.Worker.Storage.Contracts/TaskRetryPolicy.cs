using CRS.Worker.Abstractions;

namespace CRS.Worker.Service;

public static class TaskRetryPolicy
{
    public const int MaximumRetries = 3;
    public static bool IsFailure(string result) => result is "Failed" or "AccessBlocked" or "SourceSchemaChanged";

    private static bool ShouldRetry(BackgroundJobResult result, int failures, bool cancellationRequested)
    {
        if (cancellationRequested || failures >= MaximumRetries || !IsFailure(result.Status))
            return false;

        // Runner退出后无法确认外部副作用是否已提交；禁止自动重放结果未知的业务命令。
        return !(result.Status == "Failed" && result.Checkpoint == "RunnerOutcomeUnknown");
    }

    // 在结束执行的事务内按已读取的取消意图决策。所有数据库实现遵守同一计划和回执语义。
    public static (int Failures, DateTimeOffset? NotBefore, bool QueueNotice, bool RetryCommand) Decide(
        TaskDefinition plan, BackgroundJobResult result, bool cancellationRequested, DateTimeOffset now)
    {
        var failed = IsFailure(result.Status);
        var retry = ShouldRetry(result, plan.Failures, cancellationRequested);
        var deferred = retry || result.Status is "NotPublished" or "RetryDeferred";
        var seconds = Math.Min(21600, 60 * Math.Pow(2, Math.Min(plan.Failures, 8)));
        if (result.Status is "AccessBlocked" or "SourceSchemaChanged") seconds = 86400;
        if (!failed) seconds = 300;
        if (result.RetryAfter is { } after) seconds = Math.Clamp(after.TotalSeconds, failed ? seconds : 30, 86400);
        return (retry ? plan.Failures + 1 : result.Status == "RetryDeferred" ? plan.Failures : 0,
            deferred ? now.AddSeconds(seconds) : null,
            failed && !retry && !cancellationRequested && plan.PluginId != "crs.heartbeat",
            retry || result.Status == "RetryDeferred");
    }
}
