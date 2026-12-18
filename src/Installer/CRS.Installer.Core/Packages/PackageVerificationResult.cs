namespace CRS.Installer.Core.Packages;

public sealed record PackageVerificationResult(
    bool IsValid,
    string PackageDirectory,
    WorkerReleaseManifest? Manifest,
    string ManifestSha256,
    IReadOnlyList<string> VerifiedFiles,
    IReadOnlyList<string> Errors);
