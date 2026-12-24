using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using CRS.Worker.Ipc;
using Request = CRS.Update.Contracts.PluginActivationRequest;

namespace CRS.Worker.Service;

/// <summary>Worker owns admission only. The separate SCM agent validates and stages before asking for idle.</summary>
internal sealed class WorkerAutomaticPluginActivation(string dataDirectory, string programDirectory,
    WorkerPluginUpdateMonitor monitor, Action<string, string, string> diagnostic)
{
    private bool reservationHeld;
    private WorkerPluginActivationStatus? snapshot;
    internal WorkerPluginActivationStatus? Snapshot => Volatile.Read(ref snapshot);
    private string Cache => Path.Combine(dataDirectory, "maintenance", "plugin-downloads");
    private sealed record Attempt(string Baseline, string Plugin, string Version, string Digest,
        DateTimeOffset StartedUtc, Guid RequestId = default, int Number = 1, DateTimeOffset? RetryUtc = null);
    private const int MaxAttempts = 3;
    private readonly Dictionary<string, DateTimeOffset> retryAfter = new();
    private DateTimeOffset nextProbe;

    internal async Task RunAsync(BackgroundRuntime runtime, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await TickAsync(runtime, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { Report("InstallFailed", Snapshot?.PluginId, Snapshot?.Version, ex); }
            await Task.Delay(TimeSpan.FromSeconds(30), token);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", Request.Pipe, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            await pipe.ConnectAsync(2500, token);
            PipeServerIdentity.Verify(pipe, Request.Service);
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    internal async Task TickAsync(BackgroundRuntime runtime, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (reservationHeld)
        {
            await ReleaseIfSafeAsync(runtime, token);
            if (reservationHeld) return;
        }
        if (!TerminalJournal()) return;
        var rows = monitor.Snapshot?.Plugins.Where(x => x.State == "Downloaded").ToArray() ?? [];
        if (rows.Length == 0)
        {
            if (DateTimeOffset.UtcNow < nextProbe) return;
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
            probe.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var connection = await ConnectAsync(probe.Token);
                await connection.WriteAsync(new byte[] { Request.Probe }, probe.Token);
                if (await Request.ReadSignalAsync(connection, probe.Token) != Request.Alive) throw new IOException();
                await connection.WriteAsync(new byte[] { Request.Alive }, probe.Token);
                Report("AgentReady", null, null);
                nextProbe = DateTimeOffset.UtcNow.AddMinutes(15);
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { Report("InstallerUnavailable", null, null, ex); }
            return;
        }

        var baseline = WorkerUpgradeJournal.ReleaseHash(programDirectory);
        var core = Update.Core.WorkerCoreFingerprint.Compute(programDirectory);
        foreach (var row in rows)
        {
            var selector = row.AssetName?.Contains("-core-", StringComparison.Ordinal) == true ? core : null;
            if (!ValidCandidate(row, baseline, coreHash: selector))
            {
                Report("BaselineChanged", row.PluginId, row.ReleasedVersion);
                continue;
            }
            var request = new Request(selector is null ? 1 : 2, Guid.NewGuid(), row.PluginId, row.ReleasedVersion!, baseline,
                row.AssetSha256!, row.AssetBytes!.Value, selector);
            var key = Receipt(request);
            if (retryAfter.GetValueOrDefault(key) > DateTimeOffset.UtcNow) continue;
            try
            {
                if (BlockedByAttempt(request))
                {
                    Report("AttemptAlreadyRecorded", row.PluginId, row.ReleasedVersion);
                    continue;
                }
                await ActivateAsync(runtime, request, token);
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                retryAfter[key] = DateTimeOffset.UtcNow.AddMinutes(5);
                Report(ex is InvalidDataException ? "ArchiveRejected" :
                    ex is TimeoutException or System.ComponentModel.Win32Exception or UnauthorizedAccessException
                        ? "InstallerUnavailable" : "InstallFailed", row.PluginId, row.ReleasedVersion, ex);
            }
            finally
            {
                if (reservationHeld && !token.IsCancellationRequested) await ReleaseIfSafeAsync(runtime, token);
            }
            if (reservationHeld) return;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task ActivateAsync(BackgroundRuntime runtime, Request request, CancellationToken token)
    {
        var archive = Path.Combine(Cache, request.Plugin + ".zip");
        StorageSecurity.RejectLinks(archive);
        await using var candidate = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (candidate.Length != request.Bytes ||
            !Convert.ToHexString(await SHA256.HashDataAsync(candidate, token)).Equals(request.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid cached plugin.");
        candidate.Position = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var pipe = await ConnectAsync(deadline.Token);
        await pipe.WriteAsync(new byte[] { Request.Prepare }, deadline.Token);
        await request.SendAsync(pipe, deadline.Token);
        await ExpectAsync(pipe, Request.Upload, deadline.Token);
        await request.CopyArchiveAsync(candidate, pipe, deadline.Token);
        await ExpectAsync(pipe, Request.Ready, deadline.Token);
        if (!await runtime.TryReserveIdlePluginUpgradeAsync(deadline.Token))
        {
            Report("WaitingForIdle", request.Plugin, request.Version);
            return;
        }
        reservationHeld = true;
        if (!TerminalJournal() || !WorkerUpgradeJournal.ReleaseHash(programDirectory).Equals(request.Baseline, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Worker baseline changed during admission.");
        var journal = JournalDigest();
        WriteAttempt(request);
        await pipe.WriteAsync(new byte[] { Request.Commit }, deadline.Token);
        Report("Installing", request.Plugin, request.Version);
        // Cancellation on service stop closes this pipe without cancelling the agent's independent transaction.
        // A returned signal or EOF while Worker is still alive means the handoff failed.
        var signal = await Request.ReadSignalAsync(pipe, token);
        if (signal == Request.Retry)
        {
            // Never infer rejection from a timeout, EOF or process death. The agent may own a live transaction.
            var path = Path.Combine(dataDirectory, "maintenance.lock");
            StorageSecurity.RejectLinks(path);
            using var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (TerminalJournal() && JournalDigest() == journal &&
                WorkerUpgradeJournal.ReleaseHash(programDirectory).Equals(request.Baseline, StringComparison.OrdinalIgnoreCase) &&
                ScheduleRetry(request, DateTimeOffset.UtcNow))
            {
                Report("RetryScheduled", request.Plugin, request.Version);
                return;
            }
        }
        throw new IOException("Agent returned before service shutdown.");
    }

    private string? JournalDigest()
    {
        var path = Path.Combine(dataDirectory, "maintenance", "upgrade.json");
        StorageSecurity.RejectLinks(path);
        if (!File.Exists(path)) return null;
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > 16 * 1024) throw new InvalidDataException("Invalid upgrade journal size.");
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static async Task ExpectAsync(Stream pipe, byte expected, CancellationToken token)
    {
        var signal = await Request.ReadSignalAsync(pipe, token);
        if (signal == Request.Rejected) throw new InvalidDataException("Agent rejected the plugin.");
        if (signal != expected) throw new IOException("Agent is unavailable.");
    }

    private async Task ReleaseIfSafeAsync(BackgroundRuntime runtime, CancellationToken token)
    {
        if (!TerminalJournal())
        {
            Report("NeedsRecovery", Snapshot?.PluginId, Snapshot?.Version);
            return;
        }
        var path = Path.Combine(dataDirectory, "maintenance.lock");
        StorageSecurity.RejectLinks(path);
        using var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!TerminalJournal()) return;
        await runtime.ReleaseIdlePluginUpgradeAsync(token);
        reservationHeld = false;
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

    private string Receipt(Request request) => Path.Combine(Cache,
        $"activation-{request.Plugin}-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{request.Baseline.ToUpperInvariant()}|{request.Version}|{request.Digest.ToUpperInvariant()}"))) + ".json");

    private static Attempt? ReadAttempt(string path)
    {
        StorageSecurity.RejectLinks(path);
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        if (file.Length > 4096) throw new InvalidDataException("Invalid activation receipt.");
        var attempt = JsonSerializer.Deserialize<Attempt>(file);
        if (attempt is null || !Hash(attempt.Baseline) || !Hash(attempt.Digest) ||
            attempt.Plugin is not ("crs.national-team" or "crs.xueqiu-watch") ||
            !Version.TryParse(attempt.Version, out _) || attempt.StartedUtc == default ||
            attempt.Number is < 1 or > MaxAttempts ||
            (attempt.RetryUtc is { } retry && (attempt.RequestId == Guid.Empty || retry <= attempt.StartedUtc)))
            throw new InvalidDataException("Invalid activation receipt.");
        return attempt;
    }

    private static bool Matches(Attempt attempt, Request request) =>
        attempt.Plugin == request.Plugin && attempt.Version == request.Version &&
        attempt.Digest.Equals(request.Digest, StringComparison.OrdinalIgnoreCase) &&
        attempt.Baseline.Equals(request.Baseline, StringComparison.OrdinalIgnoreCase);

    internal bool BlockedByAttempt(Request request, DateTimeOffset? now = null)
    {
        var legacy = ReadAttempt(Path.Combine(Cache, "activation.json"));
        if (legacy is not null && Matches(legacy, request)) return true;
        var attempt = ReadAttempt(Receipt(request));
        return attempt is not null && (!Matches(attempt, request) || attempt.Number >= MaxAttempts ||
            attempt.RetryUtc is null || attempt.RetryUtc > (now ?? DateTimeOffset.UtcNow));
    }

    internal bool ScheduleRetry(Request request, DateTimeOffset now)
    {
        var path = Receipt(request);
        var previous = ReadAttempt(path);
        if (previous is null || !Matches(previous, request) || previous.RequestId != request.RequestId ||
            previous.Number >= MaxAttempts || previous.RetryUtc is not null || previous.StartedUtc > now) return false;
        var retry = now.AddMinutes(previous.Number == 1 ? 5 : 15);
        Persist(path, previous with { RetryUtc = retry }, replace: true);
        retryAfter[path] = retry;
        return true;
    }

    internal void WriteAttempt(Request request, DateTimeOffset? now = null)
    {
        var started = now ?? DateTimeOffset.UtcNow;
        var path = Receipt(request);
        if (BlockedByAttempt(request, started)) throw new InvalidOperationException("Plugin activation already recorded.");
        var previous = ReadAttempt(path);
        var attempt = new Attempt(request.Baseline, request.Plugin, request.Version, request.Digest,
            started, request.RequestId, (previous?.Number ?? 0) + 1);
        Persist(path, attempt, replace: previous is not null);
    }

    private static void Persist(string path, Attempt attempt, bool replace)
    {
        StorageSecurity.RejectLinks(path);
        var partial = path + ".partial";
        StorageSecurity.RejectLinks(partial);
        if (File.Exists(partial)) File.Delete(partial);
        try
        {
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(output, attempt); output.Flush(true); }
            File.Move(partial, path, overwrite: replace);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    private static bool Hash(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);
    internal static bool ValidCandidate(WorkerPluginUpdateStatus row, string baseline, string? workerVersion = null,
        string? coreHash = null)
    {
        if (!Hash(baseline) || !Hash(row.AssetSha256) || row.AssetBytes is not (> 0 and <= WorkerPluginUpdateMonitor.MaxArchiveBytes) ||
            !Version.TryParse(row.ReleasedVersion, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != row.ReleasedVersion || !Version.TryParse(row.InstalledVersion, out var installed) ||
            version <= installed || row.State != "Downloaded") return false;
        var name = row.PluginId switch { "crs.national-team" => "NationalTeam", "crs.xueqiu-watch" => "XueqiuWatch", _ => null };
        workerVersion ??= typeof(BackgroundRuntime).Assembly.GetName().Version!.ToString(3);
        return name is not null && (coreHash is null || Hash(coreHash)) &&
            row.AssetName == Update.Core.WorkerCoreFingerprint.AssetName(name, version.ToString(3), workerVersion, baseline, coreHash);
    }

    private void Report(string state, string? plugin, string? version, Exception? error = null)
    {
        var previous = Snapshot;
        if (previous?.State == state && previous.PluginId == plugin && previous.Version == version) return;
        Volatile.Write(ref snapshot, new(state, plugin, version, DateTimeOffset.UtcNow));
        try { diagnostic("PluginAutoActivation", plugin ?? "service", error is null ? state : state + ":" + error.GetType().Name); }
        catch (Exception) { /* Reporting cannot interrupt scheduling. */ }
    }
}
