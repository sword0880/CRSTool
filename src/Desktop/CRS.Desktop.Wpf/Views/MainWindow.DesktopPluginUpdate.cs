using System.IO;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using CRS.PluginHost;

namespace CRS.DesktopClient.Views;

public partial class MainWindow
{
    private IReadOnlyDictionary<string, DesktopPluginUpdateStore>? desktopPluginUpdates;
    private bool checkingPluginUpdate;

    private string? PluginUpdateAction(string id)
    {
        if (desktopPluginUpdates?.GetValueOrDefault(id) is not { } updates) return null;
        try
        {
            if (updates.RestartRequired || updates.PendingVersion is not null)
                return "重启 WPF";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
        return $"检查{updates.Channel.Name}更新";
    }

    private async Task CheckDesktopPluginsOnStartupAsync()
    {
        if (desktopPluginUpdates is null) return;
        foreach (var id in desktopPluginUpdates.Keys)
            await UpdateDesktopPluginAsync(id, interactive: false);
    }

    private Task<string> UpdateDesktopPluginAsync(string id) => UpdateDesktopPluginAsync(id, interactive: true);

    private async Task<string> UpdateDesktopPluginAsync(string id, bool interactive)
    {
        if (checkingPluginUpdate || forceClose || desktopPluginUpdates?.GetValueOrDefault(id) is not { } store) return "";
        checkingPluginUpdate = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            if (store.RestartRequired || store.PendingVersion is not null)
            {
                if (!interactive) return "";
                if (!store.RestartRequired && plugins?.IsEnabledForNextStart(id)==false)
                    return $"请先启用{store.Channel.Name}，再重启 WPF 应用更新。";
                if (DataContext is not ShellViewModel { State.IsIdle: true })
                    return "请先完成当前操作，再重启 WPF。";
                var executable = Path.Combine(AppContext.BaseDirectory, DesktopRelease.Executable);
                if (!File.Exists(executable)) return "请关闭并重新打开 WPF。";
                ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(executable);
                Close();
                return "";
            }

            var status = plugins?.Statuses.SingleOrDefault(plugin => plugin.Id == id);
            if (status is not { State: PluginState.Started } || !Version.TryParse(status.Version, out var current))
                return $"请先启用并启动{store.Channel.Name}插件。";
            var service = DesktopPluginReleaseService.Shared;
            var release = await service.CheckAsync(current, store, timeout.Token);
            if (release is null) return $"当前版本 {current}，未发现适用于此 WPF 版本的更新。";
            await service.DownloadAndStageAsync(release, current, store, timeout.Token);
            return $"{store.Channel.Name} {release.Version} 已下载，重启 WPF 后生效。";
        }
        catch (OperationCanceledException) when (taskPageLifetime.IsCancellationRequested) { return ""; }
        catch (Exception error)
        {
            return error is System.Text.Json.JsonException
                ? "GitHub 发行信息或插件更新记录无法读取。"
                : DesktopUpdateService.DescribeFailure(error);
        }
        finally { checkingPluginUpdate = false; }
    }
}
