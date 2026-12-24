using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.DesktopClient.Services;
using CRS.Timing;
using CRS.Worker.Ipc;

namespace CRS.DesktopClient.ViewModels;

public partial class BackgroundServiceViewModel
{
    [ObservableProperty] private string snapshotTime = "尚未取得状态快照";
    [ObservableProperty] private string healthLabel = "等待连接";
    [ObservableProperty] private string healthTone = "Warning";
    [ObservableProperty] private string serviceStatus = "尚未查询后台服务。";
    [ObservableProperty] private string workerVersionDisplay = "未确认";
    [ObservableProperty] private string buildDetails = "";
    [ObservableProperty] private string workerPluginUpdateStatus = "尚未取得后台插件自动检查状态。";
    [ObservableProperty] private string compatibilityWarning = "";
    public string DesktopVersionDisplay => DesktopUpdateService.CurrentVersion.ToString(3);
    public string PairedWorkerVersionDisplay => WorkerProtocol.PairedWorkerVersion.ToString(3);
    [ObservableProperty] private bool isCheckingService;
    private Task<BackgroundResponse?>? healthRead;

    [RelayCommand]
    private async Task RefreshServiceStatusAsync() => await ReadServiceHealthAsync();

    // 健康查询独立于任务读写门槛。计划刷新和状态页同时查询时共用这次采样。
    private Task<BackgroundResponse?> ReadServiceHealthAsync() => healthRead is { IsCompleted: false }
        ? healthRead : healthRead = QueryServiceHealthAsync();

    private async Task<BackgroundResponse?> QueryServiceHealthAsync()
    {
        if (lifetime.IsCancellationRequested) return null;
        IsCheckingService = true;
        try
        {
            var response = await client.QueryAsync("GetHealth", lifetime);
            lifetime.ThrowIfCancellationRequested();
            if (response.Code != "Ok" || response.Health is not { } sample)
            {
                SetServiceUnavailable(WorkerVersionNotice.GetWarning(response) ??
                    "后台没有返回可用的健康状态。请检查配套服务版本后刷新。");
                return response;
            }

            (HealthLabel, HealthTone, ServiceStatus) = sample.State switch
            {
                "Running" => ("运行正常", "Success", ""),
                "Degraded" => ("部分服务异常", "Warning", "后台服务仍在运行，部分插件或来源暂不可用。"),
                "Maintenance" => ("后台维护中", "Warning", "服务正在维护，请稍后刷新查看。"),
                "StorageFault" => ("后台存储故障", "Error", "后台已停止启动新任务。请修复存储并重启服务后核对。"),
                "UnresponsivePlugin" or "PluginUnresponsive" => ("插件未响应", "Error", "后台服务正在安全停止。"),
                _ => ("状态未确认", "Warning", $"后台报告的状态为 {sample.State}。")
            };
            WorkerVersionDisplay = string.IsNullOrWhiteSpace(sample.WorkerVersion) ? "未报告" : sample.WorkerVersion;
            BuildDetails = WorkerVersionNotice.DescribeBuilds(sample);
            WorkerPluginUpdateStatus = DescribePluginUpdates(sample.PluginUpdates);
            if (sample.PluginActivation is { } activation)
                WorkerPluginUpdateStatus += "\n" + DescribePluginActivation(activation);
            CompatibilityWarning = WorkerVersionNotice.GetWarning(response) ?? "";
            SetInstalledWorkerVersion(sample.WorkerVersion);
            SnapshotTime = $"更新于 {BeijingClock.Normalize(sample.ObservedUtc):yyyy-MM-dd HH:mm:ss}（北京时间）";
            return response;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return null; }
        catch (Exception)
        {
            SetServiceUnavailable("无法确认后台服务状态。请检查服务是否已启动，然后刷新。");
            return null;
        }
        finally { IsCheckingService = false; }
    }

    private static string DescribePluginUpdates(WorkerPluginUpdateSnapshot? snapshot)
    {
        if (snapshot is null) return "当前 Worker 未报告插件自动检查状态。";
        if (snapshot.State == "Checking") return "后台正在自动检查插件更新。";
        var time = BeijingClock.Normalize(snapshot.CheckedUtc).ToString("yyyy-MM-dd HH:mm:ss");
        if (snapshot.State == "Unavailable") return $"后台插件检查失败，将自动重试（{time}）。";
        var lines = snapshot.Plugins.Select(plugin =>
        {
            var name = CRS.Update.Core.PluginRegistry.DisplayName(plugin.PluginId);
            return plugin.State switch
            {
                "Available" => $"{name} {plugin.InstalledVersion} → {plugin.ReleasedVersion}：正在下载匹配基线的安装包。",
                "Downloaded" => $"{name} {plugin.InstalledVersion} → {plugin.ReleasedVersion}：安装包已下载并通过 SHA-256 校验，等待事务式安装。",
                "DownloadFailed" => $"{name} {plugin.InstalledVersion} → {plugin.ReleasedVersion}：下载或校验未完成，将自动重试。",
                "BaselineMismatch" => $"{name} {plugin.InstalledVersion}：发现 {plugin.ReleasedVersion}，暂无匹配当前 Worker 发行指纹的安装包。",
                "Unverifiable" => $"{name} {plugin.InstalledVersion}：发现 {plugin.ReleasedVersion}，但发行未提供 SHA-256 校验依据，暂不安装。",
                "Revoked" => $"{name} {plugin.InstalledVersion}：{plugin.ReleasedVersion} 已被撤销，不会安装。",
                "Current" => $"{name} {plugin.InstalledVersion}：未发现新版。",
                _ => $"{name} {plugin.InstalledVersion}：检查结果尚未确认。"
            };
        });
        return string.Join("\n", new[] { $"后台自动检查：{time}（北京时间）" }
            .Concat(snapshot.State == "Incomplete" ? new[] { "发行列表未完整读取，将自动重试。" } : Array.Empty<string>())
            .Concat(lines));
    }

    private static string DescribePluginActivation(WorkerPluginActivationStatus activation)
    {
        var name = activation.PluginId is null ? "后台插件" : CRS.Update.Core.PluginRegistry.DisplayName(activation.PluginId);
        var state = activation.State switch
        {
            "WaitingForIdle" => "等待当前任务、查询及清理结束后自动安装。",
            "Installing" => "正在执行安装事务，Worker 将自动重启。",
            "InstallerCompleted" => "安装器已完成，等待核对新版本。",
            "AgentReady" => "升级代理已连接。",
            "InstallerUnavailable" => "升级代理不可用，后台任务可继续运行。请用新版 Worker 安装包修复升级组件。",
            "AttemptAlreadyRecorded" => "此插件版本已尝试安装，请核对安装记录。其他插件及新版本仍可更新。",
            "RetryScheduled" => "升级代理暂时无法安装，稍后自动重试。",
            "NeedsRecovery" => "安装事务尚未解决，请使用安装恢复工具。",
            "BaselineChanged" => "Worker 基线已变化，等待重新检查。",
            "ArchiveRejected" => "缓存校验失败，拒绝安装。",
            _ => "自动安装未完成，请核对安装记录。"
        };
        return $"{name} {activation.Version}：{state}";
    }

    private void SetServiceUnavailable(string message)
    {
        HealthLabel = "无法确认服务状态";
        HealthTone = "Warning";
        SnapshotTime = "本次未取得健康快照";
        WorkerVersionDisplay = "未确认";
        BuildDetails = "";
        WorkerPluginUpdateStatus = "无法取得后台插件自动检查状态。";
        CompatibilityWarning = "";
        SetInstalledWorkerVersion(null);
        ServiceStatus = message;
    }
}
