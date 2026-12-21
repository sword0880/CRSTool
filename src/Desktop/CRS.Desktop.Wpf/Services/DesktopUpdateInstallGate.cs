namespace CRS.DesktopClient.Services;

/// <summary>Process-wide coordination across workspace lock/unlock. A cancelled or failed
/// automatic attempt can be retried manually, but must not repeatedly prompt for elevation.</summary>
internal sealed class DesktopUpdateInstallGate
{
    private readonly HashSet<Version> automaticAttempts = [];
    private bool installing;
    internal bool IsInstalling => installing;
    internal (Version Version, string Executable)? InstalledUpdate { get; private set; }

    internal bool CanAttemptAutomatically(DownloadedDesktopUpdate download) =>
        download.MachineInstaller && !installing && !automaticAttempts.Contains(download.Release.Version);

    internal bool TryBegin(DownloadedDesktopUpdate download, bool automatic)
    {
        if (installing || (automatic && !CanAttemptAutomatically(download))) return false;
        installing = true;
        // A manually initiated attempt also counts: do not auto-prompt after an unlock.
        automaticAttempts.Add(download.Release.Version);
        return true;
    }

    internal void RecordInstalled(DownloadedDesktopUpdate download, string executable)
    {
        if (!installing) throw new InvalidOperationException("No active Desktop installation.");
        InstalledUpdate = (download.Release.Version, executable);
    }

    internal void End() => installing = false;

    internal static async Task WaitForReadyAsync(Func<bool> ready, CancellationToken cancellation,
        TimeSpan? interval = null)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (ready()) return;
            await Task.Delay(interval ?? TimeSpan.FromSeconds(1), cancellation);
        }
    }
}
