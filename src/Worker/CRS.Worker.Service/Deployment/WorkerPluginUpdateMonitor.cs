using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using CRS.Common.Net;
using CRS.Worker.Ipc;
using CRS.Update.Core;

namespace CRS.Worker.Service;

/// <summary>Release discovery and verified download on the Worker machine. Installation remains the responsibility of the transactional installer.</summary>
internal sealed class WorkerPluginUpdateMonitor
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);
    private const int PageSize = 100, MaxPages = 5, MaxResponseBytes = 8 * 1024 * 1024;
    internal const long MaxArchiveBytes = 256L * 1024 * 1024;
    private const string Releases = "https://api.github.com/repos/sword0880/CRSTool/releases";
    private static readonly Channel[] Channels =
    [
        new("crs.national-team", "NationalTeam", "plugin-national-team-v"),
        new("crs.xueqiu-watch", "XueqiuWatch", "plugin-xueqiu-watch-v")
    ];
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
        foreach (var channel in Channels.Where(channel => ids.Contains(channel.Id, StringComparer.Ordinal)))
        {
            var entries = index.Where(entry => entry is not null && entry.Id == channel.Id).ToArray();
            if (entries.Length != 1 || ParseVersion(entries[0].Version) is not { } version)
                throw new InvalidDataException("Invalid installed plugin version.");
            versions.Add(channel.Id, version);
        }
        return new(typeof(BackgroundRuntime).Assembly.GetName().Version!.ToString(3),
            WorkerUpgradeJournal.ReleaseHash(directory), versions, WorkerCoreFingerprint.Compute(directory));
    }

    internal static async Task<WorkerPluginUpdateSnapshot> DiscoverAsync(HttpClient http, Baseline baseline, CancellationToken token)
    {
        if (ParseVersion(baseline.WorkerVersion) is null || !IsHash(baseline.ReleaseHash) ||
            (baseline.CoreHash is not null && !IsHash(baseline.CoreHash)))
            throw new InvalidDataException("Unknown Worker release baseline.");
        var current = Channels.Where(channel => baseline.Versions.ContainsKey(channel.Id)).ToArray();
        if (current.Length == 0) return new("Checked", DateTimeOffset.UtcNow, []);
        var compatible = new Dictionary<string, (Version Version, string Asset, string Digest, long Bytes)>(StringComparer.Ordinal);
        var newerWorkerPackage = new Dictionary<string, Version>(StringComparer.Ordinal);
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            using var response = await http.GetAsync($"{Releases}?per_page={PageSize}&page={page}",
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await BoundedContentReader.ReadAsync(response.Content, MaxResponseBytes, token).ConfigureAwait(false);
            var releases = JsonSerializer.Deserialize<Publication[]>(bytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("Missing release list.");
            if (releases.Length > PageSize) throw new InvalidDataException("Release list exceeds page limit.");
            foreach (var release in releases.Where(release => release is not null && !release.Draft && !release.Prerelease && release.Tag is not null))
            foreach (var channel in current)
            {
                if (!release.Tag!.StartsWith(channel.Tag, StringComparison.Ordinal) ||
                    ParseVersion(release.Tag[channel.Tag.Length..]) is not { } version ||
                    version <= baseline.Versions[channel.Id]) continue;
                var prefix = $"CRS.{channel.Asset}.Worker-{version}-worker-";
                string Name(string? core) => WorkerCoreFingerprint.AssetName(channel.Asset, version.ToString(3),
                    baseline.WorkerVersion, baseline.ReleaseHash, core);
                var name = Name(baseline.CoreHash);
                if (baseline.CoreHash is not null && !(release.Assets ?? []).Any(asset => asset?.Name == name))
                    name = Name(null);
                var assets = (release.Assets ?? []).Where(asset => asset is not null && asset.Name is not null && asset.State == "uploaded" &&
                    asset.Size is > 0 and <= MaxArchiveBytes && asset.Digest is { Length: 71 } digest &&
                    digest.StartsWith("sha256:", StringComparison.Ordinal) && IsHash(digest[7..])).ToArray();
                if (assets.Any(asset => asset.Name!.StartsWith(prefix, StringComparison.Ordinal) &&
                    asset.Name.EndsWith("-win-x64.zip", StringComparison.Ordinal)) &&
                    (!newerWorkerPackage.TryGetValue(channel.Id, out var known) || version > known))
                    newerWorkerPackage[channel.Id] = version;
                var matches = assets.Where(asset => asset.Name == name).ToArray();
                if (matches is [var match] && (release.Assets ?? []).Count(asset => asset?.Name == name) == 1 &&
                    (!compatible.TryGetValue(channel.Id, out var old) || version > old.Version))
                    compatible[channel.Id] = (version, name, match.Digest![7..], match.Size);
            }
            if (releases.Length < PageSize) { complete = true; break; }
        }
        var rows = current.Select(channel =>
        {
            var installed = baseline.Versions[channel.Id].ToString(3);
            if (compatible.TryGetValue(channel.Id, out var candidate))
                return new WorkerPluginUpdateStatus(channel.Id, installed, candidate.Version.ToString(3), "Available", candidate.Asset, candidate.Digest, candidate.Bytes);
            if (complete && newerWorkerPackage.TryGetValue(channel.Id, out var newer))
                return new WorkerPluginUpdateStatus(channel.Id, installed, newer.ToString(3), "BaselineMismatch");
            return new WorkerPluginUpdateStatus(channel.Id, installed, null, complete ? "Current" : "Unknown");
        }).ToArray();
        return new(complete ? "Checked" : "Incomplete", DateTimeOffset.UtcNow, rows);
    }

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);
    private static Version? ParseVersion(string? text) => Version.TryParse(text, out var version) &&
        version.Build >= 0 && version.Revision < 0 && version.ToString(3) == text ? version : null;

    internal sealed record Baseline(string WorkerVersion, string ReleaseHash, IReadOnlyDictionary<string, Version> Versions,
        string? CoreHash = null);
    private sealed record Channel(string Id, string Asset, string Tag);
    private sealed record IndexEntry(string Id, string Version);
    private sealed record Publication([property: JsonPropertyName("tag_name")] string? Tag, bool Draft, bool Prerelease, Asset[]? Assets);
    private sealed record Asset(string? Name, string? State, long Size, string? Digest);
}
