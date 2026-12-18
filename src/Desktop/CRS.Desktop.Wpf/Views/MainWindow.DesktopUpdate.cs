using System.Windows;
using System.Windows.Automation;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using MessageBox = System.Windows.MessageBox;

namespace CRS.DesktopClient.Views;

public partial class MainWindow
{
    private const string DesktopUpdateTitle = "桌面更新";
    private const string CheckUpdatesText = "检查更新";
    public static readonly DependencyProperty DesktopUpdateActionTextProperty = DependencyProperty.Register(
        nameof(DesktopUpdateActionText), typeof(string), typeof(MainWindow), new PropertyMetadata(CheckUpdatesText));
    public static readonly DependencyProperty CanUseDesktopUpdateProperty = DependencyProperty.Register(
        nameof(CanUseDesktopUpdate), typeof(bool), typeof(MainWindow), new PropertyMetadata(true));

    public string DesktopUpdateActionText => (string)GetValue(DesktopUpdateActionTextProperty);
    public bool CanUseDesktopUpdate => (bool)GetValue(CanUseDesktopUpdateProperty);
    private DownloadedDesktopUpdate? readyDesktopUpdate;
    private DesktopRelease? availableDesktopUpdate;

    internal Task CheckDesktopUpdateOnStartupAsync() => CheckAndDownloadDesktopUpdateAsync(null);

    private async void OnDesktopUpdate(object sender, RoutedEventArgs e) => await RunDesktopUpdateAsync(this);

    internal async Task RunDesktopUpdateAsync(Window promptOwner)
    {
        if (!CanUseDesktopUpdate || forceClose || DataContext is not ShellViewModel { State.IsIdle: true }) return;
        CloseCompactNavigation();
        if (readyDesktopUpdate is { } download)
            await InstallDesktopUpdateAsync(download, promptOwner);
        else
            await CheckAndDownloadDesktopUpdateAsync(promptOwner);
    }

    private async Task CheckAndDownloadDesktopUpdateAsync(Window? promptOwner)
    {
        if (!CanUseDesktopUpdate || forceClose) return;
        SetValue(CanUseDesktopUpdateProperty, false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            SetDesktopUpdateStatus("正在检查更新…");
            var update = DesktopUpdateService.Shared;
            var check = availableDesktopUpdate is { } known ? new DesktopUpdateCheck(known) : await update.CheckAsync(timeout.Token);
            if (forceClose) return;
            if (check.ManualPage is not null)
            {
                if (promptOwner is not null)
                {
                    var message = check.PublicVersion is { } version
                        ? $"发现桌面版本 {version}，暂时无法核实安装包。请稍后重试。"
                        : "GitHub 更新接口暂时受限，暂时无法确认是否有桌面新版。";
                    MessageBox.Show(UpdateDialogOwner(promptOwner),message,DesktopUpdateTitle);
                }
                return;
            }
            var release = check.Release;
            if (release is null)
            {
                if (promptOwner is not null)
                    MessageBox.Show(UpdateDialogOwner(promptOwner),
                        $"当前版本 {DesktopUpdateService.CurrentVersion}，未发现可安装的正式新版。", DesktopUpdateTitle);
                return;
            }

            if(update.UsesMachineInstaller && promptOwner is null)
            {
                availableDesktopUpdate=release;
                return;
            }
            if(update.UsesMachineInstaller && promptOwner is not null && availableDesktopUpdate is null &&
                MessageBox.Show(UpdateDialogOwner(promptOwner),$"发现小财牛 {release.Version}。是否下载并安装？\n\n安装时请在 Windows 管理员提示中确认。",
                    DesktopUpdateTitle,MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)
            {
                availableDesktopUpdate=release;
                return;
            }
            SetDesktopUpdateStatus($"正在下载 {release.Version}…");
            readyDesktopUpdate = update.UsesMachineInstaller
                ? await update.DownloadInstallerAsync(release,timeout.Token)
                : await update.DownloadUpdateAsync(release,timeout.Token);
            availableDesktopUpdate=null;
        }
        catch (Exception error)
        {
            if (promptOwner is not null && !forceClose)ShowDesktopUpdateError(UpdateDialogOwner(promptOwner),error);
        }
        finally { FinishDesktopUpdate(); }
        if(promptOwner is not null && readyDesktopUpdate is { } download && !forceClose)
            await InstallDesktopUpdateAsync(download,promptOwner);
    }

    private async Task InstallDesktopUpdateAsync(DownloadedDesktopUpdate download, Window promptOwner)
    {
        if (DataContext is not ShellViewModel shell || !shell.State.IsIdle) return;
        SetValue(CanUseDesktopUpdateProperty, false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var release = download.Release;
            var confirmation = $"小财牛 {release.Version} 已下载并校验。安装完成后关闭当前窗口并打开新版。";
            if (!download.MachineInstaller && MessageBox.Show(UpdateDialogOwner(promptOwner), confirmation, DesktopUpdateTitle,
                    MessageBoxButton.YesNo, MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            if(forceClose || !shell.State.IsIdle)return;

            SetDesktopUpdateStatus($"正在安装 {release.Version}…");
            var executable = await Task.Run(() => DesktopUpdateService.Shared.InstallAsync(download, timeout.Token));
            readyDesktopUpdate = null;
            if (forceClose) return;
            if (!shell.State.IsIdle)
            {
                MessageBox.Show(UpdateDialogOwner(promptOwner),
                    "新版已安装。请完成当前操作并关闭窗口，再从开始菜单打开“小财牛 (CRSTool)”。", DesktopUpdateTitle);
                return;
            }
            ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(executable);
            Close();
        }
        catch (Exception error)
        {
            if(error is System.IO.InvalidDataException)readyDesktopUpdate=null;
            if (!forceClose) ShowDesktopUpdateError(UpdateDialogOwner(promptOwner), error);
        }
        finally { FinishDesktopUpdate(); }
    }

    private void FinishDesktopUpdate()
    {
        if (forceClose) return;
        SetDesktopUpdateStatus(readyDesktopUpdate is { } ready ? $"安装更新 {ready.Release.Version}" :
            availableDesktopUpdate is { } available ? $"下载安装更新 {available.Version}" : CheckUpdatesText);
        SetValue(CanUseDesktopUpdateProperty, true);
    }

    private void SetDesktopUpdateStatus(string status)
    {
        SetValue(DesktopUpdateActionTextProperty, status);
        DesktopUpdateItem.Content = status;
        DesktopUpdateItem.ToolTip = status;
        AutomationProperties.SetName(DesktopUpdateItem, status);
    }

    private Window UpdateDialogOwner(Window preferred) =>
        preferred != this && preferred.IsVisible ? preferred : OwnedWindows.OfType<SettingsWindow>().FirstOrDefault(x => x.IsVisible) ?? (Window)this;

    private static void ShowDesktopUpdateError(Window owner, Exception error) =>
        MessageBox.Show(owner, DesktopUpdateService.DescribeFailure(error), DesktopUpdateTitle,
            MessageBoxButton.OK, MessageBoxImage.Warning);

}
