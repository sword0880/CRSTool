using CRS.Worker.PluginHost;

namespace CRS.Worker.Service;

public sealed partial class BackgroundRuntime
{
    internal static void RegisterPausedLinuxDefaults(ITaskRepository repository, IReadOnlyList<HostedBackgroundJob> jobs)
    {
        // 先验证所有声明，再为原本默认启用的任务建立暂停计划。仓储只插入缺失项，保留管理员后续设置。
        foreach (var job in jobs) Validate(job.Descriptor.DefaultCron, job.Descriptor.TimeZoneId);
        foreach (var job in jobs.Where(job => job.Descriptor.EnabledByDefault && !WaitsForPlanCreation(job)))
            repository.RegisterDefault(job.PluginId, job.Descriptor with { EnabledByDefault = false });
    }
}
