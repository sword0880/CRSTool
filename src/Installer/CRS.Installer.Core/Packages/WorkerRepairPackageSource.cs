using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Packages;

/// <summary>Fetches an exact previously confirmed public release, never a "latest" package.
/// The retained manifest digest, not the download server or archive digest, authorizes execution.</summary>
public static class WorkerRepairPackageSource
{
    private const long MaximumArchiveBytes = 256L * 1024 * 1024;
    private const string ReleaseRoot = "https://github.com/sword0880/CRSTool/releases/download/";

    public static async Task<PackageVerificationResult> DownloadAsync(HttpClient client, string version, string manifestDigest,
        string protectedDirectory, CancellationToken cancellationToken = default)
        => await DownloadCoreAsync(client, version, manifestDigest, protectedDirectory, cancellationToken);

    // With no retained fingerprint, the administrator must explicitly identify the
    // original version. Trust only its published checksum, never the downloaded ZIP's self-hash.
    public static Task<PackageVerificationResult> DownloadAdministratorConfirmedAsync(HttpClient client, string version,
        string protectedDirectory, CancellationToken cancellationToken = default)
        => DownloadCoreAsync(client, version, null, protectedDirectory, cancellationToken);

    private static async Task<PackageVerificationResult> DownloadCoreAsync(HttpClient client, string version, string? manifestDigest,
        string protectedDirectory, CancellationToken cancellationToken)
    {
        if (!Version.TryParse(version, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 ||
            parsed.ToString(3) != version || (manifestDigest is not null &&
                (manifestDigest.Length != 64 || !manifestDigest.All(char.IsAsciiHexDigit))))
            throw new InvalidDataException("Confirmed Worker release identity is invalid.");
        UpgradeFiles.RejectLinks(protectedDirectory);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        Dictionary<string, string>? checksums = null;
        if (manifestDigest is null)
        {
            using var response = await client.GetAsync(ReleaseRoot + "worker-v" + version + "/SHA256SUMS.txt",
                HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[65537];
            var length = 0;
            while (length < buffer.Length)
            {
                var count = await input.ReadAsync(buffer.AsMemory(length), token);
                if (count == 0) break;
                length += count;
            }
            if (length >= buffer.Length) throw new InvalidDataException("Published checksum file exceeds size limit.");
            checksums = new(StringComparer.Ordinal);
            foreach (var line in System.Text.Encoding.UTF8.GetString(buffer, 0, length).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 2 || fields[0].Length != 64 || !fields[0].All(char.IsAsciiHexDigit) ||
                    !checksums.TryAdd(fields[1], fields[0]))
                    throw new InvalidDataException("Published checksum file is invalid.");
            }
        }
        Exception? last = null;
        foreach (var asset in new[] { "CRS.Worker.Service-win-x64-unsigned.zip", "CRS.Worker.Service-win-x64.zip" })
        {
            if (checksums is not null && !checksums.ContainsKey(asset)) continue;
            var archive = UpgradeFiles.Child(protectedDirectory, asset);
            var destination = UpgradeFiles.Child(protectedDirectory, asset + ".extracted");
            try
            {
                using var response = await client.GetAsync(ReleaseRoot + "worker-v" + version + "/" + asset,
                    HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is > MaximumArchiveBytes)
                    throw new InvalidDataException("Worker repair archive exceeds the size limit.");
                await using (var input = await response.Content.ReadAsStreamAsync(token))
                await using (var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[64 * 1024];
                    long bytes = 0;
                    while (true)
                    {
                        var count = await input.ReadAsync(buffer, token);
                        if (count == 0) break;
                        bytes += count;
                        if (bytes > MaximumArchiveBytes) throw new InvalidDataException("Worker repair archive exceeds the size limit.");
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                    }
                }
                await WorkerArchive.ExtractAsync(archive, checksums is null ? UpgradeFiles.Hash(archive) : checksums[asset], destination, token);
                var verified = await new WorkerPackageVerifier().VerifyAsync(destination, manifestDigest, token);
                if (verified.IsValid && verified.Manifest is { Development: false } && verified.Manifest.Version == version)
                    return verified;
                last = new InvalidDataException("Downloaded Worker baseline does not match the confirmed release fingerprint.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out retrieving the confirmed Worker {version} repair package. No program or data was replaced.");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException)
            {
                last = error;
            }
        }
        throw new InvalidOperationException($"Could not obtain the exact confirmed Worker {version} baseline ({manifestDigest}). " +
            "No program or data was replaced. Connect to GitHub or provide the original verified release.", last);
    }
}
