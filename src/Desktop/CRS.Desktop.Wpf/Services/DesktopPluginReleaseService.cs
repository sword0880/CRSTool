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

internal sealed class DesktopPluginReleaseService(HttpClient http, Version hostVersion)
{
    private const long MaxArchive = 64L * 1024 * 1024;
    private const long MaxExpanded = 200L * 1024 * 1024;
    internal static DesktopPluginReleaseService Shared { get; } = new(CreateClient(), DesktopUpdateService.CurrentVersion);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CRS-Desktop-Plugin-Updater/1");
        return client;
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

    internal async Task DownloadAndStageAsync(DesktopPluginRelease release, Version current, DesktopPluginUpdateStore store, CancellationToken token)
    {
        if (release.Version <= current || release.Version.Revision >= 0 || release.Version.Build < 0 ||
            release.Tag != store.Channel.TagPrefix + release.Version.ToString(3) || release.Asset != ArchiveName(store.Channel, release.Version) ||
            release.Size is <= 0 or > MaxArchive || !ContentFingerprint.IsSha256Hex(release.Sha256))
            throw new InvalidDataException("GitHub 插件发行信息不符合当前更新通道。");
        var stage = store.CreateStagingDirectory();
        try
        {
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
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private string ArchiveName(DesktopPluginChannel channel, Version version) =>
        $"CRS.{channel.AssetName}.Desktop-{version.ToString(3)}-wpf-{hostVersion.ToString(3)}-win-x64.zip";

    private static Version? ReadVersion(string tag, string prefix) =>
        tag.StartsWith(prefix, StringComparison.Ordinal) && Version.TryParse(tag[prefix.Length..], out var version) &&
        version.Build >= 0 && version.Revision < 0 && tag == prefix + version.ToString(3) ? version : null;

    private sealed record Publication([property: JsonPropertyName("tag_name")] string? Tag, bool Draft, bool Prerelease, Asset[]? Assets);
    private sealed record Asset(string? Name, string? State, long Size, string? Digest);
}
