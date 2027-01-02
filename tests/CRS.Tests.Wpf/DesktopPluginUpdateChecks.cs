using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using CRS.DesktopClient.Services;
using CRS.PluginHost;
using CRS.Worker.Ipc;
using CRS.Installer.Core.Transactions;

internal static partial class DesktopPluginUpdateChecks
{
    private static readonly Version Host = DesktopUpdateService.CurrentVersion;
    private static readonly Guid HostBuild = typeof(CRS.DesktopClient.App).Module.ModuleVersionId;
    private static readonly string[] SharedFiles = ["CRS.Plugin.Wpf.dll", "CRS.Plugin.Abstractions.dll", "CRS.Worker.Ipc.dll"];
    private static readonly string Id = DesktopPluginChannel.Xueqiu.Id;

    internal static async Task RunAcceptanceSuiteAsync(string bundled)
    {
        var cases = new (string Mode, string[] Arguments)[]
        {
            ("--desktop-plugin-journal-sta-probe", [bundled]),
            ("--desktop-plugin-revocation-probe", [bundled]),
            ("--desktop-plugin-update-probe", [bundled]),
            ("--desktop-plugin-crash-probe", [bundled])
        };
        await RunCasesAsync(cases);
    }

    internal static async Task RunRealHotSwapSuiteAsync(string bundled, string x1, string x2, string n1, string n2)
    {
        // Each fault uses the independently compiled release, not a renamed development DLL.
        // It gets a fresh process, isolating WPF static caches and the per-process swap cap.
        await RunCasesAsync([
            ("--desktop-plugin-hot-swap-failure-probe", [bundled, x1, "page"]),
            ("--desktop-plugin-hot-swap-failure-probe", [bundled, x1, "throw"]),
            ("--desktop-plugin-hot-swap-failure-probe", [bundled, x1, "timeout"]),
            ("--desktop-plugin-hot-swap-integration-probe", [bundled, x1, x2, n1, n2])
        ]);
    }

    private static async Task RunCasesAsync((string Mode, string[] Arguments)[] cases)
    {
        var failures = new List<Exception>();
        foreach (var test in cases)
        {
            try { await RunInChildAsync(test.Mode, test.Arguments); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"FAIL {test.Mode} {string.Join(" ", test.Arguments.Skip(1))}: {error}");
                failures.Add(error);
            }
        }
        if (failures.Count != 0)
            throw new AggregateException("One or more plugin acceptance scenarios failed.", failures);
    }

    internal static async Task RunInChildAsync(string mode, params string[] args)
    {
        var temp = Directory.CreateTempSubdirectory("crs-plugin-updates-");
        var completed = false;
        try
        {
            // Run against the exact published host DLLs even if the test runner was built with a different SDK.
            var baseline = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0])))!.FullName;
            var runner = Directory.CreateDirectory(Path.Combine(temp.FullName, "runner")).FullName;
            foreach (var library in Directory.EnumerateFiles(baseline, "*.dll"))
                File.Copy(library, Path.Combine(runner, Path.GetFileName(library)));
            var testName = typeof(DesktopPluginUpdateChecks).Assembly.GetName().Name!;
            foreach (var extension in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, testName + extension), Path.Combine(runner, testName + extension));
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Current test executable is missing.");
            var launch = new ProcessStartInfo(executable) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                launch.ArgumentList.Add(Path.Combine(runner, testName + ".dll"));
            else
            {
                launch.FileName = Path.Combine(runner, testName + ".exe");
                File.Copy(executable, launch.FileName);
            }
            launch.ArgumentList.Add(mode);
            launch.ArgumentList.Add(Path.Combine(temp.FullName, "state"));
            foreach (var argument in args) launch.ArgumentList.Add(argument);
            Console.WriteLine($"START plugin acceptance: {mode}, {string.Join(" ", args.Skip(1))}");
            using var process = Process.Start(launch) ?? throw new InvalidOperationException("Cannot start the plugin test process.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(mode is "--desktop-plugin-hot-swap-integration-probe" or "--desktop-plugin-crash-probe" ? 5 : mode == "--desktop-plugin-journal-sta-probe" ? 1 : 3));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine($"TIMEOUT plugin acceptance: {mode}, PID {process.Id}; terminating complete process tree.");
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException($"Plugin test '{mode}' did not finish.");
            }
            if (process.ExitCode != 0) throw new Exception($"Plugin test '{mode}' failed with exit code {process.ExitCode}.");
            completed = true;
            Console.WriteLine($"END plugin acceptance: {mode}");
        }
        finally
        {
            try { await DeleteTestDirectoryAsync(temp); }
            catch (Exception error) when (!completed && (error is IOException or UnauthorizedAccessException))
            {
                // Preserve the actual timeout/assertion failure rather than reporting only cleanup.
                Console.Error.WriteLine($"Secondary cleanup failure for {mode}: {error.GetType().Name}: {temp.FullName}");
            }
        }
    }

    private static async Task DeleteTestDirectoryAsync(DirectoryInfo directory)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(directory.FullName)) directory.Delete(recursive: true);
                return;
            }
            catch (Exception error) when (attempt < 5 && (error is IOException or UnauthorizedAccessException))
            {
                // Windows may briefly retain mapped DLLs after process-tree termination.
                await Task.Delay(500 * (attempt + 1));
            }
        }
    }

    private static (string Root, string Directory, Version Version) ReadBundledPlugin(string bundledRoot)
    {
        var bundled = Path.GetFullPath(bundledRoot);
        using var trusted=JsonDocument.Parse(File.ReadAllText(Path.Combine(bundled,"trusted-plugins.json")));
        var bundledDirectory=trusted.RootElement.EnumerateArray().Select(entry=>entry.GetProperty("Directory").GetString()!)
            .Single(path=>path.StartsWith(Id+"/",StringComparison.Ordinal));
        return (bundled, bundledDirectory, Version.Parse(bundledDirectory.Split('/')[1]));
    }

    // 撤销、首次安装与运行中暂存使用同一个宿主，后续回滚测试使用另一进程的独立超时预算。
    internal static async Task RunRevocationAsync(string storage, string bundledRoot)
    {
        CheckAutomaticDiscoverySchedule();
        var (bundled, bundledDirectory, bundledVersion) = ReadBundledPlugin(bundledRoot);
        Version Newer(int builds)=>new(bundledVersion.Major,bundledVersion.Minor,bundledVersion.Build+builds);
        var bundledPackages = JsonSerializer.Deserialize<TrustedPackage[]>(File.ReadAllText(Path.Combine(bundled,"trusted-plugins.json")),PackageVerifier.Json)
            ?? throw new Exception("Bundled plugin index is invalid.");
        var bundledPackage = bundledPackages.Single(package=>package.Directory==bundledDirectory);
        var bundledManifestPath = Path.Combine(bundled,bundledDirectory,"plugin.json");
        var bundledManifestHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundledManifestPath)));
        var revocationStore = Store(Path.Combine(storage,"revocation-test"));
        var revocationTime = DateTimeOffset.UtcNow;
        var revocation = new DesktopPluginRevocationDocument(1,revocationTime,
            [new(Id,bundledVersion.ToString(3),DesktopPluginChannel.Xueqiu.TagPrefix+bundledVersion.ToString(3),
                bundledManifestHash,"Acceptance test revocation",revocationTime)]);
        revocationStore.UpdateRevocations(revocation);
        if (!revocationStore.IsRevoked(bundledVersion.ToString(3),bundled,bundledPackage) ||
            revocationStore.IsRevoked(Newer(1).ToString(3),bundled,bundledPackage))
            throw new Exception("Revocation must match the exact plugin ID, version and manifest fingerprint.");
        try
        {
            new DesktopPluginRevocationDocument(2,revocationTime,[]).Validate();
            throw new Exception("Unsupported revocation schema was accepted.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS exact-version and manifest-fingerprint desktop plugin revocation.");

        await using (var revokedRuntime = new PluginRuntime(bundled, Path.Combine(storage, "revoked-startup"),
            hostVersion: Host, desktopUpdates: new Dictionary<string, DesktopPluginUpdateStore>
            { [Id] = revocationStore }))
        {
            await revokedRuntime.StartAsync();
            var revokedStatus = revokedRuntime.Statuses.Single(status => status.Id == Id);
            if (revokedStatus.State != PluginState.Failed ||
                revokedStatus.Failure?.Message.Contains("撤销", StringComparison.Ordinal) != true)
                throw new Exception("A revoked bundled plugin was not blocked during runtime startup.");
        }

        var noSnapshotRoot = Path.Combine(storage, "no-revocation-snapshot");
        var noSnapshotStore = new DesktopPluginUpdateStore(noSnapshotRoot, Host, HostBuild,
            WorkerProtocol.Version, DesktopPluginChannel.Xueqiu);
        if (noSnapshotStore.HasRevocationSnapshot)
            throw new Exception("The fail-closed fixture unexpectedly contains a revocation snapshot.");
        await using (var offlineRuntime = new PluginRuntime(bundled, noSnapshotRoot,
            hostVersion: Host, desktopUpdates: new Dictionary<string, DesktopPluginUpdateStore>
            { [Id] = noSnapshotStore }))
        {
            await offlineRuntime.StartAsync();
            var offlineStatus = offlineRuntime.Statuses.Single(status => status.Id == Id);
            if (offlineStatus.State != PluginState.Failed ||
                offlineStatus.Failure?.Message.Contains("没有已验证缓存", StringComparison.Ordinal) != true)
                throw new Exception("Plugin loading did not fail closed without a verified revocation snapshot.");
        }
        Console.WriteLine("PASS revoked startup rejection and fail-closed behavior without a verified revocation snapshot.");

        var revokedLiveStorage = Path.Combine(storage, "live-revocation");
        var revokedLiveStore = Store(revokedLiveStorage);
        await using (var liveRuntime = new PluginRuntime(bundled, revokedLiveStorage,
            hostVersion: Host, desktopUpdates: new Dictionary<string, DesktopPluginUpdateStore>
            { [Id] = revokedLiveStore }))
        {
            await liveRuntime.StartAsync();
            if (liveRuntime.Statuses.Single(status => status.Id == Id).State != PluginState.Started)
                throw new Exception("Live revocation fixture did not start its baseline plugin.");
            revokedLiveStore.UpdateRevocations(revocation);
            var stopped = await liveRuntime.StopRevokedPluginsAsync();
            var liveStatus = liveRuntime.Statuses.Single(status => status.Id == Id);
            if (!stopped.Contains(Id, StringComparer.Ordinal) || liveStatus.State != PluginState.Failed ||
                liveRuntime.Pages.Any(page => page.PluginId == Id))
                throw new Exception("A newly revoked running plugin was not stopped and removed from navigation.");
        }
        Console.WriteLine("PASS live revocation stops an already-running plugin and removes its navigation pages.");

        var first = Newer(1);
        var second = Newer(2);
        var store = Store(storage);
        using var http = new FakeGitHub(first, MakeArchive(Path.Combine(bundled,bundledDirectory), first));
        using var catalogHttp = new HttpClient(new FakeGitHub(first, http.Bytes) { DesktopRelease = true, RateLimited = true });
        var catalogService = new DesktopPluginReleaseService(catalogHttp, Host);
        var catalog = await catalogService.BrowseAsync([store.Channel], default);
        if (catalog is not [{ DesktopVersion: var desktop, MinimumWorkerVersion: var worker, Release.Version: var offered }] ||
            desktop != Host || worker != new Version(2, 0, 6) || offered != first)
            throw new Exception("GitHub catalog did not list the compatible official plugin for an empty installation.");
        using var apiHttp = new HttpClient(new FakeGitHub(first, http.Bytes) { DesktopRelease = true, FailTagQuery = true });
        var apiCatalog = await new DesktopPluginReleaseService(apiHttp, Host).BrowseAsync([store.Channel], default);
        if (!apiCatalog.SequenceEqual(catalog))
            throw new Exception("公开标签与 API 应给出相同的桌面插件候选及兼容要求。");
        using var fallbackHttp = new HttpClient(new FakeGitHub(first, http.Bytes)
            { DesktopRelease = true, FailTagQuery = true, NewerVersion = second });
        var fallback = await new DesktopPluginReleaseService(fallbackHttp, Host)
            .BrowseAsync([store.Channel], default, new Version(2, 0, 6));
        if (fallback is not [{ Release.Version: var compatible, Restriction: { } reason }] ||
            compatible != first || !reason.Contains("2.0.15", StringComparison.Ordinal))
            throw new Exception("应选择较低的兼容版本，并说明最新版要求的 Worker 版本。");
        // A cached/bundled release must not masquerade as a successful check for new versions.
        using var unavailableHttp = new HttpClient(new FakeGitHub(first, http.Bytes)
            { DesktopRelease = true, RateLimited = true, FailTagQuery = true });
        try
        {
            await new DesktopPluginReleaseService(unavailableHttp, Host).BrowseAsync([store.Channel], default);
            throw new Exception("An unsuccessful release discovery was treated as a current plugin.");
        }
        catch (HttpRequestException) { }
        var firstInstallStorage = Path.Combine(storage, "first-install");
        var firstInstall = Store(firstInstallStorage);
        var emptyReleaseRoot = Path.Combine(firstInstallStorage, "no-bundled-plugins");
        await CheckEmptyAsync();
        await catalogService.DownloadAndStageAsync(catalog[0].Release, new Version(0, 0, 0), firstInstall, default);
        if (ReadPluginJournal(firstInstallStorage)?.Stage != InstallationStage.Staged)
            throw new Exception("First-install plugin package did not persist its shared Staged journal.");
        await CheckEmptyAsync();
        await CheckStartupAsync(emptyReleaseRoot, firstInstallStorage, Store(firstInstallStorage), first);
        if (ReadPluginJournal(firstInstallStorage)?.Stage != InstallationStage.Committed)
            throw new Exception("First-install plugin update did not commit its shared transaction journal.");
        await CheckStartupAsync(emptyReleaseRoot, firstInstallStorage, Store(firstInstallStorage), first);
        Console.WriteLine("PASS official catalog, initial installation without bundled plugins, and two successive starts.");

        // Reproduce a running plugin whose next release has the same assembly identity but different bytes.
        // It must download and stage, but must not execute side-by-side in the default context.
        var liveStorage = Path.Combine(storage, "running-plugin-update");
        var liveStore = Store(liveStorage);
        using (var liveClient = new HttpClient(new FakeGitHub(second, MakeArchive(Path.Combine(bundled,bundledDirectory), second, changedEntry: true))))
        {
            var liveService = new DesktopPluginReleaseService(liveClient, Host);
            var liveRelease = await liveService.CheckAsync(first, liveStore, default) ?? throw new Exception("Cannot discover running-plugin update.");
            await liveService.DownloadAndStageAsync(liveRelease, first, liveStore, default);
            if (liveStore.PendingVersion != second.ToString(3) || ReadPluginJournal(liveStorage)?.Stage != InstallationStage.Staged)
                throw new Exception("Running plugin incorrectly blocked candidate staging.");
            var root = Path.Combine(liveStorage, "desktop-updates", Host.ToString(3), HostBuild.ToString("N"));
            var relative = $"{Id}/{second.ToString(3)}";
            var directory = Path.Combine(root, relative);
            var hashes = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(
                file => Path.GetRelativePath(directory,file).Replace('\\','/'), file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
            await ExpectInvalidAsync(() => Task.Run(() => PackageVerifier.Verify(root, new TrustedPackage(relative, hashes), Host)));
            Console.WriteLine("PASS changed running-plugin DLL can stage; incompatible in-process activation remains blocked.");
        }

        async Task CheckEmptyAsync()
        {
            await using var runtime=new PluginRuntime(emptyReleaseRoot,firstInstallStorage,hostVersion:Host,
                desktopUpdates:new Dictionary<string,DesktopPluginUpdateStore>{[Id]=firstInstall});
            await runtime.StartAsync();
            if(runtime.Statuses.Count!=0)throw new Exception("First installation was activated before restarting WPF.");
        }
    }

    internal static async Task RunAsync(string storage, string bundledRoot)
    {
        var (bundled, bundledDirectory, bundledVersion) = ReadBundledPlugin(bundledRoot);
        Version Newer(int builds) => new(bundledVersion.Major, bundledVersion.Minor, bundledVersion.Build + builds);
        var first = Newer(1);
        var second = Newer(2);
        var third = Newer(3);
        var store = Store(storage);
        using var http = new FakeGitHub(first, MakeArchive(Path.Combine(bundled,bundledDirectory), first));
        using var client = new HttpClient(http);
        var service = new DesktopPluginReleaseService(client, Host);
        var release = await service.CheckAsync(bundledVersion, store, default);
        if (release?.Version != first) throw new Exception("Plugin discovery selected the wrong tag, host or asset.");

        http.Tamper = true;
        await ExpectInvalidAsync(() => service.DownloadAndStageAsync(release, bundledVersion, store, default));
        if (store.PendingVersion is not null) throw new Exception("A corrupt archive was scheduled.");

        http.Tamper = false;
        http.Bytes = MakeArchive(Path.Combine(bundled,bundledDirectory), first, badSharedHash: true);
        release = await service.CheckAsync(bundledVersion, store, default) ?? throw new Exception("Missing host-mismatch fixture.");
        await ExpectInvalidAsync(() => service.DownloadAndStageAsync(release, bundledVersion, store, default));
        if (store.PendingVersion is not null) throw new Exception("An incompatible host build was scheduled.");

        http.Bytes = MakeArchive(Path.Combine(bundled,bundledDirectory), first);
        await StageAsync(service, bundledVersion, store);
        if (store.PendingVersion != first.ToString(3)) throw new Exception("Verified plugin was not scheduled.");
        if (ReadPluginJournal(storage)?.Stage != InstallationStage.Staged)
            throw new Exception("Plugin update did not persist the shared Staged journal.");
        await CheckStartupAsync(bundled, storage, store, first, failPage: true);
        if (ReadPluginJournal(storage)?.Stage != InstallationStage.RolledBack)
            throw new Exception("Failed plugin activation did not record a shared rollback.");
        if (!store.RestartRequired || store.PendingVersion is not null ||
            await service.CheckAsync(bundledVersion, store, default) is not null)
            throw new Exception("Failed startup did not roll back and prevent a retry of the same release.");
        await CheckStartupAsync(bundled, storage, Store(storage), bundledVersion);

        http.Version = second;
        http.Bytes = MakeArchive(Path.Combine(bundled,bundledDirectory), second);
        await StageAsync(service, bundledVersion, store = Store(storage));
        await CheckStartupAsync(bundled, storage, store, second);
        if (ReadPluginJournal(storage)?.Stage != InstallationStage.Committed)
            throw new Exception("Successful plugin update did not commit the shared transaction journal.");

        http.Version = third;
        http.Bytes = MakeArchive(Path.Combine(bundled,bundledDirectory), third);
        await StageAsync(service, second, Store(storage));
        var candidate = Path.Combine(storage, "desktop-updates", Host.ToString(3), HostBuild.ToString("N"), Id, third.ToString(3), "plugin.json");
        File.AppendAllText(candidate, " ");
        await CheckStartupAsync(bundled, storage, Store(storage), second);
        var orphan = Path.Combine(storage, "orphan");
        var orphanStore = Store(orphan);
        await StageAsync(service, bundledVersion, orphanStore);
        var orphanRoot = PackageVerifier.Resolve(orphan, $"desktop-updates/{Host.ToString(3)}/{HostBuild:N}");
        var orphanRecord = ReadPluginJournal(orphan) ?? throw new Exception("Missing orphan journal.");
        File.Delete(Path.Combine(orphanRoot, "selection.json"));
        if (!orphanStore.HasUnresolvedTransaction) throw new Exception("Interrupted plugin recovery not exposed.");
        // An old abandoned download is not eligible while this channel's transaction is unresolved.
        var stale = CreateStaleLease(orphanRoot, Id);
        var otherStale = CreateStaleLease(orphanRoot, DesktopPluginChannel.NationalTeam.Id);
        using (var lease = orphanStore.CreateManagedStagingDirectory())
        {
            if (!Directory.Exists(stale) || !Directory.Exists(otherStale))
                throw new Exception("Unresolved plugin transaction or different channel lost staging evidence.");
        }
        await CheckStartupAsync(bundled, orphan, Store(orphan), bundledVersion);
        if (ReadPluginJournal(orphan)?.Stage != InstallationStage.RolledBack ||
            Directory.Exists(Path.Combine(orphanRoot, Id, third.ToString(3))) ||
            !Directory.EnumerateFiles(Path.Combine(orphanRoot, ".recovery", Id, orphanRecord.TransactionId.ToString("N")), "plugin.json", SearchOption.AllDirectories).Any())
            throw new Exception("Orphan plugin candidate was not independently preserved and rolled back.");
        using (var lease = Store(orphan).CreateManagedStagingDirectory())
        {
            if (Directory.Exists(stale) || !Directory.Exists(otherStale) ||
                !Directory.EnumerateFiles(Path.Combine(orphanRoot, ".recovery", Id, orphanRecord.TransactionId.ToString("N")),
                    "plugin.json", SearchOption.AllDirectories).Any())
                throw new Exception("Resolved plugin staging cleanup must be channel-scoped and preserve recovery evidence.");
        }
        if (Store(orphan, DesktopPluginChannel.NationalTeam).HasUnresolvedTransaction)
            throw new Exception("Interrupted plugin recovery affected another channel.");
        Console.WriteLine("PASS Xueqiu plugin update: host-specific discovery, SHA-256, activation, rollback and isolated orphan recovery.");

        // Fault and crash probes are launched by the outer test runner independently.
        // Do not nest a long-running WPF child within this probe's timeout.

    }

    private static void CheckAutomaticDiscoverySchedule()
    {
        var schedule = new DesktopPluginUpdateSchedule();
        var first = DesktopPluginChannel.Xueqiu.Id;
        var second = DesktopPluginChannel.NationalTeam.Id;
        var now = DateTimeOffset.UnixEpoch;
        if (!schedule.IsDue(first, now) || !schedule.IsDue(second, now))
            throw new Exception("Automatic discovery must start immediately, without a click.");
        schedule.RecordCheck(first, now);
        if (schedule.IsDue(first, now.AddMinutes(14)) || !schedule.IsDue(first, now.AddMinutes(15)) ||
            !schedule.IsDue(second, now))
            throw new Exception("Plugin checks must run on independent fifteen-minute deadlines.");
        schedule.RecordFailure(second, now);
        if (schedule.IsDue(second, now.AddMinutes(4)) || !schedule.IsDue(second, now.AddMinutes(5)) ||
            schedule.IsDue(first, now.AddMinutes(5)))
            throw new Exception("Transient failure must retry one channel without delaying the others.");
        Console.WriteLine("PASS independent automatic plugin discovery and failure retry schedule.");
    }

    internal static async Task RunStaJournalAsync(string storage, string bundled)
    {
        // Force an actual dispatcher continuation before the synchronous store calls.
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        if (SynchronizationContext.Current is not System.Windows.Threading.DispatcherSynchronizationContext)
            throw new InvalidOperationException("STA journal regression must execute on the WPF synchronization context.");
        using var trusted = JsonDocument.Parse(File.ReadAllText(Path.Combine(bundled, "trusted-plugins.json")));
        var directory = trusted.RootElement.EnumerateArray().Select(entry => entry.GetProperty("Directory").GetString()!)
            .Single(path => path.StartsWith(Id + "/", StringComparison.Ordinal));
        var current = Version.Parse(directory.Split('/')[1]);
        var candidate = new Version(current.Major, current.Minor, current.Build + 1);
        var store = Store(storage);
        using var http = new HttpClient(new FakeGitHub(candidate, MakeArchive(PackageVerifier.Resolve(bundled, directory), candidate)));
        Console.WriteLine("STA journal: staging candidate");
        await StageAsync(new DesktopPluginReleaseService(http, Host), current, store);
        if (store.ReadLatestTransaction()?.Stage != InstallationStage.Staged)
            throw new Exception("STA staging did not persist the journal.");
        var pending = store.PendingForHotSwap() ?? throw new Exception("STA candidate missing.");
        Console.WriteLine("STA journal: BeginHotSwap");
        store.BeginHotSwap(pending);
        if (store.ReadLatestTransaction()?.Stage != InstallationStage.Switched)
            throw new Exception("STA switch checkpoint missing.");
        Console.WriteLine("STA journal: Confirm");
        store.Confirm(pending);
        if (Store(storage).ReadLatestTransaction()?.Stage != InstallationStage.Committed)
            throw new Exception("STA commit missing from the durable journal.");
        Console.WriteLine("PASS WPF DispatcherSynchronizationContext: staged, switched, committed and read back without deadlock.");
    }

    internal static async Task RunCrashRecoveryChecksAsync(string bundled, string storage)
    {
        using var trusted = JsonDocument.Parse(File.ReadAllText(Path.Combine(bundled, "trusted-plugins.json")));
        var directory = trusted.RootElement.EnumerateArray()
            .Select(entry => entry.GetProperty("Directory").GetString()!)
            .Single(path => path.StartsWith(Id + "/", StringComparison.Ordinal));
        var current = Version.Parse(directory.Split('/')[1]);
        var candidate = new Version(current.Major, current.Minor, current.Build + 1);
        var archive = Path.Combine(storage, "candidate.zip");
        Directory.CreateDirectory(storage);
        File.WriteAllBytes(archive, MakeArchive(PackageVerifier.Resolve(bundled, directory), candidate));

        foreach (var phase in new[] { "starting", "healthy" })
        {
            var caseRoot = Path.Combine(storage, phase);
            var marker = Path.Combine(storage, phase + ".ready");
            using var process = StartCrashCheckpoint(caseRoot, bundled, archive, marker, phase);
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (!File.Exists(marker) && !process.HasExited && DateTime.UtcNow < deadline)
                await Task.Delay(100);
            if (!File.Exists(marker))
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException($"Crash checkpoint '{phase}' did not become durable.");
            }
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();

            await CheckStartupAsync(bundled, caseRoot, Store(caseRoot), phase == "healthy" ? candidate : current);
            var journal = ReadPluginJournal(caseRoot);
            var projected = Store(caseRoot).ReadLatestTransaction();
            if (projected is null || journal is null || projected.Stage != journal.Stage || projected.CandidateVersion != candidate.ToString(3) ||
                projected.UpdatedAt == default)
                throw new Exception("Management recovery status does not match the durable journal after process termination.");
            if (phase == "starting" && journal?.Stage != InstallationStage.RolledBack)
                throw new Exception("Hard process termination after BeginHotSwap must recover to RolledBack.");
            if (phase == "healthy" && journal?.Stage != InstallationStage.Committed)
                throw new Exception("Hard process termination after durable candidate selection must recover to Committed.");
            Console.WriteLine($"PASS hard-kill recovery at '{phase}': {journal?.Stage}, active version { (phase == "healthy" ? candidate : current).ToString(3)}.");
        }

        // Simulate a broken diagnostics sink while the durable journal is still writable.
        var logFaultRoot = Path.Combine(storage, "diagnostic-log-unavailable");
        var logFaultStore = Store(logFaultRoot);
        using var logFaultHttp = new HttpClient(new FakeGitHub(candidate, File.ReadAllBytes(archive)));
        await StageAsync(new DesktopPluginReleaseService(logFaultHttp, Host), current, logFaultStore);
        var diagnosticPath = Path.Combine(logFaultStore.PackageRoot, "maintenance", "plugin-updates.jsonl");
        File.Delete(diagnosticPath);
        Directory.CreateDirectory(diagnosticPath);
        var logFaultPending = logFaultStore.PendingForHotSwap() ?? throw new Exception("Missing log fault candidate.");
        logFaultStore.BeginHotSwap(logFaultPending);
        logFaultStore.Confirm(logFaultPending);
        if (logFaultStore.ReadLatestTransaction()?.Stage != InstallationStage.Committed)
            throw new Exception("A diagnostic log failure incorrectly prevented durable plugin commit.");
        await CheckStartupAsync(bundled, logFaultRoot, Store(logFaultRoot), candidate);
        Console.WriteLine("PASS unavailable secondary diagnostics log does not invalidate durable plugin selection.");
    }

    private static Process StartCrashCheckpoint(string storage, string bundled, string archive, string marker, string phase)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Current test executable is missing.");
        var launch = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            launch.ArgumentList.Add(typeof(DesktopPluginUpdateChecks).Assembly.Location);
        launch.ArgumentList.Add("--desktop-plugin-crash-checkpoint");
        launch.ArgumentList.Add(storage);
        launch.ArgumentList.Add(bundled);
        launch.ArgumentList.Add(archive);
        launch.ArgumentList.Add(marker);
        launch.ArgumentList.Add(phase);
        return Process.Start(launch) ?? throw new InvalidOperationException("Cannot start crash checkpoint process.");
    }

    internal static async Task RunCrashCheckpointAsync(string storage, string bundled, string archive, string marker, string phase)
    {
        using var trusted = JsonDocument.Parse(File.ReadAllText(Path.Combine(bundled, "trusted-plugins.json")));
        var directory = trusted.RootElement.EnumerateArray()
            .Select(entry => entry.GetProperty("Directory").GetString()!)
            .Single(path => path.StartsWith(Id + "/", StringComparison.Ordinal));
        var current = Version.Parse(directory.Split('/')[1]);
        var candidateBytes = File.ReadAllBytes(archive);
        var candidateVersion = ReadArchiveVersion(candidateBytes);
        using var http = new HttpClient(new FakeGitHub(candidateVersion, candidateBytes));
        var store = Store(storage);
        await StageAsync(new DesktopPluginReleaseService(http, Host), current, store);
        var pending = store.PendingForHotSwap() ?? throw new Exception("Crash fixture did not stage its candidate.");
        store.BeginHotSwap(pending);
        if (phase == "healthy")
            store.Confirm(pending, AtCheckpoint);
        else if (phase == "starting") AtCheckpoint();
        else throw new ArgumentOutOfRangeException(nameof(phase));

        void AtCheckpoint()
        {
            File.WriteAllText(marker, phase);
            Thread.Sleep(Timeout.Infinite);
        }
    }

    internal static async Task RunHotSwapFailureAsync(string storage, string bundled, string archive, string fault)
    {
        using var trusted = JsonDocument.Parse(File.ReadAllText(Path.Combine(bundled, "trusted-plugins.json")));
        var directory = trusted.RootElement.EnumerateArray()
            .Select(entry => entry.GetProperty("Directory").GetString()!)
            .Single(path => path.StartsWith(Id + "/", StringComparison.Ordinal));
        var current = Version.Parse(directory.Split('/')[1]);
        var bytes = File.ReadAllBytes(archive);
        var candidate = ReadArchiveVersion(bytes);
        if (candidate <= current) throw new InvalidOperationException("Fault probe requires a real newer plugin release.");
        var store = Store(storage);
        var pageFaultEntered = false;
        var validateCandidate = false;
        await using var runtime = new PluginRuntime(bundled, storage,
            validatePage: async (page, token) =>
            {
                await ValidateHostedPageAsync(page, token);
                if (validateCandidate && fault == "page")
                {
                    pageFaultEntered = true;
                    throw new InvalidOperationException("Synthetic candidate page validation failure.");
                }
            },
            hostVersion: Host,
            desktopUpdates: new Dictionary<string, DesktopPluginUpdateStore> { [Id] = store });
        Console.WriteLine($"Hot-swap fault {fault}: starting old host");
        await runtime.StartAsync();
        AssertBusinessPluginsStarted(runtime);
        var active = runtime.Statuses.Single(status => status.Id == Id);
        foreach (var page in runtime.Pages.Where(page => page.PluginId == Id))
            await ValidateHostedPageAsync(page, default);

        using var http = new HttpClient(new FakeGitHub(candidate, bytes));
        await StageAsync(new DesktopPluginReleaseService(http, Host), current, store);
        var pending = store.PendingForHotSwap() ?? throw new Exception("Fault candidate not staged.");
        var entry = PackageVerifier.Resolve(store.PackageRoot, Path.Combine(pending.Directory, store.Channel.EntryAssembly));
        var baselineEntry = PackageVerifier.Resolve(bundled, Path.Combine(directory, store.Channel.EntryAssembly));
        if (System.Reflection.AssemblyName.GetAssemblyName(entry).Version ==
            System.Reflection.AssemblyName.GetAssemblyName(baselineEntry).Version)
            throw new Exception("Fault fixture must be built with a distinct CLR assembly version.");

        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEntered = false;
        runtime.StopOldForHotSwapAsync = (_, _) =>
        {
            stopEntered = true;
            return fault switch
            {
                "throw" => Task.FromException(new InvalidOperationException("Synthetic old plugin StopAsync failure.")),
                "timeout" => neverCompletes.Task,
                _ => throw new InvalidOperationException("Old session must not stop when candidate validation fails.")
            };
        };
        validateCandidate = true;
        Console.WriteLine($"Hot-swap fault {fault}: invoking real release candidate {candidate}");
        var started = Stopwatch.StartNew();
        var result = await runtime.TryHotSwapAsync(Id, () => true);
        neverCompletes.TrySetResult();

        var pageFailure = fault == "page";
        if (pageFailure ? !pageFaultEntered || stopEntered : !stopEntered || pageFaultEntered)
            throw new Exception($"Fault probe did not reach requested {fault} checkpoint: {result.State} {result.Message}", result.Failure);
        if (result.State != (pageFailure ? PluginHotSwapState.Failed : PluginHotSwapState.RequiresRestart) ||
            active.State != (pageFailure ? PluginState.Started : PluginState.Failed) ||
            active.Version != current.ToString(3) || store.RestartRequired == pageFailure ||
            store.PendingVersion is not null || ReadPluginJournal(storage)?.Stage != InstallationStage.RolledBack ||
            runtime.Pages.Any(page => page.PluginId == Id) != pageFailure ||
            runtime.Statuses.Single(status => status.Id == DesktopPluginChannel.NationalTeam.Id).State != PluginState.Started)
            throw new Exception($"Hot-swap {fault} did not fail closed: {result.State} {result.Message}", result.Failure);
        if (started.Elapsed > TimeSpan.FromSeconds(35))
            throw new TimeoutException("Plugin fault exceeded the bounded recovery budget.");
        await runtime.DisposeAsync();
        await CheckStartupAsync(bundled, storage, Store(storage), current);
        Console.WriteLine($"PASS real release injected {fault}: rollback, correct route state, peer unaffected, old version recovers on a fresh host.");
    }

    private static void AssertBusinessPluginsStarted(PluginRuntime runtime)
    {
        var expected = new[] { DesktopPluginChannel.Xueqiu.Id, DesktopPluginChannel.NationalTeam.Id };
        Console.WriteLine("Host startup: " + string.Join(" | ", runtime.Statuses.Select(status =>
            $"{status.Id} {status.Version} {status.State} {status.Error}")));
        foreach (var id in expected)
        {
            var status = runtime.Statuses.SingleOrDefault(status => status.Id == id);
            if (status?.State != PluginState.Started)
                throw new Exception($"Business plugin {id} failed startup: {status?.State} {status?.Error}", status?.Failure);
        }
    }

    internal static async Task RunHotSwapSequenceAsync(
        string bundled, string storage,
        string xueqiuFirstArchive, string xueqiuSecondArchive,
        string nationalFirstArchive, string nationalSecondArchive)
    {
        using var trusted = JsonDocument.Parse(File.ReadAllText(Path.Combine(bundled, "trusted-plugins.json")));
        var directories = trusted.RootElement.EnumerateArray().ToDictionary(
            entry => entry.GetProperty("Directory").GetString()!.Split('/')[0],
            entry => entry.GetProperty("Directory").GetString()!,
            StringComparer.Ordinal);
        var channels = new[] { DesktopPluginChannel.Xueqiu, DesktopPluginChannel.NationalTeam };
        var stores = channels.ToDictionary(channel => channel.Id, channel => Store(storage, channel), StringComparer.Ordinal);
        await using var runtime = new PluginRuntime(bundled, storage,
            validatePage: ValidateHostedPageAsync,
            hostVersion: Host,
            desktopUpdates: stores);
        await runtime.StartAsync();
        AssertBusinessPluginsStarted(runtime);

        var visitedViews = new List<(string PluginId, string Version, WeakReference View)>();
        const int visitsPerGeneration = 15;
        ReportResources("baseline");
        foreach (var channel in channels)
        {
            var packageDirectory = PackageVerifier.Resolve(bundled, directories[channel.Id]);
            var current = Version.Parse(directories[channel.Id].Split('/')[1]);
            var store = stores[channel.Id];
            var expectedRoutes = runtime.Pages.Where(page => page.PluginId == channel.Id)
                .Select(page => page.Route).Order(StringComparer.Ordinal).ToArray();
            if (expectedRoutes.Length == 0 || expectedRoutes.Distinct(StringComparer.Ordinal).Count() != expectedRoutes.Length)
                throw new Exception($"Initial WPF page set for {channel.Id} is empty or contains duplicate routes.");
            var archives = channel.Id == DesktopPluginChannel.Xueqiu.Id
                ? new[] { xueqiuFirstArchive, xueqiuSecondArchive }
                : new[] { nationalFirstArchive, nationalSecondArchive };
            var activeEntry = Path.Combine(packageDirectory, channel.EntryAssembly);
            var activeHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(activeEntry)));
            var activeIdentity = System.Reflection.AssemblyName.GetAssemblyName(activeEntry);

            for (var generation = 0; generation < archives.Length; generation++)
            {
                var archive = archives[generation];
                var bytes = File.ReadAllBytes(archive);
                var candidateVersion = ReadArchiveVersion(bytes);
                if (candidateVersion <= current)
                    throw new Exception($"Candidate {channel.Id} {candidateVersion} is not newer than {current}.");
                using var http = new HttpClient(new FakeGitHub(candidateVersion, bytes, channel));
                var service = new DesktopPluginReleaseService(http, Host);
                await StageAsync(service, current, store);
                var pending = store.PendingForHotSwap() ?? throw new Exception($"Missing staged hot-swap candidate for {channel.Id}.");
                var manifest = store.VerifyPendingForHotSwap(pending);
                if (manifest.Version != candidateVersion.ToString(3) ||
                    manifest.HotSwapMode != "side-by-side-v1" || manifest.EntryAssembly != channel.EntryAssembly)
                    throw new Exception($"Candidate {channel.Id} is not configured for stable-name side-by-side loading.");

                var candidateEntry = PackageVerifier.Resolve(store.PackageRoot, Path.Combine(pending.Directory, channel.EntryAssembly));
                var candidateBytes = File.ReadAllBytes(candidateEntry);
                var candidateHash = Convert.ToHexString(SHA256.HashData(candidateBytes));
                var candidateIdentity = System.Reflection.AssemblyName.GetAssemblyName(candidateEntry);
                if (candidateHash == activeHash || candidateIdentity.Name != activeIdentity.Name ||
                    candidateIdentity.Version == activeIdentity.Version)
                    throw new Exception($"Candidate {channel.Id} must be a byte-distinct, separately versioned assembly with the same stable simple name.");

                var oldPages = runtime.Pages.Where(page => page.PluginId == channel.Id).ToArray();
                var deferred = await runtime.TryHotSwapAsync(channel.Id, () => false);
                if (deferred.State != PluginHotSwapState.Deferred || store.PendingVersion != candidateVersion.ToString(3) ||
                    ReadPluginJournal(storage, channel)?.Stage != InstallationStage.Staged ||
                    !runtime.Pages.Where(page => page.PluginId == channel.Id).SequenceEqual(oldPages))
                    throw new Exception($"Busy navigation did not safely defer {channel.Id} without consuming the candidate.");
                var result = await runtime.TryHotSwapAsync(channel.Id, () => true);
                if (result.State != PluginHotSwapState.Activated)
                    throw new Exception($"Hot-swap {channel.Id} generation {generation + 1} failed: {result.State} {result.Message}", result.Failure);
                var active = runtime.Statuses.Single(status => status.Id == channel.Id);
                if (active.State != PluginState.Started || active.Version != candidateVersion.ToString(3) ||
                    ReadPluginJournal(storage, channel)?.Stage != InstallationStage.Committed)
                    throw new Exception($"Hot-swap {channel.Id} generation {generation + 1} did not commit the active version.");
                var peerId = channels.Single(peer => peer.Id != channel.Id).Id;
                var other = runtime.Statuses.Single(status => status.Id == peerId);
                if (other.State != PluginState.Started)
                    throw new Exception($"Updating {channel.Id} affected the other business plugin.");
                var actualRoutes = runtime.Pages.Where(page => page.PluginId == channel.Id)
                    .Select(page => page.Route).Order(StringComparer.Ordinal).ToArray();
                if (!actualRoutes.SequenceEqual(expectedRoutes, StringComparer.Ordinal) ||
                    actualRoutes.Distinct(StringComparer.Ordinal).Count() != actualRoutes.Length)
                    throw new Exception($"Hot-swap {channel.Id} left stale, missing or duplicate WPF navigation pages.");
                var newPages = runtime.Pages.Where(page => page.PluginId == channel.Id).ToArray();
                if (newPages.Any(page => oldPages.Any(previous => ReferenceEquals(previous, page) ||
                    ReferenceEquals(previous.Contribution, page.Contribution))))
                    throw new Exception($"Hot-swap {channel.Id} retained an old page contribution.");
                foreach (var page in newPages)
                    for (var visit = 0; visit < visitsPerGeneration; visit++)
                        visitedViews.Add((channel.Id, candidateVersion.ToString(3), await VisitHostedPageAsync(page, candidateIdentity)));
                // Give cancellation and dispatcher continuations time to settle between generations.
                await Task.Delay(TimeSpan.FromSeconds(2));
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                ReportResources($"{channel.Id} {candidateVersion}");
                current = candidateVersion;
                activeHash = candidateHash;
                activeIdentity = candidateIdentity;
            }
            Console.WriteLine($"PASS {channel.Id}: two separately compiled CLR generations activated with real WPF page validation and repeated Loaded/Unloaded; peer plugin remained running.");
        }
        await runtime.DisposeAsync();
        if (runtime.Pages.Count != 0 || channels.Any(channel =>
            runtime.Statuses.Single(status => status.Id == channel.Id).State != PluginState.Stopped))
            throw new Exception("Plugin host disposal failed to remove routes and stop both real business sessions.");
        await Task.Delay(TimeSpan.FromSeconds(3));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        ReportResources("after host disposal");
        Console.WriteLine($"PASS bounded stability: {visitedViews.Count} real page visits, deferred busy updates, and final host disposal.");

        void ReportResources(string checkpoint)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"DIAGNOSTIC {checkpoint}: views {visitedViews.Count(item => item.View.IsAlive)}/{visitedViews.Count}; managed bytes {GC.GetTotalMemory(false)}, private bytes {process.PrivateMemorySize64}, handles {process.HandleCount}.");
            foreach (var group in visitedViews.GroupBy(item => (item.PluginId, item.Version)))
                Console.WriteLine($"DIAGNOSTIC {group.Key.PluginId} {group.Key.Version}: reachable views {group.Count(item => item.View.IsAlive)}/{group.Count()}.");
            // Diagnostic only. Non-collectible WPF assembly generations and temporary references
            // are not evidence of a leak, and no fixed machine-dependent memory threshold is asserted.
        }
    }

    private static async Task<WeakReference> VisitHostedPageAsync(HostedPage page, System.Reflection.AssemblyName expectedIdentity)
    {
        var view = page.Contribution.CreateView();
        var actualAssembly = view.GetType().Assembly;
        if (actualAssembly.GetName().FullName != expectedIdentity.FullName ||
            System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(actualAssembly) == System.Runtime.Loader.AssemblyLoadContext.Default)
            throw new InvalidOperationException($"WPF page {page.Route} uses {actualAssembly.FullName} rather than isolated candidate {expectedIdentity.FullName}.");
        var loaded = 0;
        var unloaded = 0;
        view.Loaded += OnLoaded;
        view.Unloaded += OnUnloaded;
        var window = new Window
        {
            Width = 1200, Height = 800, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000,
            Content = view
        };
        try
        {
            window.Show();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (!view.IsLoaded || loaded != 1)
                throw new InvalidOperationException("Plugin view did not receive Loaded from a real WPF window: " + page.Route);
            window.Content = null;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (view.IsLoaded || unloaded != 1)
                throw new InvalidOperationException("Plugin view did not receive Unloaded after navigation away: " + page.Route);
            return new WeakReference(view);
        }
        finally
        {
            window.Content = null;
            window.Close();
            view.Loaded -= OnLoaded;
            view.Unloaded -= OnUnloaded;
        }
        void OnLoaded(object sender, RoutedEventArgs args) => loaded++;
        void OnUnloaded(object sender, RoutedEventArgs args) => unloaded++;
    }

    private static Version ReadArchiveVersion(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = archive.GetEntry("plugin.json") ?? throw new InvalidDataException("Candidate package has no plugin.json.");
        using var input = entry.Open();
        using var manifest = JsonDocument.Parse(input);
        return Version.Parse(manifest.RootElement.GetProperty("version").GetString()!);
    }

    private static Task ValidateHostedPageAsync(HostedPage page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var view = page.Contribution.CreateView();
        view.Measure(new Size(1200, 800));
        view.Arrange(new Rect(0, 0, 1200, 800));
        view.UpdateLayout();
        if (view.ActualWidth <= 0 || view.ActualHeight <= 0)
            throw new InvalidOperationException("WPF candidate page did not produce a measurable view: " + page.Route);
        return Task.CompletedTask;
    }

    private static string CreateStaleLease(string root, string channel)
    {
        var path = Path.Combine(root, ".package-leases", channel, "lease-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var marker = Path.Combine(path, ".crs-lease");
        File.WriteAllText(marker, "CRS disposable package staging v1");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-8));
        File.WriteAllText(Path.Combine(path, "partial.zip"), "abandoned");
        return path;
    }

    private static DesktopPluginUpdateStore Store(string storage, DesktopPluginChannel? channel = null)
    {
        var store = new DesktopPluginUpdateStore(storage, Host, HostBuild, WorkerProtocol.Version,
            channel ?? DesktopPluginChannel.Xueqiu);
        // Test hosts do not run MainWindow's network bootstrap. Seed the same valid empty administrator feed
        // that a successful production bootstrap would persist, rather than weakening production fail-closed behavior.
        if (!store.HasRevocationSnapshot)
            store.UpdateRevocations(new DesktopPluginRevocationDocument(1, DateTimeOffset.UtcNow, []));
        return store;
    }

    private static InstallationJournalEntry? ReadPluginJournal(string storage, DesktopPluginChannel? channel = null)
    {
        var root = PackageVerifier.Resolve(storage, $"desktop-updates/{Host.ToString(3)}/{HostBuild:N}");
        return Task.Run(() => new JsonInstallationJournal(root, $"plugin-{(channel ?? DesktopPluginChannel.Xueqiu).Id}.json")
            .ReadAsync(default)).GetAwaiter().GetResult();
    }

    // 使用发行目录的空索引，同时验证两个独立通道的首次激活和下次启动。
    internal static async Task VerifyPairAsync(string storage, string root, string xZip, Version x, string nZip, Version n)
    {
        var packages = new[] { (DesktopPluginChannel.Xueqiu, xZip, x), (DesktopPluginChannel.NationalTeam, nZip, n) };
        var checks = 0;
        await using (var empty = new PluginRuntime(root, storage, hostVersion: Host)
            { BeforeFirstPluginLoadAsync = _ => { checks++; return Task.CompletedTask; } })
        {
            await empty.StartAsync();
            if (checks != 0 || empty.Statuses.Count != 0) throw new Exception("空宿主触发了插件加载。");
        }
        for (var pass = 0; pass < 2; pass++)
        {
            var stores = new Dictionary<string, DesktopPluginUpdateStore>();
            foreach (var (channel, zip, version) in packages)
            {
                var store = Store(storage, channel);
                stores.Add(channel.Id, store);
                if (pass > 0) continue;
                if (store.HasLocalState) throw new Exception("空宿主出现未选择的插件。");
                using var http = new HttpClient(new FakeGitHub(version, File.ReadAllBytes(zip), channel) { PublicOnly = true });
                await StageAsync(new DesktopPluginReleaseService(http, Host), new Version(0, 0, 0), store);
            }
            await using var runtime = new PluginRuntime(root, storage, validatePage: (_, _) => Task.CompletedTask,
                hostVersion: Host, desktopUpdates: stores)
                { BeforeFirstPluginLoadAsync = _ => { checks++; return Task.CompletedTask; } };
            await runtime.StartAsync();
            if (checks != pass + 1) throw new Exception("撤销目录检查次数异常。");
            foreach (var (channel, _, version) in packages)
            {
                var status = runtime.Statuses.Single(p => p.Id == channel.Id);
                if (status.State != PluginState.Started || status.Version != version.ToString(3))
                    throw new Exception($"{channel.Id} 独立安装异常，{status.State} {status.Error}");
            }
        }
        Console.WriteLine("PASS 两个独立插件共同首装及再次加载。");
    }

    internal static async Task VerifyPublishedPackageAsync(string storage, string bundled, string archive, Version version)
    {
        var channel = DesktopPluginChannelRegistry.All.Single(candidate =>
            Path.GetFileName(archive).StartsWith($"CRS.{candidate.AssetName}.Desktop-", StringComparison.Ordinal));
        var store = Store(storage, channel);
        using var http = new HttpClient(new FakeGitHub(version, File.ReadAllBytes(archive), channel) { PublicOnly = true });
        await StageAsync(new DesktopPluginReleaseService(http, Host), new Version(0,0,0), store);
        foreach (var other in DesktopPluginChannelRegistry.All.Where(candidate => candidate.Id != channel.Id))
            if (Store(storage, other).PendingVersion is not null) throw new Exception("A plugin update leaked into another update channel.");
        await CheckStartupAsync(Path.Combine(storage,"no-bundled-plugins"), storage, store, version);
        await CheckStartupAsync(Path.Combine(storage,"no-bundled-plugins"), storage, Store(storage,channel), version);
        Console.WriteLine("PASS packaged plugin was verified and loaded twice against its WPF baseline without bundled plugins.");
    }

    private static async Task StageAsync(DesktopPluginReleaseService service, Version current, DesktopPluginUpdateStore store)
    {
        var release = await service.CheckAsync(current, store, default) ?? throw new Exception("Missing plugin update fixture.");
        await service.DownloadAndStageAsync(release, current, store, default);
    }

    private static async Task ExpectInvalidAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Expected the untrusted plugin update to be rejected.");
    }

    private static async Task CheckStartupAsync(string bundled, string storage, DesktopPluginUpdateStore store, Version expected,
        bool failPage = false)
    {
        await using var runtime = new PluginRuntime(bundled, storage, validatePage: (_, _) => failPage
            ? Task.FromException(new InvalidOperationException("Synthetic UI startup failure."))
            : Task.CompletedTask, hostVersion: Host, desktopUpdates: new Dictionary<string, DesktopPluginUpdateStore>
            { [store.Channel.Id] = store });
        await runtime.StartAsync();
        var status = runtime.Statuses.Single(plugin => plugin.Id == store.Channel.Id);
        if (status.Version != expected.ToString(3) || status.State != (failPage ? PluginState.Failed : PluginState.Started))
            throw new Exception($"Expected plugin {expected}, got {status.Version} ({status.State}, {status.Error}).");
    }

    private static byte[] MakeArchive(string source, Version version, bool badSharedHash = false, bool changedEntry = false, DesktopPluginChannel? channel = null, byte overlayByte = 0x5a)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(source, file).Replace('\\', '/');
                // 本地预装包也可能带宿主清单。下方会按测试宿主重新生成两份清单，避免重复 ZIP 条目。
                if (name is "plugin.json" or "desktop-host.json") continue;
                if (changedEntry && name == (channel ?? DesktopPluginChannel.Xueqiu).EntryAssembly)
                {
                    using var entry = zip.CreateEntry(name).Open();
                    using var sourceFile = File.OpenRead(file);
                    sourceFile.CopyTo(entry);
                    entry.WriteByte(overlayByte); // valid PE overlay changes bytes but not assembly identity
                }
                else zip.CreateEntryFromFile(file, name);
            }
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(source, "plugin.json")))!.AsObject();
            manifest["version"] = version.ToString(3);
            manifest["minHostVersion"] = Host.ToString(3);
            manifest["maxHostVersion"] = Host.ToString(3);
            manifest["workerProtocol"] = WorkerProtocol.Version;
            manifest["hotSwapMode"] = "side-by-side-v1";
            manifest["entryAssembly"] = (channel ?? DesktopPluginChannel.Xueqiu).EntryAssembly;
            using (var writer = new StreamWriter(zip.CreateEntry("plugin.json").Open()))
                writer.Write(manifest.ToJsonString());
            var hostFiles = SharedFiles.ToDictionary(name => name,
                name => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name)))));
            if (badSharedHash) hostFiles[SharedFiles[0]] = new string('0', 64);
            using var baseline = new StreamWriter(zip.CreateEntry("desktop-host.json").Open());
            baseline.Write(JsonSerializer.Serialize(hostFiles));
        }
        return output.ToArray();
    }

    private sealed class FakeGitHub(Version version, byte[] bytes, DesktopPluginChannel? channel = null) : HttpMessageHandler
    {
        private readonly DesktopPluginChannel releaseChannel = channel ?? DesktopPluginChannel.Xueqiu;
        internal Version Version { get; set; } = version;
        internal byte[] Bytes { get; set; } = bytes;
        internal bool Tamper { get; set; }
        internal bool PublicOnly { get; init; }
        internal bool DesktopRelease { get; init; }
        internal bool RateLimited { get; init; }
        internal bool FailTagQuery { get; init; }
        internal Version? NewerVersion { get; init; }
        internal byte[]? CandidateMetadata { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri?.AbsoluteUri;
            var tag = DesktopRelease ? $"desktop-v{Host}" : releaseChannel.TagPrefix + Version;
            if (url == GitHubPublicUpdates.RefsUrl)
                return Task.FromResult(!FailTagQuery && (PublicOnly || DesktopRelease) ? GitHubPublicUpdateChecks.Refs(tag) : new HttpResponseMessage(HttpStatusCode.NotFound));
            var name = $"CRS.{releaseChannel.AssetName}.Desktop-{Version}-wpf-{Host}-win-x64.zip";
            var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant();
            var metadata = CandidateMetadata ?? JsonSerializer.SerializeToUtf8Bytes(new { minimumWorkerVersion = "2.0.6", packageBytes = Bytes.Length });
            var metadataHash = Convert.ToHexString(SHA256.HashData(metadata));
            var newerName = $"CRS.{releaseChannel.AssetName}.Desktop-{NewerVersion}-wpf-{Host}-win-x64.zip";
            var newerMetadata = JsonSerializer.SerializeToUtf8Bytes(new { minimumWorkerVersion = "2.0.15", packageBytes = Bytes.Length });
            object Asset(string asset, byte[]? sidecar = null) => new { name = asset, state = "uploaded",
                size = sidecar?.Length ?? Bytes.Length, digest = sidecar is null ? digest : "sha256:" + Convert.ToHexString(SHA256.HashData(sidecar)) };
            HttpContent content;
            if (url == "https://raw.githubusercontent.com/sword0880/CRSTool/main/release/plugin-revocations.json")
                content = new StringContent("{\"schemaVersion\":1,\"updatedAt\":\"2026-12-25T00:00:00Z\",\"revocations\":[]}");
            else if ((PublicOnly || DesktopRelease) && url == $"{WorkerGitHubReleases.ReleasesPage}/download/{tag}/SHA256SUMS.txt")
                content = new StringContent($"{digest[7..]}  {name}\n"+(DesktopRelease?$"{metadataHash}  {name}.json\n":""));
            else if (RateLimited && request.RequestUri?.Host == "api.github.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            else if (!PublicOnly && request.RequestUri?.Host == "api.github.com")
                content = JsonContent.Create(new[]
                {
                    new { tag_name = tag, draft = false, prerelease = false, assets = DesktopRelease ? new[] { Asset(name), Asset(name+".json", metadata) } : new[] { Asset(name) } },
                    new { tag_name = releaseChannel.TagPrefix + NewerVersion, draft = NewerVersion is null, prerelease = false,
                        assets = new[] { Asset(newerName), Asset(newerName+".json", newerMetadata) } },
                    new { tag_name = "plugin-xueqiu-watch-v99.0.0", draft = false, prerelease = true, assets = new[] { Asset(name) } },
                    new { tag_name = "plugin-xueqiu-watch-v98.0.0", draft = DesktopRelease, prerelease = false, assets = new[] { Asset("CRS.XueqiuWatch.Desktop-98.0.0-wpf-99.0.0-win-x64.zip") } },
                    new { tag_name = "worker-v99.0.0", draft = false, prerelease = false, assets = new[] { Asset(name) } }
                });
            else if (NewerVersion is not null && url == $"{WorkerGitHubReleases.ReleasesPage}/download/{releaseChannel.TagPrefix}{NewerVersion}/{newerName}.json")
                content = new ByteArrayContent(newerMetadata);
            else if (url == $"{WorkerGitHubReleases.ReleasesPage}/download/{tag}/{name}.json")
                content = new ByteArrayContent(metadata);
            else if (url == $"{WorkerGitHubReleases.ReleasesPage}/download/{tag}/{name}")
            {
                var body = Bytes.ToArray();
                if (Tamper) body[0] ^= 0xff;
                content = new ByteArrayContent(body);
            }
            else throw new Exception("Unexpected plugin download endpoint.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }
}
