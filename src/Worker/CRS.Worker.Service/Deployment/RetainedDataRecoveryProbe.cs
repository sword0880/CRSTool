using System.Security.Cryptography;
using System.Text.Json;
using CRS.Worker.PluginHost;

namespace CRS.Worker.Service;

/// <summary>Disaster recovery preflight: run the normal storage open and plugin initialization
/// against an installer-created clone, under the actual SCM identity, without scheduling jobs.</summary>
internal static class RetainedDataRecoveryProbe
{
    public static async Task<bool> TryRunAsync(string data, string program, string plugins, string trust, CancellationToken token)
    {
        var journal = Path.Combine(data, "maintenance", "installation.json");
        StorageSecurity.RejectLinks(journal);
        if (!File.Exists(journal)) return false;
        if (new FileInfo(journal).Length > 32768) throw new InvalidDataException("Installation journal exceeds size limit.");
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(journal, token));
        var entry = document.RootElement;
        if (!entry.TryGetProperty("IsDisasterRecovery", out var disaster) || !disaster.GetBoolean()) return false;
        var stage = entry.GetProperty("Stage").GetString();
        var newFacts = entry.GetProperty("NewFactsPossible").GetBoolean();
        // A committed initial recovery does not restrict subsequent ordinary upgrades.
        if (newFacts && stage == "Committed") return false;
        if (newFacts && stage is "Starting" or "Healthy")
        {
            var id = entry.GetProperty("TransactionId").GetGuid();
            var expected = entry.GetProperty("CandidateManifestSha256").GetString();
            var resultPath = Path.Combine(data, "maintenance", id.ToString("N"), "probe-result.json");
            StorageSecurity.RejectLinks(resultPath);
            if (!File.Exists(resultPath) || new FileInfo(resultPath).Length > 16384 ||
                !string.Equals(expected, WorkerUpgradeJournal.ReleaseHash(program), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("No verified retained data preflight receipt.");
            using var result = JsonDocument.Parse(await File.ReadAllBytesAsync(resultPath, token));
            if (!result.RootElement.GetProperty("Success").GetBoolean() || result.RootElement.GetProperty("TransactionId").GetGuid() != id ||
                !string.Equals(expected, result.RootElement.GetProperty("ManifestSha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Retained data preflight receipt does not match the active release.");
            return false;
        }
        if (newFacts || stage != "Switched" || entry.GetProperty("Product").GetString() != "CRS.Worker.Service" ||
            !entry.GetProperty("IsRepair").GetBoolean() || !entry.TryGetProperty("RepairBackupManifestSha256", out var backup) ||
            backup.GetString() is not { Length: 64 } || new WorkerUpgradeJournal(data).Read() is not null)
            throw new InvalidOperationException("Disaster recovery has not authorized opening storage.");
        var tx = entry.GetProperty("TransactionId").GetGuid();
        var digest = entry.GetProperty("CandidateManifestSha256").GetString();
        if (tx == Guid.Empty || !string.Equals(digest, WorkerUpgradeJournal.ReleaseHash(program), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Disaster recovery candidate does not match the journal.");
        var root = Path.Combine(data, "maintenance", tx.ToString("N"));
        var copy = Path.Combine(root, "probe");
        var receipt = Path.Combine(root, "probe-result.json");
        StorageSecurity.RejectLinks(copy);
        StorageSecurity.RejectLinks(receipt);
        bool success = false;
        string? failure = null;
        byte[]? key = null;
        try
        {
            if (!Directory.Exists(copy) || !File.Exists(Path.Combine(copy, "scheduler-config.db")) ||
                WorkerStorageMigrationPlans.Read(program).Length != 0)
                throw new InvalidDataException("Recovery clone or standalone compatibility is unavailable.");
            key = ServiceKey.OpenExisting(copy);
            using var repository = new EncryptedTaskRepository(Path.Combine(copy, "scheduler-config.db"), key);
            using var sources = new SourceBudgetRegistry(new SqliteSourceBudgetStore(copy, key));
            var financialData = new FinancialDataService(repository, sources);
            await using (var catalog = new BackgroundPluginCatalog(
                hostContext: id => new WorkerPluginContext(id, copy, key, sources: sources, financialData: financialData),
                processSessions: package => new IsolatedPluginSession(Path.Combine(program, "Runner", "CRS.Worker.PluginRunner.exe"),
                    plugins, trust, package, new WorkerPluginContext(package.Id, copy, key, sources: sources, financialData: financialData))))
            {
                await catalog.LoadAsync(plugins, trust, token);
                if (catalog.Statuses.Any(p => p.State != "Started") ||
                    !catalog.ExpectedPlugins.ToHashSet(StringComparer.Ordinal).SetEquals(catalog.Statuses.Select(p => p.PluginId)))
                    throw new InvalidDataException("A background plugin failed retained data validation.");
                var existingPlugins = Path.Combine(copy, "plugins");
                if (Directory.Exists(existingPlugins) && Directory.EnumerateDirectories(existingPlugins)
                    .Any(p => !catalog.ExpectedPlugins.Contains(Path.GetFileName(p), StringComparer.Ordinal)))
                    throw new InvalidDataException("Retained data belongs to a plugin absent from the candidate.");
            }
            success = true;
        }
        catch (Exception error) when (error is not OperationCanceledException) { failure = error.GetType().Name; }
        finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
        var temporary = receipt + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new { Success = success, TransactionId = tx, ManifestSha256 = digest, Failure = failure });
            stream.Flush(true);
        }
        File.Move(temporary, receipt);
        // Keep the SCM service alive in probe mode until the installer stops it.
        await Task.Delay(Timeout.Infinite, token);
        return true;
    }
}
