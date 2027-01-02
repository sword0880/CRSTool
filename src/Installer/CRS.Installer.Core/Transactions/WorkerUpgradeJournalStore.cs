using System.Security.Cryptography;
using System.Text.Json;

namespace CRS.Installer.Core.Transactions;

/// <summary>
/// Durable writer/reader for the exact format-1 journal consumed by WorkerUpgradeJournal.
/// The installer and Worker therefore agree on the data-open safety gate.
/// </summary>
public sealed class WorkerUpgradeJournalStore(string dataDirectory)
{
    private const int MaximumBytes = 16 * 1024;
    // 不能把缺失的 NewFactsPossible 按 false 解释，也不能让重复字段覆盖写入边界。
    internal static JsonSerializerOptions ReadOptions { get; } = new()
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };
    private static readonly HashSet<string> Stages = new(StringComparer.Ordinal)
    {
        "Prepared", "BackedUp", "Staged", "Switched", "Starting", "Healthy",
        "Committed", "RollingBack", "RolledBack", "NeedsManualRepair"
    };
    private readonly string _path = Path.Combine(Path.GetFullPath(dataDirectory), "maintenance", "upgrade.json");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<WorkerUpgradeRecord?> ReadAsync(CancellationToken cancellationToken = default)
    {
        UpgradeFiles.RejectLinks(_path);
        if (!File.Exists(_path))
            return null;
        var info = new FileInfo(_path);
        if (info.Length is <= 0 or > MaximumBytes)
            throw new InvalidDataException("Worker upgrade journal is empty or exceeds 16 KB.");
        await using var input = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var record = await JsonSerializer.DeserializeAsync<WorkerUpgradeRecord>(input, ReadOptions, cancellationToken)
            ?? throw new InvalidDataException("Worker upgrade journal is invalid.");
        Validate(record);
        return record;
    }

    public async Task WriteAsync(WorkerUpgradeRecord record, CancellationToken cancellationToken = default)
    {
        Validate(record);
        UpgradeFiles.RejectLinks(_path);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(output, record, cancellationToken: cancellationToken);
                    await output.FlushAsync(cancellationToken);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temporary, _path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        finally { _gate.Release(); }
    }

    internal static void Validate(WorkerUpgradeRecord record)
    {
        if (record.Format != 1 || !Guid.TryParseExact(record.Id, "N", out _) ||
            !Stages.Contains(record.Stage) || !IsHash(record.PreviousReleaseHash) ||
            !IsHash(record.CandidateReleaseHash) || !Version.TryParse(record.PreviousVersion, out _) ||
            !Version.TryParse(record.CandidateVersion, out _) ||
            (record.BackupManifestHash is not null && !IsHash(record.BackupManifestHash)) ||
            (record.StorageMigrationReceiptHash is not null && !IsHash(record.StorageMigrationReceiptHash)) ||
            record.ProgramLayout is not (null or 1) ||
            (record.Stage is "Switched" or "Starting" or "Healthy" or "Committed" && record.BackupManifestHash is null) ||
            (record.Stage is "Starting" or "Healthy" or "Committed" && !record.NewFactsPossible) ||
            (record.Stage == "RolledBack" && record.NewFactsPossible))
            throw new InvalidDataException("Worker upgrade journal violates the Worker format-1 schema or safety invariants.");
    }

    private static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
