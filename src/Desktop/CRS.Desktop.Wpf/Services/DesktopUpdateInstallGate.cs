using System.IO;
using CRS.Installer.Core.Transactions;

namespace CRS.DesktopClient.Services;

/// <summary>Process-wide coordination across workspace lock/unlock. A cancelled or failed
/// automatic attempt can be retried manually, but must not repeatedly prompt for elevation.</summary>
internal sealed class DesktopUpdateInstallGate(string? attemptsDirectory = null)
{
    internal static DesktopUpdateInstallGate ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CRSTool", "DesktopVersions", "maintenance", "automatic-install"));
    private readonly HashSet<Version> automaticAttempts = [];
    private bool installing;
    internal bool IsInstalling => installing;
    internal (Version Version, string Executable)? InstalledUpdate { get; private set; }

    internal bool CanAttemptAutomatically(DownloadedDesktopUpdate download) =>
        download.MachineInstaller && !installing && !automaticAttempts.Contains(download.Release.Version) &&
        (attemptsDirectory is null || !File.Exists(AttemptPath(download.Release.Version)));

    private string AttemptPath(Version target) => Path.Combine(attemptsDirectory!,
        $"{DesktopUpdateService.CurrentVersion.ToString(3)}-{target.ToString(3)}.attempted");

    private bool ReservePrompt(Version target)
    {
        if (attemptsDirectory is null) return true;
        try
        {
            UpgradeFiles.RejectLinks(attemptsDirectory);
            Directory.CreateDirectory(attemptsDirectory);
            // 跨进程原子占用同一版本的自动授权机会。用户取消或进程中断后保留手动重试。
            using var marker = new FileStream(AttemptPath(target), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { return false; }
    }

    internal bool TryBegin(DownloadedDesktopUpdate download, bool automatic)
    {
        if (installing || (automatic && !CanAttemptAutomatically(download))) return false;
        if (download.MachineInstaller && !ReservePrompt(download.Release.Version) && automatic) return false;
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
