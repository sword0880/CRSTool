using System.Security.Cryptography;
using System.Text.Json;
using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Transactions;

/// <summary>Repair an identical release proven by journals or a matching trusted manifest;
/// an empty installation can be initialized. Different releases must use ordinary upgrade.</summary>
public static class InstallationRepairCoordinator
{
    public static (string Version, string Digest)? ConfirmedRelease(InstallationJournalEntry? installation,
        WorkerUpgradeRecord? upgrade)
    {
        if (installation is not null && (installation.Product != "CRS.Worker.Service" ||
            installation.Stage is not (InstallationStage.Committed or InstallationStage.RolledBack)) ||
            upgrade is { Stage: not ("Committed" or "RolledBack") })
            throw new InvalidOperationException("An unresolved or conflicting Worker installation transaction requires recovery.");
        if (upgrade != null)
            return upgrade.Stage == "RolledBack" ? (upgrade.PreviousVersion, upgrade.PreviousReleaseHash) :
                (upgrade.CandidateVersion, upgrade.CandidateReleaseHash);
        return installation is { Stage: InstallationStage.Committed }
            ? (installation.CandidateVersion, installation.CandidateManifestSha256) : null;
    }

    // Only an otherwise empty data root is eligible for initial deployment without a baseline.
    // In particular, absence of the service key does not imply absence of a database.
    public static bool HasRetainedData(string data)
    {
        UpgradeFiles.RejectLinks(data);
        return InstallationStateDetector.PathExists(data) && Directory.EnumerateFileSystemEntries(data)
            .Any(path => !string.Equals(Path.GetFileName(path), "maintenance.lock", StringComparison.OrdinalIgnoreCase) ||
                Directory.Exists(path));
    }

    // This is only a recovery hint. The exact release must still be verified against
    // a trusted setup or fetched from the pinned release repository before repair.
    public static (string Version, string Digest)? SurvivingManifest(string program)
    {
        var path = UpgradeFiles.Child(program, "release.json");
        if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 2 * 1024 * 1024)
            return null;
        var bytes = File.ReadAllBytes(path);
        try
        {
            using var json = JsonDocument.Parse(bytes);
            var root = json.RootElement;
            if (root.GetProperty("product").GetString() != "CRS.Worker.Service" ||
                root.GetProperty("format").GetInt32() != 1 || root.GetProperty("development").GetBoolean() ||
                root.GetProperty("version").GetString() is not { } version || !Version.TryParse(version, out _))
                return null;
            return (version, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return null; }
    }

    public static InstallationJournalEntry BeginWorkerRepair(InstallationJournalEntry? installation,
        WorkerUpgradeRecord? upgrade, PackageVerificationResult candidate,
        string program, string data, bool administratorConfirmedOriginalRelease = false)
    {
        var confirmed = ConfirmedRelease(installation, upgrade);
        if (!candidate.IsValid || candidate.Manifest is not { Development: false } manifest)
            throw new InvalidDataException("Worker repair requires a verified production package.");
        if (confirmed is null)
        {
            // A surviving manifest matching the independently trusted setup proves the
            // generation even when its journal or executable is missing. Do not trust
            // the version text alone or infer a baseline from the supplied setup alone.
            var activeManifest = SurvivingManifest(program);
            var manifestMatches = activeManifest is { } active && active.Version == manifest.Version &&
                UpgradeFiles.Equal(active.Digest, candidate.ManifestSha256);
            var emptyInstallation = installation is null && upgrade is null &&
                !HasRetainedData(data) && (!InstallationStateDetector.PathExists(program) ||
                    Directory.Exists(program) && !Directory.EnumerateFileSystemEntries(program).Any());
            var explicitRecovery = administratorConfirmedOriginalRelease && installation is null && upgrade is null &&
                !InstallationStateDetector.PathExists(program) && HasRetainedData(data);
            if (!manifestMatches && !emptyInstallation && !explicitRecovery)
                throw new InvalidOperationException("Worker repair cannot identify the previous release. Existing data has not been changed. Confirm the original Worker version with --repair-from-version, or restore the original installation/upgrade journal.");
            confirmed = (manifest.Version, candidate.ManifestSha256);
        }
        if (manifest.Version != confirmed.Value.Version ||
            !UpgradeFiles.Equal(candidate.ManifestSha256, confirmed.Value.Digest))
            throw new InvalidDataException($"Worker program is missing or damaged. Repair requires the original verified Worker {confirmed.Value.Version} release (manifest SHA-256 {confirmed.Value.Digest}). Repair it before upgrading; data has not been changed.");
        var now = DateTimeOffset.UtcNow;
        return new InstallationJournalEntry(1, Guid.NewGuid(), "CRS.Worker.Service", confirmed.Value.Version,
            confirmed.Value.Version, confirmed.Value.Digest, confirmed.Value.Digest, InstallationStage.Prepared, false, now, now)
            { IsRepair = true };
    }
}
