using System.ComponentModel;
using System.Diagnostics;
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
    private DesktopRelease? machineDesktopUpdate;

    internal Task CheckDesktopUpdateOnStartupAsync() => CheckAndDownloadDesktopUpdateAsync(null);

    private async void OnDesktopUpdate(object sender, RoutedEventArgs e) => await RunDesktopUpdateAsync(this);

    internal async Task RunDesktopUpdateAsync(Window promptOwner)
    {
        if (!CanUseDesktopUpdate || forceClose || DataContext is not ShellViewModel { State.IsIdle: true }) return;
        CloseCompactNavigation();
        if(machineDesktopUpdate is { } machine)
            OfferDesktopReleasePage(UpdateDialogOwner(promptOwner),$"发现桌面版本 {machine.Version}。请使用发行页的安装程序更新系统目录中的版本。",machine.Page);
        else if (readyDesktopUpdate is { } download)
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
        DesktopRelease? release = null;
        try
        {
            SetDesktopUpdateStatus("正在检查更新…");
            var update = DesktopUpdateService.Shared;
            var check = await update.CheckAsync(timeout.Token);
            if (forceClose) return;
            if (check.ManualPage is { } page)
            {
                if (promptOwner is not null)
                {
                    var message = check.PublicVersion is { } version
                        ? $"GitHub 更新接口暂时受限。公开发行订阅中有桌面版本 {version}，请到发行页核对。"
                        : "GitHub 更新接口暂时受限，暂时无法确认是否有桌面新版。";
                    OfferDesktopReleasePage(UpdateDialogOwner(promptOwner), message, page);
                }
                return;
            }
            release = check.Release;
            if (release is null)
            {
                if (promptOwner is not null)
                    MessageBox.Show(UpdateDialogOwner(promptOwner),
                        $"当前版本 {DesktopUpdateService.CurrentVersion}，未发现可安装的正式新版。", DesktopUpdateTitle);
                return;
            }

            if(update.UsesMachineInstaller)
            {
                machineDesktopUpdate=release;
                if(promptOwner is not null)
                    OfferDesktopReleasePage(UpdateDialogOwner(promptOwner),$"发现桌面版本 {release.Version}。请使用发行页的安装程序更新系统目录中的版本。",release.Page);
                return;
            }
            SetDesktopUpdateStatus($"正在下载 {release.Version}…");
            readyDesktopUpdate = await update.DownloadUpdateAsync(release, timeout.Token);
        }
        catch (Exception error)
        {
            if (promptOwner is not null && !forceClose)
            {
                var owner = UpdateDialogOwner(promptOwner);
                if (release is not null && DesktopUpdateService.IsGitHubRestriction(error))
                    OfferDesktopReleasePage(owner, $"GitHub 暂时限制了桌面版本 {release.Version} 的更新文件下载。", release.Page);
                else
                    ShowDesktopUpdateError(owner, error);
            }
        }
        finally { FinishDesktopUpdate(); }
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
            var confirmation = $"小财牛 {release.Version} 已下载。安装完成后关闭当前窗口并打开新版。\n\n发行说明 {release.Page}";
            if (MessageBox.Show(UpdateDialogOwner(promptOwner), confirmation, DesktopUpdateTitle, MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes || forceClose || !shell.State.IsIdle) return;

            readyDesktopUpdate = null;
            SetDesktopUpdateStatus($"正在安装 {release.Version}…");
            var executable = await Task.Run(() => DesktopUpdateService.Shared.InstallAsync(download, timeout.Token));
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
            if (!forceClose) ShowDesktopUpdateError(UpdateDialogOwner(promptOwner), error);
        }
        finally { FinishDesktopUpdate(); }
    }

    private void FinishDesktopUpdate()
    {
        if (forceClose) return;
        SetDesktopUpdateStatus(machineDesktopUpdate is { } machine?$"查看更新 {machine.Version}":
            readyDesktopUpdate is { } ready ? $"安装更新 {ready.Release.Version}" : CheckUpdatesText);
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

    private static void OfferDesktopReleasePage(Window owner, string message, string page)
    {
        if (MessageBox.Show(owner, $"{message}\n\n是否打开发行页？", DesktopUpdateTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(owner, $"无法打开浏览器，请访问以下发行页。\n\n{page}",
                DesktopUpdateTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
