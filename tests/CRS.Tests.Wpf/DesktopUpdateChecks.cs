using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using CRS.DesktopClient.Services;

internal static class DesktopUpdateChecks
{
    internal static async Task RunAsync()
    {
        var current = DesktopUpdateService.CurrentVersion;
        var next = new Version(current.Major, current.Minor, current.Build + 1).ToString(3);
        var newer = new Version(current.Major, current.Minor, current.Build + 2).ToString(3);
        var newest = new Version(current.Major, current.Minor, current.Build + 3).ToString(3);
        var noise = Enumerable.Repeat(Release("worker-v99.0.0", Assets("99.0.0")), 25);
        var releases = noise.Concat(new[]
        {
            Release($"desktop-v{current.ToString(3)}", Assets(current.ToString(3))),
            Release($"desktop-v{newest}", Assets(newest), prerelease: true),
            Release($"desktop-v{newest}", Assets(newest), draft: true),
            Release($"desktop-v{newest}", Assets(newest).Take(1).ToArray()),
            Release($"desktop-v{newer}.1", Assets(newer)),
        }).ToArray();
        using var handler = new FakeHttp(page => page == 1 ? releases : new[]
        {
            Release($"desktop-v{next}", Assets(next)),
            Release($"desktop-v{newer}", Assets(newer).Take(2).ToArray()),
            Release($"desktop-v{newest}", Assets(newest).Append(Assets(newest)[0]).ToArray()),
        });
        using var http = new HttpClient(handler);
        var selected = await new DesktopUpdateService(http).CheckAsync(default);
        if (selected is null || selected.Version.ToString(3) != newer || selected.ArchiveBytes != 500 ||
            selected.HasSignature || handler.Requests != 2)
            throw new Exception("桌面更新没有在分页中正确筛选可安装的最新正式版。");
        if (selected.Asset(selected.Archive).AbsoluteUri !=
            $"https://github.com/sword0880/CRSTool/releases/download/desktop-v{newer}/CRS.Desktop.Wpf-{newer}-win-x64.zip")
            throw new Exception("桌面更新资产没有绑定规范的 GitHub 发行地址。");

        using var empty = new HttpClient(new FakeHttp(_ => releases.Take(29).ToArray()));
        if (await new DesktopUpdateService(empty).CheckAsync(default) is not null)
            throw new Exception("预发布、草稿、旧版或缺少校验清单的发行不可安装。");

        using var signed = new HttpClient(new FakeHttp(_ => [Release($"desktop-v{next}", Assets(next))]));
        if (await new DesktopUpdateService(signed).CheckAsync(default) is not { HasSignature: true })
            throw new Exception("带分离签名的发行应继续使用签名校验。");

        await VerifyDownloadsAsync(selected);
        Console.WriteLine("桌面更新通过：正式版发现、无签名包的 SHA-256 校验、缓存复用和下载失败清理。");
    }

    private static async Task VerifyDownloadsAsync(DesktopRelease release)
    {
        var root = Directory.CreateTempSubdirectory("crs-desktop-update-tests-");
        try
        {
            byte[] expected = [1, 2, 3, 4];
            var hash = Convert.ToHexString(SHA256.HashData(expected));
            using var downloads = new FakeDownload(release, hash, expected);
            using var http = new HttpClient(downloads);
            var updater = new DesktopUpdateService(http, root.FullName);
            release = release with { ArchiveBytes = expected.Length, Digest = $"sha256:{hash}" };
            var download = await updater.DownloadUpdateAsync(release, default);
            var cached = Path.Combine(root.FullName, "Downloads", release.Archive);
            if (download.Publisher is not null || !File.ReadAllBytes(cached).SequenceEqual(expected) ||
                Directory.Exists(Path.Combine(root.FullName, release.Version.ToString(3))))
                throw new Exception("自动下载应缓存完整包，并等待用户确认安装。");

            await updater.DownloadUpdateAsync(release, default);
            if (downloads.ArchiveRequests != 1) throw new Exception("同一发行的已校验缓存应被复用。");

            var wrongDigest = release with { Digest = "sha256:" + new string('0', 64) };
            await RejectDownloadAsync(updater, wrongDigest);
            if (downloads.ArchiveRequests != 1) throw new Exception("GitHub 摘要与清单冲突时，应在下载 ZIP 前停止。");

            File.WriteAllBytes(cached, [4, 3, 2, 1]);
            await updater.DownloadUpdateAsync(release, default);
            if (downloads.ArchiveRequests != 2 || !File.ReadAllBytes(cached).SequenceEqual(expected))
                throw new Exception("缓存内容发生变化时应重新下载。");

            File.Delete(cached);
            downloads.Archive = [4, 3, 2, 1];
            await RejectDownloadAsync(updater, release);
            downloads.Archive = [1, 2];
            await RejectDownloadAsync(updater, release);
            if (File.Exists(cached) || Directory.EnumerateDirectories(root.FullName, ".update-*").Any())
                throw new Exception("损坏或截断的下载不应成为缓存，也不应留下临时目录。");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task RejectDownloadAsync(DesktopUpdateService updater, DesktopRelease release)
    {
        try { await updater.DownloadUpdateAsync(release, default); }
        catch (InvalidDataException) { return; }
        throw new Exception("桌面更新接受了校验失败的下载。");
    }

    private sealed class FakeDownload(DesktopRelease release, string hash, byte[] archive) : HttpMessageHandler
    {
        internal int ArchiveRequests { get; private set; }
        internal byte[] Archive { get; set; } = archive;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpContent content;
            if (request.RequestUri == release.Asset("SHA256SUMS.txt"))
                content = new StringContent($"{hash}  {release.Archive}\n");
            else if (request.RequestUri == release.Asset(release.Archive))
            {
                ArchiveRequests++;
                content = new ByteArrayContent(Archive);
            }
            else throw new Exception("更新服务请求了意外的资产。");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static object Release(string tag, object[] assets, bool prerelease = false, bool draft = false)
        => new { tag_name = tag, assets, prerelease, draft };

    private static object[] Assets(string version) =>
        [new { name = $"CRS.Desktop.Wpf-{version}-win-x64.zip", size = 500 },
            new { name = "SHA256SUMS.txt", size = 200 }, new { name = "SHA256SUMS.txt.p7s", size = 1500 }];

    private sealed class FakeHttp(Func<int, object[]> releases) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri is not { Host: "api.github.com" } uri || uri.AbsolutePath != "/repos/sword0880/CRSTool/releases")
                throw new Exception("发行请求必须指向指定 GitHub 仓库。");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(releases(++Requests)) });
        }
    }
}
