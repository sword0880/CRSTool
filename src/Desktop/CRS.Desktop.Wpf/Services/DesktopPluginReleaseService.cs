using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using CRS.Common.Integrity;
using CRS.PluginHost;
using CRS.Update.Core;

namespace CRS.DesktopClient.Services;

internal sealed record DesktopPluginRelease(Version Version, string Tag, string Asset, long Size, string Sha256);
internal sealed record DesktopPluginListing(DesktopPluginChannel Channel, DesktopPluginRelease Release,
    Version DesktopVersion, Version MinimumWorkerVersion, string? Restriction = null);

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
        CancellationToken token, Version? worker = null)
    {
        var official = channels.ToArray();
        try
        {
            var listings=await BrowsePublicAsync(official,token,worker).ConfigureAwait(false);
            if(listings.Count>0)return listings;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException)
        {
            // 与插件更新共用公开 Git 标签和发行附件，失败时兼容 GitHub API。
        }
        return ChooseListings(await BrowseApiAsync(official, token).ConfigureAwait(false), worker);
    }

    private async Task<IReadOnlyList<DesktopPluginListing>> BrowsePublicAsync(DesktopPluginChannel[] channels,
        CancellationToken token, Version? worker)
    {
        var desktopTag = $"desktop-v{hostVersion.ToString(3)}";
        var bundled = await ReadPublicListingsAsync(desktopTag, channels, token).ConfigureAwait(false);
        // A bundled release alone cannot prove that no independent plugin update exists.
        // Let BrowseAsync fall back to the release API if public tag discovery fails.
        var tags = await GitHubPublicUpdates.ReadTagsAsync(http, token).ConfigureAwait(false);

        foreach (var channel in channels)
        {
            var versions = tags.Select(tag=>ReadVersion(tag,channel.TagPrefix)).OfType<Version>().Distinct().OrderDescending();
            var inspected = 0;
            foreach (var version in versions)
            {
                if (bundled.Any(item=>item.Channel.Id==channel.Id && Compatible(item, worker) && item.Release.Version>=version)) break;
                // 单个标签逐次探测达到预算后转向分页目录，避免把只读了前八个标签当作完整结果。
                if (++inspected > 8) throw new InvalidDataException("需要从发行目录继续查找兼容插件。");
                var listings = await ReadPublicListingsAsync(channel.TagPrefix+version.ToString(3), [channel], token).ConfigureAwait(false);
                bundled.AddRange(listings);
                if (listings.Any(item => Compatible(item, worker))) break;
            }
        }
        return ChooseListings(bundled, worker);
    }

    private async Task<List<DesktopPluginListing>> ReadPublicListingsAsync(string tag, DesktopPluginChannel[] channels,
        CancellationToken token)
    {
        var manifest = await GitHubPublicUpdates.ReadAssetAsync(http,tag,"SHA256SUMS.txt",8192,token).ConfigureAwait(false);
        var listings = new List<DesktopPluginListing>();
        if (manifest is null) return listings;
        var rows = System.Text.Encoding.UTF8.GetString(manifest).Split('\n', StringSplitOptions.TrimEntries);
        foreach (var line in rows)
        {
            var separator=line.IndexOf("  ",StringComparison.Ordinal);
            if(separator!=64 || !ContentFingerprint.IsSha256Hex(line[..separator]))continue;
            var name=line[(separator+2)..];
            foreach (var channel in channels)
            {
                if (!ReadListingIdentity(tag,channel,name,out var plugin,out var desktop)) continue;
                if (GitHubPublicUpdates.FindChecksum(manifest, name) is null)
                    throw new InvalidDataException($"插件包 {name} 的校验记录重复或无效。");
                var metadataName=name+".json";
                var metadataHash=GitHubPublicUpdates.FindChecksum(manifest,metadataName);
                if (metadataHash is null && rows.Any(row => row.EndsWith("  " + metadataName, StringComparison.Ordinal)))
                    throw new InvalidDataException($"插件兼容说明 {metadataName} 的校验记录重复或无效。");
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
                    listings.Add(new(channel,new(plugin,tag,name,size.Value,line[..separator].ToUpperInvariant()),desktop,compatibility?.Worker??LegacyMinimumWorker));
            }
        }
        return listings;
    }

    private async Task<IReadOnlyList<DesktopPluginListing>> BrowseApiAsync(DesktopPluginChannel[] official,
        CancellationToken token)
    {
        var found = new List<DesktopPluginListing>();
        var catalog = await ReleaseCatalog.ReadAsync(http, token, 50, 10).ConfigureAwait(false);
        if (!catalog.Complete) throw new InvalidDataException("GitHub 插件发行列表不完整，无法确认最新版本。");
        foreach (var publication in catalog.Releases)
        foreach (var channel in official)
        foreach (var asset in publication.Assets)
        {
            var tag = publication.Tag;
            if (!ReadListingIdentity(tag, channel, asset.Name, out var plugin, out var desktop)) continue;
            if (asset.Size > MaxArchive || asset.Sha256 is null || publication.Single(asset.Name) is null)
                throw new InvalidDataException($"插件包 {asset.Name} 重复、超限或缺少可信摘要。");
            var minimum = LegacyMinimumWorker;
            var metadata = asset.Name + ".json";
            if (publication.Assets.Any(entry => entry.Name == metadata))
            {
                if (publication.Single(metadata) is not { Sha256: { } hash, Size: <= 2048 })
                    throw new InvalidDataException($"插件兼容说明 {metadata} 重复、超限或缺少可信摘要。");
                var compatibility = await ReadCompatibilityAsync(tag, metadata, token, hash).ConfigureAwait(false);
                if (compatibility.PackageBytes is long bytes && bytes != asset.Size)
                    throw new InvalidDataException($"插件包 {asset.Name} 与兼容说明中的大小不一致。");
                minimum = compatibility.Worker;
            }
            found.Add(new(channel, new(plugin, tag, asset.Name, asset.Size, asset.Sha256), desktop, minimum));
        }
        return found;
    }

    private bool Compatible(DesktopPluginListing item, Version? worker) =>
        item.DesktopVersion == hostVersion && (worker is null || worker >= item.MinimumWorkerVersion);

    private DesktopPluginListing[] ChooseListings(IEnumerable<DesktopPluginListing> found, Version? worker) =>
        found.GroupBy(item => item.Channel.Id).Select(group =>
        {
            var ordered = group.OrderByDescending(item => item.Release.Version)
                .ThenByDescending(item => item.DesktopVersion).ToArray();
            var latest = ordered[0];
            var selected = ordered.FirstOrDefault(item => Compatible(item, worker))
                ?? ordered.FirstOrDefault(item => item.DesktopVersion == hostVersion) ?? latest;
            if (selected.Release.Version == latest.Release.Version) return selected;
            var reason = latest.DesktopVersion != hostVersion
                ? $"需要 Desktop {latest.DesktopVersion}" : $"需要 Worker {latest.MinimumWorkerVersion} 或更高版本";
            return selected with { Restriction = $"最新版 {latest.Release.Version} {reason}。" };
        }).OrderBy(item => item.Channel.Name).ToArray();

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
        var listings = await BrowseApiAsync([store.Channel], token).ConfigureAwait(false);
        return listings.Where(item => item.DesktopVersion == hostVersion &&
                item.Release.Tag.StartsWith(store.Channel.TagPrefix, StringComparison.Ordinal) &&
                store.CanOffer(item.Release.Version, current))
            .OrderByDescending(item => item.Release.Version).FirstOrDefault()?.Release;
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
