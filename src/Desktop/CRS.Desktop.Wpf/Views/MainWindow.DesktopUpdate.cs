using System.Windows;
using System.Windows.Automation;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using MessageBox = System.Windows.MessageBox;

namespace CRS.DesktopClient.Views;

public partial class MainWindow
{
    private const string DesktopUpdateTitle = "桌面更新";
    private bool desktopUpdateRunning;
    private DownloadedDesktopUpdate? readyDesktopUpdate;

    internal Task CheckDesktopUpdateOnStartupAsync() => CheckAndDownloadDesktopUpdateAsync(interactive: false);

    private async void OnDesktopUpdate(object sender, RoutedEventArgs e)
    {
        if (desktopUpdateRunning || forceClose) return;
        CloseCompactNavigation();
        if (readyDesktopUpdate is { } download)
            await InstallDesktopUpdateAsync(download);
        else
            await CheckAndDownloadDesktopUpdateAsync(interactive: true);
    }

    private async Task CheckAndDownloadDesktopUpdateAsync(bool interactive)
    {
        if (desktopUpdateRunning || forceClose) return;
        desktopUpdateRunning = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            SetDesktopUpdateStatus("正在检查桌面更新…");
            var update = DesktopUpdateService.Shared;
            var release = await update.CheckAsync(timeout.Token);
            if (forceClose) return;
            if (release is null)
            {
                if (interactive)
                    MessageBox.Show(this, $"当前版本 {DesktopUpdateService.CurrentVersion}，未发现可安装的正式新版。", DesktopUpdateTitle);
                return;
            }

            SetDesktopUpdateStatus($"正在下载 {release.Version}…");
            readyDesktopUpdate = await update.DownloadUpdateAsync(release, timeout.Token);
        }
        catch (Exception error)
        {
            if (interactive && !forceClose) ShowDesktopUpdateError(error);
        }
        finally { FinishDesktopUpdate(); }
    }

    private async Task InstallDesktopUpdateAsync(DownloadedDesktopUpdate download)
    {
        if (DataContext is not ShellViewModel shell || !shell.State.IsIdle) return;
        desktopUpdateRunning = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var release = download.Release;
            var confirmation = $"小财牛 {release.Version} 已下载。安装完成后关闭当前窗口并打开新版。\n\n发行说明 {release.Page}";
            if (MessageBox.Show(this, confirmation, DesktopUpdateTitle, MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes || forceClose || !shell.State.IsIdle) return;

            readyDesktopUpdate = null;
            SetDesktopUpdateStatus($"正在安装 {release.Version}…");
            var executable = await Task.Run(() => DesktopUpdateService.Shared.InstallAsync(download, timeout.Token));
            if (forceClose) return;
            if (!shell.State.IsIdle)
            {
                MessageBox.Show(this, "新版已安装。请完成当前操作并关闭窗口，再从开始菜单打开“小财牛 (CRSTool)”。", DesktopUpdateTitle);
                return;
            }
            ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(executable);
            Close();
        }
        catch (Exception error)
        {
            if (!forceClose) ShowDesktopUpdateError(error);
        }
        finally { FinishDesktopUpdate(); }
    }

    private void FinishDesktopUpdate()
    {
        desktopUpdateRunning = false;
        if (forceClose) return;
        SetDesktopUpdateStatus(readyDesktopUpdate is { } ready ? $"安装更新 {ready.Release.Version}" : "检查桌面更新");
    }

    private void SetDesktopUpdateStatus(string status)
    {
        DesktopUpdateItem.Content = status;
        DesktopUpdateItem.ToolTip = status;
        AutomationProperties.SetName(DesktopUpdateItem, status);
    }

    private void ShowDesktopUpdateError(Exception error) =>
        MessageBox.Show(this, DesktopUpdateService.DescribeFailure(error), DesktopUpdateTitle,
            MessageBoxButton.OK, MessageBoxImage.Warning);
}
