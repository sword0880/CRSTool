using System.Security.Cryptography;
using System.Text.Json;

namespace CRS.Installer.Core.Packages;

/// <summary>
/// Read-only verifier for the Worker release inventory. This verifies integrity against
/// an independently trusted manifest digest; it does not claim publisher authenticity.
/// </summary>
public sealed class WorkerPackageVerifier
{
    private const long MaximumManifestBytes = 2 * 1024 * 1024;
    private const int MaximumFiles = 10_000;
    private const string ManifestName = "release.json";

    public async Task<PackageVerificationResult> VerifyAsync(
        string packageDirectory,
        string? expectedManifestSha256,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        var verified = new List<string>();
        WorkerReleaseManifest? manifest = null;
        var fullRoot = Path.GetFullPath(packageDirectory);

        if (!Directory.Exists(fullRoot))
            return Invalid("Package directory does not exist.");

        try
        {
            EnsureNoReparsePoints(fullRoot);
            var manifestPath = SafeCombine(fullRoot, ManifestName);
            var info = new FileInfo(manifestPath);
            if (!info.Exists || info.Length is <= 0 or > MaximumManifestBytes)
                return Invalid("Release manifest is missing, empty, or exceeds the size limit.");

            var bytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken);
            var manifestHash = Convert.ToHexString(SHA256.HashData(bytes));
            if (!string.IsNullOrWhiteSpace(expectedManifestSha256) &&
                !CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(NormalizeHash(expectedManifestSha256)),
                    Convert.FromHexString(manifestHash)))
                return Invalid("Release manifest SHA-256 does not match the trusted digest.", manifestHash);

            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetInt32(root, "format", out var format) || format != 1 ||
                !TryGetString(root, "product", out var product) || product != "CRS.Worker.Service" ||
                !TryGetString(root, "version", out var version) || !Version.TryParse(version, out _) ||
                !TryGetBoolean(root, "development", out var development) ||
                !TryGetInt32(root, "maintenanceFormat", out var maintenanceFormat) || maintenanceFormat != 1 ||
                !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
                return Invalid("Release manifest schema or required fields are invalid.", manifestHash);

            var hasList = root.TryGetProperty("upgradeFromVersions", out var upgrades);
            var hasMinimum = root.TryGetProperty("minimumUpgradeFromVersion", out var minimumProperty);
            if ((!hasList && !hasMinimum) || (hasList && upgrades.ValueKind != JsonValueKind.Array))
                return Invalid("Worker upgrade compatibility metadata is missing or invalid.", manifestHash);
            var upgradeVersions = hasList ? upgrades.EnumerateArray()
                .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : null).ToArray() : Array.Empty<string?>();
            if (upgradeVersions.Any(x => string.IsNullOrWhiteSpace(x) || !Version.TryParse(x, out _)))
                return Invalid("upgradeFromVersions contains an invalid version.", manifestHash);

            string? minimumVersion = null;
            if (hasMinimum)
            {
                minimumVersion = minimumProperty.ValueKind == JsonValueKind.String ? minimumProperty.GetString() : null;
                if (!Version.TryParse(minimumVersion, out var minimum) || !Version.TryParse(version, out var target) ||
                    minimum.Build < 0 || minimum.Revision >= 0 || target.Build < 0 || target.Revision >= 0 ||
                    minimumVersion != minimum.ToString(3) || version != target.ToString(3) ||
                    minimum.Major != target.Major || minimum.Minor != target.Minor || minimum >= target ||
                    target.Build - minimum.Build > 1000)
                    return Invalid("minimumUpgradeFromVersion must be an earlier patch in the same Worker release series.", manifestHash);
                // During transition, legacy consumers receive the complete equivalent list.
                // Reject conflicting declarations instead of silently broadening compatibility.
                if (hasList && (upgradeVersions.Length != target.Build - minimum.Build ||
                    !upgradeVersions.ToHashSet(StringComparer.Ordinal).SetEquals(
                        Enumerable.Range(minimum.Build, target.Build - minimum.Build)
                            .Select(patch => new Version(target.Major, target.Minor, patch).ToString(3)))))
                    return Invalid("Worker upgrade compatibility list conflicts with minimumUpgradeFromVersion.", manifestHash);
            }

            if (files.EnumerateObject().Count() is < 1 or > MaximumFiles)
                return Invalid("Release file inventory is empty or exceeds the entry limit.", manifestHash);

            var inventory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.Value.ValueKind != JsonValueKind.String)
                    return Invalid("A release file hash is not a string.", manifestHash);

                var relative = NormalizeRelativePath(file.Name);
                var hash = NormalizeHash(file.Value.GetString() ?? string.Empty);
                if (relative.Equals(ManifestName, StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals("release.json.p7s", StringComparison.OrdinalIgnoreCase) ||
                    !inventory.TryAdd(relative, hash))
                    return Invalid("The release inventory contains a reserved or duplicate path.", manifestHash);

                var path = SafeCombine(fullRoot, relative);
                EnsureNoReparsePoints(path);
                if (!File.Exists(path))
                    return Invalid($"A declared release file is missing: {relative}", manifestHash);

                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                cancellationToken.ThrowIfCancellationRequested();
                var integrity = await new Sha256PackageIntegrityVerifier().VerifyAsync(stream, hash, long.MaxValue, cancellationToken, allowEmpty: true);
                if (!integrity.IsValid)
                    return Invalid($"A release file hash does not match: {relative}. {integrity.Error}", manifestHash);

                verified.Add(relative);
            }

            foreach (var filePath in EnumerateFilesWithoutFollowingLinks(fullRoot, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(fullRoot, filePath).Replace('\\', '/');
                if (!relative.Equals(ManifestName, StringComparison.OrdinalIgnoreCase) &&
                    !relative.Equals("release.json.p7s", StringComparison.OrdinalIgnoreCase) &&
                    !inventory.ContainsKey(relative))
                    return Invalid($"The package contains an unindexed file: {relative}", manifestHash);
            }

            if (!inventory.ContainsKey("CRS.Worker.Service.exe") ||
                !inventory.ContainsKey("trusted-background-plugins.json"))
                return Invalid("The release is missing the Worker executable or trusted plugin index.", manifestHash);

            manifest = new WorkerReleaseManifest(format, product, version, development, maintenanceFormat,
                upgradeVersions.Select(x => x!).ToArray(), inventory) { MinimumUpgradeFromVersion = minimumVersion };
            return new PackageVerificationResult(true, fullRoot, manifest, manifestHash, verified, errors);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
                                   FormatException or ArgumentException or NotSupportedException)
        {
            errors.Add($"{ex.GetType().Name}: {ex.Message}");
            return new PackageVerificationResult(false, fullRoot, manifest, string.Empty, verified, errors);
        }

        PackageVerificationResult Invalid(string message, string hash = "")
        {
            errors.Add(message);
            return new PackageVerificationResult(false, fullRoot, manifest, hash, verified, errors);
        }
    }

    private static string NormalizeRelativePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value) || value.Contains(':'))
            throw new InvalidDataException("A release inventory path is rooted or empty.");

        var normalized = value.Replace('\\', '/');
        var segments = normalized.Split('/');
        if (segments.Any(x => x.Length == 0 || x is "." or ".."))
            throw new InvalidDataException("A release inventory path contains an invalid segment.");
        return string.Join('/', segments);
    }

    private static string SafeCombine(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("A release inventory path escapes the package root.");
        return full;
    }

    private static IEnumerable<string> EnumerateFilesWithoutFollowingLinks(string root, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var count = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Package paths must not contain symbolic links or reparse points.");
                if (++count > MaximumFiles * 4)
                    throw new InvalidDataException("Package contains too many filesystem entries.");
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
                else
                    yield return entry;
            }
        }
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Package paths must not contain symbolic links or reparse points.");
            }
            current = Path.GetDirectoryName(current);
        }
    }

    private static string NormalizeHash(string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        if (normalized.Length != 64 || normalized.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("A SHA-256 value is malformed.");
        return normalized;
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String)
            return false;
        value = item.GetString() ?? string.Empty;
        return value.Length > 0;
    }

    private static bool TryGetInt32(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var item) && item.TryGetInt32(out value);
    }

    private static bool TryGetBoolean(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out var item) || (item.ValueKind != JsonValueKind.True && item.ValueKind != JsonValueKind.False))
            return false;
        value = item.GetBoolean();
        return true;
    }
}
