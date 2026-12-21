using System.Diagnostics;
using CRS.Installer.Core.Diagnostics;

namespace CRS.Installer.Core.Transactions;

/// <summary>Shared exclusive file lease; only true sharing conflicts are retried.</summary>
public static class InstallationLock
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);

    public static async Task<FileStream> AcquireAsync(string path, InstallationProgress? progress = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        var limit = timeout ?? DefaultTimeout;
        if (limit < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        var timer = Stopwatch.StartNew();
        var waiting = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpgradeFiles.RejectLinks(path);
            try
            {
                var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (waiting) progress?.Report(InstallationProgressStage.Checking);
                return lease;
            }
            catch (IOException error) when (IsSharingConflict(error))
            {
                var remaining = limit - timer.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    throw new InstallationLockBusyException(path, timer.Elapsed, InstallationLockDiagnostics.DescribeOwners(path), error);
                if (!waiting)
                {
                    waiting = true;
                    progress?.Report(InstallationProgressStage.WaitingForInstallationLock);
                }
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250),
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsSharingConflict(IOException error) =>
        OperatingSystem.IsWindows() ? (error.HResult & 0xFFFF) is 32 or 33 : (error.HResult & 0xFFFF) is 11 or 35;
}

public sealed class InstallationLockBusyException(string path, TimeSpan waited, string owners, IOException inner)
    : IOException($"Installation lock is busy after {waited.TotalSeconds:F0}s. {owners} Lock: {path}. Wait for the existing installation or maintenance to finish, then retry.", inner);
