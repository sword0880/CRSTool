using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace CRS.DesktopClient.Services;

internal sealed record DesktopRelease(Version Version, string Tag, long ArchiveBytes)
{
    internal const string Executable = "CRS.Desktop.Wpf.exe";
    internal string Archive => $"CRS.Desktop.Wpf-{Version}-win-x64.zip";
    internal string Page => $"{WorkerGitHubReleases.ReleasesPage}/tag/{Tag}";
    internal Uri Asset(string name) => new($"{WorkerGitHubReleases.ReleasesPage}/download/{Tag}/{name}");
}

internal sealed class DesktopUpdateService(HttpClient http)
{
    private const string Prefix = "desktop-v";
    private const string Manifest = "SHA256SUMS.txt";
    private const string Signature = "SHA256SUMS.txt.p7s";
    private const long MaxArchive = 512L * 1024 * 1024;
    private const long MaxExpanded = 2L * 1024 * 1024 * 1024;
    internal static DesktopUpdateService Shared { get; } = new(CreateClient());
    internal static Version CurrentVersion { get; } = typeof(DesktopUpdateService).Assembly.GetName().Version is { } version
        ? new Version(version.Major, version.Minor, version.Build) : throw new InvalidOperationException("无法读取桌面版本。");

    internal static string DescribeFailure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests }
            => "GitHub 暂时拒绝或限制请求。请稍后重试，或从发行页手动下载。",
        HttpRequestException => "无法连接 GitHub 或下载发行文件。请检查网络后重试。",
        OperationCanceledException => "检查或下载桌面更新超时，请重试。",
        InvalidDataException or InvalidOperationException => error.Message,
        _ => "桌面更新未能完成。请检查磁盘空间、目录权限或该版本是否已经安装。"
    };

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { MaxResponseContentBufferSize = 8 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CRS-Desktop-Updater/1");
        return client;
    }

    internal async Task<DesktopRelease?> CheckAsync(CancellationToken token)
    {
        const int pageSize = 30;
        DesktopRelease? latest = null;
        for (var page = 1; page <= 20; page++)
        {
            var releases = await http.GetFromJsonAsync<Release[]>(
                $"https://api.github.com/repos/{WorkerGitHubReleases.Repository}/releases?per_page={pageSize}&page={page}", token)
                .ConfigureAwait(false) ?? throw new InvalidDataException("GitHub 未返回桌面发行列表。");
            foreach (var release in releases)
            {
                if (release.Draft || release.Prerelease || release.Tag is not { } tag ||
                    !tag.StartsWith(Prefix, StringComparison.Ordinal) ||
                    !Version.TryParse(tag[Prefix.Length..], out var version) || version.Build < 0 ||
                    version.Revision >= 0 || tag != Prefix + version.ToString(3) ||
                    version <= CurrentVersion || (latest is not null && version <= latest.Version))
                    continue;

                var candidate = new DesktopRelease(version, tag, 0);
                var assets = release.Assets ?? [];
                if (!FindAsset(assets, candidate.Archive, MaxArchive, out var bytes) ||
                    !FindAsset(assets, Manifest, 4096, out _) ||
                    !FindAsset(assets, Signature, 128 * 1024, out _))
                    continue;
                latest = candidate with { ArchiveBytes = bytes };
            }
            if (releases.Length < pageSize) return latest;
        }
        throw new InvalidDataException("GitHub 发行列表超出检查范围。请打开发行页。");
    }

    private static bool FindAsset(Asset[] assets, string name, long limit, out long size)
    {
        size = 0;
        var matches = assets.Where(asset => asset.Name == name).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].Size <= 0 || matches[0].Size > limit) return false;
        size = matches[0].Size;
        return true;
    }

    internal async Task<string> InstallAsync(DesktopRelease release, CancellationToken token)
    {
        if (release.Version <= CurrentVersion || release.Tag != Prefix + release.Version.ToString(3))
            throw new InvalidDataException("桌面更新版本无效。");
        using var registry = Registry.CurrentUser.OpenSubKey(@"Software\CRS\DesktopUpdates");
        var publisher = (registry?.GetValue("PublisherSha256") as string)?.Trim();
        if (publisher is not { Length: 64 } || !publisher.All(Uri.IsHexDigit))
            throw new InvalidOperationException("请先配置已独立核验的桌面发布者 SHA-256 指纹和证书链。");

        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local) || string.IsNullOrEmpty(programs))
            throw new InvalidOperationException("当前 Windows 用户的应用目录不可用。");

        var root = Path.Combine(local, "CRSTool", "DesktopVersions");
        var destination = Path.Combine(root, release.Version.ToString(3));
        if (Directory.Exists(destination)) throw new IOException("此版本已在更新目录中。请从开始菜单打开，或检查该目录。");
        var stage = Path.Combine(root, ".update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            await DownloadAsync(release.Asset(Manifest), Path.Combine(stage, Manifest), 4096, token).ConfigureAwait(false);
            await DownloadAsync(release.Asset(Signature), Path.Combine(stage, Signature), 128 * 1024, token).ConfigureAwait(false);
            await RunVerifierAsync("manifest", stage, publisher, token).ConfigureAwait(false);

            var archivePath = Path.Combine(stage, release.Archive);
            var bytes = await DownloadAsync(release.Asset(release.Archive), archivePath, release.ArchiveBytes, token).ConfigureAwait(false);
            if (bytes != release.ArchiveBytes) throw new InvalidDataException("桌面更新包长度与发行记录不符。");

            var row = (await File.ReadAllTextAsync(Path.Combine(stage, Manifest), token).ConfigureAwait(false)).TrimEnd('\r', '\n');
            if (row.Length != 66 + release.Archive.Length || !row.AsSpan(0, 64).ToString().All(Uri.IsHexDigit) ||
                row[64..] != "  " + release.Archive)
                throw new InvalidDataException("签名校验清单未绑定此桌面更新包。");

            var extracted = Path.Combine(stage, "files");
            using (var stream = File.OpenRead(archivePath))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                if (!hash.Equals(row[..64], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("桌面更新包 SHA-256 校验失败。");
                stream.Position = 0;
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                if (zip.Entries.Count > 10000 || zip.Entries.Sum(entry => entry.Length) > MaxExpanded)
                    throw new InvalidDataException("桌面更新包展开后超出大小限制。");
                zip.ExtractToDirectory(extracted);
            }

            var executable = Path.Combine(extracted, DesktopRelease.Executable);
            var productVersion = FileVersionInfo.GetVersionInfo(executable).ProductVersion?.Split('+')[0];
            if (productVersion != release.Version.ToString(3)) throw new InvalidDataException("签名程序的版本与发行标签不符。");
            await RunVerifierAsync("executable", extracted, publisher, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.Move(extracted, destination);
            try
            {
                // Once the directory is committed, finish the shortcut even if the window was closed.
                await RunVerifierAsync("shortcut", destination, publisher, CancellationToken.None, programs).ConfigureAwait(false);
            }
            catch
            {
                // Only our newly committed directory is moved back; the previous launch entry stays intact.
                Directory.Move(destination, extracted);
                throw;
            }
            return Path.Combine(destination, DesktopRelease.Executable);
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<long> DownloadAsync(Uri uri, string path, long maxBytes, CancellationToken token)
    {
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("更新文件超过大小限制。");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long length = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            length += read;
            if (length > maxBytes) throw new InvalidDataException("更新文件超过大小限制。");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        return length;
    }

    private static async Task RunVerifierAsync(string mode, string directory, string publisher, CancellationToken token, string? programs = null)
    {
        using var resource = typeof(DesktopUpdateService).Assembly.GetManifestResourceStream("CRS.DesktopUpdate.Verify.ps1")
            ?? throw new InvalidOperationException("桌面更新验证器缺失。");
        using var reader = new StreamReader(resource);
        var command = Convert.ToBase64String(Encoding.Unicode.GetBytes(await reader.ReadToEndAsync(token).ConfigureAwait(false)));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", command })
            start.ArgumentList.Add(argument);
        start.Environment["CRS_UPDATE_MODE"] = mode;
        start.Environment["CRS_UPDATE_DIRECTORY"] = directory;
        start.Environment["CRS_UPDATE_PUBLISHER"] = publisher;
        start.Environment["CRS_UPDATE_PROGRAMS"] = programs ?? string.Empty;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Windows 更新验证器。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new IOException("桌面更新验证超时。");
        }
        if (process.ExitCode != 0)
        {
            throw new InvalidDataException(mode == "shortcut"
                ? "无法保存开始菜单快捷方式，上一个可运行版本仍可访问。"
                : "签名验证失败，请检查发布者指纹、Windows 信任链及下载包。");
        }
    }

    private sealed record Release([property: JsonPropertyName("tag_name")] string? Tag, bool Draft, bool Prerelease, Asset[]? Assets);
    private sealed record Asset(string? Name, long Size);
}
