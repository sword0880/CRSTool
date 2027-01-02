using System.Diagnostics;
using System.Text.Json;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;

/// <summary>Local recovery cache and the installed → cache → published baseline order.</summary>
internal static class RecoveryCacheChecks
{
    public static async Task<int> RunAsync(string root)
    {
        var passed = 0;
        var dir = Path.Combine(root, "recovery-cache-" + Guid.NewGuid().ToString("N"));
        var oldPackage = Package(Path.Combine(dir, "old"), "2.0.4", "old");
        var newPackage = Package(Path.Combine(dir, "new"), "2.0.5", "new");
        var cacheRoot = Path.Combine(dir, "cache");
        var links = 0;
        var cache = new WorkerRecoveryCache(cacheRoot, (existing, link) => { links++; File.Copy(existing, link); return true; });

        Check(await cache.StoreAsync(oldPackage.Directory, oldPackage.Digest), "Verified release was not cached.");
        Check(await cache.StoreAsync(newPackage.Directory, newPackage.Digest) && links == 2,
            "Unchanged files must reuse an existing cache entry.");
        Check((await cache.FindAsync("2.0.4", oldPackage.Digest))?.ManifestSha256 == oldPackage.Digest &&
            (await cache.FindAsync("2.0.5", null))?.ManifestSha256 == newPackage.Digest &&
            await cache.FindAsync("2.0.5", oldPackage.Digest) is null && await cache.FindAsync("2.0.6", null) is null,
            "Cache lookup must bind both version and manifest digest.");
        passed++;

        var developer = Package(Path.Combine(dir, "dev"), "2.0.7", "dev", development: true);
        var fresh = new WorkerRecoveryCache(Path.Combine(dir, "fresh"));
        Check(!await cache.StoreAsync(developer.Directory, developer.Digest) && !await fresh.StoreAsync(oldPackage.Directory, newPackage.Digest) &&
            !Directory.Exists(Path.Combine(cacheRoot, developer.Digest)) && await fresh.FindAsync("2.0.5", null) is null,
            "Development or mismatched releases entered the cache.");
        passed++;

        var twin = Package(Path.Combine(dir, "twin"), "2.0.5", "same version, other build");
        Check(await cache.StoreAsync(twin.Directory, twin.Digest) && await cache.FindAsync("2.0.5", null) is null,
            "An ambiguous version without a digest must not select an entry.");
        cache.Retain([oldPackage.Digest, newPackage.Digest]);
        Check(!Directory.Exists(Path.Combine(cacheRoot, twin.Digest)), "Retention kept an unlisted entry.");
        passed++;

        var cachedExe = Path.Combine(cacheRoot, newPackage.Digest, "CRS.Worker.Service.exe");
        File.AppendAllText(cachedExe, "-tampered");
        Check(await cache.FindAsync("2.0.5", newPackage.Digest) is null, "Tampered cache entry accepted.");
        Check(await cache.StoreAsync(newPackage.Directory, newPackage.Digest) &&
            (await cache.FindAsync("2.0.5", newPackage.Digest)) is not null, "Tampered entry was not rebuilt.");
        passed++;

        // A donor that silently links the wrong bytes must fall back to a verified copy.
        var poisoned = new WorkerRecoveryCache(Path.Combine(dir, "poisoned"), (_, link) => { File.WriteAllText(link, "wrong"); return true; });
        Check(await poisoned.StoreAsync(oldPackage.Directory, oldPackage.Digest) &&
            await poisoned.StoreAsync(newPackage.Directory, newPackage.Digest) &&
            await poisoned.FindAsync("2.0.5", newPackage.Digest) is not null, "Bad hard link was not replaced by a copy.");
        passed++;

        var fullRoot = Path.Combine(dir, "full");
        var full = new WorkerRecoveryCache(fullRoot, availableBytes: _ => 1024);
        Check(!await full.StoreAsync(oldPackage.Directory, oldPackage.Digest) &&
            (!Directory.Exists(fullRoot) || !Directory.EnumerateFileSystemEntries(fullRoot).Any()),
            "Insufficient space must leave no partial entry.");
        var untrusted = new WorkerRecoveryCache(Path.Combine(dir, "untrusted"), trustedRoot: (_, _) => false);
        Check(!await untrusted.StoreAsync(oldPackage.Directory, oldPackage.Digest) &&
            await untrusted.FindAsync("2.0.4", oldPackage.Digest) is null, "An untrusted cache root was used.");
        Directory.CreateDirectory(Path.Combine(cacheRoot, ".staging-" + Guid.NewGuid().ToString("N")));
        Check(await cache.StoreAsync(oldPackage.Directory, oldPackage.Digest) &&
            !Directory.EnumerateDirectories(cacheRoot, ".staging-*").Any(), "Interrupted staging was not discarded.");
        passed++;

        // 预检时共享文件可硬链接，实施时文件系统拒绝创建链接，复制不能透支预留空间。
        var fallbackRoot = Path.Combine(dir, "link-fallback");
        var free = long.MaxValue;
        var attempts = 0;
        var fallback = new WorkerRecoveryCache(fallbackRoot,
            (_, _) => { attempts++; return false; }, _ => free);
        Check(await fallback.StoreAsync(oldPackage.Directory, oldPackage.Digest), "旧版恢复缓存未就绪");
        var payloadBytes = Directory.EnumerateFiles(newPackage.Directory, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
        free = 1024L * 1024 * 1024 + payloadBytes - 1;
        Check(!await fallback.StoreAsync(newPackage.Directory, newPackage.Digest) && attempts > 0,
            "硬链接失败后转为复制，占用了预留空间");
        Check(await fallback.FindAsync("2.0.4", oldPackage.Digest) is not null &&
            await fallback.FindAsync("2.0.5", newPackage.Digest) is null &&
            !Directory.EnumerateDirectories(fallbackRoot, ".staging-*").Any(), "空间不足后恢复缓存未保留旧版或残留暂存");
        // 预检和回退复制期间空间足够，但在提交暂存前其他写入消耗了剩余空间。
        var drained = new WorkerRecoveryCache(fallbackRoot, availableBytes: path =>
            Directory.EnumerateDirectories(path, ".staging-*").Any() ? 0 : long.MaxValue);
        Check(!await drained.StoreAsync(newPackage.Directory, newPackage.Digest) &&
            await drained.FindAsync("2.0.4", oldPackage.Digest) is not null &&
            !Directory.EnumerateDirectories(fallbackRoot, ".staging-*").Any(), "暂存期间空间下降仍提交缓存");
        free++;
        Check(await fallback.StoreAsync(newPackage.Directory, newPackage.Digest) &&
            await fallback.FindAsync("2.0.5", newPackage.Digest) is not null, "空间恢复后复制重试未成功");
        passed++;

        await InterruptedStoreAsync(root, oldPackage, newPackage);
        passed++;
        passed += await RefreshAsync(dir, oldPackage, newPackage);
        passed += await ResolveAsync(dir, oldPackage);
        passed += await RepairAsync(dir);
        Console.WriteLine($"PASS {passed} Worker recovery cache, retention, tamper, space and baseline-source checks.");
        return passed;
    }

    private static async Task<int> RefreshAsync(string dir, (string Directory, string Digest) oldPackage,
        (string Directory, string Digest) newPackage)
    {
        var program = Path.Combine(dir, "refresh", "Background");
        var data = Directory.CreateDirectory(Path.Combine(dir, "refresh", "data")).FullName;
        Copy(newPackage.Directory, program);
        var record = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"), oldPackage.Digest, newPackage.Digest,
            "2.0.4", "2.0.5", "Prepared", false, DateTimeOffset.UtcNow);
        Copy(oldPackage.Directory, UpgradeFiles.Paths(program, record).Previous);
        var store = new WorkerUpgradeJournalStore(data);
        var cache = new WorkerRecoveryCache(Path.Combine(dir, "refresh", "cache"));
        var stale = Package(Path.Combine(dir, "refresh", "stale"), "2.0.3", "stale");
        Check(await cache.StoreAsync(stale.Directory, stale.Digest), "Stale fixture not cached.");

        await store.WriteAsync(record);
        Check(!await cache.RefreshAsync(program, data) && await cache.FindAsync("2.0.3", stale.Digest) is not null,
            "An unresolved transaction must neither refresh nor prune the cache.");
        await store.WriteAsync(record with { Stage = "Committed", NewFactsPossible = true, BackupManifestHash = new string('B', 64) });
        Check(await cache.RefreshAsync(program, data) &&
            await cache.FindAsync("2.0.5", newPackage.Digest) is not null &&
            await cache.FindAsync("2.0.4", oldPackage.Digest) is not null &&
            await cache.FindAsync("2.0.3", stale.Digest) is null, "Committed refresh must keep current and previous only.");

        File.AppendAllText(Path.Combine(program, "CRS.Worker.Service.exe"), "-damaged");
        Check(await cache.RefreshAsync(program, data) && await cache.FindAsync("2.0.5", newPackage.Digest) is not null,
            "A verified cache entry must survive later program damage.");
        cache.Retain([oldPackage.Digest]);
        Check(!await cache.RefreshAsync(program, data) && await cache.FindAsync("2.0.5", newPackage.Digest) is null &&
            await cache.FindAsync("2.0.4", oldPackage.Digest) is not null,
            "A damaged program must not enter the cache, and the last recovery material must stay.");
        return 2;
    }

    private static async Task<int> ResolveAsync(string dir, (string Directory, string Digest) oldPackage)
    {
        var program = Path.Combine(dir, "resolve", "Background");
        var cache = new WorkerRecoveryCache(Path.Combine(dir, "resolve", "cache"));
        var sources = new List<string>();
        var downloads = 0;
        Task<PackageVerificationResult> Copy(PackageVerificationResult package) => Task.FromResult(package);
        Task<PackageVerificationResult> Unavailable() { downloads++; throw new HttpRequestException("offline"); }
        Task<PackageVerificationResult> Resolve(bool installed, bool withDigest = true) => WorkerRecoveryCache.ResolveBaselineAsync(
            program, "2.0.4", withDigest ? oldPackage.Digest : null, installed, cache, Copy, Unavailable, sources.Add);

        RecoveryCacheChecks.Copy(oldPackage.Directory, program);
        Check((await Resolve(true)).PackageDirectory == Path.GetFullPath(program) && sources[^1] == "InstalledProgram",
            "A verified installed program must be the first source.");
        Check(await Throws(() => Resolve(false)) && downloads == 1 && sources[^1] == "PublishedRelease",
            "An unconfirmed installed program must not replace the published baseline.");
        Directory.Delete(program, recursive: true);
        Check(await Throws(() => Resolve(true)) && downloads == 2, "Unavailable sources must fail without a substitute.");
        Check(await cache.StoreAsync(oldPackage.Directory, oldPackage.Digest), "Fixture not cached.");
        Check((await Resolve(true)).ManifestSha256 == oldPackage.Digest && sources[^1] == "RecoveryCache" && downloads == 2,
            "The cache must be used before the network.");
        Check((await Resolve(false, withDigest: false)).ManifestSha256 == oldPackage.Digest, "Version-only cache lookup failed.");
        File.AppendAllText(Path.Combine(cache.Root, oldPackage.Digest, "trusted-background-plugins.json"), " ");
        Check(await Throws(() => Resolve(true)) && downloads == 3, "A tampered cache must fall through to the published source.");
        return 2;
    }

    // Program and SCM registration both removed, GitHub unavailable: the cache restores the confirmed release.
    private static async Task<int> RepairAsync(string dir)
    {
        var passed = 0;
        foreach (var cached in new[] { true, false })
        {
            var scenario = Path.Combine(dir, "repair-" + (cached ? "cached" : "uncached"));
            var source = Package(Path.Combine(scenario, "setup"), "2.0.5", "release");
            var program = Path.Combine(scenario, "Background");
            var data = Path.Combine(scenario, "data");
            var journal = new JsonInstallationJournal(data);
            var platform = new FakeFirstInstallPlatform();
            var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal, platform,
                new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")));
            await coordinator.InstallAsync(source.Directory, source.Digest, program, data);
            var cache = new WorkerRecoveryCache(Path.Combine(scenario, "cache"));
            if (cached) Check(await cache.RefreshAsync(program, data), "Install did not populate the cache.");
            Directory.Delete(source.Directory, recursive: true);
            File.WriteAllText(Path.Combine(data, "scheduler-config.db"), "database evidence");
            File.WriteAllText(Path.Combine(data, "service-key.dpapi"), "key evidence");
            Directory.Move(program, program + "-deleted");
            platform.ForgetRegistration();
            var before = await journal.ReadAsync(default);
            var confirmed = InstallationRepairCoordinator.ConfirmedRelease(before, null)!.Value;
            var staging = Path.Combine(scenario, "staging");
            var copy = (PackageVerificationResult package) =>
            {
                Copy(package.PackageDirectory, staging);
                return new WorkerPackageVerifier().VerifyAsync(staging, package.ManifestSha256);
            };
            Func<Task<PackageVerificationResult>> offline = () => throw new HttpRequestException("GitHub unavailable");
            if (cached)
            {
                var baseline = await WorkerRecoveryCache.ResolveBaselineAsync(program, confirmed.Version, confirmed.Digest,
                    true, cache, copy, offline);
                var repaired = await coordinator.RepairAsync(baseline.PackageDirectory, baseline.ManifestSha256, program, data);
                Check(repaired is { IsRepair: true, Stage: InstallationStage.Committed } && platform.Registered &&
                    (await new WorkerPackageVerifier().VerifyAsync(program, confirmed.Digest)).IsValid,
                    "Cached baseline did not repair a missing program and service.");
            }
            else
            {
                Check(await Throws(() => WorkerRecoveryCache.ResolveBaselineAsync(program, confirmed.Version, confirmed.Digest,
                    true, cache, copy, offline)) && !Directory.Exists(program) && !platform.Registered &&
                    await journal.ReadAsync(default) == before, "Missing historical package must refuse without changes.");
            }
            Check(File.ReadAllText(Path.Combine(data, "scheduler-config.db")) == "database evidence" &&
                File.ReadAllText(Path.Combine(data, "service-key.dpapi")) == "key evidence", "Repair changed Worker data.");
            passed++;
        }
        return passed;
    }

    private static async Task<bool> Throws(Func<Task<PackageVerificationResult>> action)
    {
        try { await action(); return false; }
        catch (HttpRequestException) { return true; }
    }

    public static async Task CrashBeforeCommitAsync(Guid testId)
    {
        var root = Path.Combine(Path.GetTempPath(), "CRS-Installer-Tests-" + testId.ToString("N"), "crash-cache");
        var source = Path.Combine(root, "new");
        var cache = new WorkerRecoveryCache(Path.Combine(root, "cache"), availableBytes: path =>
        {
            // 第二次查询空间时所有文件已经刷盘且通过复验，目录还未改名。
            if (Directory.EnumerateDirectories(path, ".staging-*").Any()) Environment.Exit(73);
            return long.MaxValue;
        });
        await cache.StoreAsync(source, UpgradeFiles.Hash(Path.Combine(source, "release.json")));
        throw new InvalidOperationException("未到达恢复缓存提交前断点。");
    }

    private static async Task InterruptedStoreAsync(string root, (string Directory, string Digest) oldPackage,
        (string Directory, string Digest) newPackage)
    {
        var dir = Path.Combine(root, "crash-cache");
        var cacheRoot = Path.Combine(dir, "cache");
        Copy(newPackage.Directory, Path.Combine(dir, "new"));
        Check(await new WorkerRecoveryCache(cacheRoot).StoreAsync(oldPackage.Directory, oldPackage.Digest),
            "中断前未缓存旧版。");
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("找不到测试宿主。");
        var start = new ProcessStartInfo(host) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(RecoveryCacheChecks).Assembly.Location);
        start.ArgumentList.Add("--cache-crash-child");
        start.ArgumentList.Add(Path.GetFileName(root)["CRS-Installer-Tests-".Length..]);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("无法启动中断测试。");
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        Check(child.ExitCode == 73, "子进程未在提交前退出。");
        var pending = Directory.EnumerateDirectories(cacheRoot, ".staging-*").Single();
        var reopened = new WorkerRecoveryCache(cacheRoot);
        Check((await new WorkerPackageVerifier().VerifyAsync(pending, newPackage.Digest)).IsValid &&
            await reopened.FindAsync("2.0.5", newPackage.Digest) is null && await reopened.FindAsync("2.0.5", null) is null &&
            await reopened.FindAsync("2.0.4", oldPackage.Digest) is not null, "重启后误认暂存或丢失旧版。");

        var unknown = Directory.CreateDirectory(Path.Combine(cacheRoot, ".staging-manual")).FullName;
        var marker = Path.Combine(unknown, "keep.txt");
        File.WriteAllText(marker, "keep");
        Check(await reopened.StoreAsync(newPackage.Directory, newPackage.Digest) && !Directory.Exists(pending) &&
            await reopened.FindAsync("2.0.5", newPackage.Digest) is not null &&
            await reopened.FindAsync("2.0.4", oldPackage.Digest) is not null, "中断后重试失败。");
        Check(File.Exists(marker) && File.ReadAllText(marker) == "keep", "重试误删了仅前缀相同的未知目录。");
    }

    private static (string Directory, string Digest) Package(string root, string version, string content, bool development = false)
    {
        Directory.CreateDirectory(Path.Combine(root, "Plugins"));
        File.WriteAllText(Path.Combine(root, "CRS.Worker.Service.exe"), content);
        File.WriteAllText(Path.Combine(root, "Plugins", "shared.dll"), "shared runtime");
        File.WriteAllText(Path.Combine(root, "trusted-background-plugins.json"), "[]");
        var files = UpgradeFiles.Inventory(root, false);
        File.WriteAllText(Path.Combine(root, "release.json"), JsonSerializer.Serialize(new
        {
            format = 1, product = "CRS.Worker.Service", version, development, maintenanceFormat = 1,
            upgradeFromVersions = new[] { "2.0.3" }, files
        }));
        return (root, UpgradeFiles.Hash(Path.Combine(root, "release.json")));
    }

    private static void Copy(string source, string destination)
    {
        foreach (var (relative, _) in UpgradeFiles.Inventory(source, false))
        {
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(source, relative), target);
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
