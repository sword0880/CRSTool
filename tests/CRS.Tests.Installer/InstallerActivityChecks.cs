using System.Text.Json;
using CRS.Installer.Core.Abstractions;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;

/// <summary>Installer heartbeat, stage budgets and stall classification. Monitoring never ends a process.</summary>
internal static class InstallerActivityChecks
{
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public static async Task<int> RunAsync(string root)
    {
        var passed = 0;
        var t0 = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        var alive = (true, (DateTimeOffset?)t0);
        InstallerActivity Activity(string stage, TimeSpan stageAge, TimeSpan progressAge, TimeSpan heartbeatAge,
            TimeSpan? totalAge = null, int? budget = null) => new(1, 4242, t0, "upgrade", stage,
            t0 - (totalAge ?? stageAge), t0 - stageAge, t0 - progressAge, t0 - heartbeatAge, budget);
        string State(InstallerActivity activity, (bool, DateTimeOffset?)? process = null) =>
            InstallerActivityMonitor.Evaluate(activity, t0, process ?? alive).State;
        static TimeSpan s(int seconds) => TimeSpan.FromSeconds(seconds);

        Check(State(Activity("Verifying", s(30), s(30), s(3))) == "Running", "Active verification misclassified.");
        Check(State(Activity("Verifying", s(400), s(400), s(3))) == "NoProgress", "Five silent minutes not detected.");
        Check(State(Activity("Staging", s(900), s(10), s(3))) == "Running", "File progress must keep a long copy running.");
        Check(State(Activity("WaitingForInstallationLock", s(100), s(100), s(3))) == "Running" &&
            State(Activity("WaitingForInstallationLock", s(106), s(106), s(3))) == "StageTimeout",
            "Lock wait must use its 90-second limit plus grace.");
        Check(State(Activity("CheckingHealth", s(600), s(600), s(3), budget: 1300)) == "Running" &&
            State(Activity("CheckingHealth", s(1320), s(1320), s(3), budget: 1300)) == "StageTimeout",
            "A declared startup and migration budget must replace the generic no-progress limit.");
        Check(State(Activity("Verifying", s(10), s(10), s(31))) == "Unresponsive", "Missing heartbeat not detected.");
        Check(State(Activity("Verifying", s(10), s(10), s(3), totalAge: TimeSpan.FromMinutes(46))) == "OverallTimeout",
            "Overall limit not applied.");
        passed++;

        Check(State(Activity("Verifying", s(10), s(10), s(3)), (false, null)) == "Exited" &&
            State(Activity("Verifying", s(10), s(10), s(3)), (true, t0.AddMinutes(3))) == "Exited",
            "A dead or reused process ID must be reported as exited.");
        Check(State(Activity("Verifying", s(10), s(10), s(3)), (true, null)) == "Unverified",
            "An unqueryable process must not be assumed healthy or dead.");
        passed++;

        var activation = InstallerActivityMonitor.Evaluate(Activity("Activating", s(400), s(400), s(60)), t0, alive);
        var copy = InstallerActivityMonitor.Evaluate(Activity("Staging", s(900), s(400), s(3)), t0, alive);
        var verify = InstallerActivityMonitor.Evaluate(Activity("Verifying", s(400), s(400), s(3)), t0, alive);
        var exited = InstallerActivityMonitor.Evaluate(Activity("Activating", s(400), s(400), s(60)), t0, (false, null));
        Check(activation is { State: "Unresponsive", TerminationUnsafe: true } && activation.Advice.Contains("禁止结束进程") &&
            copy is { State: "NoProgress", TerminationUnsafe: true } && !verify.TerminationUnsafe && !exited.TerminationUnsafe,
            "Directory switch and copy stages must forbid termination; verification and exited processes must not.");
        passed++;

        // Recorder lifecycle: atomic heartbeat, stage reset, file progress, budget, prune and cleanup.
        var directory = Path.Combine(root, "activity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "7.json"), JsonSerializer.Serialize(new InstallerActivity(1, 7, t0.AddDays(-9),
            "deploy", "Staging", t0.AddDays(-9), t0.AddDays(-9), t0.AddDays(-9), t0.AddDays(-9))));
        File.WriteAllText(Path.Combine(directory, "8.json"), "{ not json");
        var clock = new ManualClock(t0);
        using (var progress = InstallationProgress.Silent())
        {
            var recorder = InstallerActivityRecorder.TryStart(directory, "deploy", clock, Timeout.InfiniteTimeSpan, 4242, t0)
                ?? throw new Exception("Recorder did not start.");
            progress.Track(recorder);
            Check(!File.Exists(Path.Combine(directory, "7.json")), "An exited week-old heartbeat was not pruned.");
            clock.Now = t0.AddSeconds(20);
            progress.Report(InstallationProgressStage.Staging);
            clock.Now = t0.AddSeconds(50);
            progress.ReportFiles(10, 100);
            var record = Load(directory, 4242);
            Check(record is { Stage: "Staging", Command: "deploy" } && record.StageStartedUtc == t0.AddSeconds(20) &&
                record.LastProgressUtc == t0.AddSeconds(50) && record.StartedUtc == t0, "Stage and progress times are wrong.");
            progress.Report(InstallationProgressStage.CheckingHealth);
            progress.Limit(TimeSpan.FromSeconds(780));
            Check(Load(directory, 4242) is { Stage: "CheckingHealth", StageBudgetSeconds: 780 }, "Stage budget not persisted.");
            progress.Report(InstallationProgressStage.Finalizing);
            Check(Load(directory, 4242) is { StageBudgetSeconds: null }, "Budget leaked into the next stage.");
            var readings = InstallerActivityMonitor.Read(directory, t0.AddSeconds(55), _ => (true, t0));
            Check(readings is [{ State: "Running", Activity.ProcessId: 4242 }], "Monitor must skip invalid files and read the live record.");
            Check(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "Atomic write left a temporary file.");
        }
        Check(!File.Exists(Path.Combine(directory, "4242.json")), "A finished installer left its heartbeat.");
        Check(InstallerActivityRecorder.TryStart(directory, "Deploy;rm", clock, Timeout.InfiniteTimeSpan, 1, t0) is null,
            "An unsafe command label was accepted.");
        passed++;

        passed += await CoordinatorBudgetAsync(root);
        Console.WriteLine($"PASS {passed} installer heartbeat, stage budget, stall classification and termination-safety checks.");
        return passed;
    }

    // The real coordinator must declare startup plus migration time before waiting on Worker health.
    private static async Task<int> CoordinatorBudgetAsync(string root)
    {
        var dir = Path.Combine(root, "activity-upgrade-" + Guid.NewGuid().ToString("N"));
        var program = Path.Combine(dir, "Background");
        var candidate = Path.Combine(dir, "candidate");
        var data = Directory.CreateDirectory(Path.Combine(dir, "data")).FullName;
        File.WriteAllText(Path.Combine(data, "scheduler-config.db"), "db");
        File.WriteAllText(Path.Combine(data, "service-key.dpapi"), "key");
        Package(program, "2.0.4", "old");
        var digest = Package(candidate, "2.0.5", "new");
        var heartbeats = Path.Combine(dir, "activity");
        var store = new WorkerUpgradeJournalStore(data);
        InstallerActivity? observed = null;
        var platform = new UpgradeExecutionChecks.FakePlatform(store) { OnStart = () => observed = Load(heartbeats, 9001) };
        using var progress = InstallationProgress.Silent();
        progress.Track(InstallerActivityRecorder.TryStart(heartbeats, "upgrade", null, Timeout.InfiniteTimeSpan, 9001,
            DateTimeOffset.UtcNow));
        var result = await new UpgradeCoordinator(platform, new WorkerPackageVerifier(), progress: progress)
            .UpgradeAsync(candidate, digest, program, data, TimeSpan.FromMinutes(5));
        Check(result.Stage == "Committed" && observed is { Stage: "CheckingHealth", StageBudgetSeconds: 360 },
            "Startup wait did not declare its 300 s + 60 s budget.");
        return 1;
    }

    private static InstallerActivity? Load(string directory, int pid)
    {
        var path = Path.Combine(directory, pid + ".json");
        return File.Exists(path) ? JsonSerializer.Deserialize<InstallerActivity>(File.ReadAllText(path)) : null;
    }

    private static string Package(string root, string version, string content)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "CRS.Worker.Service.exe"), content);
        File.WriteAllText(Path.Combine(root, "trusted-background-plugins.json"), "[]");
        var files = UpgradeFiles.Inventory(root, false);
        File.WriteAllText(Path.Combine(root, "release.json"), JsonSerializer.Serialize(new
        {
            format = 1, product = "CRS.Worker.Service", version, development = false, maintenanceFormat = 1,
            programLayoutProtocol = 1, upgradeFromVersions = new[] { "2.0.4" }, files
        }));
        return UpgradeFiles.Hash(Path.Combine(root, "release.json"));
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
