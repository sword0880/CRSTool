using System.Text.Json;
using System.Text.Json.Serialization;
using CRS.Installer.Core.Abstractions;

namespace CRS.Installer.Core.Transactions;

/// <summary>Atomic, durable JSON journal for C# install/upgrade transactions.</summary>
public sealed class JsonInstallationJournal : IInstallationJournal
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;
    public string InstallRoot => Path.GetDirectoryName(Path.GetDirectoryName(_path)!)!;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonInstallationJournal(string dataDirectory, string journalName = "installation.json")
    {
        if (string.IsNullOrWhiteSpace(journalName) || Path.GetFileName(journalName) != journalName ||
            !journalName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Journal name must be a simple JSON file name.", nameof(journalName));
        _path = Path.Combine(Path.GetFullPath(dataDirectory), "maintenance", journalName);
    }

    public async Task<InstallationJournalEntry?> ReadAsync(CancellationToken cancellationToken)
    {
        UpgradeFiles.RejectLinks(_path);
        if (!File.Exists(_path))
            return null;

        var info = new FileInfo(_path);
        if (info.Length is <= 0 or > 32 * 1024)
            throw new InvalidDataException("Installation journal is empty or exceeds 32 KB.");

        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var entry = await JsonSerializer.DeserializeAsync<InstallationJournalEntry>(stream, Options, cancellationToken)
            ?? throw new InvalidDataException("Installation journal is invalid.");
        Validate(entry);
        return entry;
    }

    public async Task WriteAsync(InstallationJournalEntry entry, CancellationToken cancellationToken)
    {
        Validate(entry);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            UpgradeFiles.RejectLinks(_path);
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(stream, entry, Options, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, _path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Validate(InstallationJournalEntry entry)
    {
        if (entry.SchemaVersion != 1 || entry.TransactionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(entry.Product) ||
            !(entry.Product == "CRS.Worker.Service" || entry.Product == "CRS.Desktop.Wpf" ||
              entry.Product.StartsWith("CRS.Plugin.", StringComparison.Ordinal)) ||
            !Enum.IsDefined(entry.Stage) ||
            (entry.RepairBackupManifestSha256 is not null && (!entry.IsRepair || entry.Product != "CRS.Worker.Service" ||
                entry.RepairBackupManifestSha256.Length != 64 || !entry.RepairBackupManifestSha256.All(Uri.IsHexDigit))) ||
            (entry.IsDisasterRecovery && (!entry.IsRepair || entry.Product != "CRS.Worker.Service" ||
                entry.PreviousVersion != "" || entry.PreviousManifestSha256 != "" || entry.RepairBackupManifestSha256 is null)) ||
            (entry.IsRepair && !entry.IsDisasterRecovery && (entry.Product is not ("CRS.Worker.Service" or "CRS.Desktop.Wpf") ||
                entry.PreviousVersion != entry.CandidateVersion ||
                !UpgradeFiles.Equal(entry.PreviousManifestSha256, entry.CandidateManifestSha256))) ||
            string.IsNullOrWhiteSpace(entry.CandidateVersion) ||
            !Version.TryParse(entry.CandidateVersion, out _) ||
            string.IsNullOrEmpty(entry.CandidateManifestSha256) || entry.CandidateManifestSha256.Length != 64 ||
            entry.CandidateManifestSha256.Any(c => !Uri.IsHexDigit(c)) ||
            entry.UpdatedAt < entry.CreatedAt ||
            (entry.Product == "CRS.Worker.Service" &&
             (entry.Stage is InstallationStage.Starting or InstallationStage.Healthy or InstallationStage.Committed) &&
             !entry.NewFactsPossible && !string.IsNullOrEmpty(entry.PreviousVersion)))
        {
            // NewFactsPossible is reserved for Worker upgrades. Desktop/plugin code activation has no tax-data write boundary.
            throw new InvalidDataException("Installation journal violates its schema or transaction invariants.");
        }
        if (!string.IsNullOrEmpty(entry.PreviousVersion) && !Version.TryParse(entry.PreviousVersion, out _))
            throw new InvalidDataException("Previous installation version is invalid.");
        if (entry.PreviousManifestSha256 is null ||
            entry.PreviousManifestSha256.Length is not (0 or 64) ||
            entry.PreviousManifestSha256.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Previous manifest digest is invalid.");
    }
}
