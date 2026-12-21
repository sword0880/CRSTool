using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Xml;
using CRS.Installer.Core.Packages;

namespace CRS.DesktopClient.Services;

/// <summary>后台更新统一状态；界面只消费结果，不自行解释网络、安装环境或文件生命周期。</summary>
internal enum WorkerUpdateState
{
    NoRelease,
    ReleaseInfoOnly,
    Current,
    InstalledVersionUnknown,
    UpdateAvailable,
    RateLimited,
    CheckUnavailable,
    InvalidResponse,
    EnvironmentCheckFailed,
    TimedOut,
    Cancelled,
    UnsupportedEnvironment,
    InstallerUnavailable,
    PublisherNotTrusted,
    Downloading,
    VerifyingDownload,
    Installing,
    Installed,
    InstallationVerified,
    VerificationPending,
    InstallCancelled,
    DownloadTimedOut,
    DownloadFailed,
    PackageRejected,
    InstallFailed
}

/// <summary>更新检查和安装共用的结果模型，保留发行信息供界面打开发布页及刷新安装能力。</summary>
internal sealed record WorkerUpdateResult(
    WorkerUpdateState State,
    string Message,
    WorkerGitHubCheck? Check = null,
    WorkerGitHubRelease? Release = null,
    Uri? ReleasePage = null,
    bool CanInstall = false,
    WorkerDownloadProgress? DownloadProgress = null);

/// <summary>更新环境快照；单元测试可注入确定性环境，生产环境始终读取本机真实状态。</summary>
internal sealed record WorkerUpdateEnvironment(bool SupportsPackage, bool HasInstaller, bool HasTrustedPublisher);

internal sealed record PreparedWorkerUpdate(WorkerGitHubRelease Release, string Path, TemporaryPackageLease? Lease = null) : IDisposable
{
    public void Dispose()
    {
        if (Lease is not null) Lease.Dispose();
        else WorkerUpdateService.DeleteTemporaryPackage(Path);
    }
}

/// <summary>
/// 统一协调后台更新检查、异常分类、安装环境校验、下载与安装。
/// WorkerGitHubReleases 只负责 GitHub 数据传输，WorkerReleaseInstaller 只负责本机维护程序。
/// </summary>
internal sealed class WorkerUpdateService
{
    internal static Uri DefaultReleasePage { get; } = new(WorkerGitHubReleases.ReleasesPage);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    private readonly WorkerGitHubReleases github;
    private readonly Func<WorkerUpdateEnvironment> readEnvironment;
    private readonly Func<WorkerGitHubRelease, string, Task<WorkerInstallResult>> installPackage;
    private readonly Func<string> createTemporaryPackagePath;
    private readonly TimeSpan downloadTimeout;
    private readonly bool useManagedTemporaryLease;

    internal WorkerUpdateService()
        : this(WorkerGitHubReleases.Shared, ReadEnvironment)
    {
    }

    internal WorkerUpdateService(
        WorkerGitHubReleases github,
        Func<WorkerUpdateEnvironment>? readEnvironment = null,
        Func<WorkerGitHubRelease, string, Task<WorkerInstallResult>>? installPackage = null,
        Func<string>? createTemporaryPackagePath = null,
        TimeSpan? downloadTimeout = null)
    {
        this.github = github;
        this.readEnvironment = readEnvironment ?? ReadEnvironment;
        this.installPackage = installPackage ?? WorkerReleaseInstaller.InstallAsync;
        useManagedTemporaryLease = createTemporaryPackagePath is null;
        this.createTemporaryPackagePath = createTemporaryPackagePath ??
            (() => Path.Combine(Path.GetTempPath(), $"CRS-Worker-{Guid.NewGuid():N}.zip"));
        this.downloadTimeout = downloadTimeout ?? DownloadTimeout;
        if (this.downloadTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(downloadTimeout), "下载超时必须大于零。");
    }

    /// <summary>检查 GitHub 发行并将异常归一化为界面可直接展示的状态。</summary>
    internal async Task<WorkerUpdateResult> CheckAsync(Version? installedVersion, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(CheckTimeout);
        WorkerGitHubCheck check;
        try
        {
            check = await github.CheckAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(WorkerUpdateState.Cancelled, string.Empty);
        }
        catch (OperationCanceledException)
        {
            return new(WorkerUpdateState.TimedOut, "GitHub 更新检查超时。请稍后重试或打开发布页查看。");
        }
        catch (HttpRequestException error) when (IsRateLimit(error))
        {
            return new(WorkerUpdateState.RateLimited, "GitHub 暂时限制发行查询。可打开发布页查看。");
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or XmlException or InvalidOperationException)
        {
            return new(WorkerUpdateState.InvalidResponse, "GitHub 返回的发行信息无法识别。可打开发布页查看。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return new(WorkerUpdateState.CheckUnavailable, "暂时无法连接 GitHub 检查发行。可打开发布页查看。");
        }

        return Evaluate(check, installedVersion);
    }

    /// <summary>根据已读取的发行信息和后台版本重新计算是否允许安装。</summary>
    internal WorkerUpdateResult Evaluate(WorkerGitHubCheck check, Version? installedVersion)
    {
        var releasePage = check.Installable?.Page
            ?? (check.Stable ?? check.Preview)?.Page
            ?? new Uri(WorkerGitHubReleases.ReleasesPage);

        if (check.Installable is not { } release)
        {
            if (check.Stable is { } kit && (kit.HasWindowsSetup || kit.HasWindowsDeployKit))
            {
                if (installedVersion is not null && installedVersion >= kit.Version)
                    return new(WorkerUpdateState.Current, $"后台已达到 GitHub 发布版本 {kit.DisplayVersion}。",
                        check, ReleasePage: kit.Page);
                return new(WorkerUpdateState.ReleaseInfoOnly,
                    kit.HasWindowsSetup
                        ? $"后台 {kit.DisplayVersion} 已发布。打开发布页下载并运行 CRS-Worker-Setup-x64.exe。"
                        : $"后台 {kit.DisplayVersion} 已发布。打开发布页下载 Windows 部署包，解压后按包内 README.md 安装。",
                    check, ReleasePage: kit.Page);
            }
            if (check.Stable is { } stable)
                return new(WorkerUpdateState.ReleaseInfoOnly,
                    check.FromPublicFeed
                        ? $"已读取 GitHub 后台 {stable.DisplayVersion} 的发布记录。API 暂时限流，安装包校验信息待确认。"
                        : $"已找到后台 {stable.DisplayVersion}。安装包或校验信息尚未齐备。",
                    check, ReleasePage: releasePage);
            if (check.Preview is { } preview)
                return new(WorkerUpdateState.ReleaseInfoOnly,
                    $"已找到后台 {preview.DisplayVersion} 开发预发行版。请在发布页下载并手动安装。",
                    check, ReleasePage: releasePage);
            return new(WorkerUpdateState.NoRelease,
                check.FromPublicFeed
                    ? "GitHub 公开发行订阅里暂未找到后台版本。"
                    : "GitHub 暂无可用的正式后台发行包。",
                check, ReleasePage: releasePage);
        }

        if (installedVersion is null)
            return new(WorkerUpdateState.InstalledVersionUnknown,
                $"GitHub 发布了 {release.Version}。当前后台版本未确认。",
                check, release, releasePage);

        if (release.Version <= installedVersion)
            return new(WorkerUpdateState.Current,
                $"后台已达到 GitHub 可安装版本 {release.Version}。",
                check, release, releasePage);

        WorkerUpdateEnvironment environment;
        try
        {
            environment = readEnvironment();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or Win32Exception or InvalidOperationException)
        {
            return new(WorkerUpdateState.EnvironmentCheckFailed,
                "无法读取本机后台更新安装环境。请检查系统权限和安装配置。",
                check, release, releasePage);
        }
        if (!environment.SupportsPackage)
            return new(WorkerUpdateState.UnsupportedEnvironment,
                $"发现后台更新 {release.Version}。当前发行支持 Windows x64。",
                check, release, releasePage);
        if (!release.UsesSetup && !environment.HasInstaller)
            return new(WorkerUpdateState.InstallerUnavailable,
                "桌面发行缺少 Worker 安装管理器，请使用完整桌面发行包。",
                check, release, releasePage);
        if (!release.UsesSetup && !environment.HasTrustedPublisher)
            return new(WorkerUpdateState.PublisherNotTrusted,
                $"发现后台更新 {release.Version}。请由管理员配置受信发布者后安装。",
                check, release, releasePage);

        return new(WorkerUpdateState.UpdateAvailable,
            $"发现后台更新 {release.Version}，可安装。",
            check, release, releasePage, CanInstall: true);
    }

    internal async Task<PreparedWorkerUpdate> PrepareAsync(WorkerGitHubRelease release, CancellationToken token,
        IProgress<WorkerUpdateResult>? progress = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(downloadTimeout);
        TemporaryPackageLease? lease = null;
        var path = useManagedTemporaryLease
            ? (lease = TemporaryPackageLease.Create("CRS-Worker", release.UsesSetup ? ".exe" : ".zip")).Path
            : createTemporaryPackagePath();
        try
        {
            await github.DownloadAsync(release, path, deadline.Token,
                value => ReportDownload(progress, release, null, value)).ConfigureAwait(false);
            return new(release, path, lease);
        }
        catch
        {
            if (lease is not null) lease.Dispose();
            else DeleteTemporaryPackage(path);
            throw;
        }
    }

    internal async Task<PreparedWorkerUpdate?> TryPrepareAsync(WorkerGitHubRelease release, CancellationToken token,
        IProgress<WorkerUpdateResult>? progress = null)
    {
        try { return await PrepareAsync(release, token, progress).ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
            or UnauthorizedAccessException or System.Security.SecurityException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>下载并协调后台安装；临时安装包由本服务创建并在所有退出路径中清理。</summary>
    internal async Task<WorkerUpdateResult> InstallAsync(
        WorkerUpdateResult availability,
        Version? installedVersion,
        CancellationToken cancellationToken,
        IProgress<WorkerUpdateResult>? progress = null, PreparedWorkerUpdate? prepared = null)
    {
        // Installation consumes the prepared download, including rejection/cancellation paths.
        // The caller may also dispose its reference; managed leases are idempotent.
        using var consumedPrepared = prepared;
        if (availability.Check is not { } check || availability.Release is not { } release)
            return new(WorkerUpdateState.NoRelease, "没有可安装的后台发行包。", availability.Check,
                ReleasePage: availability.ReleasePage);

        var readiness = Evaluate(check, installedVersion);
        if (!readiness.CanInstall) return readiness;

        string? packagePath = null;
        var installStarted = false;
        var borrowedPreparedPackage = false;
        TemporaryPackageLease? ownedLease = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(downloadTimeout);

            if (prepared?.Release == release && File.Exists(prepared.Path))
            {
                packagePath = prepared.Path;
                borrowedPreparedPackage = true;
            }
            else
            {
                if (useManagedTemporaryLease)
                {
                    ownedLease = TemporaryPackageLease.Create("CRS-Worker", release.UsesSetup ? ".exe" : ".zip");
                    packagePath = ownedLease.Path;
                }
                else
                {
                    packagePath = release.UsesSetup ? Path.Combine(Path.GetTempPath(), $"CRS-Worker-{Guid.NewGuid():N}.exe") :
                        createTemporaryPackagePath();
                }
                await github.DownloadAsync(release, packagePath, deadline.Token,
                    value => ReportDownload(progress, release, check, value)).ConfigureAwait(false);
            }
            deadline.Token.ThrowIfCancellationRequested();

            progress?.Report(new(WorkerUpdateState.Installing, "正在校验并安装。升级期间后台任务会暂时停止。",
                check, release, release.Page));

            // 提权维护进程启动后必须完成事务，不因桌面会话取消而中断服务升级。
            installStarted = true;
            var installResult = await installPackage(release, packagePath).ConfigureAwait(false);
            return installResult switch
            {
                WorkerInstallResult.Completed => new(WorkerUpdateState.Installed,
                    "维护程序已结束，正在核对后台状态。", check, release, release.Page),
                WorkerInstallResult.Cancelled => new(WorkerUpdateState.InstallCancelled,
                    "已取消安装，可重新尝试。", check, release, release.Page, CanInstall: true),
                WorkerInstallResult.InstallerUnavailable => new(WorkerUpdateState.InstallerUnavailable,
                    "桌面发行缺少 Worker 安装管理器，请使用完整桌面发行包。", check, release, release.Page),
                WorkerInstallResult.PackageRejected => new(WorkerUpdateState.PackageRejected,
                    "安装包校验未通过。请核对发布者签名、版本和桌面兼容性。", check, release, release.Page),
                _ => new(WorkerUpdateState.InstallFailed,
                    "后台升级未完成。请查看当前服务状态和维护记录。", check, release, release.Page, CanInstall: true)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(WorkerUpdateState.Cancelled, string.Empty, check, release, release.Page);
        }
        catch (OperationCanceledException)
        {
            return new(WorkerUpdateState.DownloadTimedOut, "后台更新下载超时。请检查网络后重试。",
                check, release, release.Page, CanInstall: true);
        }
        catch (HttpRequestException error) when (IsRateLimit(error))
        {
            return new(WorkerUpdateState.RateLimited, "GitHub 暂时限制安装包下载。请稍后重试。",
                check, release, release.Page, CanInstall: true);
        }
        catch (InvalidDataException)
        {
            return new(WorkerUpdateState.PackageRejected, "安装包下载不完整或校验失败，已拒绝安装。",
                check, release, release.Page);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return installStarted
                ? new(WorkerUpdateState.InstallFailed, "后台安装程序无法完成。请检查管理员权限和本机安装环境。",
                    check, release, release.Page, CanInstall: true)
                : new(WorkerUpdateState.DownloadFailed, "后台更新下载失败。请检查网络和临时目录权限后重试。",
                    check, release, release.Page, CanInstall: true);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return new(WorkerUpdateState.InstallFailed, "后台安装程序无法启动。请检查管理员权限和本机安装环境。",
                check, release, release.Page, CanInstall: true);
        }
        finally
        {
            ownedLease?.Dispose();
            if (ownedLease is null && !borrowedPreparedPackage)
                DeleteTemporaryPackage(packagePath);
        }
    }

    private static void ReportDownload(IProgress<WorkerUpdateResult>? progress, WorkerGitHubRelease release,
        WorkerGitHubCheck? check, WorkerDownloadProgress value) => progress?.Report(new(
            value.IsVerifying ? WorkerUpdateState.VerifyingDownload : WorkerUpdateState.Downloading,
            value.IsVerifying ? $"正在校验后台 {release.Version} 安装包……" : $"正在下载后台 {release.Version}……",
            check, release, release.Page, DownloadProgress: value));

    /// <summary>安装程序结束后，以后台健康快照确认版本和运行状态。</summary>
    internal WorkerUpdateResult VerifyInstallation(
        WorkerUpdateResult installation,
        Version? installedVersion,
        bool serviceRunning)
    {
        if (installation.State != WorkerUpdateState.Installed || installation.Release is not { } release)
            return installation;

        return installedVersion == release.Version && serviceRunning
            ? installation with
            {
                State = WorkerUpdateState.InstallationVerified,
                Message = $"后台 {release.Version} 已安装，运行正常。"
            }
            : installation with
            {
                State = WorkerUpdateState.VerificationPending,
                Message = "维护程序已结束，当前运行版本尚未核实。请刷新服务状态。"
            };
    }

    private static WorkerUpdateEnvironment ReadEnvironment() => new(
        WorkerReleaseInstaller.SupportsPackage,
        WorkerReleaseInstaller.HasInstaller,
        WorkerReleaseInstaller.HasTrustedPublisher());

    private static bool IsRateLimit(HttpRequestException error) =>
        error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests;

    internal static void DeleteTemporaryPackage(string? path)
    {
        if (path is null) return;
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // 清理失败不覆盖安装结果，也不在异常处理中再次抛出。
        }
    }
}
