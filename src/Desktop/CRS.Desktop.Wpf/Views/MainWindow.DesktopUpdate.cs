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
    private static readonly DesktopUpdateInstallGate desktopInstallGate = new();
    private DownloadedDesktopUpdate? readyDesktopUpdate;
    private DesktopRelease? availableDesktopUpdate;

    internal async Task CheckDesktopUpdateOnStartupAsync()
    {
        // The elevated installer can finish safely after a workspace is locked.
        // The next authenticated workspace resumes the restart instead of starting a duplicate installer.
        if (desktopInstallGate.IsInstalling || desktopInstallGate.InstalledUpdate is not null)
        {
            SetValue(CanUseDesktopUpdateProperty, false);
            try
            {
                SetDesktopUpdateStatus("等待桌面更新完成…");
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
                if (!forceClose) ShowDesktopUpdateError(this, error);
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

            availableDesktopUpdate = release;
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
        try
        {
            var release = download.Release;
            if (automatic)
            {
                SetDesktopUpdateStatus($"等待空闲后更新 {release.Version}");
                await DesktopUpdateInstallGate.WaitForReadyAsync(() => IsAutomaticDesktopUpdateReady(shell), taskPageLifetime.Token);
            }
            else if (download.MachineInstaller && !shell.State.IsIdle)
            {
                SetDesktopUpdateStatus($"等待空闲后更新 {release.Version}");
                await shell.State.WaitForIdleAsync(taskPageLifetime.Token);
            }
            var confirmation = $"小财牛 {release.Version} 已下载并校验。安装完成后关闭当前窗口并打开新版。";
            if (!download.MachineInstaller && MessageBox.Show(UpdateDialogOwner(promptOwner), confirmation, DesktopUpdateTitle,
                    MessageBoxButton.YesNo, MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            if(forceClose || !shell.State.IsIdle || !desktopInstallGate.TryBegin(download, automatic))return;
            acquired = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));

            SetDesktopUpdateStatus($"正在安装 {release.Version}…");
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
            if (!forceClose && !taskPageLifetime.IsCancellationRequested) ShowDesktopUpdateError(UpdateDialogOwner(promptOwner), error);
        }
        finally
        {
            if (acquired) desktopInstallGate.End();
            FinishDesktopUpdate();
        }
    }

    private async Task RestartAfterAutomaticDesktopUpdateAsync(ShellViewModel shell, Version version, string executable)
    {
        SetDesktopUpdateStatus($"已安装 {version}，等待空闲重启");
        await DesktopUpdateInstallGate.WaitForReadyAsync(() => IsAutomaticDesktopUpdateReady(shell), taskPageLifetime.Token);
        if (forceClose) return;
        if (!System.IO.File.Exists(executable))
            throw new InvalidOperationException("未找到已安装的新版本，请从开始菜单打开小财牛。");
        ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(executable);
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
