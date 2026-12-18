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
    IReadOnlyDictionary<string, string> Files);
