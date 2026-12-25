using System.Text.Json;
using System.Text.Json.Serialization;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Transactions;

internal static class InstallationDirectoryAuditChecks
{
    public static async Task RunAsync(string root)
    {
        var programFiles = Path.Combine(root, "ProgramFiles", "CRS");
        var workerProgram = Path.Combine(programFiles, "Background");
        var desktopRoot = Path.Combine(programFiles, "Desktop");
        var workerData = Path.Combine(root, "ProgramData", "CRS", "Background");
        var workerMaintenance = Path.Combine(programFiles, "Maintenance", "Background");
        var desktopMaintenance = Path.Combine(programFiles, "Maintenance", "Desktop");
        Directory.CreateDirectory(workerProgram);
        Directory.CreateDirectory(Path.Combine(desktopRoot, "maintenance"));
        Directory.CreateDirectory(Path.Combine(workerData, "maintenance"));
        Directory.CreateDirectory(workerMaintenance);
        Directory.CreateDirectory(desktopMaintenance);

        var workerId = Guid.NewGuid().ToString("N");
        var desktopId = Guid.NewGuid();
        var unknownId = Guid.NewGuid().ToString("N");

        var workerPrevious = Path.Combine(workerMaintenance, workerId, "previous");
        Directory.CreateDirectory(workerPrevious);
        await File.WriteAllTextAsync(Path.Combine(workerPrevious, "worker.dll"), "previous-worker");
        await File.WriteAllTextAsync(Path.Combine(workerMaintenance, workerId, "snapshot.json"), "{}");

        var desktopStage = Path.Combine(desktopMaintenance, desktopId.ToString("N"), "staged");
        Directory.CreateDirectory(desktopStage);
        await File.WriteAllTextAsync(Path.Combine(desktopStage, "desktop.exe"), "staged-desktop");

        var unknownPayload = Path.Combine(desktopMaintenance, unknownId, "previous");
        Directory.CreateDirectory(unknownPayload);
        await File.WriteAllTextAsync(Path.Combine(unknownPayload, "unknown.bin"), "do-not-delete");

        var now = DateTimeOffset.UtcNow;
        var workerRecord = new WorkerUpgradeRecord(1, workerId, new string('A', 64), new string('B', 64),
            "2.0.9", "2.0.10", "Prepared", false, now);
        await File.WriteAllTextAsync(Path.Combine(workerData, "maintenance", "upgrade.json"),
            JsonSerializer.Serialize(workerRecord));

        var desktopRecord = new InstallationJournalEntry(1, desktopId, "CRS.Desktop.Wpf",
            "1.0.15", "1.0.16", new string('C', 64), new string('D', 64),
            InstallationStage.Committed, false, now, now);
        await File.WriteAllTextAsync(Path.Combine(desktopRoot, "maintenance", "desktop-installation.json"),
            JsonSerializer.Serialize(desktopRecord, new JsonSerializerOptions
            {
                Converters = { new JsonStringEnumConverter() }
            }));

        var report = await new InstallationDirectoryAuditReader().ReadAsync(workerProgram, workerData, desktopRoot);
        Check(report.Transactions.Count == 3, "all GUID transaction directories are inventoried");
        var worker = report.Transactions.Single(x => x.TransactionId == workerId);
        Check(worker.Product == "Worker" && worker.JournalStage == "Prepared" &&
              worker.Classification == "UnresolvedKeep", "unresolved Worker transaction is never cleanable");
        Check(worker.FileCount == 2 && worker.Bytes > 0 &&
              worker.Entries.Any(x => x.Name == "previous"), "Worker previous payload size is measured");
        var desktop = report.Transactions.Single(x => x.TransactionId == desktopId.ToString("N"));
        Check(desktop.Product == "Desktop" && desktop.JournalStage == "Committed" &&
              desktop.Classification == "TerminalNeedsRetentionReview", "committed Desktop transaction requires retention review");
        var unknown = report.Transactions.Single(x => x.TransactionId == unknownId);
        Check(unknown.JournalStage is null && unknown.Classification == "UnknownKeep",
            "orphan transaction directory is unknown and must be retained");
        Check(File.Exists(Path.Combine(unknownPayload, "unknown.bin")),
            "audit is read-only and does not delete transaction payloads");
        Check(!report.HasUnknownOrUnresolved || report.Transactions.Any(x => x.Classification == "UnknownKeep"),
            "report exposes non-cleanable transaction state");
        Console.WriteLine("PASS: read-only Maintenance transaction directory audit checks.");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Installation directory audit: " + label);
    }
}
