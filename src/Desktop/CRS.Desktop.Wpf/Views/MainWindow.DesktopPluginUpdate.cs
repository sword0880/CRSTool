using System.IO;
using CRS.Installer.Core.Transactions;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views.Pages;
using CRS.PluginHost;
using CRS.Worker.Ipc;

namespace CRS.DesktopClient.Views;

public partial class MainWindow
{
    private IReadOnlyDictionary<string, DesktopPluginUpdateStore>? desktopPluginUpdates;
    private bool checkingPluginUpdate;
    private readonly DesktopPluginUpdateSchedule automaticPluginChecks = new();
    private readonly Dictionary<string,string> pluginUpdateNotices = new();
    private readonly HashSet<string> restartOnlyPlugins = new(StringComparer.Ordinal);

    private string? PluginUpdateAction(string id)
    {
        if (desktopPluginUpdates?.GetValueOrDefault(id) is not { } updates) return null;
        try
        {
            if (updates.RestartRequired || restartOnlyPlugins.Contains(id)) return "重启 WPF";
            if (updates.PendingVersion is not null) return updates.PendingSupportsHotSwap ? "应用更新" : "重启 WPF";
            if (updates.HasUnresolvedTransaction) return "重启恢复插件";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
        return "立即检查";
    }

    private string? ReadPluginUpdateNotice(string id)
    {
        var notices = new List<string>();
        if (pluginUpdateNotices.GetValueOrDefault(id) is { Length: > 0 } current) notices.Add(current);
        if (plugins?.Statuses.FirstOrDefault(status => status.Id == id)?.RecoveryMessage is { Length: > 0 } recovery &&
            !notices.Contains(recovery, StringComparer.Ordinal)) notices.Add(recovery);
        if (desktopPluginUpdates?.GetValueOrDefault(id) is { } store)
        {
            try
            {
                if (store.ReadLatestTransaction() is { } record)
                {
                    var stage = record.Stage switch
                    {
                        InstallationStage.Committed => "已提交",
                        InstallationStage.RolledBack => "已回滚",
                        InstallationStage.Staged => "等待应用",
                        InstallationStage.Switched or InstallationStage.Starting or InstallationStage.Healthy => "正在激活",
                        InstallationStage.NeedsManualRepair => "需要修复",
                        InstallationStage.RollingBack => "正在回滚",
                        _ => "更新处理中"
                    };
                    notices.Add($"最近更新：{record.CandidateVersion} · {stage} · {record.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                }
                if (store.RestartRequired || restartOnlyPlugins.Contains(id)) notices.Add("需要重启 WPF。");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
            { notices.Add("无法读取插件更新记录，请检查插件恢复状态。"); }
        }
        return notices.Count == 0 && desktopPluginUpdates?.ContainsKey(id) == true
            ? "登录后自动检查插件更新，每 15 分钟检查一次。"
            : notices.Count == 0 ? null : string.Join(" · ", notices);
    }

    // Check after login and periodically while the authenticated window is open.
    // A staged update is never installed over a running non-isolated WPF assembly.
    private async Task MonitorDesktopPluginUpdatesAsync()
    {
        if (desktopPluginUpdates is null) return;
        var token = taskPageLifetime.Token;
        try
        {
            while (!token.IsCancellationRequested && !forceClose)
            {
                foreach (var id in desktopPluginUpdates.Keys)
                {
                    token.ThrowIfCancellationRequested();
                    // A manual operation or host installation must not consume a scheduled check.
                    if (checkingPluginUpdate || desktopInstallGate.IsInstalling || desktopInstallGate.InstalledUpdate is not null)
                        break;
                    // Pending candidates are reconsidered every 30 seconds without querying GitHub.
                    await CheckAndRememberPluginUpdateAsync(id, interactive: false,
                        refreshRelease: automaticPluginChecks.IsDue(id, DateTimeOffset.UtcNow));
                }
                await Task.Delay(TimeSpan.FromSeconds(30), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private Task<string> UpdateDesktopPluginAsync(string id) => CheckAndRememberPluginUpdateAsync(id, interactive: true);

    private async Task<string> CheckAndRememberPluginUpdateAsync(string id, bool interactive, bool refreshRelease = true)
    {
        var result = await UpdateDesktopPluginAsync(id, interactive, refreshRelease);
        if (!string.IsNullOrWhiteSpace(result)) pluginUpdateNotices[id] = result;
        return result;
    }

    private async Task<IReadOnlyList<PluginCatalogRow>> ReadPluginCatalogAsync()
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        await DesktopPluginReleaseService.Shared.RefreshRevocationsOrUseCacheAsync(desktopPluginUpdates!.Values, timeout.Token);
        if (plugins is not null)
            foreach (var revokedId in await plugins.StopRevokedPluginsAsync(timeout.Token))
                RefreshPluginNavigation(revokedId);
        var worker = await ReadPluginWorkerVersionAsync(timeout.Token);
        var releases = await DesktopPluginReleaseService.Shared.BrowseAsync(
            desktopPluginUpdates.Values.Select(store => store.Channel), timeout.Token, worker);
        return releases.Select(item => CreateCatalogRow(item, worker)).ToArray();
    }

    private PluginCatalogRow CreateCatalogRow(DesktopPluginListing item,Version? worker)
    {
        var store=desktopPluginUpdates![item.Channel.Id];
        if(store.PendingVersion is { } pending)return new(item,$"{pending} 已下载，等待应用。",PluginUpdateAction(item.Channel.Id) ?? "应用更新",true,true);
        if(store.RestartRequired || store.HasUnresolvedTransaction)return new(item,"需重启以恢复插件版本。","重启 WPF",true,true);
        var installed=InstalledPluginVersion(item.Channel.Id);
#if CRS_LOCAL_DESKTOP
        // 本地开发版的预装包与本次宿主一起构建，不能用 GitHub 的旧宿主版本判断是否已安装。
        if (installed.Major>0 && item.DesktopVersion!=DesktopUpdateService.CurrentVersion)
        {
            var state=plugins?.Statuses.FirstOrDefault(plugin=>plugin.Id==item.Channel.Id)?.State;
            var label=state switch { PluginState.Started=>"运行中", PluginState.Disabled=>"已停用", _=>"请检查插件状态" };
            return new(item,$"本机开发版已安装 {installed.ToString(3)}，{label}。此 GitHub 包适用于其他桌面版本。","已安装",false);
        }
#endif
        if(installed>=item.Release.Version)return new(item,$"已安装 {installed.ToString(3)}。{item.Restriction}","已安装",false);
        if(item.DesktopVersion!=DesktopUpdateService.CurrentVersion)
            return new(item,$"当前 Desktop {DesktopUpdateService.CurrentVersion}，暂无匹配安装包。","无法安装",false);
        if(worker is null)return new(item,"无法读取 Worker 版本，请启动后台服务后刷新。","无法安装",false);
        if(worker<item.MinimumWorkerVersion)return new(item,$"当前 Worker {worker}，请先升级后台服务。","无法安装",false);
        if(!store.CanOffer(item.Release.Version,installed))return new(item,"此版本已排队或曾启动失败。","无法安装",false);
        return new(item,(installed.Major==0?"未安装。":$"已安装 {installed.ToString(3)}。")+item.Restriction,installed.Major==0?"安装":"更新",true);
    }

    private Version InstalledPluginVersion(string id) =>
        Version.TryParse(plugins?.Statuses.FirstOrDefault(plugin=>plugin.Id==id)?.Version,out var version) ? version : new(0,0,0);

    private static async Task<Version?> ReadPluginWorkerVersionAsync(CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var response=await new BackgroundPipeClient().QueryAsync("GetHealth",deadline.Token);
            return response.Code=="Ok" && response.Health is { State: "Running" } health &&
                Version.TryParse(health.WorkerVersion,out var version) ? version : null;
        }
        catch (BackgroundServiceException) { return null; }
        catch (OperationCanceledException) when(!token.IsCancellationRequested) { return null; }
    }

    private async Task<(string Notice,PluginCatalogRow Row)> InstallCatalogPluginAsync(PluginCatalogRow request)
    {
        if(forceClose || checkingPluginUpdate)return ("插件操作正在进行，请稍后重试。",request);
        var id=request.Listing.Channel.Id;
        if(request.Restart)return (await UpdateDesktopPluginAsync(id),request);
        checkingPluginUpdate=true;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var worker=await ReadPluginWorkerVersionAsync(timeout.Token);
            var current=CreateCatalogRow(request.Listing,worker);
            if(!current.CanAct || current.Restart)return (current.State,current);
            var store=desktopPluginUpdates![id];
            var installed=InstalledPluginVersion(id);
            await DesktopPluginReleaseService.Shared.DownloadAndStageAsync(request.Listing.Release,installed,store,timeout.Token);
            if(installed.Major==0 && plugins?.IsEnabledForNextStart(id)==false)plugins.SetEnabledForNextStart(id,true);
            var staged=CreateCatalogRow(request.Listing,worker);
            return (staged.State,staged);
        }
        finally {checkingPluginUpdate=false;}
    }

    private async Task<string> UpdateDesktopPluginAsync(string id, bool interactive, bool refreshRelease)
    {
        if (checkingPluginUpdate || forceClose || desktopPluginUpdates?.GetValueOrDefault(id) is not { } store) return "";
        checkingPluginUpdate = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            // 未安装的插件只能由用户从市场主动选择。待切换的候选仍须检查。
            if (!interactive && InstalledPluginVersion(id).Major == 0 && !store.HasLocalState) return "";
            var service = DesktopPluginReleaseService.Shared;
            await service.RefreshRevocationsOrUseCacheAsync([store], timeout.Token);
            if (plugins is not null)
            {
                foreach (var revokedId in await plugins.StopRevokedPluginsAsync(timeout.Token))
                    RefreshPluginNavigation(revokedId);
                if (plugins.Statuses.Any(status => status.Id == id && status.State == PluginState.Failed &&
                    status.RecoveryMessage?.Contains("版本已被管理员撤销", StringComparison.Ordinal) == true))
                    return "当前插件版本已被管理员撤销，插件已停止；请安装未撤销版本并重启 WPF。";
            }
            if (!interactive && plugins?.IsEnabledForNextStart(id) != true) return "";
            if (store.RestartRequired || store.PendingVersion is not null || store.HasUnresolvedTransaction)
            {
                if (store.PendingVersion is not null && store.PendingSupportsHotSwap && !restartOnlyPlugins.Contains(id) && !store.RestartRequired)
                {
                    var hot = await TryApplyHotPluginAsync(id, timeout.Token);
                    if (hot.State != PluginHotSwapState.RequiresRestart) return hot.Message;
                    restartOnlyPlugins.Add(id);
                    return hot.Message;
                }
                if (!interactive) return "";
                if (plugins?.IsEnabledForNextStart(id)==false)
                    return $"请先启用{store.Channel.Name}，再重启 WPF 应用更新。";
                if (DataContext is not ShellViewModel { State.IsIdle: true })
                    return "请先完成当前操作，再重启 WPF。";
                var executable = Path.Combine(AppContext.BaseDirectory, DesktopRelease.Executable);
                if (!File.Exists(executable)) return "请关闭并重新打开 WPF。";
                ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(executable);
                Close();
                return "";
            }

            if (!refreshRelease) return "";
            var status = plugins?.Statuses.SingleOrDefault(plugin => plugin.Id == id);
            if (status is not { State: PluginState.Started } || !Version.TryParse(status.Version, out var current))
                return $"请先启用并启动{store.Channel.Name}插件。";
            automaticPluginChecks.RecordCheck(id, DateTimeOffset.UtcNow);
            pluginUpdateNotices[id] = interactive ? "正在检查插件更新…" : "正在自动检查插件更新…";
            var worker = await ReadPluginWorkerVersionAsync(timeout.Token);
            var listings = await service.BrowseAsync([store.Channel], timeout.Token, worker);
            var listing = listings.FirstOrDefault(item => item.Channel.Id == id && item.DesktopVersion == DesktopUpdateService.CurrentVersion && store.CanOffer(item.Release.Version, current));
            if (listing is null) return listings.FirstOrDefault()?.Restriction ?? $"当前版本 {current}，未发现适用于此 WPF 版本的更新。";
            if (worker is null)
            {
                automaticPluginChecks.RecordFailure(id, DateTimeOffset.UtcNow);
                return "发现插件更新，等待 Worker 服务可用后自动重试。";
            }
            if (worker < listing.MinimumWorkerVersion) return $"当前 Worker {worker}，请先升级后台服务至 {listing.MinimumWorkerVersion} 或更高版本。";
            var release = listing.Release;
            pluginUpdateNotices[id] = $"发现 {store.Channel.Name} {release.Version}，正在下载及校验…";
            await service.DownloadAndStageAsync(release, current, store, timeout.Token);
            restartOnlyPlugins.Remove(id);
            if (store.PendingSupportsHotSwap)
            {
                var hot = await TryApplyHotPluginAsync(id, timeout.Token);
                if (hot.State == PluginHotSwapState.RequiresRestart) restartOnlyPlugins.Add(id);
                return hot.Message;
            }
            return $"{store.Channel.Name} {release.Version} 已下载，重启 WPF 后生效。";
        }
        catch (OperationCanceledException) when (taskPageLifetime.IsCancellationRequested) { return ""; }
        catch (Exception error)
        {
            automaticPluginChecks.RecordFailure(id, DateTimeOffset.UtcNow);
            return error is System.Text.Json.JsonException
                ? "GitHub 发行信息或插件更新记录无法读取。"
                : DesktopUpdateService.DescribeFailure(error);
        }
        finally { checkingPluginUpdate = false; }
    }
    private async Task<PluginHotSwapResult> TryApplyHotPluginAsync(string id, CancellationToken token)
    {
        bool Idle() => !forceClose && activeHostedPluginId != id && !(id==WatchPlugin && showingMentions) &&
            DataContext is ShellViewModel { State.IsIdle: true } && !OwnedWindows.Cast<System.Windows.Window>().Any(window => window.IsVisible);
        if (plugins is null || !Idle()) return new(PluginHotSwapState.Deferred, "新版已下载，离开插件页面并完成当前操作后自动应用。");
        hotSwitchingPluginId = id;
        CloseCompactNavigation();
        var items = pluginItems.Where(item => item.Tag is string route && route.StartsWith(id + ":", StringComparison.Ordinal)).ToArray();
        foreach (var item in items) item.IsEnabled = false;
        try
        {
            var result = await (pluginHotSwapHost ?? plugins).TryHotSwapAsync(id, Idle, token);
            DesktopDiagnostics.HotSwap(id, result);
            if (!forceClose && result.State is PluginHotSwapState.Activated or PluginHotSwapState.RequiresRestart &&
                (result.State == PluginHotSwapState.Activated || plugins.Statuses.Any(status => status.Id == id && status.State == PluginState.Failed)))
                RefreshPluginNavigation(id);
            return result;
        }
        finally
        {
            hotSwitchingPluginId = null;
            foreach (var item in items) item.IsEnabled = true;
        }
    }
}
