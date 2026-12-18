using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using CRS.Common.Net;

namespace CRS.DesktopClient.Services;

internal static class GitHubPublicUpdates
{
    internal const string RefsUrl = $"https://github.com/{WorkerGitHubReleases.Repository}.git/info/refs?service=git-upload-pack";
    private const string TagPrefix = "refs/tags/";

    internal static async Task<IReadOnlyList<string>> ReadTagsAsync(HttpClient http, CancellationToken token)
    {
        using var response = await http.GetAsync(RefsUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/x-git-upload-pack-advertisement")
            throw new InvalidDataException("GitHub 未返回 Git 标签列表。");
        var bytes = await BoundedContentReader.ReadAsync(response.Content, 4 * 1024 * 1024, token).ConfigureAwait(false);
        return ParseTags(bytes);
    }

    private static IReadOnlyList<string> ParseTags(ReadOnlySpan<byte> packets)
    {
        var tags = new List<string>();
        while (!packets.IsEmpty)
        {
            if (packets.Length < 4 || !int.TryParse(packets[..4], NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var length) || length > packets.Length || length is > 0 and <= 4)
                throw new InvalidDataException("GitHub Git 标签列表的封包无效。");
            if (length == 0)
            {
                packets = packets[4..];
                continue;
            }

            var line = packets[4..length];
            packets = packets[length..];
            // 第一个引用可能附带以 NUL 分隔的 Git 能力列表。
            var ending = line.IndexOfAny((byte)0, (byte)'\n');
            if (ending >= 0) line = line[..ending];
            var space = line.IndexOf((byte)' ');
            if (space is not (40 or 64)) continue;
            var reference = Encoding.UTF8.GetString(line[(space + 1)..]);
            if (reference.StartsWith(TagPrefix, StringComparison.Ordinal) && !reference.EndsWith("^{}", StringComparison.Ordinal))
                tags.Add(reference[TagPrefix.Length..]);
        }
        return tags;
    }

    internal static async Task<byte[]?> ReadAssetAsync(HttpClient http, string tag, string name, int sizeLimit, CancellationToken token)
    {
        var url = AssetUrl(tag, name);
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        VerifyAssetAddress(response, url);
        return await BoundedContentReader.ReadAsync(response.Content, sizeLimit, token).ConfigureAwait(false);
    }

    internal static async Task<bool> HasAssetAsync(HttpClient http, string tag, string name, CancellationToken token)
        => (await InspectAssetAsync(http, tag, name, token).ConfigureAwait(false)).Exists;

    internal static async Task<(bool Exists, long? Length)> InspectAssetAsync(HttpClient http, string tag, string name, CancellationToken token)
    {
        var url = AssetUrl(tag, name);
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return (false, null);
        response.EnsureSuccessStatusCode();
        VerifyAssetAddress(response, url);
        return (true, response.Content.Headers.ContentLength);
    }

    internal static string? FindChecksum(byte[] manifest, string asset)
    {
        var suffix = "  " + asset;
        var rows = Encoding.UTF8.GetString(manifest).Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => line.EndsWith(suffix, StringComparison.Ordinal)).Take(2).ToArray();
        return rows is [var row] && row.Length == 64 + suffix.Length && row[..64].All(Uri.IsHexDigit) ? row[..64] : null;
    }

    internal static async Task<string?> ReadLatestReleaseTagAsync(HttpClient http, CancellationToken token)
    {
        using var response = await http.GetAsync(WorkerGitHubReleases.ReleasesPage + "/latest",
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        const string prefix = $"/{WorkerGitHubReleases.Repository}/releases/tag/";
        return response.RequestMessage?.RequestUri is { Scheme: "https", Host: "github.com", IsDefaultPort: true } uri &&
            uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) ? uri.AbsolutePath[prefix.Length..] : null;
    }

    private static string AssetUrl(string tag, string name) =>
        $"{WorkerGitHubReleases.ReleasesPage}/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}";

    internal static void VerifyAssetAddress(HttpResponseMessage response, string requestedUrl)
    {
        var uri = response.RequestMessage?.RequestUri;
        if (uri is not { Scheme: "https", IsDefaultPort: true } ||
            (uri.AbsoluteUri != requestedUrl && !uri.Host.EndsWith(".githubusercontent.com", StringComparison.Ordinal)))
            throw new InvalidDataException("GitHub 发行资产返回了意外的地址。");
    }
}
