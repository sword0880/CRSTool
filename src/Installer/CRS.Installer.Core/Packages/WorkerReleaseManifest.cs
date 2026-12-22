namespace CRS.Installer.Core.Packages;

/// <summary>
/// Minimal strongly typed fields required before a Worker package may be installed.
/// The verifier must additionally validate the complete per-file hash inventory.
/// </summary>
public sealed record WorkerReleaseManifest(
    int Format,
    string Product,
    string Version,
    bool Development,
    int MaintenanceFormat,
    IReadOnlyList<string> UpgradeFromVersions,
    IReadOnlyDictionary<string, string> Files)
{
    public string? MinimumUpgradeFromVersion { get; init; }

    // The range applies to full Worker upgrades only, never to plugin deltas or repair.
    public bool SupportsUpgradeFrom(string sourceVersion)
    {
        if (!System.Version.TryParse(sourceVersion, out var source) ||
            !System.Version.TryParse(Version, out var target) || source >= target)
            return false;
        if (MinimumUpgradeFromVersion is null)
            return UpgradeFromVersions.Contains(sourceVersion, StringComparer.Ordinal);
        return System.Version.TryParse(MinimumUpgradeFromVersion, out var minimum) &&
            source.Build >= 0 && source.Revision < 0 && source.Major == target.Major &&
            source.Minor == target.Minor && source >= minimum;
    }
}
