using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Windows.Installation;
using CRS.Installer.Windows.Services;
using Request = CRS.Update.Contracts.PluginActivationRequest;

namespace CRS.Update.Agent;

/// <summary>Separate SCM process hosted by the installed manager. Accepts no caller-supplied commands or paths.</summary>
internal sealed class PluginUpdateAgent : ServiceBase
{
    private readonly CancellationTokenSource stopping = new();
    private readonly Action<Action> withDeploymentMutex;
    private Task? listener;
    private static readonly string ProgramRoot = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    private static readonly string DataRoot = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");

    internal PluginUpdateAgent(Action<Action> withDeploymentMutex)
    {
        ServiceName = Request.Service;
        AutoLog = false;
        this.withDeploymentMutex = withDeploymentMutex;
    }

    protected override void OnStart(string[] args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem) throw new UnauthorizedAccessException();
        var server = CreateServer();
        listener = ListenAsync(server, stopping.Token);
    }

    protected override void OnStop()
    {
        stopping.Cancel();
        listener?.GetAwaiter().GetResult();
    }

    private static NamedPipeServerStream CreateServer()
    {
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        var worker = (SecurityIdentifier)new NTAccount("NT SERVICE", WindowsServiceManager.DefaultServiceName)
            .Translate(typeof(SecurityIdentifier));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(worker, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(Request.Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 65536, acl);
    }

    private async Task ListenAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        using (pipe)
        using (var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
               { MaxResponseContentBufferSize = 1024 * 1024, Timeout = TimeSpan.FromSeconds(30) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("CRS-Update-Agent/1");
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token);
                    VerifyWorker(pipe);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(2));
                    await HandleAsync(pipe, http, deadline.Token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    try
                    {
                        var signal = error is InvalidDataException or UnauthorizedAccessException or JsonException
                            ? Request.Rejected : Request.Retry;
                        await pipe.WriteAsync(new byte[] { signal }, timeout.Token);
                    }
                    catch (Exception) { /* Worker exits normally during the transaction. */ }
                }
                finally
                {
                    // Reuse the first instance so a disconnected client cannot take the server name.
                    try { pipe.Disconnect(); }
                    catch (InvalidOperationException) { }
                    catch (IOException) when (!pipe.IsConnected) { }
                }
            }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, HttpClient http, CancellationToken token)
    {
        var command = await Request.ReadSignalAsync(pipe, token);
        if (command == Request.Probe)
        {
            await pipe.WriteAsync(new byte[] { Request.Alive }, token);
            await Request.ReadSignalAsync(pipe, token);
            return;
        }
        if (command != Request.Prepare) throw new InvalidDataException();
        var request = await Request.ReceiveAsync(pipe, token);
        var confirmed = InstallationRepairCoordinator.ConfirmedRelease(
            await new JsonInstallationJournal(DataRoot).ReadAsync(token),
            await new WorkerUpgradeJournalStore(DataRoot).ReadAsync(token));
        if (confirmed is not { } current || !UpgradeFiles.Equal(current.Digest, request.Baseline) ||
            !UpgradeFiles.Equal(UpgradeFiles.Hash(UpgradeFiles.Child(ProgramRoot, "release.json")), current.Digest))
            throw new InvalidDataException("Unconfirmed Worker generation.");
        var asset = request.Asset(current.Version);
        if (request.Protocol == 2 && !UpgradeFiles.Equal(request.CoreHash, Core.WorkerCoreFingerprint.Compute(ProgramRoot)))
            throw new InvalidDataException("Worker core fingerprint mismatch.");
        using var response = await http.GetAsync(Core.ReleaseCatalog.ReleasesApi + "/tags/" + Uri.EscapeDataString(asset.Tag), token);
        response.EnsureSuccessStatusCode();
        request.VerifyPublication(await response.Content.ReadAsByteArrayAsync(token), current.Version);
        using var stage = new WindowsWorkerArchive();
        await pipe.WriteAsync(new byte[] { Request.Upload }, token);
        await using (var output = new FileStream(stage.AgentArchive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await request.CopyArchiveAsync(pipe, output, token);
        // Prepare verifies the digest against the exact staged bytes, all file hashes and plugin-only scope.
        var candidate = await stage.PrepareAsync(stage.AgentArchive, request.Digest, request.Plugin, ProgramRoot,
            DataRoot, request.Protocol, token);
        using var index = JsonDocument.Parse(await File.ReadAllBytesAsync(
            UpgradeFiles.Child(stage.Package, "trusted-background-plugins.json"), token));
        if (index.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == request.Plugin)
            .GetProperty("version").GetString() != request.Version) throw new InvalidDataException("Wrong plugin version.");
        withDeploymentMutex(() => CommitAsync(pipe, request, candidate, token).GetAwaiter().GetResult());
    }

    private static async Task CommitAsync(NamedPipeServerStream pipe, Request request, PackageVerificationResult candidate,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await pipe.WriteAsync(new byte[] { Request.Ready }, deadline.Token);
        if (await Request.ReadSignalAsync(pipe, deadline.Token) != Request.Commit) return;
        VerifyWorker(pipe);
        var log = new InstallerLog(UpgradeFiles.Child(DataRoot, "maintenance/installer.jsonl"));
        await log.WriteAsync("Information", "AgentPluginAccepted", request.RequestId,
            new Dictionary<string, object?> { ["plugin"] = request.Plugin, ["version"] = request.Version,
                ["baseline"] = request.Baseline, ["candidate"] = candidate.ManifestSha256 }, token);
        // From this point the existing transaction and its journal own the result, even after the client stops.
        // The agent process is long-lived, so each transaction gets its own heartbeat keyed by the service PID.
        using var progress = InstallationProgress.Silent();
        progress.Track(WindowsInstallerActivity.Start("agent-plugin"));
        var coordinator = new UpgradeCoordinator(new WindowsUpgradePlatform(progress), new WorkerPackageVerifier(),
            verifyPrevious: (previous, _) =>
            {
                if (previous.Manifest?.Development != false || !UpgradeFiles.Equal(previous.ManifestSha256, request.Baseline))
                    throw new InvalidDataException("The reserved Worker baseline is no longer active.");
            }, progress: progress);
        WorkerUpgradeRecord result;
        try
        {
            result = await coordinator.UpgradeAsync(candidate.PackageDirectory, candidate.ManifestSha256,
                ProgramRoot, DataRoot, TimeSpan.FromSeconds(420), request.Plugin);
        }
        catch (Exception error)
        {
            await log.WriteAsync("Error", "AgentPluginFailed", request.RequestId,
                new Dictionary<string, object?> { ["errorType"] = error.GetType().Name }, CancellationToken.None);
            throw;
        }
        await log.WriteAsync("Information", "AgentPluginCommitted", request.RequestId,
            new Dictionary<string, object?> { ["transaction"] = result.Id, ["stage"] = result.Stage }, CancellationToken.None);
        // Still inside the deployment mutex. A cache failure is logged and never undoes the commit.
        var cached = await WindowsRecoveryCache.Create().RefreshAsync(ProgramRoot, DataRoot);
        await log.WriteAsync(cached ? "Information" : "Warning", "RecoveryCacheRefreshed", request.RequestId,
            new Dictionary<string, object?> { ["verified"] = cached }, CancellationToken.None);
    }

    private static void VerifyWorker(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || !WindowsServiceManager.IsRunningWorker(pid))
            throw new UnauthorizedAccessException("Only the running Worker may request plugin maintenance.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}
