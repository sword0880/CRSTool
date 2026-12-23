using Quartz;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

/// <summary>Automatic upgrades never cancel a running business request to obtain an idle slot.</summary>
internal sealed class AutomaticPluginAdmission
{
    private readonly object sync = new();
    private int active;
    private bool reserved;
    internal bool Reserved { get { lock (sync) return reserved; } }

    internal bool TryEnter()
    {
        lock (sync)
        {
            if (reserved) return false;
            active++;
            return true;
        }
    }

    internal void Exit() { lock (sync) active--; }

    internal bool TryReserve()
    {
        lock (sync)
        {
            if (reserved || active != 0) return false;
            reserved = true;
            return true;
        }
    }

    internal void Release() { lock (sync) reserved = false; }
}

public sealed partial class BackgroundRuntime
{
    private readonly AutomaticPluginAdmission automaticPluginAdmission = new();
    internal WorkerAutomaticPluginActivation? PluginActivation { get; init; }

    internal async Task<bool> TryReserveIdlePluginUpgradeAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (maintenance || fault is not null || catalog.RequiresProcessRestart ||
                scheduler is null || scheduler.Status == SchedulerStatus.Shutdown ||
                running.Count != 0 || activeQueries.Count != 0 || queued.Count != 0 || waiting.Count != 0 ||
                pluginWriters.Any(x => x.Value.CurrentCount != pluginLimits[x.Key]) ||
                repository.PendingRuns().Count != 0 ||
                cleanupRecovery is { IsCompleted: false } || failureNotifications is { IsCompleted: false } ||
                !automaticPluginAdmission.TryReserve())
                return false;
            try
            {
                if (cleanup?.IsIdleForPluginUpgrade() == false)
                {
                    automaticPluginAdmission.Release();
                    return false;
                }
                await scheduler.Standby(token);
                return true;
            }
            catch
            {
                automaticPluginAdmission.Release();
                throw;
            }
        }
        finally { gate.Release(); }
    }

    internal async Task ReleaseIdlePluginUpgradeAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (!automaticPluginAdmission.Reserved || maintenance) return;
            if (scheduler is not null && scheduler.Status != SchedulerStatus.Shutdown)
                await scheduler.Start(token);
            automaticPluginAdmission.Release();
        }
        finally { gate.Release(); }
    }

    public async Task<BackgroundResponse> HandleAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
    {
        // Health and the existing trusted installer cleanup-pause command must remain available.
        if (request.Command is "GetHealth" or "PauseAutoCleanup")
            return await HandleRequestAsync(request, caller, token);
        if (!automaticPluginAdmission.TryEnter())
            return new(WorkerProtocol.Version, request.RequestId, "Maintenance");
        try { return await HandleRequestAsync(request, caller, token); }
        finally { automaticPluginAdmission.Exit(); }
    }
}
