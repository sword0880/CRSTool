using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Diagnostics;

/// <summary>Advisory heartbeat of one installer process. Transaction journals remain authoritative.</summary>
public sealed record InstallerActivity(int Format, int ProcessId, DateTimeOffset ProcessStartedUtc, string Command,
    string Stage, DateTimeOffset StartedUtc, DateTimeOffset StageStartedUtc, DateTimeOffset LastProgressUtc,
    DateTimeOffset HeartbeatUtc, int? StageBudgetSeconds = null);

public sealed record InstallerActivityAssessment(InstallerActivity Activity, string State, long StageSeconds,
    long SilentSeconds, bool TerminationUnsafe, string Advice);

/// <summary>Writes a heartbeat every five seconds. Failures never affect the installation.</summary>
public sealed class InstallerActivityRecorder : IDisposable
{
    private readonly object gate = new();
    private readonly string path;
    private readonly TimeProvider time;
    private readonly ITimer heartbeat;
    private InstallerActivity activity;
    private bool disposed;

    private InstallerActivityRecorder(string path, InstallerActivity activity, TimeProvider time, TimeSpan interval)
    {
        this.path = path;
        this.activity = activity;
        this.time = time;
        Write();
        heartbeat = time.CreateTimer(_ => Beat(), null, interval, interval);
    }

    public static InstallerActivityRecorder? TryStart(string directory, string command, TimeProvider? time = null,
        TimeSpan? interval = null, int? processId = null, DateTimeOffset? processStartedUtc = null)
    {
        try
        {
            if (!InstallerActivityMonitor.ValidCommand(command)) return null;
            var clock = time ?? TimeProvider.System;
            var now = clock.GetUtcNow();
            using var self = Process.GetCurrentProcess();
            var pid = processId ?? self.Id;
            var started = processStartedUtc ?? new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero);
            UpgradeFiles.RejectLinks(directory);
            Directory.CreateDirectory(directory);
            InstallerActivityMonitor.PruneExited(directory, now, InstallerActivityMonitor.ProbeProcess);
            var file = UpgradeFiles.Child(directory, pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json");
            return new InstallerActivityRecorder(file, new(1, pid, started, command, nameof(InstallationProgressStage.Checking),
                now, now, now, now), clock, interval ?? TimeSpan.FromSeconds(5));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            Trace.TraceWarning("Installer activity heartbeat unavailable: {0}", error.GetType().Name);
            return null;
        }
    }

    internal void Stage(InstallationProgressStage stage)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            activity = activity.Stage == stage.ToString()
                ? activity with { LastProgressUtc = now, HeartbeatUtc = now }
                : activity with { Stage = stage.ToString(), StageStartedUtc = now, LastProgressUtc = now, HeartbeatUtc = now, StageBudgetSeconds = null };
            Write();
        }
    }

    internal void Progress()
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            activity = activity with { LastProgressUtc = now, HeartbeatUtc = now };
            Write();
        }
    }

    internal void Limit(TimeSpan budget)
    {
        lock (gate)
        {
            activity = activity with { StageBudgetSeconds = (int)Math.Clamp(Math.Ceiling(budget.TotalSeconds), 1, 24 * 3600) };
            Write();
        }
    }

    private void Beat()
    {
        lock (gate)
        {
            activity = activity with { HeartbeatUtc = time.GetUtcNow() };
            Write();
        }
    }

    private void Write()
    {
        if (disposed) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            UpgradeFiles.RejectLinks(path);
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, activity);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            try { File.Delete(temporary); } catch (Exception) { }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            heartbeat.Dispose();
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Classifies heartbeats. It never ends or signals an installer process.</summary>
public static class InstallerActivityMonitor
{
    public static readonly TimeSpan HeartbeatLimit = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan NoProgressLimit = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan OverallLimit = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ExitedRetention = TimeSpan.FromDays(7);
    private static readonly Regex Name = new(@"^[1-9][0-9]{0,9}\.json$", RegexOptions.CultureInvariant);

    // Directory switches, snapshots, staging, migrations and commits must finish or be recovered from the journal.
    private static readonly HashSet<string> Protected = new(StringComparer.Ordinal)
    {
        nameof(InstallationProgressStage.BackingUp), nameof(InstallationProgressStage.Staging),
        nameof(InstallationProgressStage.Activating), nameof(InstallationProgressStage.WaitingForDirectoryActivation),
        nameof(InstallationProgressStage.StartingService), nameof(InstallationProgressStage.CheckingHealth),
        nameof(InstallationProgressStage.Finalizing), nameof(InstallationProgressStage.Recovering),
        nameof(InstallationProgressStage.RepairingInstallation), nameof(InstallationProgressStage.Registering)
    };

    /// <summary>Upper limits already enforced by the installer for each waiting stage, in seconds.</summary>
    public static TimeSpan? Budget(string stage) => stage switch
    {
        nameof(InstallationProgressStage.WaitingForInstallationLock) => TimeSpan.FromSeconds(90),
        nameof(InstallationProgressStage.PausingCleanup) => TimeSpan.FromSeconds(60),
        nameof(InstallationProgressStage.StoppingService) => TimeSpan.FromSeconds(65),
        nameof(InstallationProgressStage.WaitingForDirectoryActivation) => TimeSpan.FromSeconds(12),
        nameof(InstallationProgressStage.DownloadingRepairBaseline) => TimeSpan.FromMinutes(4),
        nameof(InstallationProgressStage.StartingService) => TimeSpan.FromSeconds(45),
        nameof(InstallationProgressStage.Registering) => TimeSpan.FromSeconds(60),
        _ => null
    };

    public static bool ValidCommand(string? command) => command is { Length: > 0 and <= 32 } &&
        command.All(c => c is >= 'a' and <= 'z' or '-');

    /// <summary>Null when the process is gone; Start is null when it runs but cannot be identified.</summary>
    public static (bool Alive, DateTimeOffset? Start) ProbeProcess(int processId)
    {
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return (false, null); }
        catch (InvalidOperationException) { return (false, null); }
        using (process)
        {
            // A non-elevated reader may not query an elevated installer. Report it as running but unverified.
            try
            {
                if (process.HasExited) return (false, null);
                return (true, new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero));
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            { return (true, null); }
        }
    }

    public static IReadOnlyList<InstallerActivityAssessment> Read(string directory, DateTimeOffset now,
        Func<int, (bool Alive, DateTimeOffset? Start)>? probe = null)
    {
        var result = new List<InstallerActivityAssessment>();
        try
        {
            UpgradeFiles.RejectLinks(directory);
            if (!Directory.Exists(directory)) return result;
            foreach (var file in Directory.EnumerateFiles(directory, "*.json").Where(x => Name.IsMatch(Path.GetFileName(x))).Take(64))
                if (Load(file) is { } activity)
                    result.Add(Evaluate(activity, now, (probe ?? ProbeProcess)(activity.ProcessId)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        return result.OrderBy(x => x.Activity.StartedUtc).ToArray();
    }

    public static InstallerActivityAssessment Evaluate(InstallerActivity activity, DateTimeOffset now,
        (bool Alive, DateTimeOffset? Start) process)
    {
        var stage = Seconds(now - activity.StageStartedUtc);
        var silent = Seconds(now - activity.HeartbeatUtc);
        var unsafeStage = Protected.Contains(activity.Stage);
        var budget = activity.StageBudgetSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : Budget(activity.Stage);
        var sameProcess = process.Start is not { } start || (start - activity.ProcessStartedUtc).Duration() <= TimeSpan.FromSeconds(2);
        var state = !process.Alive || !sameProcess ? "Exited"
            : process.Start is null ? "Unverified"
            : now - activity.HeartbeatUtc > HeartbeatLimit ? "Unresponsive"
            : budget is { } limit && now - activity.StageStartedUtc > limit + Grace ? "StageTimeout"
            : budget is null && now - activity.LastProgressUtc > NoProgressLimit ? "NoProgress"
            : now - activity.StartedUtc > OverallLimit ? "OverallTimeout"
            : "Running";
        return new(activity, state, stage, silent, unsafeStage && state != "Exited", Advice(state, unsafeStage));
    }

    private static string Advice(string state, bool unsafeStage) => state switch
    {
        "Running" => "安装管理器正在执行。",
        "Exited" => "安装管理器已退出。运行 status 核对事务阶段，按诊断提供的动作恢复，不要重复启动安装。",
        "Unverified" => "无法确认该进程身份。请在管理员会话中运行 status 复核。",
        _ when unsafeStage => "安装管理器可能卡住，但当前阶段涉及目录切换、数据快照、迁移或提交，禁止结束进程。保留现场，核对 status 与安装日志后再按事务恢复。",
        "StageTimeout" => "等待已超过该阶段的上限。安装管理器应自行报错退出；若仍不退出，先核对事务与锁持有者，再决定是否处理。",
        _ => "长时间没有进度。先核对 status、安装日志和锁持有者，确认事务状态后再决定是否处理。"
    };

    internal static void PruneExited(string directory, DateTimeOffset now, Func<int, (bool Alive, DateTimeOffset? Start)> probe)
    {
        foreach (var file in Directory.EnumerateFiles(directory).Take(256))
        {
            try
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".tmp", StringComparison.Ordinal) && now - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(1))
                {
                    File.Delete(file);
                    continue;
                }
                if (!Name.IsMatch(name) || Load(file) is not { } activity) continue;
                if (now - activity.HeartbeatUtc > ExitedRetention && Evaluate(activity, now, probe(activity.ProcessId)).State == "Exited")
                    File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static InstallerActivity? Load(string file)
    {
        try
        {
            if (new FileInfo(file).Length is <= 0 or > 4096) return null;
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var activity = JsonSerializer.Deserialize<InstallerActivity>(input);
            return activity is { Format: 1, ProcessId: > 0 } && ValidCommand(activity.Command) &&
                Enum.TryParse<InstallationProgressStage>(activity.Stage, false, out _) &&
                Path.GetFileName(file) == activity.ProcessId + ".json" ? activity : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static long Seconds(TimeSpan value) => Math.Max(0, (long)value.TotalSeconds);
}
