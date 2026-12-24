using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CRS.Update.Core;

public sealed record ReleaseAsset(string Name, long Size, string? Sha256);

/// <summary>A stable, non-draft release from the fixed repository. Only uploaded assets with valid sizes are kept.</summary>
public sealed record PublishedRelease(string Tag, IReadOnlyList<ReleaseAsset> Assets)
{
    /// <summary>The asset named exactly once, or null when absent or duplicated.</summary>
    public ReleaseAsset? Single(string name) =>
        Assets.Where(x => x.Name == name).Take(2).ToArray() is [var asset] ? asset : null;
}

/// <summary>Complete is false when paging stopped before the end; then "no candidate" is not proof of being current.</summary>
public sealed record ReleaseListing(IReadOnlyList<PublishedRelease> Releases, bool Complete);

/// <summary>Signals a server-requested back-off. Callers retry after <see cref="RetryAfter"/>, never treat it as "current".</summary>
public sealed class ReleaseCatalogRateLimitedException(TimeSpan? retryAfter, HttpStatusCode status)
    : HttpRequestException($"GitHub release catalog is rate limited ({(int)status}).", null, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// One reader for the GitHub release list. Every component applies the same rules: drafts, prereleases,
/// non-uploaded, oversized and duplicate-named assets are ignored; digests are kept only in sha256 form.
/// </summary>
public static class ReleaseCatalog
{
    public const string Repository = "sword0880/CRSTool";
    public const string ReleasesApi = "https://api.github.com/repos/" + Repository + "/releases";
    public const string DownloadRoot = "https://github.com/" + Repository + "/releases/download/";
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static string DownloadUrl(string tag, string asset) =>
        DownloadRoot + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(asset);

    public static async Task<ReleaseListing> ReadAsync(HttpClient http, CancellationToken token, int pageSize = 100,
        int maxPages = 5, long maxAssetBytes = 512L * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 100);
        var releases = new List<PublishedRelease>();
        for (var page = 1; page <= maxPages; page++)
        {
            using var response = await http.GetAsync($"{ReleasesApi}?per_page={pageSize}&page={page}",
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new ReleaseCatalogRateLimitedException(RetryAfter(response), response.StatusCode);
            response.EnsureSuccessStatusCode();
            var items = Parse(await ReadBoundedAsync(response.Content, token).ConfigureAwait(false));
            if (items.Length > pageSize) throw new InvalidDataException("Release list exceeds page limit.");
            releases.AddRange(Normalize(items, maxAssetBytes));
            if (items.Length < pageSize) return new(releases, Complete: true);
        }
        return new(releases, Complete: false);
    }

    /// <summary>Reads one exact release by tag, for publication checks before installation.</summary>
    public static PublishedRelease? ReadOne(byte[] json, string tag, long maxAssetBytes = 512L * 1024 * 1024)
    {
        var item = JsonSerializer.Deserialize<Item>(json, Json) ?? throw new InvalidDataException("Missing release.");
        return Normalize([item], maxAssetBytes).SingleOrDefault(x => x.Tag == tag);
    }

    internal static Item[] Parse(byte[] json) =>
        JsonSerializer.Deserialize<Item[]>(json, Json) ?? throw new InvalidDataException("Missing release list.");

    internal static IEnumerable<PublishedRelease> Normalize(IEnumerable<Item?> items, long maxAssetBytes) =>
        items.Where(x => x is { Draft: false, Prerelease: false, Tag.Length: > 0 and <= 128 })
            .Select(x => new PublishedRelease(x!.Tag!, (x.Assets ?? [])
                .Where(a => a is { Name.Length: > 0 and <= 255, State: "uploaded" } && a.Size > 0 && a.Size <= maxAssetBytes)
                .Select(a => new ReleaseAsset(a!.Name!, a.Size, Sha256(a.Digest))).ToArray()));

    private static string? Sha256(string? digest) =>
        digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) && digest[7..].All(char.IsAsciiHexDigit)
            ? digest[7..].ToUpperInvariant() : null;

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
        if (response.Headers.RetryAfter?.Date is { } date) return date - DateTimeOffset.UtcNow;
        if (response.Headers.TryGetValues("x-ratelimit-reset", out var values) &&
            long.TryParse(values.FirstOrDefault(), out var reset))
            return DateTimeOffset.FromUnixTimeSeconds(reset) - DateTimeOffset.UtcNow;
        return null;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength > MaxResponseBytes) throw new InvalidDataException("Release list exceeds size limit.");
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > MaxResponseBytes) throw new InvalidDataException("Release list exceeds size limit.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    internal sealed record Item([property: JsonPropertyName("tag_name")] string? Tag, bool Draft, bool Prerelease, ItemAsset?[]? Assets);
    internal sealed record ItemAsset(string? Name, string? State, long Size, string? Digest);
}
