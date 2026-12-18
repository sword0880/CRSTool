using System.Security.Cryptography;
using System.Text.Json;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;

var root = Path.Combine(Path.GetTempPath(), "CRS-Installer-Tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
try
{
    await VerifyValidPackageAsync();
    await RejectTamperedFileAsync();
    await RejectUnindexedFileAsync();
    await ReadLegacyJournalAsync();
    await RejectUntrustedManifestDigestAsync();
    await RejectTraversalPathAsync();
    await RejectPackageSymlinkAsync();
    await RejectUnsafeJournalStateAsync();
    Console.WriteLine($"PASS: {passed} installer verification checks.");
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

async Task VerifyValidPackageAsync()
{
    var package = await CreatePackageAsync();
    var hash = HashFile(Path.Combine(package, "release.json"));
    var result = await new WorkerPackageVerifier().VerifyAsync(package, hash);
    Assert(result.IsValid, "valid package should pass");
    Assert(result.VerifiedFiles.Count == 2, "both indexed files should be verified");
    passed++;
}

async Task RejectTamperedFileAsync()
{
    var package = await CreatePackageAsync();
    await File.AppendAllTextAsync(Path.Combine(package, "CRS.Worker.Service.exe"), "tampered");
    var result = await new WorkerPackageVerifier().VerifyAsync(package, HashFile(Path.Combine(package, "release.json")));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("hash", StringComparison.OrdinalIgnoreCase)),
        "tampered package file should be rejected");
    passed++;
}

async Task RejectUnindexedFileAsync()
{
    var package = await CreatePackageAsync();
    await File.WriteAllTextAsync(Path.Combine(package, "unexpected.txt"), "not in manifest");
    var result = await new WorkerPackageVerifier().VerifyAsync(package, HashFile(Path.Combine(package, "release.json")));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("unindexed", StringComparison.OrdinalIgnoreCase)),
        "unindexed package file should be rejected");
    passed++;
}

async Task ReadLegacyJournalAsync()
{
    var data = Path.Combine(root, "data");
    var maintenance = Path.Combine(data, "maintenance");
    Directory.CreateDirectory(maintenance);
    var journal = new
    {
        Format = 1,
        Id = Guid.NewGuid().ToString("N"),
        PreviousReleaseHash = new string('A', 64),
        CandidateReleaseHash = new string('B', 64),
        PreviousVersion = "2.0.4",
        CandidateVersion = "2.0.5",
        Stage = "Prepared",
        NewFactsPossible = false,
        UpdatedUtc = DateTimeOffset.UtcNow.ToString("O"),
        BackupManifestHash = (string?)null
    };
    await File.WriteAllTextAsync(Path.Combine(maintenance, "upgrade.json"), JsonSerializer.Serialize(journal));
    var result = await new LegacyUpgradeJournalReader().ReadAsync(data);
    Assert(result?.Stage == "Prepared" && !result.NewFactsPossible, "legacy PowerShell journal should be readable");
    passed++;
}


async Task RejectUntrustedManifestDigestAsync()
{
    var package = await CreatePackageAsync();
    var result = await new WorkerPackageVerifier().VerifyAsync(package, new string('0', 64));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("trusted digest", StringComparison.OrdinalIgnoreCase)),
        "manifest with an untrusted digest should be rejected");
    passed++;
}

async Task RejectTraversalPathAsync()
{
    var package = await CreatePackageAsync();
    var manifestPath = Path.Combine(package, "release.json");
    var json = await File.ReadAllTextAsync(manifestPath);
    json = json.Replace("\"files\":{", "\"files\":{\"../outside.txt\":\"" + new string('A', 64) + "\",");
    await File.WriteAllTextAsync(manifestPath, json);
    var result = await new WorkerPackageVerifier().VerifyAsync(package, HashFile(manifestPath));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("path", StringComparison.OrdinalIgnoreCase)),
        "path traversal in manifest should be rejected");
    passed++;
}

async Task RejectPackageSymlinkAsync()
{
    var package = await CreatePackageAsync();
    var outside = Path.Combine(root, "outside.txt");
    await File.WriteAllTextAsync(outside, "outside package");
    File.CreateSymbolicLink(Path.Combine(package, "linked.txt"), outside);
    var result = await new WorkerPackageVerifier().VerifyAsync(package, HashFile(Path.Combine(package, "release.json")));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("symbolic links", StringComparison.OrdinalIgnoreCase)),
        "symbolic links in package should be rejected");
    passed++;
}

async Task RejectUnsafeJournalStateAsync()
{
    var data = Path.Combine(root, "unsafe-data");
    var maintenance = Path.Combine(data, "maintenance");
    Directory.CreateDirectory(maintenance);
    var journal = new
    {
        Format = 1,
        Id = Guid.NewGuid().ToString("N"),
        PreviousReleaseHash = new string('A', 64),
        CandidateReleaseHash = new string('B', 64),
        PreviousVersion = "2.0.4",
        CandidateVersion = "2.0.5",
        Stage = "Committed",
        NewFactsPossible = false,
        UpdatedUtc = DateTimeOffset.UtcNow.ToString("O"),
        BackupManifestHash = new string('C', 64)
    };
    await File.WriteAllTextAsync(Path.Combine(maintenance, "upgrade.json"), JsonSerializer.Serialize(journal));
    var rejected = false;
    try { _ = await new LegacyUpgradeJournalReader().ReadAsync(data); }
    catch (InvalidDataException) { rejected = true; }
    Assert(rejected, "Committed journal without NewFactsPossible must be rejected");
    passed++;
}

async Task<string> CreatePackageAsync()
{
    var package = Path.Combine(root, Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(package);
    await File.WriteAllTextAsync(Path.Combine(package, "CRS.Worker.Service.exe"), "worker-binary-fixture");
    await File.WriteAllTextAsync(Path.Combine(package, "trusted-background-plugins.json"), "[]");
    var files = new Dictionary<string, string>
    {
        ["CRS.Worker.Service.exe"] = HashFile(Path.Combine(package, "CRS.Worker.Service.exe")),
        ["trusted-background-plugins.json"] = HashFile(Path.Combine(package, "trusted-background-plugins.json"))
    };
    var release = new
    {
        format = 1,
        product = "CRS.Worker.Service",
        version = "2.0.5",
        development = false,
        maintenanceFormat = 1,
        upgradeFromVersions = new[] { "2.0.4" },
        files
    };
    await File.WriteAllTextAsync(Path.Combine(package, "release.json"), JsonSerializer.Serialize(release));
    return package;
}

static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
}
