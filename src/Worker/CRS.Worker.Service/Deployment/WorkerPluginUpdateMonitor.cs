using System.Net.Http;
using System.Text.Json;
using CRS.Worker.Ipc;
using CRS.Update.Core;

namespace CRS.Worker.Service;

/// <summary>Release discovery and verified download on the Worker machine. Installation remains the responsibility of the transactional installer.</summary>
internal sealed class WorkerPluginUpdateMonitor
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);
    private const int PageSize = 100, MaxPages = 5;
    internal const long MaxArchiveBytes = 256L * 1024 * 1024;
    private WorkerPluginUpdateSnapshot? snapshot = new("Checking", DateTimeOffset.UtcNow, []);
    internal WorkerPluginUpdateSnapshot? Snapshot => Volatile.Read(ref snapshot);

    internal async Task RunAsync(string dataDirectory, string programDirectory, string trustFile, IReadOnlyList<string> installedIds,
        Action<string, string, string> diagnostic, CancellationToken token)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CRS-Worker-Plugin-Discovery/1");
        await RunLoopAsync(async checkToken =>
        {
            Baseline baseline;
            WorkerPluginUpdateSnapshot result;
            using (var discoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(checkToken))
            {
                discoveryDeadline.CancelAfter(TimeSpan.FromSeconds(45));
                baseline = await ReadBaselineAsync(programDirectory, trustFile, installedIds, discoveryDeadline.Token).ConfigureAwait(false);
                result = await DiscoverAsync(http, baseline, discoveryDeadline.Token).ConfigureAwait(false);
            }
            Volatile.Write(ref snapshot, result);
            return await WorkerPluginDownloadCache.StageAsync(http, dataDirectory, baseline, result, checkToken).ConfigureAwait(false);
        }, (duration, cancellation) => Task.Delay(duration, cancellation), diagnostic, token).ConfigureAwait(false);
    }

    internal async Task RunLoopAsync(Func<CancellationToken, Task<WorkerPluginUpdateSnapshot>> discover,
        Func<TimeSpan, CancellationToken, Task> wait, Action<string, string, string> diagnostic, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            WorkerPluginUpdateSnapshot result;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                try { result = await discover(deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    // Never interpret a network or baseline failure as "no updates".
                    result = new("Unavailable", DateTimeOffset.UtcNow, []);
                }
            }
            Volatile.Write(ref snapshot, result);
            try { diagnostic("PluginUpdateDiscovery", "service", result.State); }
            catch (Exception) { /* Discovery must never stop business scheduling. */ }
            try { await wait(result.State == "Checked" ? CheckInterval : RetryInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        }
    }

    private static async Task<Baseline> ReadBaselineAsync(string directory, string trustFile, IReadOnlyList<string> ids, CancellationToken token)
    {
        // This index has already been loaded by the trusted plugin catalog at service startup.
        using var input = File.OpenRead(trustFile);
        if (input.Length > 4 * 1024 * 1024) throw new InvalidDataException("Plugin index exceeds discovery limit.");
        var index = await JsonSerializer.DeserializeAsync<IndexEntry[]>(input,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing plugin index.");
        var versions = new Dictionary<string, Version>(StringComparer.Ordinal);
        foreach (var plugin in PluginRegistry.WorkerPlugins.Where(plugin => ids.Contains(plugin.Id, StringComparer.Ordinal)))
        {
            var entries = index.Where(entry => entry is not null && entry.Id == plugin.Id).ToArray();
            if (entries.Length != 1 || ParseVersion(entries[0].Version) is not { } version)
                throw new InvalidDataException("Invalid installed plugin version.");
            versions.Add(plugin.Id, version);
        }
        return new(typeof(BackgroundRuntime).Assembly.GetName().Version!.ToString(3),
            WorkerUpgradeJournal.ReleaseHash(directory), versions, WorkerCoreFingerprint.Compute(directory));
    }

    internal static async Task<WorkerPluginUpdateSnapshot> DiscoverAsync(HttpClient http, Baseline baseline, CancellationToken token)
    {
        var identity = baseline.Identity();
        var current = PluginRegistry.WorkerPlugins.Where(plugin => baseline.Versions.ContainsKey(plugin.Id)).ToArray();
        if (current.Length == 0) return new("Checked", DateTimeOffset.UtcNow, []);
        // The shared catalog and resolver are also used by the update agent, so both reach the same decision.
        var listing = await ReleaseCatalog.ReadAsync(http, token, PageSize, MaxPages, MaxArchiveBytes).ConfigureAwait(false);
        var rows = current.Select(plugin => ToStatus(WorkerPluginCompatibility.Resolve(plugin, identity, listing))).ToArray();
        return new(listing.Complete ? "Checked" : "Incomplete", DateTimeOffset.UtcNow, rows);
    }

    internal static WorkerPluginUpdateStatus ToStatus(PluginResolution resolution)
    {
        var installed = resolution.Installed.ToString(3);
        return resolution.Candidate is { } candidate
            ? new(resolution.Plugin.Id, installed, candidate.Version.ToString(3), "Available", candidate.Asset.Name,
                candidate.Asset.Sha256, candidate.Asset.Size)
            : new(resolution.Plugin.Id, installed, resolution.State == "Current" ? null : resolution.Newest?.ToString(3), resolution.State);
    }

    private static Version? ParseVersion(string? text) => WorkerPluginCompatibility.ParseVersion(text);

    internal sealed record Baseline(string WorkerVersion, string ReleaseHash, IReadOnlyDictionary<string, Version> Versions,
        string? CoreHash = null)
    {
        internal WorkerPluginBaseline Identity() => new(WorkerVersion, ReleaseHash, CoreHash, Versions);
    }
    private sealed record IndexEntry(string Id, string Version);
}
