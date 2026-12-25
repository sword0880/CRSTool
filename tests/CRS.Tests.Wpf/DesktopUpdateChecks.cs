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
        var selected = (await new DesktopUpdateService(http).CheckAsync(default)).Release;
        if (selected is null || selected.Version.ToString(3) != newer || selected.ArchiveBytes != 500 ||
            selected.HasSignature || handler.Requests != 2)
            throw new Exception("桌面更新没有在分页中正确筛选可安装的最新正式版。");
        if (selected.Asset(selected.Archive).AbsoluteUri !=
            $"https://github.com/sword0880/CRSTool/releases/download/desktop-v{newer}/CRS.Desktop.Wpf-{newer}-win-x64.zip")
            throw new Exception("桌面更新资产没有绑定规范的 GitHub 发行地址。");

        using var empty = new HttpClient(new FakeHttp(_ => releases.Take(29).ToArray()));
        if (await new DesktopUpdateService(empty).CheckAsync(default) is not { Release: null, ManualPage: null })
            throw new Exception("预发布、草稿、旧版或缺少校验清单的发行不可安装。");

        using var signed = new HttpClient(new FakeHttp(_ => [Release($"desktop-v{next}", Assets(next))]));
        if (await new DesktopUpdateService(signed).CheckAsync(default) is not { Release.HasSignature: true })
            throw new Exception("带分离签名的发行应继续使用签名校验。");

        await VerifyRateLimitFallbackAsync(current, next, newer, newest);
        await GitHubPublicUpdateChecks.CheckDesktopAsync();
        await VerifyDownloadsAsync(selected);
        await VerifyMachineDownloadAsync(selected);
        await DesktopUpdateVerifierChecks.RunAsync();
        DesktopVersionRetentionChecks.Run();
        DesktopStartupConfirmationChecks.Run();
        VerifyInstallerFailureDiagnostics();
        await VerifyAutomaticInstallationAsync(selected);
        Console.WriteLine("桌面更新通过：正式版发现、限流降级、多资产校验清单、缓存复用和下载失败清理。");
    }

    private static async Task VerifyAutomaticInstallationAsync(DesktopRelease release)
    {
        var gate = new DesktopUpdateInstallGate();
        var machine = new DownloadedDesktopUpdate(release, new string('a', 64), null, MachineInstaller: true);
        var portable = machine with { MachineInstaller = false };
        var attempts = Directory.CreateTempSubdirectory("crs-install-attempts-");
        try
        {
            var before = new DesktopUpdateInstallGate(attempts.FullName);
            var after = new DesktopUpdateInstallGate(attempts.FullName);
            if (!before.TryBegin(machine, automatic: true)) throw new Exception("首次自动安装未获准。");
            before.End();
            if (after.TryBegin(machine, automatic: true) || !after.TryBegin(machine, automatic: false))
                throw new Exception("进程重建后必须保留手动重试并抑制重复的自动授权。");
            after.End();
        }
        finally { attempts.Delete(true); }
        if (gate.CanAttemptAutomatically(portable) || gate.TryBegin(portable, automatic: true))
            throw new Exception("Portable Desktop must not start an unattended elevated install.");
        if (!gate.CanAttemptAutomatically(machine) || !gate.TryBegin(machine, automatic: true))
            throw new Exception("Verified machine update was not eligible for automatic installation.");
        if (gate.TryBegin(machine, automatic: false) || !gate.IsInstalling)
            throw new Exception("Concurrent machine update was not prevented.");
        gate.End(); // A UAC cancellation or installer failure must leave a manual retry available.
        if (gate.CanAttemptAutomatically(machine) || gate.TryBegin(machine, automatic: true))
            throw new Exception("Automatic elevation was re-prompted after an unsuccessful attempt.");
        if (!gate.TryBegin(machine, automatic: false))
            throw new Exception("Manual installation retry was blocked.");
        gate.RecordInstalled(machine, "verified-desktop.exe");
        gate.End();
        if (gate.InstalledUpdate is not { } installed || installed.Version != release.Version ||
            installed.Executable != "verified-desktop.exe")
            throw new Exception("A successful install was not retained across workspace recreation.");

        var checks = 0;
        await DesktopUpdateInstallGate.WaitForReadyAsync(() => ++checks >= 3, default, TimeSpan.FromMilliseconds(1));
        if (checks != 3) throw new Exception("Automatic update did not wait for readiness.");
        using var cancellation = new CancellationTokenSource();
        var waiting = DesktopUpdateInstallGate.WaitForReadyAsync(() => false, cancellation.Token, TimeSpan.FromMilliseconds(1));
        cancellation.Cancel();
        try { await waiting; throw new Exception("Workspace cancellation did not stop the pending update."); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        Console.WriteLine("PASS Desktop automatic install eligibility, UAC retry, exclusive attempt and workspace readiness.");
    }
    private static void VerifyInstallerFailureDiagnostics()
    {
        var root = Directory.CreateTempSubdirectory("crs-desktop-install-log-");
        try
        {
            var log = Path.Combine(root.FullName, "setup.log");
            File.WriteAllText(log, "2026-12-21 13:33:28   {\"Success\":false,\"Error\":\"The process cannot access installation.lock because it is being used by another process.\",\"ExceptionType\":\"IOException\"}\n");
            var message = DesktopUpdateService.DescribeInstallerFailure(7, log);
            if (!message.Contains("安装锁") || !message.Contains(log))
                throw new Exception("Desktop updater did not surface legacy lock contention and log path.");
            File.WriteAllText(log, "{\"Success\":false,\"Error\":\"Desktop installation lock is busy.\",\"ExceptionType\":\"DesktopInstallationBusyException\"}\n");
            if (!DesktopUpdateService.DescribeInstallerFailure(7, log).Contains("安装锁"))
                throw new Exception("Desktop updater did not classify the new lock timeout.");
            File.WriteAllText(log, "{\"Success\":false,\"Error\":\"Invalid archive.\",\"ExceptionType\":\"InvalidDataException\"}\n");
            if (!DesktopUpdateService.DescribeInstallerFailure(7, log).Contains("Invalid archive."))
                throw new Exception("Desktop updater lost the underlying manager error.");
            File.Delete(log);
            if (!DesktopUpdateService.DescribeInstallerFailure(7, log).Contains("7"))
                throw new Exception("Missing installation log hid the original exit code.");
        }
        finally { root.Delete(recursive: true); }
    }
    private static async Task VerifyRateLimitFallbackAsync(Version current, string next, string newer, string newest)
    {
        const string page = "https://github.com/sword0880/CRSTool/releases";
        var feed = $"""
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><link href="{page}/tag/desktop-v{next}" /></entry>
              <entry><link href="{page}/tag/desktop-v{newer}" /></entry>
              <entry><link href="{page}/tag/desktop-v{newest}-preview.1" /></entry>
              <entry><link href="{page}/tag/worker-v99.0.0" /></entry>
              <entry><link href="https://example.com/sword0880/CRSTool/releases/tag/desktop-v{newest}" /></entry>
            </feed>
            """;
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests })
        {
            using var http = new HttpClient(new RateLimitedHttp(status, feed));
            var result = await new DesktopUpdateService(http).CheckAsync(default);
            if (result.Release is not null || result.PublicVersion != Version.Parse(newer) ||
                result.ManualPage != $"{page}/tag/desktop-v{newer}")
                throw new Exception("API 限流后，应从公开订阅找到较新桌面版本并提供发行页入口。");
        }

        var currentFeed = $"""<feed xmlns="http://www.w3.org/2005/Atom"><entry><link href="{page}/tag/desktop-v{current}" /></entry></feed>""";
        foreach (var unavailableFeed in new[] { currentFeed, "<invalid", null })
        {
            using var http = new HttpClient(new RateLimitedHttp(HttpStatusCode.Forbidden, unavailableFeed));
            var result = await new DesktopUpdateService(http).CheckAsync(default);
            if (result.Release is not null || result.PublicVersion is not null || result.ManualPage != page)
                throw new Exception("公开订阅没有可用的新版信息时，应保留手动查看入口。");
        }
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
            var progress = new RecordedProgress();
            var download = await updater.DownloadUpdateAsync(release, default, progress);
            if (!progress.Values.Where(x => !x.Verifying).Select(x => x.ReceivedBytes).SequenceEqual(new long[] { 0, expected.Length }) ||
                !progress.Values[^1].Verifying)
                throw new Exception("普通下载进度未准确反映实际下载和校验阶段。");
            var cached = Path.Combine(root.FullName, "Downloads", release.Archive);
            if (download.Publisher is not null || !File.ReadAllBytes(cached).SequenceEqual(expected) ||
                Directory.Exists(Path.Combine(root.FullName, release.Version.ToString(3))))
                throw new Exception("自动下载应缓存完整包，并等待用户确认安装。");

            downloads.Manifest += $"{new string('1', 64)}  CRS-Desktop-Setup-x64.exe\r\n";
            await updater.DownloadUpdateAsync(release, default);
            if (downloads.ArchiveRequests != 1) throw new Exception("同一发行的已校验缓存应被复用。");

            var publishedManifest = downloads.Manifest;
            downloads.Manifest += $"{hash}  {release.Archive}\n";
            await RejectDownloadAsync(updater, release);
            downloads.Manifest = publishedManifest;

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
            downloads.Archive = expected;
            using (var cancellation = new CancellationTokenSource())
            {
                downloads.OnArchive = cancellation.Cancel;
                var cancelled = false;
                try { await updater.DownloadUpdateAsync(release, cancellation.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                if (!cancelled) throw new Exception("取消下载没有终止更新。");
                downloads.OnArchive = null;
            }
            if (File.Exists(cached) || Directory.EnumerateDirectories(root.FullName, ".update-*").Any() ||
                Directory.EnumerateDirectories(Path.Combine(root.FullName, ".download-leases"), "lease-*").Any())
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

    private static async Task VerifyMachineDownloadAsync(DesktopRelease release)
    {
        var bytes=new byte[8*1024*1024+7];
        bytes[^1]=0x7F;
        var hash=Convert.ToHexString(SHA256.HashData(bytes));
        release=release with {SetupBytes=bytes.Length,SetupDigest="sha256:"+hash};
        var root=Directory.CreateTempSubdirectory("crs-system-installer-");
        try
        {
            using var transport=new FakeInstallerDownload(release,bytes,hash);
            using var http=new HttpClient(transport);
            var service=new DesktopUpdateService(http,root.FullName);
            var progress = new RecordedProgress();
            var update=await service.DownloadInstallerAsync(release,default,progress);
            var transferred = progress.Values.Where(x => !x.Verifying).ToArray();
            if (!transferred.Select(x => x.ReceivedBytes).SequenceEqual(new long[] { 0, 8*1024*1024, bytes.Length }) ||
                transferred.Any(x => x.TotalBytes != bytes.Length) ||
                !transferred[^1].Describe(release.Version).Contains("100%") ||
                !progress.Values[^1].Verifying ||
                new DesktopDownloadProgress(1024, null).Describe(release.Version).Contains('%'))
                throw new Exception("分段下载进度、断流重试或校验阶段显示不正确。");
            var cache=Path.Combine(root.FullName,"Downloads",release.Tag,DesktopRelease.Setup);
            if(!update.MachineInstaller || transport.Ranges!=3 || !File.ReadAllBytes(cache).SequenceEqual(bytes))
                throw new Exception("系统安装程序分段下载、断流重试或 SHA-256 校验失败。");
            var cachedProgress = new RecordedProgress();
            await service.DownloadInstallerAsync(release,default,cachedProgress);
            if (cachedProgress.Values.Count != 1 || !cachedProgress.Values[0].Verifying)
                throw new Exception("已下载的缓存应只报告校验阶段。");
            if(transport.Ranges!=3)throw new Exception("系统安装程序未复用已校验的缓存。");
            try { await service.DownloadInstallerAsync(release with{SetupDigest="sha256:"+new string('0',64)},default); }
            catch(InvalidDataException) { return; }
            throw new Exception("系统更新接受了与发行信息不符的安装程序摘要。");
        }
        finally {root.Delete(recursive:true);}
    }

    private sealed class RecordedProgress : IProgress<DesktopDownloadProgress>
    {
        internal List<DesktopDownloadProgress> Values { get; } = [];
        public void Report(DesktopDownloadProgress value) => Values.Add(value);
    }

    private sealed class FakeInstallerDownload(DesktopRelease release,byte[] bytes,string hash):HttpMessageHandler
    {
        internal int Ranges{get;private set;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            if(request.RequestUri==release.Asset("SHA256SUMS.txt"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){RequestMessage=request,
                    Content=new StringContent($"{hash}  {DesktopRelease.Setup}\n")});
            if(request.RequestUri?.GetLeftPart(UriPartial.Path)!=release.Asset(DesktopRelease.Setup).AbsoluteUri ||
                request.Headers.Range?.Ranges.SingleOrDefault() is not {From:{ } from,To:{ } to})
                throw new Exception("系统更新请求未绑定官方安装程序范围。");
            Ranges++;
            var content=new ByteArrayContent(bytes,(int)from,Ranges==1?1:(int)(to-from+1));
            content.Headers.ContentRange=new System.Net.Http.Headers.ContentRangeHeaderValue(from,to,bytes.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent){RequestMessage=request,Content=content});
        }
    }

    private sealed class FakeDownload(DesktopRelease release, string hash, byte[] archive) : HttpMessageHandler
    {
        internal int ArchiveRequests { get; private set; }
        internal byte[] Archive { get; set; } = archive;
        internal Action? OnArchive { get; set; }
        internal string Manifest { get; set; } = $"{hash}  {release.Archive}\n";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpContent content;
            if (request.RequestUri == release.Asset("SHA256SUMS.txt"))
                content = new StringContent(Manifest);
            else if (request.RequestUri == release.Asset(release.Archive))
            {
                ArchiveRequests++;
                OnArchive?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                content = new ByteArrayContent(Archive);
            }
            else throw new Exception("更新服务请求了意外的资产。");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    private static object Release(string tag, object[] assets, bool prerelease = false, bool draft = false)
        => new { tag_name = tag, assets, prerelease, draft };

    private static object[] Assets(string version) =>
        [new { name = $"CRS.Desktop.Wpf-{version}-win-x64.zip", size = 500, state = "uploaded" },
            new { name = "SHA256SUMS.txt", size = 200, state = "uploaded" }, new { name = "SHA256SUMS.txt.p7s", size = 1500, state = "uploaded" }];

    private sealed class RateLimitedHttp(HttpStatusCode apiStatus, string? feed) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri?.AbsoluteUri == GitHubPublicUpdates.RefsUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (request.RequestUri?.Host == "api.github.com")
                return Task.FromResult(new HttpResponseMessage(apiStatus));
            if (request.RequestUri?.AbsoluteUri != "https://github.com/sword0880/CRSTool/releases.atom")
                throw new Exception("限流降级只能访问指定仓库的公开发行订阅。");
            return Task.FromResult(feed is null ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed) });
        }
    }

    private sealed class FakeHttp(Func<int, object[]> releases) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri?.AbsoluteUri == GitHubPublicUpdates.RefsUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (request.RequestUri is not { Host: "api.github.com" } uri || uri.AbsolutePath != "/repos/sword0880/CRSTool/releases")
                throw new Exception("发行请求必须指向指定 GitHub 仓库。");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(releases(++Requests)) });
        }
    }
}
