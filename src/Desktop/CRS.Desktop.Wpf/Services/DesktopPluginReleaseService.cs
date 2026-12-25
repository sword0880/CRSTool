using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using CRS.Common.Integrity;
using CRS.PluginHost;

namespace CRS.DesktopClient.Services;

internal sealed record DesktopPluginRelease(Version Version, string Tag, string Asset, long Size, string Sha256);
internal sealed record DesktopPluginListing(DesktopPluginChannel Channel, DesktopPluginRelease Release,
    Version DesktopVersion, Version MinimumWorkerVersion);

internal sealed class DesktopPluginReleaseService(HttpClient http, Version hostVersion)
{
    private const long MaxArchive = 64L * 1024 * 1024;
    private const long MaxExpanded = 200L * 1024 * 1024;
    private static readonly Version LegacyMinimumWorker = new(2, 0, 5);
    internal static DesktopPluginReleaseService Shared { get; } = new(CreateClient(), DesktopUpdateService.CurrentVersion);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CRS-Desktop-Plugin-Updater/1");
        return client;
    }

    internal async Task<IReadOnlyList<DesktopPluginListing>> BrowseAsync(IEnumerable<DesktopPluginChannel> channels,
        CancellationToken token)
    {
        var official = channels.ToArray();
        try
        {
            var listings=await BrowsePublicAsync(official,token).ConfigureAwait(false);
            if(listings.Count>0)return listings;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException)
        {
            // 与插件更新共用公开 Git 标签和发行附件，失败时兼容 GitHub API。
        }
        return await BrowseApiAsync(official,token).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<DesktopPluginListing>> BrowsePublicAsync(DesktopPluginChannel[] channels,
        CancellationToken token)
    {
        var desktopTag = $"desktop-v{hostVersion.ToString(3)}";
        var bundled = await ReadPublicListingsAsync(desktopTag, channels, token).ConfigureAwait(false);
        // A bundled release alone cannot prove that no independent plugin update exists.
        // Let BrowseAsync fall back to the release API if public tag discovery fails.
        var tags = await GitHubPublicUpdates.ReadTagsAsync(http, token).ConfigureAwait(false);

        foreach (var channel in channels)
        {
            var versions = tags.Select(tag=>ReadVersion(tag,channel.TagPrefix)).OfType<Version>().Distinct().OrderDescending();
            foreach (var version in versions.Take(3))
            {
                if (bundled.Any(item=>item.Channel.Id==channel.Id && item.DesktopVersion==hostVersion && item.Release.Version>=version)) break;
                var listings = await ReadPublicListingsAsync(channel.TagPrefix+version.ToString(3), [channel], token).ConfigureAwait(false);
                bundled.AddRange(listings);
                if (listings.Any(item=>item.DesktopVersion==hostVersion)) break;
            }
        }
        return ChooseListings(bundled);
    }

    private async Task<List<DesktopPluginListing>> ReadPublicListingsAsync(string tag, DesktopPluginChannel[] channels,
        CancellationToken token)
    {
        var manifest = await GitHubPublicUpdates.ReadAssetAsync(http,tag,"SHA256SUMS.txt",8192,token).ConfigureAwait(false);
        var listings = new List<DesktopPluginListing>();
        if (manifest is null) return listings;
        foreach (var line in System.Text.Encoding.UTF8.GetString(manifest).Split('\n',StringSplitOptions.TrimEntries))
        {
            var separator=line.IndexOf("  ",StringComparison.Ordinal);
            if(separator!=64 || !ContentFingerprint.IsSha256Hex(line[..separator]))continue;
            var name=line[(separator+2)..];
            foreach (var channel in channels)
            {
                if (!ReadListingIdentity(tag,channel,name,out var plugin,out var desktop)) continue;
                var metadataName=name+".json";
                var metadataHash=GitHubPublicUpdates.FindChecksum(manifest,metadataName);
                (Version Worker,long? PackageBytes)? compatibility=metadataHash is null ? null
                    : await ReadCompatibilityAsync(tag,metadataName,token,metadataHash).ConfigureAwait(false);
                var size=compatibility?.PackageBytes;
                if (size is null)
                {
                    var asset=await GitHubPublicUpdates.InspectAssetAsync(http,tag,name,token).ConfigureAwait(false);
                    if(!asset.Exists)continue;
                    size=asset.Length;
                }
                if(size is >0 and <=MaxArchive)
                    listings.Add(new(channel,new(plugin,tag,name,size.Value,line[..separator]),desktop,compatibility?.Worker??LegacyMinimumWorker));
            }
        }
        return listings;
    }

    private async Task<IReadOnlyList<DesktopPluginListing>> BrowseApiAsync(DesktopPluginChannel[] official,
        CancellationToken token)
    {
        var found = new List<DesktopPluginListing>();
        var metadataAssets = new HashSet<(string Tag, string Name)>();
        for (var page = 1; page <= 10; page++)
        {
            var releases = await http.GetFromJsonAsync<Publication[]>(
                $"https://api.github.com/repos/{WorkerGitHubReleases.Repository}/releases?per_page=50&page={page}", token)
                .ConfigureAwait(false) ?? throw new InvalidDataException("GitHub 未返回插件发行列表。");
            foreach (var publication in releases.Where(release => !release.Draft && !release.Prerelease && release.Tag is not null))
            {
                var tag = publication.Tag!;
                foreach (var asset in publication.Assets ?? [])
                    if (asset is { State: "uploaded", Name: { } metadataName } && metadataName.EndsWith(".zip.json", StringComparison.Ordinal))
                        metadataAssets.Add((tag, metadataName));
                foreach (var channel in official)
                foreach (var asset in publication.Assets ?? [])
                {
                    if (asset is not { Name: { } name, State: "uploaded", Size: > 0 and <= MaxArchive,
                        Digest: { Length: 71 } digest } || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                        !ContentFingerprint.IsSha256Hex(digest[7..]) || !ReadListingIdentity(tag,channel,name,out var plugin,out var desktop)) continue;
                    found.Add(new(channel, new(plugin, tag, name, asset.Size, digest[7..]), desktop, LegacyMinimumWorker));
                }
            }
            if (releases.Length < 50) break;
        }
        var selected = ChooseListings(found);
        for (var i = 0; i < selected.Length; i++)
        {
            var item = selected[i];
            var metadataName = item.Release.Asset + ".json";
            if (!metadataAssets.Contains((item.Release.Tag, metadataName))) continue;
            var compatibility=await ReadCompatibilityAsync(item.Release.Tag,metadataName,token).ConfigureAwait(false);
            selected[i] = item with { MinimumWorkerVersion = compatibility.Worker };
        }
        return selected;
    }

    private DesktopPluginListing[] ChooseListings(IEnumerable<DesktopPluginListing> found)=>found.GroupBy(item => item.Channel.Id)
        .Select(group => group.OrderByDescending(item => item.DesktopVersion==hostVersion).ThenByDescending(item => item.Release.Version)
            .ThenByDescending(item => item.DesktopVersion).First()).OrderBy(item=>item.Channel.Name).ToArray();

    private static bool ReadListingIdentity(string tag,DesktopPluginChannel channel,string name,out Version plugin,out Version desktop)
    {
        plugin=desktop=null!;
        var prefix=$"CRS.{channel.AssetName}.Desktop-";
        const string suffix="-win-x64.zip";
        if (name.Length<=prefix.Length+suffix.Length || !name.StartsWith(prefix,StringComparison.Ordinal) || !name.EndsWith(suffix,StringComparison.Ordinal) ||
            name[prefix.Length..^suffix.Length].Split("-wpf-",StringSplitOptions.None) is not [var pluginText,var desktopText] ||
            ReadVersion(pluginText,"") is not { } pluginVersion || ReadVersion(desktopText,"") is not { } desktopVersion ||
            (tag!=channel.TagPrefix+pluginText && tag!="desktop-v"+desktopText))return false;
        plugin=pluginVersion;
        desktop=desktopVersion;
        return true;
    }

    private async Task<(Version Worker,long? PackageBytes)> ReadCompatibilityAsync(string tag,string name,CancellationToken token,
        string? hash=null)
    {
        var bytes=await GitHubPublicUpdates.ReadAssetAsync(http,tag,name,2048,token).ConfigureAwait(false);
        if(bytes is null || hash is not null && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GitHub 发行的插件兼容说明缺失或校验失败。");
        var compatibility=System.Text.Json.JsonSerializer.Deserialize<Compatibility>(bytes);
        if(compatibility?.MinimumWorkerVersion is not { } minimum || ReadVersion(minimum,"") is not { } worker)
            throw new InvalidDataException("插件的 Worker 兼容版本无效。");
        return (worker,compatibility.PackageBytes);
    }

    internal async Task<DesktopPluginRelease?> CheckAsync(Version current, DesktopPluginUpdateStore store, CancellationToken token)
    {
        try
        {
            var tags = await GitHubPublicUpdates.ReadTagsAsync(http, token).ConfigureAwait(false);
            var prefix = store.Channel.TagPrefix;
            var versions = tags.Select(tag => ReadVersion(tag, prefix)).OfType<Version>().Distinct().OrderDescending().ToArray();
            if (versions.Length > 0 && versions[0] <= current) return null;
            foreach (var version in versions.Where(version => store.CanOffer(version, current)).Take(8))
            {
                var tag = prefix + version.ToString(3);
                var name = ArchiveName(store.Channel, version);
                var manifest = await GitHubPublicUpdates.ReadAssetAsync(http, tag, "SHA256SUMS.txt", 8192, token)
                    .ConfigureAwait(false);
                if (manifest is null || GitHubPublicUpdates.FindChecksum(manifest, name) is not { } hash) continue;
                var asset = await GitHubPublicUpdates.InspectAssetAsync(http, tag, name, token).ConfigureAwait(false);
                if (asset is { Exists: true, Length: > 0 and <= MaxArchive })
                    return new(version, tag, name, asset.Length.Value, hash);
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException)
        {
            // 旧插件发行或公开 Git 查询失败时保留 API 兼容路径。
        }
        return await CheckApiAsync(current, store, token).ConfigureAwait(false);
    }

    private async Task<DesktopPluginRelease?> CheckApiAsync(Version current, DesktopPluginUpdateStore store, CancellationToken token)
    {
        const int size = 30;
        var prefix = store.Channel.TagPrefix;
        DesktopPluginRelease? latest = null;
        for (var page = 1; page <= 20; page++)
        {
            var releases = await http.GetFromJsonAsync<Publication[]>(
                $"https://api.github.com/repos/{WorkerGitHubReleases.Repository}/releases?per_page={size}&page={page}", token)
                .ConfigureAwait(false) ?? throw new InvalidDataException("GitHub 未返回插件发行列表。");
            foreach (var release in releases)
            {
                if (release.Draft || release.Prerelease || release.Tag is not { } tag ||
                    ReadVersion(tag, prefix) is not { } version ||
                    latest is not null && latest.Version >= version)
                    continue;

                var name = ArchiveName(store.Channel, version);
                var assets = release.Assets?.Where(asset => asset.Name == name).Take(2).ToArray();
                if (assets is not [{ State: "uploaded", Size: > 0 and <= MaxArchive, Digest: { Length: 71 } digest } asset] ||
                    !digest.StartsWith("sha256:", StringComparison.Ordinal) || !ContentFingerprint.IsSha256Hex(digest[7..]) ||
                    !store.CanOffer(version, current))
                    continue;
                latest = new(version, tag, name, asset.Size, digest[7..]);
            }
            if (releases.Length < size) return latest;
        }
        throw new InvalidDataException("GitHub 发行列表超出插件更新检查范围。");
    }

    internal async Task RefreshRevocationsAsync(IEnumerable<DesktopPluginUpdateStore> stores, CancellationToken token)
    {
        const string feed = "https://raw.githubusercontent.com/sword0880/CRSTool/main/release/plugin-revocations.json";
        var document = await http.GetFromJsonAsync<DesktopPluginRevocationDocument>(feed, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("GitHub 未返回桌面插件撤销清单。");
        document.Validate();
        foreach (var store in stores) store.UpdateRevocations(document);
    }

    private Task RefreshRevocationsAsync(DesktopPluginUpdateStore store, CancellationToken token) =>
        RefreshRevocationsAsync([store], token);

    internal async Task RefreshRevocationsOrUseCacheAsync(IEnumerable<DesktopPluginUpdateStore> stores, CancellationToken token)
    {
        var snapshot = stores.ToArray();
        try
        {
            await RefreshRevocationsAsync(snapshot, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (snapshot.Any(store => !store.HasRevocationSnapshot)) throw;
            System.Diagnostics.Trace.TraceWarning("Desktop plugin revocation feed timed out; using last verified cache.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            if (snapshot.Any(store => !store.HasRevocationSnapshot)) throw;
            System.Diagnostics.Trace.TraceWarning("Desktop plugin revocation feed unavailable or invalid; using last verified cache: {0}", error.GetType().Name);
        }
    }

    internal async Task DownloadAndStageAsync(DesktopPluginRelease release, Version current, DesktopPluginUpdateStore store, CancellationToken token)
    {
        // Refresh immediately before staging. If the feed is unavailable, fail closed for new installs/updates;
        // the last verified local snapshot remains available for startup and recovery decisions.
        await RefreshRevocationsAsync(store, token).ConfigureAwait(false);
        if (release.Version <= current || release.Version.Revision >= 0 || release.Version.Build < 0 ||
            (release.Tag != store.Channel.TagPrefix + release.Version.ToString(3) && release.Tag != $"desktop-v{hostVersion.ToString(3)}") ||
            release.Asset != ArchiveName(store.Channel, release.Version) ||
            release.Size is <= 0 or > MaxArchive || !ContentFingerprint.IsSha256Hex(release.Sha256))
            throw new InvalidDataException("GitHub 插件发行信息不符合当前更新通道。");
        using var stageLease = store.CreateManagedStagingDirectory();
        var stage = stageLease.Path;
        var archive = Path.Combine(stage, "package.zip");
        await WorkerGitHubReleases.DownloadAssetAsync(http,
            $"{WorkerGitHubReleases.ReleasesPage}/download/{release.Tag}/{release.Asset}",
            release.Size, MaxArchive, release.Sha256, archive, token).ConfigureAwait(false);

        var relative = $"{store.Channel.Id}/{release.Version.ToString(3)}";
        var destination = PackageVerifier.Resolve(stage, relative);
        using (var zip = ZipFile.OpenRead(archive))
        {
            if (zip.Entries.Count > 2048 || zip.Entries.Sum(entry => entry.Length) > MaxExpanded)
                throw new InvalidDataException("桌面插件包解压大小超出限制。");
            zip.ExtractToDirectory(destination);
        }
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(file);
            hashes.Add(Path.GetRelativePath(destination, file).Replace('\\', '/'),
                Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)));
        }
        token.ThrowIfCancellationRequested();
        store.Stage(stage, new(relative, hashes), current);
    }

    private string ArchiveName(DesktopPluginChannel channel, Version version) =>
        $"CRS.{channel.AssetName}.Desktop-{version.ToString(3)}-wpf-{hostVersion.ToString(3)}-win-x64.zip";

    private static Version? ReadVersion(string tag, string prefix) =>
        tag.StartsWith(prefix, StringComparison.Ordinal) && Version.TryParse(tag[prefix.Length..], out var version) &&
        version.Build >= 0 && version.Revision < 0 && tag == prefix + version.ToString(3) ? version : null;

    private sealed record Publication([property: JsonPropertyName("tag_name")] string? Tag, bool Draft, bool Prerelease, Asset[]? Assets);
    private sealed record Asset(string? Name, string? State, long Size, string? Digest);
    private sealed record Compatibility([property: JsonPropertyName("minimumWorkerVersion")] string? MinimumWorkerVersion,
        [property: JsonPropertyName("packageBytes")] long? PackageBytes);
}

/// <summary>One independent background discovery deadline per installed plugin.</summary>
internal sealed class DesktopPluginUpdateSchedule
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan FailureRetry = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, DateTimeOffset> nextChecks = new(StringComparer.Ordinal);

    internal bool IsDue(string id, DateTimeOffset now) =>
        !nextChecks.TryGetValue(id, out var next) || now >= next;

    internal void RecordCheck(string id, DateTimeOffset now) => nextChecks[id] = now + CheckInterval;
    internal void RecordFailure(string id, DateTimeOffset now) => nextChecks[id] = now + FailureRetry;
}
