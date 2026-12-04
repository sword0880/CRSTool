using CRS.Worker.Abstractions;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;

internal static class LinuxBusinessSchedulingChecks
{
    internal static async Task RunAsync(string workspace, HostedBackgroundJob fixture, byte[] key, CancellationToken token)
    {
        var state = Directory.CreateDirectory(Path.Combine(workspace, "scheduled-defaults")).FullName;
        var path = Path.Combine(state, "scheduler.db");
        var automatic = fixture with { Descriptor = fixture.Descriptor with { Diagnostic = false, EnabledByDefault = true, RunOnStartup = true } };
        var optIn = automatic with { Descriptor = automatic.Descriptor with { JobId = "opt-in", RequiresPlanCreation = true } };
        var addedLater = automatic with { Descriptor = automatic.Descriptor with { JobId = "added-later" } };
        var future = new Quartz.CronExpression("0 0 0 1 1 ? 2099", TimeZoneInfo.Utc);
        Require(future.GetNextValidTimeAfter(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero))?.Year == 2099,
            "服务验证使用的未来计划无效。");
        using (var repository = new EncryptedTaskRepository(path, key))
        {
            BackgroundRuntime.RegisterPausedLinuxDefaults(repository, [automatic, optIn]);
            var initial = repository.Plans().Single();
            Require(initial.JobId == automatic.Descriptor.JobId && !initial.Enabled, "默认补跑任务没有暂停。");
            repository.Save(initial with { Enabled = true }, initial.Revision);
        }
        using (var repository = new EncryptedTaskRepository(path, key))
        {
            BackgroundRuntime.RegisterPausedLinuxDefaults(repository, [automatic, optIn, addedLater]);
            var plans = repository.Plans();
            Require(plans.Count == 2 && plans.Single(plan => plan.JobId == automatic.Descriptor.JobId) is { Enabled: true, Revision: 2 } &&
                !plans.Single(plan => plan.JobId == addedLater.Descriptor.JobId).Enabled, "重启覆盖了已启用计划或启用了新任务。");
        }

        const string host = "query.sse.com.cn";
        using (var sources = new SourceBudgetRegistry(new SqliteSourceBudgetStore(state, key)))
            sources.ReportFailure(host, 429, DateTimeOffset.UtcNow.AddMinutes(10));
        using var reopened = new SourceBudgetRegistry(new SqliteSourceBudgetStore(state, key));
        var snapshot = reopened.Snapshot();
        Require(snapshot.Single(source => source.Source == "SSE").State == "Cooldown" &&
            snapshot.Single(source => source.Source == "SZSE").State == "Ready", "重启后来源预算未恢复或阻塞了独立来源。");
        try
        {
            var legacy = new SourceBudgetState(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0);
            using var lease = await reopened.AcquireAsync(fixture.PluginId, "www.sse.com.cn", legacy, token);
            throw new InvalidOperationException("同一来源切换域名后绕过了冷却。");
        }
        catch (SourceBudgetUnavailableException error) when (error.Code == "SourceCooldown") { }
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}
