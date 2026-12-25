using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Diagnostics;

/// <summary>
/// Read-only inventory of transaction payloads under the machine-level Maintenance tree.
/// It deliberately never deletes, moves, repairs, or changes timestamps.
/// </summary>
public sealed class InstallationDirectoryAuditReader
{
    private const int MaximumEntriesPerTransaction = 100_000;

    public async Task<InstallationDirectoryAuditReport> ReadAsync(
        string workerProgramRoot,
        string workerDataDirectory,
        string desktopInstallRoot,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        var journals = new Dictionary<string, JournalSnapshot>(StringComparer.OrdinalIgnoreCase);

        var workerProgram = Path.GetFullPath(workerProgramRoot);
        var workerData = Path.GetFullPath(workerDataDirectory);
        var desktopRoot = Path.GetFullPath(desktopInstallRoot);

        try
        {
            var worker = await new WorkerUpgradeJournalStore(workerData).ReadAsync(cancellationToken);
            if (worker is not null)
                journals[worker.Id] = new JournalSnapshot("Worker", worker.Stage, worker.UpdatedUtc,
                    worker.PreviousVersion, worker.CandidateVersion);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or System.Text.Json.JsonException)
        {
            warnings.Add($"Worker upgrade journal 无法核验：{error.GetType().Name}；相关目录全部按 Unknown 保留。");
        }

        try
        {
            var desktop = await new JsonInstallationJournal(desktopRoot, "desktop-installation.json").ReadAsync(cancellationToken);
            if (desktop is not null)
                journals[desktop.TransactionId.ToString("N")] = new JournalSnapshot("Desktop", desktop.Stage.ToString(),
                    desktop.UpdatedAt, desktop.PreviousVersion, desktop.CandidateVersion);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or System.Text.Json.JsonException)
        {
            warnings.Add($"Desktop installation journal 无法核验：{error.GetType().Name}；相关目录全部按 Unknown 保留。");
        }

        var transactions = new List<InstallationDirectoryTransaction>();
        var workerMaintenance = Path.Combine(Path.GetDirectoryName(workerProgram)!, "Maintenance", "Background");
        var desktopMaintenance = Path.Combine(Path.GetDirectoryName(desktopRoot)!, "Maintenance", "Desktop");

        ScanProductRoot(workerMaintenance, "Worker", journals, transactions, warnings, cancellationToken);
        ScanProductRoot(desktopMaintenance, "Desktop", journals, transactions, warnings, cancellationToken);

        return new InstallationDirectoryAuditReport(
            DateTimeOffset.UtcNow,
            transactions.OrderBy(x => x.Product, StringComparer.Ordinal)
                .ThenBy(x => x.TransactionId, StringComparer.Ordinal).ToArray(),
            warnings.ToArray());
    }

    private static void ScanProductRoot(
        string root,
        string product,
        IReadOnlyDictionary<string, JournalSnapshot> journals,
        List<InstallationDirectoryTransaction> output,
        List<string> warnings,
        CancellationToken token)
    {
        try
        {
            UpgradeFiles.RejectLinks(root);
            if (!Directory.Exists(root)) return;

            foreach (var path in Directory.EnumerateDirectories(root))
            {
                token.ThrowIfCancellationRequested();
                var id = Path.GetFileName(path);
                var directoryAttributes = File.GetAttributes(path);
                if ((directoryAttributes & FileAttributes.ReparsePoint) != 0)
                {
                    warnings.Add($"{product} Maintenance 事务目录是重解析点，禁止跟随或清理：{path}");
                    output.Add(new InstallationDirectoryTransaction(product, id, path, null, null, null, null,
                        "UnknownKeep", "Incomplete", 0, 0, []));
                    continue;
                }
                if (!Guid.TryParseExact(id, "N", out _))
                {
                    warnings.Add($"{product} Maintenance 中存在非 GUID 事务目录，未作清理判断：{path}");
                    continue;
                }

                JournalSnapshot? journal = journals.TryGetValue(id, out var found) && found.Product == product
                    ? found : null;
                var entries = new List<InstallationDirectoryEntry>();
                long totalBytes = 0;
                var fileCount = 0;
                var inventoryStatus = "Complete";
                try
                {
                    UpgradeFiles.RejectLinks(path);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                    {
                        token.ThrowIfCancellationRequested();
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException($"Maintenance tree contains a reparse point: {entry}");
                        var isDirectory = (attributes & FileAttributes.Directory) != 0;
                        var stats = Measure(entry, isDirectory, token);
                        totalBytes = checked(totalBytes + stats.Bytes);
                        fileCount = checked(fileCount + stats.Files);
                        entries.Add(new InstallationDirectoryEntry(Path.GetFileName(entry),
                            isDirectory ? "Directory" : "File", stats.Files, stats.Bytes));
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException or OverflowException)
                {
                    inventoryStatus = "Incomplete";
                    warnings.Add($"{product} 事务目录无法完整盘点，必须保留：{path}（{error.GetType().Name}）。");
                }

                var classification = journal is null
                    ? "UnknownKeep"
                    : journal.Stage is "Committed" or "RolledBack"
                        ? "TerminalNeedsRetentionReview"
                        : "UnresolvedKeep";

                output.Add(new InstallationDirectoryTransaction(
                    product, id, path, journal?.Stage, journal?.UpdatedAt,
                    journal?.PreviousVersion, journal?.CandidateVersion,
                    classification, inventoryStatus, fileCount, totalBytes,
                    entries.OrderByDescending(x => x.Bytes).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray()));
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException)
        {
            warnings.Add($"{product} Maintenance 根目录无法读取：{root}（{error.GetType().Name}）。");
        }
    }

    private static (int Files, long Bytes) Measure(string path, bool directory, CancellationToken token)
    {
        if (!directory)
        {
            var info = new FileInfo(path);
            return (1, info.Length);
        }

        var files = 0;
        var visitedEntries = 0;
        long bytes = 0;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            foreach (var child in Directory.EnumerateFileSystemEntries(current))
            {
                token.ThrowIfCancellationRequested();
                if (++visitedEntries > MaximumEntriesPerTransaction)
                    throw new InvalidDataException("Maintenance transaction exceeds the audit entry-count limit.");
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Maintenance tree contains a reparse point: {child}");
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(child);
                else
                {
                    files++;
                    bytes = checked(bytes + new FileInfo(child).Length);
                }
            }
        }
        return (files, bytes);
    }

    private sealed record JournalSnapshot(
        string Product, string Stage, DateTimeOffset UpdatedAt, string PreviousVersion, string CandidateVersion);
}

public sealed record InstallationDirectoryAuditReport(
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<InstallationDirectoryTransaction> Transactions,
    IReadOnlyList<string> Warnings)
{
    public bool HasUnknownOrUnresolved => Warnings.Count > 0 || Transactions.Any(x =>
        x.Classification is "UnknownKeep" or "UnresolvedKeep" || x.InventoryStatus != "Complete");
}

public sealed record InstallationDirectoryTransaction(
    string Product,
    string TransactionId,
    string Path,
    string? JournalStage,
    DateTimeOffset? JournalUpdatedAt,
    string? PreviousVersion,
    string? CandidateVersion,
    string Classification,
    string InventoryStatus,
    int FileCount,
    long Bytes,
    IReadOnlyList<InstallationDirectoryEntry> Entries);

public sealed record InstallationDirectoryEntry(string Name, string Kind, int FileCount, long Bytes);
