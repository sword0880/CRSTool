using System.Diagnostics;
using System.Globalization;

namespace CRS.Installer.Core.Diagnostics;

public enum InstallationProgressStage
{
    Checking, Verifying, StoppingService, BackingUp, Staging, Activating,
    Registering, StartingService, CheckingHealth, Finalizing, Recovering, Completed, Failed,
    WaitingForInstallationLock, CleaningOldVersions, VerifyingPayload, PausingCleanup, WaitingForDirectoryActivation, RepairingInstallation, DownloadingRepairBaseline
}

/// <summary>Optional advisory progress channel; transaction journals remain authoritative.</summary>
public sealed class InstallationProgress(Action<string> write) : IDisposable
{
    public const string Switch = "--progress-v1";
    public const string Prefix = "CRS_PROGRESS_V1|";
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly object gate = new();
    private Timer? heartbeat;
    private InstallationProgressStage? current;
    private InstallerActivityRecorder? activity;
    private bool disposed;

    /// <summary>Records stages for external monitoring without writing progress lines.</summary>
    public static InstallationProgress Silent() => new(_ => { });

    /// <summary>Mirrors stages into an activity heartbeat. The progress object owns and disposes it.</summary>
    public void Track(InstallerActivityRecorder? recorder)
    {
        lock (gate)
        {
            activity?.Dispose();
            activity = recorder;
        }
    }

    /// <summary>Declares the bounded wait of the current stage, such as a startup and migration budget.</summary>
    public void Limit(TimeSpan budget)
    {
        lock (gate)
        {
            if (!disposed) activity?.Limit(budget);
        }
    }

    public static InstallationProgress? Extract(ref string[] args)
    {
        if (args.Length == 0 || args[^1] != Switch) return null;
        args = args[..^1];
        var progress = new InstallationProgress(Console.WriteLine);
        progress.heartbeat = new Timer(_ => progress.Repeat(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        return progress;
    }

    public void Report(InstallationProgressStage stage)
    {
        // Emit only fixed stage tokens and elapsed seconds, never secrets or raw exception text.
        if (!Enum.IsDefined(stage)) return;
        lock (gate)
        {
            if (disposed || current is InstallationProgressStage.Completed or InstallationProgressStage.Failed) return;
            current = stage;
            activity?.Stage(stage);
            Write(stage);
        }
    }

    public void ReportVersions(string? previous, string candidate)
    {
        static string? Normalize(string? version) => Version.TryParse(version, out var parsed) &&
            parsed.Build >= 0 && parsed.Revision < 0 ? parsed.ToString(3) : null;
        var target = Normalize(candidate);
        if (target is null) return;
        var source = Normalize(previous) ?? (previous == string.Empty ? "none" : "unknown");
        lock (gate)
        {
            if (disposed || current is InstallationProgressStage.Completed or InstallationProgressStage.Failed) return;
            TryWrite(Prefix + "Versions|" + source + "|" + target);
        }
    }

    public void ReportFiles(int completed, int total)
    {
        if (total <= 0 || completed < 0 || completed > total) return;
        lock (gate)
        {
            if (disposed || current is not (InstallationProgressStage.Staging or InstallationProgressStage.BackingUp)) return;
            activity?.Progress();
            TryWrite(Prefix + "Files|" + completed.ToString(CultureInfo.InvariantCulture) + "|" +
                total.ToString(CultureInfo.InvariantCulture));
        }
    }

    private void Repeat()
    {
        lock (gate)
        {
            if (!disposed && current is { } stage && stage is not (InstallationProgressStage.Completed or InstallationProgressStage.Failed))
                Write(stage);
        }
    }

    private void Write(InstallationProgressStage stage) =>
        TryWrite(Prefix + stage + "|" + ((long)elapsed.Elapsed.TotalSeconds).ToString(CultureInfo.InvariantCulture));

    private void TryWrite(string line)
    {
        try { write(line); }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        { /* A broken progress consumer must not interrupt a deployment transaction. */ }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            heartbeat?.Dispose();
            activity?.Dispose();
        }
    }
}
