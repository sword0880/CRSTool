using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CRS.DesktopClient.Services;

internal static class GitHubPublicUpdateChecks
{
    internal static async Task CheckDesktopAsync()
    {
        var current = DesktopUpdateService.CurrentVersion;
        var version = new Version(current.Major, current.Minor, current.Build + 1);
        var tag = $"desktop-v{version}";
        var archive = $"CRS.Desktop.Wpf-{version}-win-x64.zip";
        var hash = new string('a', 64);
        using var http = new HttpClient(new PublicHandler(request =>
        {
            if (request.RequestUri?.AbsoluteUri == GitHubPublicUpdates.RefsUrl)
                return Refs(tag, tag + "^{}", "desktop-v99.0.0-preview.1", "worker-v99.0.0");
            var asset = request.RequestUri?.Segments.Last();
            if (asset == "CRS-Desktop-Update.json")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { tag, archive, size = 500, sha256 = hash }) };
            if (request.Method == HttpMethod.Head && (asset == archive || asset == "SHA256SUMS.txt"))
                return new(HttpStatusCode.OK);
            if (request.Method == HttpMethod.Head && asset == "SHA256SUMS.txt.p7s") return new(HttpStatusCode.NotFound);
            throw new InvalidOperationException($"Unexpected desktop update request: {request.RequestUri}");
        }));
        var result = await new DesktopUpdateService(http).CheckAsync(default);
        if (result.Release is not { ArchiveBytes: 500, HasSignature: false } release ||
            release.Version != version || release.Digest != "sha256:" + hash)
            throw new InvalidOperationException("桌面更新应通过公开 Git 标签和正式发行清单获取已绑定的包信息。");

        using var upToDate = new HttpClient(new PublicHandler(request =>
            request.RequestUri?.AbsoluteUri == GitHubPublicUpdates.RefsUrl ? Refs($"desktop-v{current}") :
                throw new InvalidOperationException("当前桌面已最新，不应消耗 REST API 额度。")));
        if (await new DesktopUpdateService(upToDate).CheckAsync(default) is not { Release: null, ManualPage: null })
            throw new InvalidOperationException("桌面已是当前正式版本。");

        using var tagOnly = new HttpClient(new PublicHandler(request =>
        {
            if (request.RequestUri?.AbsoluteUri == GitHubPublicUpdates.RefsUrl) return Refs(tag);
            if (request.RequestUri?.Host == "api.github.com") return new(HttpStatusCode.Forbidden);
            if (request.RequestUri?.AbsoluteUri == WorkerGitHubReleases.ReleasesPage + ".atom")
                return new(HttpStatusCode.OK) { Content = new StringContent("""<feed xmlns="http://www.w3.org/2005/Atom"/>""") };
            if (request.RequestUri?.Segments.Last() == "CRS-Desktop-Update.json") return new(HttpStatusCode.NotFound);
            throw new InvalidOperationException($"A tag alone must not trigger a download: {request.RequestUri}");
        }));
        if (await new DesktopUpdateService(tagOnly).CheckAsync(default) is not { Release: null, PublicVersion: null, ManualPage: not null })
            throw new InvalidOperationException("只有标签且发行尚未公开时，不可启用桌面自动下载。");
    }

    internal static async Task CheckWorkerAsync()
    {
        const string tag = "worker-v2.0.3";
        var page = WorkerGitHubReleases.ReleasesPage;
        var archive = new byte[] { 2, 3, 4 };
        var hash = Convert.ToHexString(SHA256.HashData(archive));
        var downloads = 0;
        using var http = new HttpClient(new PublicHandler(request =>
        {
            var url = request.RequestUri?.AbsoluteUri;
            if (url == GitHubPublicUpdates.RefsUrl) return Refs(tag, "worker-v9.0.0-preview.1", "desktop-v99.0.0");
            if (url == page + "/latest")
                return new(HttpStatusCode.OK) { RequestMessage = new(HttpMethod.Get, $"{page}/tag/{tag}") };
            if (url == $"{page}/download/{tag}/SHA256SUMS.txt")
                return new(HttpStatusCode.OK) { Content = new StringContent($"{hash}  {WorkerGitHubReleases.WindowsSetup}\n") };
            if (url == $"{page}/download/{tag}/{WorkerGitHubReleases.WindowsSetup}")
            {
                if (request.Method == HttpMethod.Get) downloads++;
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
            }
            throw new InvalidOperationException($"Unexpected Worker update request: {request.RequestUri}");
        }));
        var result = await new WorkerGitHubReleases(http).CheckAsync(default);
        if (result is not { Stable.HasWindowsSetup: true, Installable: { UsesSetup: true, Bytes: 3 } setup } ||
            result.Stable.Tag != tag || setup.Sha256 != hash)
            throw new InvalidOperationException("公开 Worker 发行应找到有完整校验信息的 Windows 安装向导。");
        var service = new WorkerUpdateService(new WorkerGitHubReleases(http), () => new(true, true, false),
            (_, path) => Task.FromResult(File.ReadAllBytes(path).SequenceEqual(archive)
                ? WorkerInstallResult.Completed : WorkerInstallResult.PackageRejected));
        var installed = new Version(2, 0, 2);
        var available = service.Evaluate(result, installed);
        if (!available.CanInstall)
            throw new InvalidOperationException("公开安装向导应允许经用户确认升级。");
        using var prepared = await service.PrepareAsync(setup, default);
        if (!File.Exists(prepared.Path) || !prepared.Path.EndsWith(".exe", StringComparison.Ordinal) ||
            await service.InstallAsync(available, installed, default, prepared: prepared) is not { State: WorkerUpdateState.Installed } ||
            downloads != 1 || File.Exists(prepared.Path) || Directory.Exists(Path.GetDirectoryName(prepared.Path)))
            throw new InvalidOperationException("Worker 应复用已经校验的后台下载文件，并在安装后清理。");
        using var rejected = await service.PrepareAsync(setup, default);
        if (await service.InstallAsync(available, setup.Version, default, prepared: rejected) is not { State: WorkerUpdateState.Current } ||
            File.Exists(rejected.Path) || Directory.Exists(Path.GetDirectoryName(rejected.Path)))
            throw new InvalidOperationException("Worker 版本已更新时，拒绝重复安装也必须释放预下载包。");
    }

    internal static HttpResponseMessage Refs(params string[] tags)
    {
        var text = new StringBuilder("001e# service=git-upload-pack\n0000");
        foreach (var tag in tags)
        {
            var line = $"{new string('a', 40)} refs/tags/{tag}\n";
            text.Append((4 + Encoding.UTF8.GetByteCount(line)).ToString("x4")).Append(line);
        }
        text.Append("0000");
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent(text.ToString(), Encoding.UTF8, "application/x-git-upload-pack-advertisement")
        };
    }

    private sealed class PublicHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }
}
