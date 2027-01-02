using System.Text.Json;

namespace CRS.Installer.Core.Transactions;

public sealed record LegacyUpgradeJournal(
    string Id,
    string Stage,
    string PreviousVersion,
    string CandidateVersion,
    bool NewFactsPossible,
    DateTimeOffset UpdatedUtc,
    string PreviousReleaseHash,
    string CandidateReleaseHash,
    string? BackupManifestHash);

/// <summary>Read-only compatibility reader for the existing PowerShell format=1 upgrade.json.</summary>
public sealed class LegacyUpgradeJournalReader
{
    private const int MaximumBytes = 16 * 1024;
    private static readonly HashSet<string> Stages = new(StringComparer.Ordinal)
    {
        "Prepared", "BackedUp", "Staged", "Switched", "Starting", "Healthy",
        "Committed", "RollingBack", "RolledBack", "NeedsManualRepair"
    };

    public async Task<LegacyUpgradeJournal?> ReadAsync(string dataDirectory, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(Path.GetFullPath(dataDirectory), "maintenance", "upgrade.json");
        if (!File.Exists(path))
            return null;

        var info = new FileInfo(path);
        if (info.Length is <= 0 or > MaximumBytes)
            throw new InvalidDataException("Worker maintenance journal is empty or exceeds 16 KB.");

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var document = await JsonDocument.ParseAsync(stream, new() { AllowDuplicateProperties = false }, cancellationToken);
        var root = document.RootElement;

        if (!TryInt(root, "Format", out var format) || format != 1 ||
            !TryString(root, "Id", out var id) || !Guid.TryParseExact(id, "N", out _) ||
            !TryString(root, "Stage", out var stage) || !Stages.Contains(stage) ||
            !TryString(root, "PreviousVersion", out var previous) || !Version.TryParse(previous, out _) ||
            !TryString(root, "CandidateVersion", out var candidate) || !Version.TryParse(candidate, out _) ||
            !TryString(root, "PreviousReleaseHash", out var previousHash) || !IsHash(previousHash) ||
            !TryString(root, "CandidateReleaseHash", out var candidateHash) || !IsHash(candidateHash) ||
            !root.TryGetProperty("NewFactsPossible", out var facts) ||
            (facts.ValueKind != JsonValueKind.True && facts.ValueKind != JsonValueKind.False) ||
            !TryString(root, "UpdatedUtc", out var updatedText) ||
            !DateTimeOffset.TryParse(updatedText, out var updated))
            throw new InvalidDataException("Worker maintenance journal format or state is invalid.");

        var newFacts = facts.GetBoolean();
        if ((stage is "Starting" or "Healthy" or "Committed") && !newFacts)
            throw new InvalidDataException("Worker journal violates the NewFactsPossible safety invariant.");
        if (stage == "RolledBack" && newFacts)
            throw new InvalidDataException("Worker journal marks a rollback after new facts became possible.");

        string? backupHash = null;
        if (root.TryGetProperty("BackupManifestHash", out var backup) && backup.ValueKind == JsonValueKind.String)
            backupHash = backup.GetString();
        if ((stage is "Switched" or "Starting" or "Healthy" or "Committed") &&
            (backupHash is null || !IsHash(backupHash)))
            throw new InvalidDataException("Worker journal is missing a valid backup manifest hash.");

        return new LegacyUpgradeJournal(id, stage, previous, candidate, newFacts, updated,
            previousHash.ToUpperInvariant(), candidateHash.ToUpperInvariant(), backupHash?.ToUpperInvariant());
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String)
            return false;
        value = item.GetString() ?? string.Empty;
        return value.Length > 0;
    }

    private static bool TryInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var item) && item.TryGetInt32(out value);
    }

    private static bool IsHash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}
