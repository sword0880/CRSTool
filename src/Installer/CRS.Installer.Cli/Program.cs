using System.Text.Json;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Transactions;

if (args.Length == 0 || args[0] is "help" or "--help")
{
    Console.WriteLine("CRS.Installer.Cli verify <package-directory> --manifest-sha256 <trusted-sha256>");
    Console.WriteLine("CRS.Installer.Cli pack-plugin <baseline> <baseline-sha256> <merged> <merged-sha256> <plugin-id> <output>");
    Console.WriteLine("CRS.Installer.Cli journal <data-directory>");
    Console.WriteLine("CRS.Installer.Cli diagnostics <worker-data-directory> <desktop-install-root>");
    Console.WriteLine("CRS.Installer.Cli directory-audit <worker-program-root> <worker-data-directory> <desktop-install-root>");
    return;
}

try
{
    if (args[0] == "verify")
    {
        if (args.Length != 4 || args[2] != "--manifest-sha256")
            throw new ArgumentException("Expected: verify <package-directory> --manifest-sha256 <trusted-sha256>");
        var result = await new WorkerPackageVerifier().VerifyAsync(args[1], args[3]);
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        if (!result.IsValid) Environment.ExitCode = 1;
    }
    else if (args is ["pack-plugin", var source, var sourceHash, var merged, var mergedHash, var id, var output])
    {
        var verifier = new WorkerPackageVerifier();
        var baseline = await verifier.VerifyAsync(source, sourceHash);
        var next = await verifier.VerifyAsync(merged, mergedHash);
        var archive = WorkerPluginBundle.Create(baseline, next, id, output);
        using var stage = OwnedStagingDirectory.Create(output);
        var delta = Path.Combine(stage.Path, "delta");
        await WorkerArchive.ExtractAsync(archive, UpgradeFiles.Hash(archive), delta);
        await WorkerPluginBundle.MaterializeAsync(baseline, delta, id, Path.Combine(stage.Path, "candidate"));
        Console.WriteLine(archive);
    }
    else if (args[0] == "diagnostics")
    {
        if (args.Length != 3)
            throw new ArgumentException("Expected: diagnostics <worker-data-directory> <desktop-install-root>");
        var report = await new InstallationDiagnosticsReader().ReadAsync(args[1], args[2]);
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        if (report.HasUnresolvedTransactions) Environment.ExitCode = 2;
    }
    else if (args[0] == "directory-audit")
    {
        if (args.Length != 4)
            throw new ArgumentException("Expected: directory-audit <worker-program-root> <worker-data-directory> <desktop-install-root>");
        var report = await new InstallationDirectoryAuditReader().ReadAsync(args[1], args[2], args[3]);
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        // Unknown/unresolved transactions and incomplete inventories are explicitly non-cleanable.
        if (report.HasUnknownOrUnresolved) Environment.ExitCode = 2;
    }
    else if (args[0] == "journal")
    {
        if (args.Length != 2) throw new ArgumentException("Expected: journal <data-directory>");
        var journal = await new LegacyUpgradeJournalReader().ReadAsync(args[1]);
        Console.WriteLine(JsonSerializer.Serialize(new { ReadOnly = true, Journal = journal },
            new JsonSerializerOptions { WriteIndented = true }));
    }
    else
    {
        throw new ArgumentException($"Unknown command: {args[0]}");
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { Success = false, Error = ex.Message, Type = ex.GetType().Name }));
    Environment.ExitCode = 1;
}
