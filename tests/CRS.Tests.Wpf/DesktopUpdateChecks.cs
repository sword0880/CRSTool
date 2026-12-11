using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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
            Release($"desktop-v{newest}", Assets(newest).Take(2).ToArray()),
            Release($"desktop-v{newer}.1", Assets(newer)),
        }).ToArray();
        using var handler = new FakeHttp(page => page == 1 ? releases : new[]
        {
            Release($"desktop-v{next}", Assets(next)),
            Release($"desktop-v{newer}", Assets(newer)),
            Release($"desktop-v{newest}", Assets(newest).Append(Assets(newest)[0]).ToArray()),
        });
        using var http = new HttpClient(handler);
        var selected = await new DesktopUpdateService(http).CheckAsync(default);
        if (selected is null || selected.Version.ToString(3) != newer || selected.ArchiveBytes != 500 || handler.Requests != 2)
            throw new Exception("桌面更新没有在分页中正确筛选可安装的最新正式版。");
        if (selected.Asset(selected.Archive).AbsoluteUri !=
            $"https://github.com/sword0880/CRSTool/releases/download/desktop-v{newer}/CRS.Desktop.Wpf-{newer}-win-x64.zip")
            throw new Exception("桌面更新资产没有绑定规范的 GitHub 发行地址。");

        using var empty = new HttpClient(new FakeHttp(_ => releases.Take(29).ToArray()));
        if (await new DesktopUpdateService(empty).CheckAsync(default) is not null)
            throw new Exception("预览、草稿、旧版和不完整签名资产不可安装。");
        Console.WriteLine("桌面更新发现通过：分页、稳定标签、版本比较、签名资产筛选及固定下载地址。");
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
