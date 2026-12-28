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
    public static readonly DependencyProperty DesktopUpdateDetailTextProperty = DependencyProperty.Register(
        nameof(DesktopUpdateDetailText), typeof(string), typeof(MainWindow),
        new PropertyMetadata("自动检查桌面更新。"));
    public static readonly DependencyProperty CanUseDesktopUpdateProperty = DependencyProperty.Register(
        nameof(CanUseDesktopUpdate), typeof(bool), typeof(MainWindow), new PropertyMetadata(true));
    public static readonly DependencyProperty DesktopStartupDetailProperty = DependencyProperty.Register(
        nameof(DesktopStartupDetail), typeof(string), typeof(MainWindow));

    public string? DesktopStartupDetail => (string?)GetValue(DesktopStartupDetailProperty);
    public string DesktopUpdateActionText => (string)GetValue(DesktopUpdateActionTextProperty);
    public string DesktopUpdateDetailText => (string)GetValue(DesktopUpdateDetailTextProperty);
    public bool CanUseDesktopUpdate => (bool)GetValue(CanUseDesktopUpdateProperty);
    private static readonly DesktopUpdateInstallGate desktopInstallGate = DesktopUpdateInstallGate.ForCurrentUser();
    private DownloadedDesktopUpdate? readyDesktopUpdate;
    private DesktopRelease? availableDesktopUpdate;
    private string? desktopUpdateFailure;
    private string desktopUpdateNotice = "自动检查桌面更新。";

    internal async Task CheckDesktopUpdateOnStartupAsync()
    {
        if (System.Windows.Application.Current is App app)
            SetValue(DesktopStartupDetailProperty, app.StartupDetail);
        if (System.Windows.Application.Current is App { IsStartupRecovery: true })
        {
            SetDesktopUpdateStatus(CheckUpdatesText, "新版在显示认证窗口前退出，已恢复原版本。可手动检查更新。");
            return;
        }
        // The elevated installer can finish safely after a workspace is locked.
        // The next authenticated workspace resumes the restart instead of starting a duplicate installer.
        if (desktopInstallGate.IsInstalling || desktopInstallGate.InstalledUpdate is not null)
        {
            SetValue(CanUseDesktopUpdateProperty, false);
            try
            {
                SetDesktopUpdateStatus("更新中…", "等待已启动的管理员安装程序完成。");
                await DesktopUpdateInstallGate.WaitForReadyAsync(() => !desktopInstallGate.IsInstalling, taskPageLifetime.Token);
                if (desktopInstallGate.InstalledUpdate is { } installed && DataContext is ShellViewModel shell)
                {
                    await RestartAfterAutomaticDesktopUpdateAsync(shell, installed.Version, installed.Executable);
                    return;
                }
            }
            catch (OperationCanceledException) when (taskPageLifetime.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (!forceClose) RecordDesktopUpdateError(error);
                return;
            }
            finally { FinishDesktopUpdate(); }
        }
        await CheckAndDownloadDesktopUpdateAsync(null);
    }

    private async void OnDesktopUpdate(object sender, RoutedEventArgs e) => await RunDesktopUpdateAsync(this);

    internal async Task RunDesktopUpdateAsync(Window promptOwner)
    {
        if (!CanUseDesktopUpdate || forceClose || DataContext is not ShellViewModel { State.IsIdle: true }) return;
        CloseCompactNavigation();
        if (desktopInstallGate.InstalledUpdate is { } installed && System.IO.File.Exists(installed.Executable))
        {
            desktopUpdateFailure = null;
            try
            {
                ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(installed.Executable, installed.Version);
                Close();
            }
            catch (Exception error)
            {
                if (!forceClose) RecordDesktopUpdateError(error);
                FinishDesktopUpdate();
            }
            return;
        }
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
        desktopUpdateFailure = null;
        desktopUpdateNotice = "自动检查桌面更新。";
        var downloading = false;
        try
        {
            SetDesktopUpdateStatus("检查中…", $"当前版本 {DesktopUpdateService.CurrentVersion}，正在检查正式更新。");
            var update = DesktopUpdateService.Shared;
            var check = availableDesktopUpdate is { } known ? new DesktopUpdateCheck(known) : await update.CheckAsync(timeout.Token);
            if (forceClose) return;
            if (check.ManualPage is not null)
            {
                desktopUpdateFailure = check.PublicVersion is { } version
                    ? $"发现桌面版本 {version}，暂时无法核实安装包。请稍后重试。"
                    : "GitHub 更新接口暂时受限，无法确认是否有桌面新版。请稍后重试。";
                return;
            }
            var release = check.Release;
            if (release is null)
            {
                desktopUpdateNotice = $"当前版本 {DesktopUpdateService.CurrentVersion}，未发现可安装的正式新版。";
                return;
            }
            availableDesktopUpdate = release;
            downloading = true;
            SetDesktopUpdateStatus("下载中…", $"版本 {release.Version}：正在准备下载。");
            var progress = new Progress<DesktopDownloadProgress>(value =>
            {
                if (downloading && !forceClose)
                    SetDesktopUpdateStatus(value.Verifying ? "校验中…" : "下载中…", value.Describe(release.Version));
            });
            readyDesktopUpdate = update.UsesMachineInstaller
                ? await update.DownloadInstallerAsync(release,timeout.Token,progress)
                : await update.DownloadUpdateAsync(release,timeout.Token,progress);
            availableDesktopUpdate=null;
        }
        catch (Exception error)
        {
            if (!forceClose && !taskPageLifetime.IsCancellationRequested) RecordDesktopUpdateError(error);
        }
        finally { downloading = false; FinishDesktopUpdate(); }
        if (readyDesktopUpdate is { } download && !forceClose)
        {
            if (promptOwner is not null)
                await InstallDesktopUpdateAsync(download, promptOwner);
            else if (desktopInstallGate.CanAttemptAutomatically(download))
                await InstallDesktopUpdateAsync(download, this, automatic: true);
        }
    }

    private async Task InstallDesktopUpdateAsync(DownloadedDesktopUpdate download, Window promptOwner, bool automatic = false)
    {
        if (DataContext is not ShellViewModel shell || forceClose || (!download.MachineInstaller && !shell.State.IsIdle)) return;
        if (automatic && !desktopInstallGate.CanAttemptAutomatically(download)) return;
        SetValue(CanUseDesktopUpdateProperty, false);
        var acquired = false;
        desktopUpdateFailure = null;
        try
        {
            var release = download.Release;
            if (automatic)
            {
                SetDesktopUpdateStatus("等待更新", $"版本 {release.Version} 已下载并校验，空闲后安装。");
                await DesktopUpdateInstallGate.WaitForReadyAsync(() => IsAutomaticDesktopUpdateReady(shell), taskPageLifetime.Token);
            }
            else if (download.MachineInstaller && !shell.State.IsIdle)
            {
                SetDesktopUpdateStatus("等待更新", $"版本 {release.Version} 已下载并校验，空闲后安装。");
                await shell.State.WaitForIdleAsync(taskPageLifetime.Token);
            }
            var confirmation = $"小财牛 {release.Version} 已下载并校验。安装完成后关闭当前窗口并打开新版。";
            if (!download.MachineInstaller && MessageBox.Show(UpdateDialogOwner(promptOwner), confirmation, DesktopUpdateTitle,
                    MessageBoxButton.YesNo, MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            if(forceClose || !shell.State.IsIdle || !desktopInstallGate.TryBegin(download, automatic))return;
            acquired = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));

            SetDesktopUpdateStatus("更新中…", $"版本 {release.Version}：正在安装，请按 Windows 提示完成必要的管理员授权。");
            var executable = await Task.Run(() => DesktopUpdateService.Shared.InstallAsync(download, timeout.Token));
            desktopInstallGate.RecordInstalled(download, executable);
            readyDesktopUpdate = null;
            if (forceClose) return;
            if (automatic)
            {
                await RestartAfterAutomaticDesktopUpdateAsync(shell, release.Version, executable);
                return;
            }
            if (!shell.State.IsIdle)
            {
                desktopUpdateNotice = $"版本 {release.Version} 已安装，请在当前操作结束后重启更新。";
                return;
            }
            ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(executable, release.Version);
            Close();
        }
        catch (Exception error)
        {
            if (!forceClose && !taskPageLifetime.IsCancellationRequested) RecordDesktopUpdateError(error);
            if(error is System.IO.InvalidDataException)readyDesktopUpdate=null;
        }
        finally
        {
            if (acquired) desktopInstallGate.End();
            FinishDesktopUpdate();
        }
    }

    private async Task RestartAfterAutomaticDesktopUpdateAsync(ShellViewModel shell, Version version, string executable)
    {
        SetDesktopUpdateStatus("等待重启", $"版本 {version} 已安装，空闲后自动重启。");
        await DesktopUpdateInstallGate.WaitForReadyAsync(() => IsAutomaticDesktopUpdateReady(shell), taskPageLifetime.Token);
        if (forceClose) return;
        if (!System.IO.File.Exists(executable))
            throw new InvalidOperationException("未找到已安装的新版本，请从开始菜单打开小财牛。");
        ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(executable, version);
        Close();
    }

    // Automatic work must not interrupt active business commands, plugin startup/updates
    // or a modal edit dialog. The workspace lifetime cancels the wait on lock/close.
    private bool IsAutomaticDesktopUpdateReady(ShellViewModel shell) =>
        !forceClose && ReferenceEquals(DataContext, shell) && IsVisible && IsEnabled &&
        shell.State.IsIdle && shell.AiAssistant.CanEditDraft && !checkingPluginUpdate && (pluginStartup?.IsCompleted ?? true) &&
        backgroundServiceModel is not { Busy: true } && backgroundServiceModel is not { IsInstallingWorkerUpdate: true } &&
        !OwnedWindows.Cast<Window>().Any(window => window.IsVisible);

    private void FinishDesktopUpdate()
    {
        if (forceClose) return;
        if (desktopUpdateFailure is { } failure)
            SetDesktopUpdateStatus("重试更新", failure);
        else if (desktopInstallGate.InstalledUpdate is { } installed && System.IO.File.Exists(installed.Executable))
            SetDesktopUpdateStatus("重启更新", $"版本 {installed.Version} 已安装，点击重启应用更新。");
        else if (readyDesktopUpdate is { } ready)
            SetDesktopUpdateStatus("安装更新", $"版本 {ready.Release.Version} 已下载并校验，点击安装。");
        else if (availableDesktopUpdate is { } available)
            SetDesktopUpdateStatus("下载更新", $"版本 {available.Version} 可下载，点击重试。");
        else
            SetDesktopUpdateStatus(CheckUpdatesText, desktopUpdateNotice);
        SetValue(CanUseDesktopUpdateProperty, true);
    }

    private void SetDesktopUpdateStatus(string status, string detail)
    {
        SetValue(DesktopUpdateActionTextProperty, status);
        SetValue(DesktopUpdateDetailTextProperty, detail);
        DesktopUpdateItem.Content = status;
        if (DesktopUpdateItem.ToolTip is System.Windows.Controls.TextBlock tip)
            tip.Text = detail;
        else
            DesktopUpdateItem.ToolTip = new System.Windows.Controls.TextBlock
            {
                Text = detail, TextWrapping = TextWrapping.Wrap, MaxWidth = 420
            };
        AutomationProperties.SetName(DesktopUpdateItem, status);
        AutomationProperties.SetHelpText(DesktopUpdateItem, detail);
    }

    private void RecordDesktopUpdateError(Exception error)
    {
        Composition.DesktopComposition.LogFailure("桌面更新", error);
        var version = readyDesktopUpdate?.Release.Version ?? availableDesktopUpdate?.Version ?? desktopInstallGate.InstalledUpdate?.Version;
        var context = version is null ? $"当前版本 {DesktopUpdateService.CurrentVersion}：" : $"版本 {version}：";
        desktopUpdateFailure = context + DesktopUpdateService.DescribeFailure(error);
    }
    private Window UpdateDialogOwner(Window preferred) =>
        preferred != this && preferred.IsVisible ? preferred : OwnedWindows.OfType<SettingsWindow>().FirstOrDefault(x => x.IsVisible) ?? (Window)this;

}
