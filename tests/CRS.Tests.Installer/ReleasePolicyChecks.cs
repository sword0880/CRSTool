using System.Text.Json;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Core.Diagnostics;
using CRS.Update.Core;

internal static class ReleasePolicyChecks
{
    public static async Task<int> RunAsync(string root)
    {
        int passed = 0;
        // Regression: an omitted preceding patch must never block a supported full upgrade.
        var rangeDir = Fixture("crs.xueqiu-watch", "1.0.0", null);
        SetProperty(rangeDir, "version", "2.0.11");
        SetProperty(rangeDir, "minimumUpgradeFromVersion", "2.0.5");
        SetProperty(rangeDir, "upgradeFromVersions", new[] { "2.0.5", "2.0.6", "2.0.7", "2.0.8", "2.0.9", "2.0.10" });
        var range = await Verified(rangeDir);
        foreach (var source in new[] { "2.0.4", "2.0.5", "2.0.9", "2.0.10", "2.0.11", "2.0.12", "2.1.0" })
        {
            var oldDir = Fixture("crs.xueqiu-watch", "1.0.0", null);
            SetProperty(oldDir, "version", source);
            var oldRelease = await Verified(oldDir);
            if (source is "2.0.5" or "2.0.9" or "2.0.10")
                ReleaseUpgradePolicy.Check(oldRelease, range, null);
            else
                Reject(() => ReleaseUpgradePolicy.Check(oldRelease, range, null));
            passed++;
        }
        SetProperty(rangeDir, "upgradeFromVersions", new[] { "2.0.5", "2.0.6", "2.0.7", "2.0.8" });
        var invalid = await new WorkerPackageVerifier().VerifyAsync(rangeDir, UpgradeFiles.Hash(Path.Combine(rangeDir, "release.json")));
        if (invalid.IsValid) throw new Exception("A conflicting legacy compatibility list was accepted.");
        passed++;
        var rangePath = Path.Combine(rangeDir, "release.json");
        var rangeMetadata = JsonSerializer.Deserialize<Dictionary<string,object>>(File.ReadAllText(rangePath))!;
        rangeMetadata.Remove("upgradeFromVersions");
        File.WriteAllText(rangePath, JsonSerializer.Serialize(rangeMetadata));
        range = await Verified(rangeDir);
        if (!range.Manifest!.SupportsUpgradeFrom("2.0.9") || range.Manifest.SupportsUpgradeFrom("2.0.11"))
            throw new Exception("Range-only release compatibility is incorrect.");
        passed++;
        foreach (var invalidMinimum in new[] { "2.0.11", "2.1.0", "1.0.5", "invalid" })
        {
            SetProperty(rangeDir, "minimumUpgradeFromVersion", invalidMinimum);
            invalid = await new WorkerPackageVerifier().VerifyAsync(rangeDir, UpgradeFiles.Hash(rangePath));
            if (invalid.IsValid) throw new Exception("Invalid minimum was accepted: " + invalidMinimum);
            passed++;
        }
        Console.WriteLine("PASS Worker range compatibility, previous-patch regression, downgrade and inconsistent manifest rejection.");
        foreach (var id in new[] { "crs.xueqiu-watch", "crs.national-team" })
        {
            var old = Fixture(id, "1.0.0", null);
            var before = await Verified(old);
            var next = Fixture(id, "1.0.1", before.ManifestSha256);
            var candidate = await Verified(next);
            ReleaseUpgradePolicy.Check(before, candidate, id);
            passed++;
            Reject(() => ReleaseUpgradePolicy.Check(before, candidate, null));
            passed++;
            File.AppendAllText(Path.Combine(next, "CRS.Worker.Service.exe"), "-altered");
            RefreshInventory(next);
            var altered = await Verified(next);
            Reject(() => ReleaseUpgradePolicy.Check(before, altered, id));
            passed++;
            // A plugin transaction must bind its identity independently of Worker journal rewrites.
            var active = Fixture(id, "1.0.0", null);
            var original = await Verified(active);
            var update = Fixture(id, "1.0.1", original.ManifestSha256);
            var updateHash = (await Verified(update)).ManifestSha256;
            var pluginData = Path.Combine(root, "plugin-recovery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pluginData);
            File.WriteAllText(Path.Combine(pluginData, "service-key.dpapi"), "key");
            File.WriteAllText(Path.Combine(pluginData, "scheduler-config.db"), "database");
            var journal = new WorkerUpgradeJournalStore(pluginData);
            var platform = new UpgradeExecutionChecks.FakePlatform(journal);
            var rollback = id == "crs.xueqiu-watch";
            platform.FailHealth = !rollback;
            var coordinator = new UpgradeCoordinator(platform, new WorkerPackageVerifier(), stage =>
            {
                if (rollback && stage == "Staged") throw new IOException("Injected plugin staging interruption.");
            });
            var timeout = TimeSpan.FromMinutes(5);
            try
            {
                await coordinator.UpgradeAsync(update, updateHash, active, pluginData, timeout, id);
                throw new Exception("Expected interrupted plugin upgrade.");
            }
            catch (IOException) { }
            var interrupted = await journal.ReadAsync() ?? throw new Exception("Plugin journal missing.");
            var scope = PluginRecoveryScope.Read(pluginData, interrupted);
            if (scope?.PluginId != id || scope.PreviousPluginVersion != "1.0.0" || scope.CandidatePluginVersion != "1.0.1")
                throw new Exception("Plugin identity/version not persisted.");
            var report = await new InstallationDiagnosticsReader().ReadAsync(pluginData, Path.Combine(root, "unused-desktop"));
            var item = report.Transactions.Single();
            if (item.Source != "Worker plugin" || item.Product != "CRS.Worker.Plugin." + id ||
                item.PreviousVersion != "1.0.0" || item.CandidateVersion != "1.0.1" ||
                item.AvailableActions.Contains("RestorePrevious") != rollback || !item.AvailableActions.Contains("RetryCandidate"))
                throw new Exception("Plugin-specific recovery diagnostics are incorrect.");
            var scopeFile = Path.Combine(pluginData, "maintenance", "plugin-" + interrupted.Id + ".json");
            var scopeJson = File.ReadAllText(scopeFile);
            File.WriteAllText(scopeFile, JsonSerializer.Serialize(scope! with { CandidateReleaseHash = new string('F',64) }));
            Reject(() => PluginRecoveryScope.Read(pluginData, interrupted));
            File.WriteAllText(scopeFile, scopeJson);
            File.Delete(scopeFile);
            report = await new InstallationDiagnosticsReader().ReadAsync(pluginData, Path.Combine(root, "unused-desktop"));
            if (report.Transactions.Single().AvailableActions.Any(x => x != "Status"))
                throw new Exception("Unscoped historical plugin transactions must be read-only.");
            File.WriteAllText(scopeFile, scopeJson);
            var action = rollback ? UpgradeRecoveryAction.RestorePrevious : UpgradeRecoveryAction.RetryCandidate;
            var wrong = rollback ? "crs.national-team" : "crs.xueqiu-watch";
            coordinator = new UpgradeCoordinator(platform, new WorkerPackageVerifier());
            platform.FailHealth = false;
            await RejectRecovery(() => coordinator.RecoverAsync(active, pluginData, action, timeout,
                expectedTransactionId: interrupted.Id, expectedStage: interrupted.Stage, expectedPluginId: wrong));
            await RejectRecovery(() => coordinator.RecoverAsync(active, pluginData, action, timeout));
            await RejectRecovery(() => coordinator.RecoverAsync(active, pluginData, action, timeout,
                expectedTransactionId: Guid.NewGuid().ToString("N"), expectedStage: interrupted.Stage, expectedPluginId: id));
            if (!rollback)
                await RejectRecovery(() => coordinator.RecoverAsync(active, pluginData, UpgradeRecoveryAction.RestorePrevious, timeout,
                    expectedTransactionId: interrupted.Id, expectedStage: interrupted.Stage, expectedPluginId: id));
            var recovered = await coordinator.RecoverAsync(active, pluginData, action, timeout,
                expectedTransactionId: interrupted.Id, expectedStage: interrupted.Stage, expectedPluginId: id);
            if (recovered.Stage != (rollback ? "RolledBack" : "Committed") ||
                recovered.PreviousVersion != recovered.CandidateVersion ||
                File.ReadAllText(Path.Combine(pluginData, "scheduler-config.db")) != "database" ||
                File.ReadAllText(Path.Combine(pluginData, "service-key.dpapi")) != "key" ||
                UpgradeFiles.Hash(Path.Combine(active,"release.json")) != (rollback ? original.ManifestSha256 : updateHash))
                throw new Exception("Plugin recovery changed the Worker version, lost the data, or selected the wrong generation.");
            passed++;
        }
        var migration = Fixture("crs.national-team", "1.0.0", null);
        var runner = Path.Combine(migration, "Runner");
        Directory.CreateDirectory(runner);
        File.WriteAllText(Path.Combine(runner, "CRS.Worker.PluginRunner.exe"), "runner");
        SetProperty(migration, "storageMigrations", new[] { new { pluginId = "crs.national-team", migrationId = "test", timeoutSeconds = 16 } });
        RefreshInventory(migration);
        var release = await Verified(migration);
        if (ReleaseUpgradePolicy.MigrationBudget(release) != TimeSpan.FromSeconds(16)) throw new Exception("Migration budget mismatch.");
        var record = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"), new string('A',64), release.ManifestSha256,
            "2.0.3", "2.0.4", "Healthy", true, DateTimeOffset.UtcNow, new string('B',64));
        var data = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var receipt = Path.Combine(data, "maintenance", record.Id, "storage-migrations.json");
        Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
        File.WriteAllText(receipt, "fixture-authenticated-by-worker");
        record = record with { StorageMigrationReceiptHash = UpgradeFiles.Hash(receipt) };
        ReleaseUpgradePolicy.VerifyReceipt(data, record, release);
        passed++;
        File.AppendAllText(receipt, "tamper");
        Reject(() => ReleaseUpgradePolicy.VerifyReceipt(data, record, release));
        passed++;
        SetProperty(migration, "storageMigrations", new[] { new { pluginId = "crs.national-team", migrationId = "test", timeoutSeconds = 601 } });
        release = await Verified(migration);
        Reject(() => ReleaseUpgradePolicy.MigrationBudget(release));
        passed++;
        await CheckBundlesAsync();
        return passed;

        async Task CheckBundlesAsync()
        {
            const string x = "crs.xueqiu-watch", etf = "crs.national-team", index = "trusted-background-plugins.json";
            string NewPath() => Path.Combine(root, Guid.NewGuid().ToString("N"));
            string Both(string id, string version, string? digest)
            {
                var left = Fixture(x, id == x ? version : "1.0.0", id == x ? digest : null);
                var right = Fixture(etf, id == etf ? version : "1.0.0", null);
                Directory.Move(Path.Combine(right, "Plugins", etf), Path.Combine(left, "Plugins", etf));
                JsonElement ReadEntry(string dir) => JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllText(Path.Combine(dir, index)))!.Single();
                File.WriteAllText(Path.Combine(left, index), JsonSerializer.Serialize(new[] { ReadEntry(left), ReadEntry(right) }));
                if (id == etf) SetProperty(left, "nationalTeamPluginUpgradeFromSha256", digest!);
                RefreshInventory(left);
                return left;
            }
            async Task MustReject(PackageVerificationResult previous, string delta, string id)
            {
                try { await WorkerPluginBundle.MaterializeAsync(previous, delta, id, NewPath()); }
                catch (InvalidDataException) { passed++; return; }
                throw new Exception("Unsafe plugin bundle accepted.");
            }

            var original = await Verified(Both(x, "1.0.0", null));
            var core = WorkerCoreFingerprint.Compute(original.PackageDirectory);
            var active = Both(x, "1.0.0", null);
            var dataRoot = Directory.CreateDirectory(NewPath()).FullName;
            var key = Path.Combine(dataRoot, "service-key.dpapi");
            var database = Path.Combine(dataRoot, "scheduler-config.db");
            File.WriteAllText(key, "test-key");
            File.WriteAllText(database, "test-database");
            var journal = new WorkerUpgradeJournalStore(dataRoot);
            var coordinator = new UpgradeCoordinator(new UpgradeExecutionChecks.FakePlatform(journal), new WorkerPackageVerifier());
            var expected = new Dictionary<string,string> { [x] = "1.0.0", [etf] = "1.0.0" };
            foreach (var (id, version) in new[] { (x, "1.0.1"), (x, "1.0.2"), (x, "1.0.3"),
                (etf, "1.0.1"), (x, "1.0.4"), (etf, "1.0.2") })
            {
                // All six artifacts are built independently against the same published Worker.
                var merged = await Verified(Both(id, version, original.ManifestSha256));
                var zip = WorkerPluginBundle.Create(original, merged, id, NewPath());
                var delta = NewPath();
                await WorkerArchive.ExtractAsync(zip, UpgradeFiles.Hash(zip), delta);
                if (!zip.EndsWith("-core-" + core.ToLowerInvariant() + "-win-x64.zip", StringComparison.Ordinal) ||
                    File.Exists(Path.Combine(delta, index)) || File.Exists(Path.Combine(delta, "release.json")))
                    throw new Exception("Bundle exposed unrelated Worker metadata.");
                var previous = await Verified(active);
                if (version == "1.0.1")
                {
                    var incompatible = Both(x, "1.0.0", null);
                    File.AppendAllText(Path.Combine(incompatible, "CRS.Worker.Service.exe"), "-different");
                    RefreshInventory(incompatible);
                    await MustReject(await Verified(incompatible), delta, id);
                    await MustReject(previous, delta, id == x ? etf : x);
                }
                var candidate = await WorkerPluginBundle.MaterializeAsync(previous, delta, id, NewPath());
                if (candidate.ManifestSha256 == previous.ManifestSha256 || (await Verified(active)).ManifestSha256 != previous.ManifestSha256)
                    throw new Exception("Materialization modified the live Worker or reused its digest.");
                await coordinator.UpgradeAsync(candidate.PackageDirectory, candidate.ManifestSha256, active, dataRoot, TimeSpan.FromMinutes(5), id);
                expected[id] = version;
                var live = await Verified(active);
                var installed = JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllText(Path.Combine(active, index)))!;
                if (File.ReadAllText(key) != "test-key" || File.ReadAllText(database) != "test-database" ||
                    live.ManifestSha256 != candidate.ManifestSha256 || WorkerCoreFingerprint.Compute(active) != core ||
                    (await journal.ReadAsync()) is not { Stage: "Committed" } || installed.Length != 2 ||
                    installed.Any(p => expected[p.GetProperty("id").GetString()!] != p.GetProperty("version").GetString()))
                    throw new Exception("Plugin update lost another plugin or changed its Worker core.");
                passed++;
                await MustReject(live, delta, id);
                File.WriteAllText(Path.Combine(delta, "other.dll"), "extra");
                await MustReject(original, delta, id);
                File.Delete(Path.Combine(delta, "other.dll"));
                File.AppendAllText(Path.Combine(delta, "Plugins", id, version, "plugin.json"), "tampered");
                await MustReject(original, delta, id);
            }
            Console.WriteLine("PASS six consecutive and interleaved Worker plugin transactions, wrong core, replay, extra and altered payloads.");
        }

        string Fixture(string id, string version, string? baseline)
        {
            var dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
            bool etf = id == "crs.national-team";
            var assembly = etf ? "CRS.Plugins.NationalTeam.Jobs.dll" : "CRS.Plugins.XueqiuWatch.Jobs.dll";
            var entry = etf ? "CRS.Plugins.NationalTeam.Jobs.NationalTeamBackgroundEntry" : "CRS.Plugins.XueqiuWatch.Jobs.XueqiuBackgroundEntry";
            var relative = id + "/" + version;
            var plugin = Path.Combine(dir, "Plugins", id, version);
            Directory.CreateDirectory(plugin);
            File.WriteAllText(Path.Combine(dir, "CRS.Worker.Service.exe"), "worker");
            File.WriteAllText(Path.Combine(plugin, assembly), version);
            var manifest = new Dictionary<string,object>
            {
                ["id"] = id, ["version"] = version, ["hostContract"] = "2.0", ["schemaVersion"] = etf ? 2 : 1,
                ["backgroundEntry"] = new { assembly, type = entry }
            };
            if (etf) manifest["storageMigrationEntry"] = new { assembly, type = "CRS.Plugins.NationalTeam.Jobs.NationalTeamStorageMigrationEntry" };
            File.WriteAllText(Path.Combine(plugin, "plugin.json"), JsonSerializer.Serialize(manifest));
            File.WriteAllText(Path.Combine(dir, "trusted-background-plugins.json"), JsonSerializer.Serialize(new[]
            {
                new { id, version, directory = relative, files = UpgradeFiles.Inventory(plugin, false) }
            }));
            var metadata = new Dictionary<string,object>
            {
                ["format"] = 1, ["product"] = "CRS.Worker.Service", ["version"] = "2.0.4", ["development"] = false,
                ["maintenanceFormat"] = 1, ["upgradeFromVersions"] = new[] { "2.0.3" }, ["files"] = UpgradeFiles.Inventory(dir, false)
            };
            if (baseline is not null) metadata[etf ? "nationalTeamPluginUpgradeFromSha256" : "xueqiuPluginUpgradeFromSha256"] = baseline;
            File.WriteAllText(Path.Combine(dir, "release.json"), JsonSerializer.Serialize(metadata));
            return dir;
        }
    }
    private static void SetProperty(string directory, string key, object value)
    {
        var path = Path.Combine(directory, "release.json");
        var metadata = JsonSerializer.Deserialize<Dictionary<string,object>>(File.ReadAllText(path))!;
        metadata[key] = value;
        File.WriteAllText(path, JsonSerializer.Serialize(metadata));
    }
    private static void RefreshInventory(string directory)
    {
        var files = UpgradeFiles.Inventory(directory, false);
        files.Remove("release.json");
        SetProperty(directory, "files", files);
    }
    private static async Task<PackageVerificationResult> Verified(string directory)
    {
        var result = await new WorkerPackageVerifier().VerifyAsync(directory, UpgradeFiles.Hash(Path.Combine(directory, "release.json")));
        if (!result.IsValid) throw new Exception(string.Join("; ", result.Errors));
        return result;
    }
    private static async Task RejectRecovery(Func<Task<WorkerUpgradeRecord>> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Expected plugin recovery selection rejection.");
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Expected release policy rejection.");
    }
}
