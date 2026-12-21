using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Transactions;

/// <summary>Only a previously confirmed, identical release may repair a damaged Worker.
/// A different release must go through the ordinary snapshot/upgrade transaction.</summary>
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

    public static InstallationJournalEntry BeginWorkerRepair(InstallationJournalEntry? installation,
        WorkerUpgradeRecord? upgrade, PackageVerificationResult candidate)
    {
        var confirmed = ConfirmedRelease(installation, upgrade)
            ?? throw new InvalidOperationException("Worker repair requires a confirmed previous release. Preserve the data and installation journals for diagnosis.");
        if (!candidate.IsValid || candidate.Manifest is not { Development: false } ||
            candidate.Manifest.Version != confirmed.Version ||
            !UpgradeFiles.Equal(candidate.ManifestSha256, confirmed.Digest))
            throw new InvalidDataException($"Worker program is missing or damaged. Repair requires the original verified Worker {confirmed.Version} release (manifest SHA-256 {confirmed.Digest}). Repair it before upgrading; data has not been changed.");
        var now = DateTimeOffset.UtcNow;
        return new InstallationJournalEntry(1, Guid.NewGuid(), "CRS.Worker.Service", confirmed.Version,
            confirmed.Version, confirmed.Digest, confirmed.Digest, InstallationStage.Prepared, false, now, now)
            { IsRepair = true };
    }
}
