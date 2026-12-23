using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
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
        // Exercise both new and legacy health IPC, which has more than one constructor.
        var now = DateTimeOffset.UtcNow;
        var health = new BackgroundHealth("Running", now, now, 1) { PluginUpdates = snapshot };
        var restored = JsonSerializer.Deserialize<BackgroundHealth>(JsonSerializer.Serialize(health));
        var legacy = JsonSerializer.Deserialize<BackgroundHealth>(JsonSerializer.Serialize(health with { PluginUpdates = null }));
        if (restored is null || restored.PluginUpdates?.Plugins.Count != 2 || restored.State != "Running" || legacy is null || legacy.State != "Running" || legacy.PluginUpdates is not null)
            throw new Exception("Worker health IPC failed new/legacy JSON round-trip.");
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
        // Exercise the actual production loop (without a UI or any wall-clock delay).
        var monitor = new WorkerPluginUpdateMonitor();
        using var stop = new CancellationTokenSource();
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var reported = new List<string>();
        await monitor.RunLoopAsync(_ =>
        {
            attempts++;
            if (attempts == 1) throw new HttpRequestException("Simulated discovery outage.");
            return Task.FromResult(snapshot);
        }, (delay, _) =>
        {
            delays.Add(delay);
            if (delays.Count == 2) stop.Cancel();
            return Task.CompletedTask;
        }, (_, _, state) => reported.Add(state), stop.Token);
        if (attempts != 2 || !delays.SequenceEqual(new[] { TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15) }) ||
            !reported.SequenceEqual(new[] { "Unavailable", "Checked" }) || monitor.Snapshot != snapshot)
            throw new Exception("Worker discovery did not automatically retry and resume its normal schedule.");
        await VerifyDownloadAsync(baseline, snapshot, national);
        await VerifyActivationAsync(baseline, national);
        Console.WriteLine("PASS automatic Worker plugin discovery: exact baseline name, release channel, digest metadata and rate-limit handling.");
    }

    private static async Task VerifyDownloadAsync(WorkerPluginUpdateMonitor.Baseline baseline,
        WorkerPluginUpdateSnapshot snapshot, WorkerPluginUpdateStatus national)
    {
        var root = Path.Combine(Path.GetTempPath(), "CRS.PluginDownload." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var data = new byte[] { 1, 2, 3, 4, 5 };
            var digest = Convert.ToHexString(SHA256.HashData(data));
            var offered = national with { AssetSha256 = digest, AssetBytes = data.Length };
            var candidate = snapshot with { Plugins = new[] { offered } };
            var handler = new AssetHandler(data);
            using var client = new HttpClient(handler);
            var first = await WorkerPluginDownloadCache.StageAsync(client, root, baseline, candidate, default);
            var path = Path.Combine(root, "maintenance", "plugin-downloads", "crs.national-team.zip");
            if (first.Plugins.Single().State != "Downloaded" || !File.ReadAllBytes(path).SequenceEqual(data) || handler.Requests != 2)
                throw new Exception("Verified plugin archive was not staged.");
            var reused = await WorkerPluginDownloadCache.StageAsync(client, root, baseline, candidate, default);
            if (reused.Plugins.Single().State != "Downloaded" || handler.Requests != 2)
                throw new Exception("Verified cache should be reused without another download.");
            File.WriteAllBytes(path, new byte[] { 9, 9, 9, 9, 9 });
            var repaired = await WorkerPluginDownloadCache.StageAsync(client, root, baseline, candidate, default);
            if (repaired.Plugins.Single().State != "Downloaded" || !File.ReadAllBytes(path).SequenceEqual(data) || handler.Requests != 4)
                throw new Exception("Corrupted cache was not reverified and replaced.");
            var bad = candidate with { Plugins = new[] { offered with { AssetSha256 = new string('0', 64) } } };
            var failed = await WorkerPluginDownloadCache.StageAsync(client, root, baseline, bad, default);
            if (failed.State != "DownloadFailed" || failed.Plugins.Single().State != "DownloadFailed" || File.Exists(path) ||
                Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.partial").Any())
                throw new Exception("Unverified plugin download escaped staging.");
            using var evil = new HttpClient(new AssetHandler(data, "https://example.com/untrusted.zip"));
            var blocked = await WorkerPluginDownloadCache.StageAsync(evil, root, baseline, candidate, default);
            if (blocked.Plugins.Single().State != "DownloadFailed" || File.Exists(path))
                throw new Exception("Untrusted release redirect was not rejected.");
            await WorkerPluginDownloadCache.StageAsync(client, root, baseline, candidate, default);
            await WorkerPluginDownloadCache.StageAsync(client, root, baseline, snapshot with { Plugins = [] }, default);
            if (File.Exists(path)) throw new Exception("Obsolete plugin cache was not removed.");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("PASS verified plugin staging, cache reuse, corruption, redirect rejection and bounded cleanup.");
    }

    private static async Task VerifyActivationAsync(WorkerPluginUpdateMonitor.Baseline baseline, WorkerPluginUpdateStatus national)
    {
        var gate = new AutomaticPluginAdmission();
        if (!gate.TryEnter() || gate.TryReserve()) throw new Exception("An active request cannot be interrupted by an automatic upgrade.");
        gate.Exit();
        if (!gate.TryReserve() || gate.TryEnter() || gate.TryReserve()) throw new Exception("Upgrade admission was not exclusive.");
        gate.Release();
        if (!gate.TryEnter()) throw new Exception("Failed installation must reopen task admission.");
        gate.Exit();

        var row = national with { State = "Downloaded" };
        if (!WorkerAutomaticPluginActivation.ValidCandidate(row, baseline.ReleaseHash, baseline.WorkerVersion) ||
            WorkerAutomaticPluginActivation.ValidCandidate(row, new string('b', 64), baseline.WorkerVersion) ||
            WorkerAutomaticPluginActivation.ValidCandidate(national, baseline.ReleaseHash, baseline.WorkerVersion))
            throw new Exception("Automatic activation accepted an unverified or stale package.");
        var start = WorkerAutomaticPluginActivation.CreateStartInfo("installer.exe", "C:\\protected cache\\plugin.zip", row);
        if (start.UseShellExecute || !start.ArgumentList.SequenceEqual(new[] { "plugin-archive", "C:\\protected cache\\plugin.zip",
                "--archive-sha256", row.AssetSha256!, "--plugin", row.PluginId }))
            throw new Exception("Activation did not use the unsigned transactional installer route.");

        var root = Path.Combine(Path.GetTempPath(), "CRS.ActivationGate." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var cache = Path.Combine(root, "maintenance", "plugin-downloads");
            Directory.CreateDirectory(cache);
            var activationFile = Path.Combine(cache, "activation.json");
            using (var activation = new WorkerAutomaticPluginActivation(root, root, new WorkerPluginUpdateMonitor(), (_, _, _) => { }))
            {
                if (activation.BlockedByAttempt(baseline.ReleaseHash)) throw new Exception("An unattempted baseline was blocked.");
                File.WriteAllText(activationFile, JsonSerializer.Serialize(new
                {
                    Baseline = baseline.ReleaseHash, Plugin = row.PluginId, Version = row.ReleasedVersion,
                    Digest = row.AssetSha256, StartedUtc = DateTimeOffset.UtcNow
                }));
                if (!activation.BlockedByAttempt(baseline.ReleaseHash) || activation.BlockedByAttempt(new string('b', 64)))
                    throw new Exception("A recorded installation attempt was not scoped to the original full baseline.");
            }
            await using var catalog = new BackgroundPluginCatalog();
            using var repository = new EncryptedTaskRepository(Path.Combine(root, "scheduler.db"), key);
            await using var runtime = new BackgroundRuntime(repository, catalog);
            await runtime.StartAsync(default);
            if (!await runtime.TryReserveIdlePluginUpgradeAsync(default))
                throw new Exception("Idle Worker did not grant the automatic upgrade reservation.");
            var caller = new BackgroundCaller("S-1-5-18", true);
            var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "GetJobs");
            var blocked = await runtime.HandleAsync(request, caller, default);
            var health = await runtime.HandleAsync(request with { Command = "GetHealth" }, caller, default);
            if (blocked.Code != "Maintenance" || health.Health?.State != "Maintenance")
                throw new Exception("Reserved Worker admitted business work or hid its maintenance state.");
            await runtime.ReleaseIdlePluginUpgradeAsync(default);
            var resumed = await runtime.HandleAsync(request, caller, default);
            if (resumed.Code != "Ok") throw new Exception("Worker admissions did not resume after failed handoff.");
        }
        finally { CryptographicOperations.ZeroMemory(key); Directory.Delete(root, true); }
        Console.WriteLine("PASS automatic activation idle reservation, unsigned installer arguments and admission recovery.");
    }

    private sealed class AssetHandler(byte[] data, string redirect = "https://release-assets.githubusercontent.com/test.zip") : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests++;
            if (request.RequestUri?.Host == "github.com")
            {
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri(redirect);
                return Task.FromResult(response);
            }
            if (request.RequestUri?.Host != "release-assets.githubusercontent.com")
                throw new Exception("Unexpected asset endpoint.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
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
