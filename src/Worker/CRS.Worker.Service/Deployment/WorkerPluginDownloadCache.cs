using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

/// <summary>Bounded, protected cache for official plugin archives. Never extracts or launches a package.</summary>
internal static class WorkerPluginDownloadCache
{
    private const string Root = "https://github.com/sword0880/CRSTool/releases/download/";
    private static readonly string[] Ids = ["crs.national-team", "crs.xueqiu-watch"];

    internal static async Task<WorkerPluginUpdateSnapshot> StageAsync(HttpClient http, string dataDirectory,
        WorkerPluginUpdateMonitor.Baseline baseline, WorkerPluginUpdateSnapshot discovery, CancellationToken token)
    {
        // Inherit the existing service/admin ACL. Keep downloads separate from business databases and installer backups.
        var directory = Path.Combine(dataDirectory, "maintenance", "plugin-downloads");
        StorageSecurity.RejectLinks(directory);
        Directory.CreateDirectory(directory);
        StorageSecurity.RejectLinks(directory);
        var rows = new List<WorkerPluginUpdateStatus>();
        var failed = false;
        foreach (var row in discovery.Plugins)
        {
            token.ThrowIfCancellationRequested();
            if (!Ids.Contains(row.PluginId, StringComparer.Ordinal) || row.State != "Available")
            {
                rows.Add(row);
                continue;
            }

            try
            {
                await PrepareAsync(http, directory, baseline, row, token).ConfigureAwait(false);
                rows.Add(row with { State = "Downloaded" });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                failed = true;
                rows.Add(row with { State = "DownloadFailed" });
            }
        }
        // Remove only our fixed, obsolete cache names after a complete catalog check.
        if (discovery.State == "Checked")
            foreach (var id in Ids.Where(id => !rows.Any(row => row.PluginId == id && row.State is "Downloaded" or "DownloadFailed")))
            {
                token.ThrowIfCancellationRequested();
                Remove(Path.Combine(directory, id + ".zip"));
                Remove(Path.Combine(directory, id + ".partial"));
            }
        return discovery with { State = failed ? "DownloadFailed" : discovery.State, Plugins = rows.ToArray() };
    }

    private static async Task PrepareAsync(HttpClient http, string directory, WorkerPluginUpdateMonitor.Baseline baseline,
        WorkerPluginUpdateStatus row, CancellationToken token)
    {
        var channel = row.PluginId switch
        {
            "crs.national-team" => (Name: "NationalTeam", Tag: "plugin-national-team-v"),
            "crs.xueqiu-watch" => (Name: "XueqiuWatch", Tag: "plugin-xueqiu-watch-v"),
            _ => throw new InvalidDataException("Unknown plugin channel.")
        };
        if (!Version.TryParse(row.ReleasedVersion, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != row.ReleasedVersion || !baseline.Versions.TryGetValue(row.PluginId, out var installed) ||
            version <= installed || row.InstalledVersion != installed.ToString(3) ||
            !Version.TryParse(baseline.WorkerVersion, out var worker) || worker.Build < 0 || worker.Revision >= 0 ||
            worker.ToString(3) != baseline.WorkerVersion ||
            baseline.ReleaseHash is not { Length: 64 } || !baseline.ReleaseHash.All(char.IsAsciiHexDigit) ||
            row.AssetSha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit) ||
            row.AssetBytes is not (> 0 and <= WorkerPluginUpdateMonitor.MaxArchiveBytes))
            throw new InvalidDataException("Invalid plugin candidate.");

        var expected = Update.Core.WorkerCoreFingerprint.AssetName(channel.Name, version.ToString(3),
            baseline.WorkerVersion, baseline.ReleaseHash, row.AssetName?.Contains("-core-", StringComparison.Ordinal) == true ? baseline.CoreHash : null);
        if (row.AssetName != expected) throw new InvalidDataException("Plugin baseline mismatch.");

        var bytes = row.AssetBytes.Value;
        var path = Path.Combine(directory, row.PluginId + ".zip");
        var partial = Path.Combine(directory, row.PluginId + ".partial");
        StorageSecurity.RejectLinks(path);
        Remove(partial);
        if (File.Exists(path))
        {
            if (await MatchesAsync(path, bytes, digest, token).ConfigureAwait(false)) return;
            Remove(path);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        try
        {
            var uri = new Uri(Root + channel.Tag + version.ToString(3) + "/" + Uri.EscapeDataString(expected));
            using var response = await OpenAsync(http, uri, deadline.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is { } length && length != bytes)
                throw new InvalidDataException("Plugin content length differs from release.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous))
            {
                var buffer = new byte[64 * 1024];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > bytes) throw new InvalidDataException("Plugin download exceeded declared size.");
                    hash.AppendData(buffer.AsSpan(0, count));
                    await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
                }
                if (total != bytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Plugin download failed SHA-256 verification.");
                await output.FlushAsync(deadline.Token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            deadline.Token.ThrowIfCancellationRequested();
            StorageSecurity.RejectLinks(path);
            File.Move(partial, path); // No partially downloaded archive may become visible as a verified candidate.
        }
        finally { Remove(partial); }
    }

    private static async Task<bool> MatchesAsync(string path, long bytes, string digest, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        return stream.Length == bytes &&
            Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)).Equals(digest, StringComparison.OrdinalIgnoreCase);
    }

    private static void Remove(string path)
    {
        StorageSecurity.RejectLinks(path);
        if (File.Exists(path)) File.Delete(path);
    }

    private static async Task<HttpResponseMessage> OpenAsync(HttpClient http, Uri uri, CancellationToken token)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("Untrusted plugin download redirect.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/octet-stream");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null) throw new InvalidDataException("Missing plugin redirect.");
                uri = new Uri(uri, location);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                throw new HttpRequestException("Plugin download unavailable.");
            }
            return response;
        }
        throw new InvalidDataException("Too many plugin redirects.");
    }
}
