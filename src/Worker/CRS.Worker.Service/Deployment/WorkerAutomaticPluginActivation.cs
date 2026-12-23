using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

/// <summary>Starts the already installed C# maintenance manager, never a downloaded executable.
/// The worker owns only admission and a read lease; the manager owns the upgrade transaction and service lifecycle.</summary>
internal sealed class WorkerAutomaticPluginActivation(string dataDirectory, string programDirectory,
    WorkerPluginUpdateMonitor monitor, Action<string, string, string> diagnostic) : IDisposable
{
    private Process? installer;
    private FileStream? archiveLease;
    private bool reservationHeld;
    private WorkerPluginActivationStatus? snapshot;
    internal WorkerPluginActivationStatus? Snapshot => Volatile.Read(ref snapshot);
    private string Cache => Path.Combine(dataDirectory, "maintenance", "plugin-downloads");
    private string AttemptPath => Path.Combine(Cache, "activation.json");
    private sealed record Attempt(string Baseline, string Plugin, string Version, string Digest, DateTimeOffset StartedUtc);

    internal async Task TickAsync(BackgroundRuntime runtime, CancellationToken token)
    {
        try
        {
            if (installer is not null)
            {
                if (!installer.HasExited) return;
                var code = installer.ExitCode;
                installer.Dispose(); installer = null;
                archiveLease?.Dispose(); archiveLease = null;
                Report(code == 0 ? "InstallerCompleted" : "InstallFailed", Snapshot?.PluginId, Snapshot?.Version);
                // Never reopen business admissions while a transaction is unresolved.
                if (!TerminalJournal()) { Report("NeedsRecovery", Snapshot?.PluginId, Snapshot?.Version); return; }
            }
            if (reservationHeld)
            {
                if (!TerminalJournal()) return;
                await runtime.ReleaseIdlePluginUpgradeAsync(token);
                reservationHeld = false;
                return;
            }
            if (!OperatingSystem.IsWindows() || !TerminalJournal()) return;
            var row = monitor.Snapshot?.Plugins.FirstOrDefault(x => x.State == "Downloaded");
            if (row is null) return;
            var baseline = WorkerUpgradeJournal.ReleaseHash(programDirectory);
            if (!ValidCandidate(row, baseline))
            {
                Report("BaselineChanged", row.PluginId, row.ReleasedVersion);
                return;
            }
            // A failed or interrupted attempt for this exact installed generation must not cause restart loops.
            if (BlockedByAttempt(baseline))
            {
                Report("AttemptAlreadyRecorded", row.PluginId, row.ReleasedVersion);
                return;
            }
            var manager = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "CRS", "WorkerInstaller", "CRS.Installer.Windows.exe");
            StorageSecurity.RejectLinks(manager);
            if (!File.Exists(manager)) { Report("InstallerUnavailable", row.PluginId, row.ReleasedVersion); return; }
            var archive = Path.Combine(Cache, row.PluginId + ".zip");
            StorageSecurity.RejectLinks(archive);
            // Deny writes/deletes until the independent manager has opened and verified this archive.
            var candidate = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
            try
            {
                if (candidate.Length != row.AssetBytes ||
                    !Convert.ToHexString(await SHA256.HashDataAsync(candidate, token)).Equals(row.AssetSha256, StringComparison.OrdinalIgnoreCase))
                { Report("ArchiveRejected", row.PluginId, row.ReleasedVersion); return; }
                if (!await runtime.TryReserveIdlePluginUpgradeAsync(token))
                { Report("WaitingForIdle", row.PluginId, row.ReleasedVersion); return; }
                reservationHeld = true;
                // Another administrator may have changed the release before we froze admission.
                if (!TerminalJournal() || !WorkerUpgradeJournal.ReleaseHash(programDirectory).Equals(baseline, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Worker upgrade baseline changed.");
                WriteAttempt(new(baseline, row.PluginId, row.ReleasedVersion!, row.AssetSha256!, DateTimeOffset.UtcNow));
                token.ThrowIfCancellationRequested();
                installer = Process.Start(CreateStartInfo(manager, archive, row))
                    ?? throw new InvalidOperationException("Unable to launch Worker installation manager.");
                archiveLease = candidate;
                candidate = null!; // the lease is now owned by the activation, not the current tick
                Report("Installing", row.PluginId, row.ReleasedVersion);
                // Never await installer completion here: the installer stops this service before restarting it.
            }
            finally { candidate?.Dispose(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            Report("InstallFailed", Snapshot?.PluginId, Snapshot?.Version);
            // Release only on a later tick after the journal is confirmed terminal; never kill the installer.
        }
    }

    private bool TerminalJournal()
    {
        StorageSecurity.RejectLinks(Path.Combine(dataDirectory, "maintenance", "cold-recovery.json"));
        if (Path.Exists(Path.Combine(dataDirectory, "maintenance", "cold-recovery.json"))) return false;
        var first = Path.Combine(dataDirectory, "maintenance", "installation.json");
        StorageSecurity.RejectLinks(first);
        if (File.Exists(first))
        {
            using var input = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length is <= 0 or > 32 * 1024) return false;
            using var json = JsonDocument.Parse(input);
            if (!json.RootElement.TryGetProperty("Stage", out var stage) || stage.ValueKind != JsonValueKind.String ||
                stage.GetString() is not ("Committed" or "RolledBack")) return false;
        }
        return new WorkerUpgradeJournal(dataDirectory).Read() is null or { Stage: "Committed" or "RolledBack" };
    }

    internal bool BlockedByAttempt(string baseline)
    {
        StorageSecurity.RejectLinks(AttemptPath);
        if (!File.Exists(AttemptPath)) return false;
        using var file = File.OpenRead(AttemptPath);
        if (file.Length > 4096) throw new InvalidDataException("Invalid activation receipt.");
        var attempt = JsonSerializer.Deserialize<Attempt>(file);
        if (attempt is null || !Hash(attempt.Baseline) || !Hash(attempt.Digest) ||
            attempt.Plugin is not ("crs.national-team" or "crs.xueqiu-watch") ||
            !Version.TryParse(attempt.Version, out _) || attempt.StartedUtc == default)
            throw new InvalidDataException("Invalid activation receipt.");
        return attempt.Baseline.Equals(baseline, StringComparison.OrdinalIgnoreCase);
    }

    private void WriteAttempt(Attempt attempt)
    {
        StorageSecurity.RejectLinks(AttemptPath);
        var partial = AttemptPath + ".partial";
        StorageSecurity.RejectLinks(partial);
        if (File.Exists(partial)) File.Delete(partial);
        try
        {
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(output, attempt); output.Flush(true); }
            File.Move(partial, AttemptPath, overwrite: true);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    private static bool Hash(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);
    internal static bool ValidCandidate(WorkerPluginUpdateStatus row, string baseline, string? workerVersion = null)
    {
        if (!Hash(baseline) || !Hash(row.AssetSha256) || row.AssetBytes is not (> 0 and <= WorkerPluginUpdateMonitor.MaxArchiveBytes) ||
            !Version.TryParse(row.ReleasedVersion, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != row.ReleasedVersion || !Version.TryParse(row.InstalledVersion, out var installed) ||
            version <= installed || row.State != "Downloaded") return false;
        var name = row.PluginId switch { "crs.national-team" => "NationalTeam", "crs.xueqiu-watch" => "XueqiuWatch", _ => null };
        workerVersion ??= typeof(BackgroundRuntime).Assembly.GetName().Version!.ToString(3);
        return name is not null && row.AssetName == $"CRS.{name}.Worker-{version}-worker-{workerVersion}-{baseline[..12].ToLowerInvariant()}-win-x64.zip";
    }

    internal static ProcessStartInfo CreateStartInfo(string manager, string archive, WorkerPluginUpdateStatus row)
    {
        if (row.PluginId is not ("crs.national-team" or "crs.xueqiu-watch") || !Hash(row.AssetSha256))
            throw new InvalidDataException("Invalid installer activation request.");
        var start = new ProcessStartInfo(manager) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        foreach (var argument in new[] { "plugin-archive", archive, "--archive-sha256", row.AssetSha256!, "--plugin", row.PluginId })
            start.ArgumentList.Add(argument);
        return start;
    }

    private void Report(string state, string? plugin, string? version)
    {
        var previous = Snapshot;
        if (previous?.State == state && previous.PluginId == plugin && previous.Version == version) return;
        Volatile.Write(ref snapshot, new(state, plugin, version, DateTimeOffset.UtcNow));
        try { diagnostic("PluginAutoActivation", plugin ?? "service", state); } catch (Exception) { }
    }

    // Disposing a Process handle does not terminate the independent maintenance manager.
    public void Dispose() { installer?.Dispose(); archiveLease?.Dispose(); }
}
