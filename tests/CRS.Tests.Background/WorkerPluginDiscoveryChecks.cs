using System.Net;
using System.Net.Http.Json;
using CRS.Worker.Service;

internal static class WorkerPluginDiscoveryChecks
{
    internal static async Task RunAsync()
    {
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var baseline = new WorkerPluginUpdateMonitor.Baseline("2.0.10", hash,
            new Dictionary<string, Version> { ["crs.national-team"] = new(1, 0, 0), ["crs.xueqiu-watch"] = new(1, 0, 0) });
        object Asset(string name, string? digest = null) => new { name, state = "uploaded", size = 1234, digest = digest ?? "sha256:" + hash };
        object Release(string tag, object[] assets, bool prerelease = false, bool draft = false) =>
            new { tag_name = tag, prerelease, draft, assets };
        string Name(string plugin, string version, string fingerprint = "aaaaaaaaaaaa") =>
            $"CRS.{plugin}.Worker-{version}-worker-2.0.10-{fingerprint}-win-x64.zip";
        var good = Name("NationalTeam", "1.0.2");
        using var http = new HttpClient(new ReleasesHandler([
            Release("plugin-national-team-v1.0.3", [Asset(Name("NationalTeam", "1.0.3", "bbbbbbbbbbbb"))]),
            Release("plugin-national-team-v1.0.2", [Asset(good)]),
            Release("plugin-national-team-v1.0.4", [Asset(Name("NationalTeam", "1.0.4"))], prerelease: true),
            Release("plugin-national-team-v1.0.5", [Asset(Name("NationalTeam", "1.0.5"))], draft: true),
            Release("plugin-national-team-v1.0.6", [Asset(Name("NationalTeam", "1.0.6"), "sha256:invalid")]),
            Release("plugin-national-team-v1.0.7", [Asset(Name("NationalTeam", "1.0.7")), Asset(Name("NationalTeam", "1.0.7"))]),
            Release("plugin-xueqiu-watch-v1.0.1", [Asset(Name("XueqiuWatch", "1.0.1", "bbbbbbbbbbbb"))]),
            Release("plugin-xueqiu-watch-v1.0.2", [Asset("CRS.XueqiuWatch.Desktop-1.0.2-wpf-1.0.0-win-x64.zip")])
        ]));
        var snapshot = await WorkerPluginUpdateMonitor.DiscoverAsync(http, baseline, default);
        var national = snapshot.Plugins.Single(plugin => plugin.PluginId == "crs.national-team");
        var xueqiu = snapshot.Plugins.Single(plugin => plugin.PluginId == "crs.xueqiu-watch");
        if (snapshot.State != "Checked" || national.State != "Available" || national.ReleasedVersion != "1.0.2" ||
            national.AssetName != good || xueqiu.State != "BaselineMismatch" || xueqiu.AssetName is not null)
            throw new Exception("Worker plugin discovery accepted an incompatible or unofficial package.");
        using var empty = new HttpClient(new ReleasesHandler([]));
        var current = await WorkerPluginUpdateMonitor.DiscoverAsync(empty, baseline, default);
        if (current.Plugins.Any(p => p.State != "Current"))
            throw new Exception("Empty complete catalog was not recognized.");
        using var limited = new HttpClient(new ReleasesHandler([], HttpStatusCode.TooManyRequests));
        try
        {
            await WorkerPluginUpdateMonitor.DiscoverAsync(limited, baseline, default);
            throw new Exception("Rate-limited discovery was treated as a successful current check.");
        }
        catch (HttpRequestException) { }
        if (WorkerPluginUpdateMonitor.CheckInterval != TimeSpan.FromMinutes(15) ||
            WorkerPluginUpdateMonitor.RetryInterval != TimeSpan.FromMinutes(5))
            throw new Exception("Unexpected background polling policy.");
        Console.WriteLine("PASS automatic Worker plugin discovery: exact baseline name, release channel, digest metadata and rate-limit handling.");
    }

    private sealed class ReleasesHandler(object[] releases, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.RequestUri?.AbsoluteUri != "https://api.github.com/repos/sword0880/CRSTool/releases?per_page=100&page=1")
                throw new Exception("Unexpected discovery endpoint.");
            return Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(releases) });
        }
    }
}
