using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using CRS.Update.Core;

using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using System.Text.Json;
using System.Xml;
using Microsoft.Win32;

namespace CRS.DesktopClient.Services;

internal sealed record DesktopRelease(Version Version, string Tag, long ArchiveBytes, bool HasSignature, string? Digest,
    long SetupBytes=0,string? SetupDigest=null)
{
    internal const string Executable = "CRS.Desktop.Wpf.exe";
    internal const string Setup="CRS-Desktop-Setup-x64.exe";
    internal string Archive => $"CRS.Desktop.Wpf-{Version}-win-x64.zip";
    internal string Page => $"{WorkerGitHubReleases.ReleasesPage}/tag/{Tag}";
    internal Uri Asset(string name) => new($"{WorkerGitHubReleases.ReleasesPage}/download/{Tag}/{name}");
}

internal sealed record DownloadedDesktopUpdate(DesktopRelease Release, string Sha256, string? Publisher,bool MachineInstaller=false)
{
    internal string Asset=>MachineInstaller?DesktopRelease.Setup:Release.Archive;
    internal long Size=>MachineInstaller?Release.SetupBytes:Release.ArchiveBytes;
}
internal readonly record struct DesktopDownloadProgress(long ReceivedBytes, long? TotalBytes, bool Verifying = false)
{
    internal string Describe(Version version)
    {
        if (Verifying) return $"版本 {version}：正在校验下载文件。";
        var received = ReceivedBytes / (1024d * 1024);
        return TotalBytes is > 0 && ReceivedBytes <= TotalBytes.Value
            ? $"版本 {version}：已下载 {received:F1} / {TotalBytes.Value / (1024d * 1024):F1} MB（{ReceivedBytes * 100d / TotalBytes.Value:F0}%）"
            : $"版本 {version}：已下载 {received:F1} MB";
    }
}

internal sealed record DesktopUpdateCheck(DesktopRelease? Release, string? ManualPage = null, Version? PublicVersion = null);

internal sealed class DesktopUpdateService(HttpClient http, string? updateRoot = null)
{
    private const string Prefix = "desktop-v";
    private const string Manifest = "SHA256SUMS.txt";
    private const string Signature = "SHA256SUMS.txt.p7s";
    private const string UpdateInfo = "CRS-Desktop-Update.json";
    private const long MaxArchive = 512L * 1024 * 1024;
    private const long MaxExpanded = 2L * 1024 * 1024 * 1024;
    internal static DesktopUpdateService Shared { get; } = new(CreateClient());
    internal static Version CurrentVersion { get; } = typeof(DesktopUpdateService).Assembly.GetName().Version is { } version
        ? new Version(version.Major, version.Minor, version.Build) : throw new InvalidOperationException("无法读取桌面版本。");

    internal static string DescribeFailure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests }
            => "GitHub 暂时拒绝或限制请求。请稍后重试。",
        HttpRequestException => "无法连接 GitHub 或下载发行文件。请检查网络后重试。",
        OperationCanceledException => "检查或下载桌面更新超时，请重试。",
        Win32Exception { NativeErrorCode: 1223 } => "已取消 Windows 管理员确认。可以再次点击安装。",
        InvalidDataException or InvalidOperationException => error.Message,
        _ => "桌面更新未能完成。请检查磁盘空间、目录权限或该版本是否已经安装。"
    };

    internal static bool IsGitHubRestriction(Exception error) =>
        error is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests };

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { MaxResponseContentBufferSize = 8 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CRS-Desktop-Updater/1");
        return client;
    }

    internal async Task<DesktopUpdateCheck> CheckAsync(CancellationToken token)
    {
        try
        {
            if (await CheckGitTagsAsync(token).ConfigureAwait(false) is { } discovered)
                return discovered;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException)
        {
            // 兼容旧发行或 Git 标签服务异常。
        }

        try
        {
            return new(await CheckApiAsync(token).ConfigureAwait(false));
        }
        catch (HttpRequestException error) when (IsGitHubRestriction(error))
        {
            try
            {
                // 公开订阅缺少资产元数据和预发行标志，仅用于引导用户查看发行页。
                var tags = await WorkerGitHubReleases.ReadPublicReleaseTagsAsync(http, token).ConfigureAwait(false);
                if (tags.Select(ParseDesktopVersion).Max() is { } version && version > CurrentVersion)
                    return new(null, $"{WorkerGitHubReleases.ReleasesPage}/tag/{Prefix}{version.ToString(3)}", version);
            }
            catch (Exception feedError) when (feedError is HttpRequestException or InvalidDataException or XmlException)
            {
                // 订阅也不可用时，仍提供仓库发行页。
            }

            return new(null, WorkerGitHubReleases.ReleasesPage);
        }
    }

    private async Task<DesktopUpdateCheck?> CheckGitTagsAsync(CancellationToken token)
    {
        var tags = await GitHubPublicUpdates.ReadTagsAsync(http, token).ConfigureAwait(false);
        var version = tags.Select(ParseDesktopVersion).Max();
        if (version is null) return null;
        if (version <= CurrentVersion) return new(Release: null);
        var tag = Prefix + version.ToString(3);
        // 只有正式桌面发行流程发布此资产。即使标签已推送，草稿也无法匿名下载该文件。
        var content = await GitHubPublicUpdates.ReadAssetAsync(http, tag, UpdateInfo, 4096, token).ConfigureAwait(false);
        if (content is null) return null;
        var info = JsonSerializer.Deserialize<PublicUpdateInfo>(content, JsonSerializerOptions.Web);
        var candidate = new DesktopRelease(version, tag, 0, false, null);
        if (info is null || info.Tag != tag || info.Archive != candidate.Archive ||
            info.Size is <= 0 or > MaxArchive || info.Sha256 is not { Length: 64 } sha || !sha.All(Uri.IsHexDigit))
            throw new InvalidDataException("桌面发行的更新清单无效。");

        if (!await GitHubPublicUpdates.HasAssetAsync(http, tag, candidate.Archive, token).ConfigureAwait(false) ||
            !await GitHubPublicUpdates.HasAssetAsync(http, tag, Manifest, token).ConfigureAwait(false))
            return null;
        var hasSignature = await GitHubPublicUpdates.HasAssetAsync(http, tag, Signature, token).ConfigureAwait(false);
        if(info.SetupSize is <0 or >MaxArchive || info.SetupSha256 is { } setupHash &&
            (setupHash.Length!=64 || !setupHash.All(Uri.IsHexDigit)))throw new InvalidDataException("桌面安装程序的发行清单无效。");
        return new(candidate with { ArchiveBytes = info.Size, HasSignature = hasSignature, Digest = "sha256:" + sha,
            SetupBytes=info.SetupSize, SetupDigest=info.SetupSha256 is { } digest ? "sha256:"+digest : null });
    }

    private async Task<DesktopRelease?> CheckApiAsync(CancellationToken token)
    {
        var catalog = await ReleaseCatalog.ReadAsync(http, token, 30, 20).ConfigureAwait(false);
        if (!catalog.Complete) throw new InvalidDataException("GitHub 发行列表不完整，请打开发行页。");
        DesktopRelease? latest = null;
        foreach (var release in catalog.Releases)
        {
            if (ParseDesktopVersion(release.Tag) is not { } version || version <= CurrentVersion ||
                latest is not null && version <= latest.Version) continue;
            var candidate = new DesktopRelease(version, release.Tag, 0, false, null);
            if (release.Single(candidate.Archive) is not { Size: <= MaxArchive } archive ||
                release.Single(Manifest) is not { Size: <= 4096 }) continue;
            var signed = release.Assets.Any(asset => asset.Name == Signature);
            if (signed && release.Single(Signature) is not { Size: <= 128 * 1024 }) continue;
            var setup = release.Single(DesktopRelease.Setup) is { Size: <= MaxArchive } installer ? installer : null;
            latest = candidate with { ArchiveBytes = archive.Size, HasSignature = signed, Digest = Digest(archive),
                SetupBytes = setup?.Size ?? 0, SetupDigest = Digest(setup) };
        }
        return latest;

        static string? Digest(ReleaseAsset? asset) => asset?.Sha256 is { } hash ? "sha256:" + hash : null;
    }

    private static Version? ParseDesktopVersion(string? tag) =>
        tag is not null && tag.StartsWith(Prefix, StringComparison.Ordinal) &&
        Version.TryParse(tag[Prefix.Length..], out var version) && version.Build >= 0 &&
        version.Revision < 0 && tag == Prefix + version.ToString(3) ? version : null;

    internal async Task<DownloadedDesktopUpdate> DownloadUpdateAsync(DesktopRelease release, CancellationToken token, IProgress<DesktopDownloadProgress>? progress = null)
        => await DownloadUpdateAsync(release,false,token,progress).ConfigureAwait(false);

    internal Task<DownloadedDesktopUpdate> DownloadInstallerAsync(DesktopRelease release,CancellationToken token,IProgress<DesktopDownloadProgress>? progress = null)
        => DownloadUpdateAsync(release,true,token,progress);

    private async Task<DownloadedDesktopUpdate> DownloadUpdateAsync(DesktopRelease release,bool machineInstaller,CancellationToken token,IProgress<DesktopDownloadProgress>? progress)
    {
        if (release.Version <= CurrentVersion || release.Tag != Prefix + release.Version.ToString(3) ||
            release.ArchiveBytes <= 0 || release.ArchiveBytes > MaxArchive)
            throw new InvalidDataException("桌面更新版本无效。");

        using var stageLease = OwnedStagingDirectory.Create(Path.Combine(UpdateRoot(), ".download-leases"));
        var stage = stageLease.Path;
        var manifestPath = Path.Combine(stage, Manifest);
        await DownloadAsync(release.Asset(Manifest), manifestPath, 4096, token).ConfigureAwait(false);
        string? publisher = null;
        if (release.HasSignature)
        {
            publisher = ReadPublisher();
            await DownloadAsync(release.Asset(Signature), Path.Combine(stage, Signature), 128 * 1024, token).ConfigureAwait(false);
            await DesktopUpdateVerifier.VerifyManifestAsync(stage, publisher, token).ConfigureAwait(false);
        }
        var asset=machineInstaller?DesktopRelease.Setup:release.Archive;
        var archiveSuffix = "  " + asset;
        var rows = await File.ReadAllLinesAsync(manifestPath, token).ConfigureAwait(false);
        var archiveRows = rows.Where(row => row.EndsWith(archiveSuffix, StringComparison.Ordinal)).Take(2).ToArray();
        if (archiveRows is not [var row] || row.Length != 64 + archiveSuffix.Length || !row[..64].All(Uri.IsHexDigit))
            throw new InvalidDataException("校验清单未绑定此桌面更新包。");

        if(machineInstaller && release.SetupBytes==0)
        {
            var inspected=await GitHubPublicUpdates.InspectAssetAsync(http,release.Tag,asset,token).ConfigureAwait(false);
            if(!inspected.Exists)throw new InvalidDataException("此桌面版本缺少系统目录安装程序。");
            release=release with {SetupBytes=inspected.Length??0};
        }
        var download = new DownloadedDesktopUpdate(release, row[..64], publisher,machineInstaller);
        var expectedDigest=machineInstaller?release.SetupDigest:release.Digest;
        if (expectedDigest is { Length: > 0 } digest &&
            !digest.Equals($"sha256:{download.Sha256}", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("校验清单与 GitHub 的 SHA-256 不一致。");

        var cached = CachedDownload(download);
        if (File.Exists(cached))
        {
            using var existing = OpenArchive(cached);
            progress?.Report(new(existing.Length, download.Size > 0 ? download.Size : existing.Length, Verifying: true));
            if (await MatchesDownloadAsync(existing, download, token).ConfigureAwait(false))
            {
                existing.Dispose();
                RegisterVerifiedSetup(download,token);
                return download;
            }
        }

        var archivePath = Path.Combine(stage, asset);
        var limit=download.Size>0?download.Size:MaxArchive;
        if(limit>MaxArchive)throw new InvalidDataException("更新文件超过大小限制。");
        progress?.Report(new(0, download.Size > 0 ? download.Size : null));
        if(machineInstaller && download.Size>8*1024*1024)
            await DownloadInstallerRangesAsync(release.Asset(asset),archivePath,download.Size,token,progress).ConfigureAwait(false);
        else
            await DownloadAsync(release.Asset(asset), archivePath, limit, token, progress, download.Size > 0 ? download.Size : null).ConfigureAwait(false);
        using (var stream = File.OpenRead(archivePath))
        {
            progress?.Report(new(stream.Length, download.Size > 0 ? download.Size : stream.Length, Verifying: true));
            if (!await MatchesDownloadAsync(stream, download, token).ConfigureAwait(false))
                throw new InvalidDataException("桌面更新包长度或 SHA-256 校验失败。");
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        File.Move(archivePath, cached, overwrite: true);
        RegisterVerifiedSetup(download,token);
        return download;
    }

    private void RegisterVerifiedSetup(DownloadedDesktopUpdate download,CancellationToken token)
    {
        if(download.MachineInstaller && updateRoot is null)
        {
            // 缓存登记失败时仍可安装，未登记的旧包始终保留。
            try { SetupRetention.Current().Register(download.Release.Version,download.Sha256,token); }
            catch(Exception error) when(SetupRetention.Unavailable(error))
            { Trace.WriteLine("未登记安装包的维护回执，保留缓存。"); }
        }
    }

    internal async Task<string> InstallAsync(DownloadedDesktopUpdate download, CancellationToken token)
    {
        if(download.MachineInstaller)return await InstallMachineUpdateAsync(download,token).ConfigureAwait(false);
        if(UsesMachineInstaller)throw new InvalidOperationException("系统目录中的桌面版本需要系统安装程序。");
        var release = download.Release;
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrEmpty(programs)) throw new InvalidOperationException("当前 Windows 用户的开始菜单目录不可用。");
        var destination = Path.Combine(UpdateRoot(), release.Version.ToString(3));
        if (Directory.Exists(destination))
            throw new InvalidOperationException("此版本已在个人目录中。请从开始菜单打开“小财牛 (CRSTool)”。");

        var stage = CreateStage();
        var cached = CachedDownload(download);
        try
        {
            var extracted = Path.Combine(stage, "files");
            using (var stream = OpenArchive(cached))
            {
                if (!await MatchesDownloadAsync(stream, download, token).ConfigureAwait(false))
                    throw new InvalidDataException("缓存中的桌面更新包校验失败，请重新检查更新。");
                stream.Position = 0;
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                if (zip.Entries.Count > 10000 || zip.Entries.Sum(entry => entry.Length) > MaxExpanded)
                    throw new InvalidDataException("桌面更新包展开后超出大小限制。");
                zip.ExtractToDirectory(extracted);
            }

            var executable = Path.Combine(extracted, DesktopRelease.Executable);
            var assembly = Path.ChangeExtension(executable, ".dll");
            if (!File.Exists(executable) || !File.Exists(assembly) ||
                FileVersionInfo.GetVersionInfo(assembly).ProductVersion?.Split('+')[0] != release.Version.ToString(3))
                throw new InvalidDataException("桌面程序的版本与发行标签不符，或更新包缺少应用入口。");
            if (download.Publisher is { } publisher)
                DesktopUpdateVerifier.VerifyExecutable(executable, publisher);
            token.ThrowIfCancellationRequested();
            Directory.Move(extracted, destination);
            try
            {
                // Once the version directory is committed, finish updating the shortcut.
                DesktopUpdateVerifier.UpdateStartMenuShortcut(Path.Combine(destination, DesktopRelease.Executable), programs);
            }
            catch
            {
                Directory.Move(destination, extracted);
                throw;
            }
            try { File.Delete(cached); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return Path.Combine(destination, DesktopRelease.Executable);
        }
        finally { RemoveStage(stage); }
    }

    private async Task<string> InstallMachineUpdateAsync(DownloadedDesktopUpdate download,CancellationToken token)
    {
        if(!UsesMachineInstaller)throw new InvalidOperationException("当前安装无需运行系统安装程序。");
        var path=CachedDownload(download);
        // Keep the verified installer locked against writes and replacement until it has exited.
        await using var installer=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(!await MatchesDownloadAsync(installer,download,token).ConfigureAwait(false))
            throw new InvalidDataException("缓存中的安装程序校验失败，请重新下载。");
        token.ThrowIfCancellationRequested();
        var logDirectory = Directory.CreateDirectory(Path.Combine(UpdateRoot(), "Logs")).FullName;
        var logPath = Path.Combine(logDirectory, $"desktop-install-{download.Release.Version}-{Guid.NewGuid():N}.log");
        using var process=Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute=true,
            Verb="runas",
            Arguments=$"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG=\"{logPath}\""
        }) ?? throw new InvalidOperationException("无法启动桌面安装程序。");
        await process.WaitForExitAsync().ConfigureAwait(false);
        if(process.ExitCode!=0)throw new InvalidOperationException(DescribeInstallerFailure(process.ExitCode, logPath));
        var version=download.Release.Version.ToString(3);
        var executable=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"CRS","Desktop",version,DesktopRelease.Executable);
        var assembly=Path.ChangeExtension(executable,".dll");
        if(!File.Exists(executable) || !File.Exists(assembly) || FileVersionInfo.GetVersionInfo(assembly).ProductVersion?.Split('+')[0]!=version)
            throw new InvalidDataException("安装程序退出后未找到匹配版本的桌面程序。");
        await installer.DisposeAsync();
        // 安装结束释放原读锁后，原路径可能已被替换。只清理同一摘要且无共享链接的包。
        try
        {
            using var cached=new SetupFileLease(path);
            if(UpgradeFiles.Equal(cached.Identify(CancellationToken.None).Digest,download.Sha256)) cached.Retire();
        }
        catch(Exception error) when(SetupRetention.Unavailable(error)) { /* 占用或身份不明时保留 */ }
        return executable;
    }

    internal static string DescribeInstallerFailure(int exitCode, string logPath)
    {
        var message = $"桌面安装未完成，安装程序退出代码 {exitCode}。";
        try
        {
            // Inno Setup returns its wrapper exit code; the child manager records the
            // operation-specific JSON error in the same per-attempt log.
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(Math.Max(0, stream.Length - 64 * 1024), SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            foreach (var line in reader.ReadToEnd().Split('\n').Reverse())
            {
                var start = line.IndexOf("{\"Success\":false,", StringComparison.Ordinal);
                if (start < 0) continue;
                try
                {
                    using var document = JsonDocument.Parse(line[start..].Trim());
                    var root = document.RootElement;
                    if (!root.TryGetProperty("Error", out var error) || error.ValueKind != JsonValueKind.String) continue;
                    var detail = error.GetString() ?? string.Empty;
                    var type = root.TryGetProperty("ExceptionType", out var kind) && kind.ValueKind == JsonValueKind.String
                        ? kind.GetString() : null;
                    if (type == "DesktopInstallationBusyException" ||
                        (detail.Contains("installation.lock", StringComparison.OrdinalIgnoreCase) &&
                         detail.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)))
                    {
                        message = "桌面安装暂时无法继续：安装或维护操作正在占用安装锁。请等待维护完成，关闭其他安装程序，再重试。";
                        if (detail.Contains("Possible lock holders:", StringComparison.Ordinal))
                        {
                            var startOfOwners = detail.IndexOf("Possible lock holders:", StringComparison.Ordinal) + "Possible lock holders:".Length;
                            var endOfOwners = detail.IndexOf(" Lock:", startOfOwners, StringComparison.Ordinal);
                            if (endOfOwners > startOfOwners)
                                message += "\n可能的占用进程：" + new string(detail[startOfOwners..endOfOwners].Where(c => !char.IsControl(c)).Take(500).ToArray());
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(detail))
                        message += "\n原因：" + new string(detail.Where(c => !char.IsControl(c)).Take(500).ToArray());
                    break;
                }
                catch (JsonException) { /* Ignore unrelated or truncated log lines. */ }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { /* Installer may have failed before opening the log. */ }
        return message + $"\n安装日志：{logPath}";
    }
    private async Task DownloadInstallerRangesAsync(Uri uri,string path,long size,CancellationToken token,IProgress<DesktopDownloadProgress>? progress)
    {
        var buffer=new byte[8*1024*1024];
        await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,useAsync:true);
        for(long offset=0;offset<size;)
        {
            var length=(int)Math.Min(buffer.Length,size-offset);
            for(var attempt=1;;attempt++)
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    var address=new UriBuilder(uri){Query="chunk="+Guid.NewGuid().ToString("N")}.Uri;
                    using var request=new HttpRequestMessage(HttpMethod.Get,address);
                    request.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(offset,offset+length-1);
                    using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    GitHubPublicUpdates.VerifyAssetAddress(response,address.AbsoluteUri);
                    var range=response.Content.Headers.ContentRange;
                    if(response.StatusCode!=HttpStatusCode.PartialContent || range?.From!=offset || range.To!=offset+length-1 || range.Length!=size)
                        throw new InvalidDataException("GitHub 安装程序分段响应与发行信息不符。");
                    await using var input=await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    await input.ReadExactlyAsync(buffer.AsMemory(0,length),timeout.Token).ConfigureAwait(false);
                    if(await input.ReadAsync(new byte[1],timeout.Token).ConfigureAwait(false)!=0)
                        throw new InvalidDataException("GitHub 安装程序分段超出预期大小。");
                    break;
                }
                catch(Exception error) when(attempt<3 && !token.IsCancellationRequested &&
                    (error is IOException or OperationCanceledException || error is HttpRequestException { StatusCode: null or >=HttpStatusCode.InternalServerError }))
                { }
            }
            await output.WriteAsync(buffer.AsMemory(0,length),token).ConfigureAwait(false);
            offset+=length;
            progress?.Report(new(offset, size));
        }
    }

    internal bool UsesMachineInstaller
    {
        get
        {
            if(updateRoot is not null)return false;
            var programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return !string.IsNullOrEmpty(programFiles)&&Path.GetFullPath(AppContext.BaseDirectory)
                .StartsWith(Path.Combine(programFiles,"CRS","Desktop")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string ReadPublisher()
    {
        using var registry = Registry.CurrentUser.OpenSubKey(@"Software\CRS\DesktopUpdates");
        var publisher = (registry?.GetValue("PublisherSha256") as string)?.Trim();
        if (publisher is not { Length: 64 } || !publisher.All(Uri.IsHexDigit))
            throw new InvalidOperationException("此签名版本需要已独立核验的桌面发布者 SHA-256 指纹和证书链。");
        return publisher;
    }

    private string UpdateRoot()
    {
        if (updateRoot is not null) return updateRoot;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new InvalidOperationException("当前 Windows 用户的应用目录不可用。");
        return Path.Combine(local, "CRSTool", "DesktopVersions");
    }

    private string CachedDownload(DownloadedDesktopUpdate download) => download.MachineInstaller
        ? Path.Combine(UpdateRoot(),"Downloads",download.Release.Tag,download.Asset)
        : Path.Combine(UpdateRoot(),"Downloads",download.Asset);

    private string CreateStage() => Directory.CreateDirectory(Path.Combine(UpdateRoot(), ".update-" + Guid.NewGuid().ToString("N"))).FullName;

    private static void RemoveStage(string stage)
    {
        try { Directory.Delete(stage, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static FileStream OpenArchive(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static async Task<bool> MatchesDownloadAsync(FileStream stream, DownloadedDesktopUpdate download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (download.Size != 0 && stream.Length != download.Size)
            return false;
        var integrity = await new Sha256PackageIntegrityVerifier().VerifyAsync(stream, download.Sha256, MaxArchive, token).ConfigureAwait(false);
        return integrity.IsValid;
    }

    private async Task DownloadAsync(Uri uri, string path, long maxBytes, CancellationToken token, IProgress<DesktopDownloadProgress>? progress = null, long? expectedLength = null)
    {
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        GitHubPublicUpdates.VerifyAssetAddress(response,uri.AbsoluteUri);
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("更新文件超过大小限制。");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long length = 0, lastReported = 0;
        var total = expectedLength ?? response.Content.Headers.ContentLength;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            length += read;
            if (length > maxBytes) throw new InvalidDataException("更新文件超过大小限制。");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            if (progress is not null && length - lastReported >= 1024 * 1024)
            {
                progress.Report(new(length, total));
                lastReported = length;
            }
        }
        progress?.Report(new(length, total));
    }

    private sealed record PublicUpdateInfo(string? Tag,string? Archive,long Size,string? Sha256,long SetupSize=0,string? SetupSha256=null);
}
