using System.Diagnostics;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.DesktopClient.Services;

namespace CRS.DesktopClient.ViewModels;

public partial class BackgroundServiceViewModel
{
    private readonly WorkerUpdateService updateService;
    private WorkerUpdateResult? updateResult;
    private PreparedWorkerUpdate? preparedUpdate;
    private Version? installedWorkerVersion;
    private DateTimeOffset? lastGitHubCheck;
    private Uri githubReleasePage = WorkerUpdateService.DefaultReleasePage;

    [ObservableProperty] private string gitHubUpdateStatus = "尚未检查 GitHub 发行。";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CheckWorkerUpdatesCommand)),
        NotifyCanExecuteChangedFor(nameof(InstallWorkerUpdateCommand))]
    private bool isCheckingWorkerUpdates;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CheckWorkerUpdatesCommand)),
        NotifyCanExecuteChangedFor(nameof(InstallWorkerUpdateCommand))]
    private bool isInstallingWorkerUpdate;

    internal async Task OpenServiceStatusAsync()
    {
        await ReadServiceHealthAsync();
        if ((lastGitHubCheck is null || DateTimeOffset.UtcNow - lastGitHubCheck >= TimeSpan.FromMinutes(15)) &&
            CheckWorkerUpdatesCommand.CanExecute(null))
            await CheckWorkerUpdatesCommand.ExecuteAsync(null);
    }

    private bool CanCheckWorkerUpdates() => !IsCheckingWorkerUpdates && !IsInstallingWorkerUpdate && !lifetime.IsCancellationRequested;

    [RelayCommand(CanExecute = nameof(CanCheckWorkerUpdates))]
    private async Task CheckWorkerUpdatesAsync()
    {
        if (!CanCheckWorkerUpdates()) return;
        IsCheckingWorkerUpdates = true;
        GitHubUpdateStatus = "正在检查 GitHub 发行……";
        try
        {
            var result = await updateService.CheckAsync(installedWorkerVersion, lifetime);
            if (result.State != WorkerUpdateState.Cancelled)
            {
                ApplyUpdateResult(result);
                if (result is { CanInstall: true, Release: { UsesSetup: true } release })
                    await PrepareUpdateAsync(result, release);
                else
                    Interlocked.Exchange(ref preparedUpdate, null)?.Dispose();
                lastGitHubCheck = result.State is WorkerUpdateState.RateLimited
                    or WorkerUpdateState.CheckUnavailable
                    or WorkerUpdateState.InvalidResponse
                    or WorkerUpdateState.EnvironmentCheckFailed
                    or WorkerUpdateState.TimedOut
                    ? null
                    : DateTimeOffset.UtcNow;
            }
        }
        finally
        {
            IsCheckingWorkerUpdates = false;
        }
    }

    private async Task PrepareUpdateAsync(WorkerUpdateResult result, WorkerGitHubRelease release)
    {
        if (preparedUpdate?.Release != release)
        {
            Interlocked.Exchange(ref preparedUpdate, null)?.Dispose();
            GitHubUpdateStatus = $"正在下载后台 {release.Version}……";
            try
            {
                var prepared = await updateService.PrepareAsync(release, lifetime);
                Interlocked.Exchange(ref preparedUpdate, prepared)?.Dispose();
                if (lifetime.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref preparedUpdate, null)?.Dispose();
                    return;
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                or UnauthorizedAccessException or OperationCanceledException)
            {
                GitHubUpdateStatus = $"后台 {release.Version} 下载未完成。可点击「安装更新」重试。";
                return;
            }
        }
        ApplyUpdateResult(result with { Message = $"后台 {release.Version} 已下载，可确认安装。" });
    }

    private bool CanInstallWorkerUpdate() =>
        !IsCheckingWorkerUpdates && !IsInstallingWorkerUpdate && !lifetime.IsCancellationRequested &&
        updateResult?.CanInstall == true;

    private void SetInstalledWorkerVersion(string? version)
    {
        installedWorkerVersion = Version.TryParse(version, out var parsed) ? parsed : null;
        if (updateResult?.Check is { } check && !IsCheckingWorkerUpdates && !IsInstallingWorkerUpdate)
            ApplyUpdateResult(updateService.Evaluate(check, installedWorkerVersion));
        else
            InstallWorkerUpdateCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanInstallWorkerUpdate))]
    private async Task InstallWorkerUpdateAsync()
    {
        var availability = updateResult;
        if (!CanInstallWorkerUpdate() || availability?.Check is not { } check) return;
        IsInstallingWorkerUpdate = true;
        try
        {
            // 安装前重新读取后台版本，避免使用过期的可安装状态。
            await ReadServiceHealthAsync();
            lifetime.ThrowIfCancellationRequested();

            var readiness = updateService.Evaluate(check, installedWorkerVersion);
            ApplyUpdateResult(readiness);
            if (!readiness.CanInstall) return;

            using var prepared = Interlocked.Exchange(ref preparedUpdate, null);
            var progress = new Progress<WorkerUpdateResult>(ApplyUpdateResult);
            var result = await updateService.InstallAsync(readiness, installedWorkerVersion, lifetime, progress, prepared);
            ApplyUpdateResult(result);

            if (result.State == WorkerUpdateState.Installed)
            {
                // 安装程序退出不等于服务已成功启动，必须重新读取健康快照确认。
                var response = await ReadServiceHealthAsync();
                ApplyUpdateResult(updateService.VerifyInstallation(
                    result, installedWorkerVersion, response?.Health?.State == "Running"));
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            IsInstallingWorkerUpdate = false;
        }
    }

    private void ApplyUpdateResult(WorkerUpdateResult result)
    {
        updateResult = result;
        githubReleasePage = result.ReleasePage ?? WorkerUpdateService.DefaultReleasePage;
        if (result.State != WorkerUpdateState.Cancelled && !string.IsNullOrWhiteSpace(result.Message))
            GitHubUpdateStatus = result.State == WorkerUpdateState.UpdateAvailable && preparedUpdate?.Release is { } prepared &&
                prepared == result.Release ? $"后台 {prepared.Version} 已下载，可确认安装。" : result.Message;
        InstallWorkerUpdateCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenGitHubReleasePage()
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(githubReleasePage.AbsoluteUri) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            GitHubUpdateStatus = "无法打开 GitHub 发布页，请检查默认浏览器设置。";
        }
    }
}
