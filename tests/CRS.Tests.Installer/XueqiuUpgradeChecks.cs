using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;

// Real package inventories, isolated filesystem and journal. No SCM or installed data.
internal static class XueqiuUpgradeChecks
{
    private const string Id = "crs.xueqiu-watch";
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    public static async Task RunAsync(string root, string published, string publishedHash,
        string host, string hostHash, string candidate, string candidateHash)
    {
        var verifier = new WorkerPackageVerifier();
        var original = await Verified(published, publishedHash);
        var active = Path.Combine(root, "Background");
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var journal = new WorkerUpgradeJournalStore(data);
        var platform = new UpgradeExecutionChecks.FakePlatform(journal);
        await platform.StageAsync(original, active, active, default);
        var key = Path.Combine(data, "service-key.dpapi");
        var schedule = Path.Combine(data, "scheduler-config.db");
        var watch = Path.Combine(Directory.CreateDirectory(Path.Combine(data, "Plugins", Id)).FullName, "sentinel.txt");
        foreach (var path in new[] { key, schedule, watch }) File.WriteAllText(path, Path.GetFileName(path));

        var coordinator = new UpgradeCoordinator(platform, verifier);
        var installed = await coordinator.UpgradeAsync(host, hostHash, active, data, Timeout);
        if (installed.Stage != "Committed") throw new Exception("Host upgrade did not commit.");
        await VerifyActive(hostHash);
        Console.WriteLine($"PASS isolated host {installed.PreviousVersion} -> {installed.CandidateVersion}");

        var switched = false;
        var interrupted = new UpgradeCoordinator(platform, verifier, stage =>
        {
            if (stage != "Switched") return;
            switched = true;
            throw new IOException("Simulated pre-start interruption.");
        });
        try { await interrupted.UpgradeAsync(candidate, candidateHash, active, data, Timeout, Id); }
        catch (IOException) when (switched) { }
        if (!switched) throw new Exception("Candidate never switched.");
        var before = await ReadFailure(false);
        var restored = await Recover(before, UpgradeRecoveryAction.RestorePrevious);
        if (restored.Stage != "RolledBack") throw new Exception("Pre-start rollback failed.");
        await VerifyActive(hostHash);
        Console.WriteLine("PASS pre-start rollback restores exact host and bundled plugin.");

        platform.FailHealth = true;
        try { await coordinator.UpgradeAsync(candidate, candidateHash, active, data, Timeout, Id); }
        catch (IOException) { }
        platform.FailHealth = false;
        var after = await ReadFailure(true);
        var newFact = Path.Combine(Path.GetDirectoryName(watch)!, "after-start.txt");
        File.WriteAllText(newFact, after.Id);
        var rejected = false;
        try { await Recover(after, UpgradeRecoveryAction.RestorePrevious); }
        catch (InvalidOperationException) { rejected = true; }
        if (!rejected) throw new Exception("Unsafe rollback accepted.");
        var retried = await Recover(after, UpgradeRecoveryAction.RetryCandidate);
        if (retried.Stage != "Committed") throw new Exception("Candidate retry failed.");
        await VerifyActive(candidateHash);
        if (File.ReadAllText(newFact) != after.Id) throw new Exception("Retry lost post-start data.");
        Console.WriteLine("PASS post-start rollback rejected, retry committed, synthetic data preserved.");

        async Task<PackageVerificationResult> Verified(string path, string digest)
        {
            if (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) throw new ArgumentException("Expected a SHA-256 digest.");
            var result = await verifier.VerifyAsync(path, digest);
            if (!result.IsValid) throw new Exception(string.Join("; ", result.Errors));
            return result;
        }

        async Task VerifyActive(string digest)
        {
            await Verified(active, digest);
            foreach (var path in new[] { key, schedule, watch })
                if (File.ReadAllText(path) != Path.GetFileName(path)) throw new Exception("Synthetic data changed.");
        }

        async Task<WorkerUpgradeRecord> ReadFailure(bool newFacts)
        {
            var record = await journal.ReadAsync() ?? throw new Exception("Missing journal.");
            var scope = PluginRecoveryScope.Read(data, record);
            if (record.NewFactsPossible != newFacts || record.Stage != "NeedsManualRepair" ||
                scope?.PluginId != Id || scope.PreviousPluginVersion == scope.CandidatePluginVersion)
                throw new Exception($"Unexpected plugin recovery scope or stage: {record.Stage}.");
            return record;
        }

        Task<WorkerUpgradeRecord> Recover(WorkerUpgradeRecord record, UpgradeRecoveryAction action) =>
            coordinator.RecoverAsync(active, data, action, Timeout, expectedTransactionId: record.Id,
                expectedStage: record.Stage, expectedPluginId: Id);
    }
}
