using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CRS.Installer.Core.Diagnostics;

namespace CRS.Installer.Core.Transactions;

/// <summary>
/// Moves a verified program generation within its trusted maintenance scope. Never overwrites,
/// copies across volumes, changes ACLs or schedules a reboot-time operation.
/// The caller owns the maintenance lease and journal.
/// </summary>
public static class DirectoryActivation
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(12);

    public static void Move(string scope, string source, string destination, InstallationProgress? progress = null,
        InstallationProgressStage resumeStage = InstallationProgressStage.Activating,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        scope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope));
        source = ValidateChild(scope, source);
        destination = ValidateChild(scope, destination);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (source.Equals(destination, comparison) ||
            destination.StartsWith(source + Path.DirectorySeparatorChar, comparison) ||
            source.StartsWith(destination + Path.DirectorySeparatorChar, comparison) ||
            !string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), comparison))
            throw new InvalidDataException("Directory activation requires separate paths on the same volume.");

        var limit = timeout ?? DefaultTimeout;
        if (limit < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        var timer = Stopwatch.StartNew();
        var waiting = false;
        var attempts = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpgradeFiles.RejectLinks(source);
            UpgradeFiles.RejectLinks(destination);
            if ((File.GetAttributes(source) & FileAttributes.Directory) == 0)
                throw new InvalidDataException("Directory activation source is not a directory.");
            if ((File.GetAttributes(Path.GetDirectoryName(destination)!) & FileAttributes.Directory) == 0)
                throw new InvalidDataException("Directory activation destination parent is not a directory.");
            // GetAttributes rather than Exists: authorization failures must not look like absence.
            try
            {
                _ = File.GetAttributes(destination);
                throw new IOException("Directory activation destination already exists: " + destination);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            attempts++;
            if (!OperatingSystem.IsWindows())
            {
                Directory.Move(source, destination);
                return;
            }

            // No COPY_ALLOWED, REPLACE_EXISTING or DELAY_UNTIL_REBOOT flags.
            if (MoveFileExW(ExtendedPath(source), ExtendedPath(destination), 8))
            {
                if (waiting) progress?.Report(resumeStage);
                return;
            }

            var errorCode = Marshal.GetLastWin32Error();
            var remaining = limit - timer.Elapsed;
            // ERROR_ACCESS_DENIED is ambiguous (ACL or temporary open image / security filter).
            // Give it a short bounded window, but never change ACLs or treat it as proof of a lock.
            if (errorCode is not (5 or 32 or 33) || remaining <= TimeSpan.Zero)
                throw new DirectoryActivationException(source, destination, attempts, timer.Elapsed, errorCode,
                    errorCode is 5 or 32 or 33 ? InstallationLockDiagnostics.DescribeDirectoryOwners(source) : "No lock query for non-sharing error.");

            if (!waiting)
            {
                waiting = true;
                progress?.Report(InstallationProgressStage.WaitingForDirectoryActivation);
            }
            var delay = remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250);
            if (cancellationToken.WaitHandle.WaitOne(delay)) cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static string ValidateChild(string scope, string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return UpgradeFiles.Child(scope, Path.GetRelativePath(scope, full));
    }

    private static string ExtendedPath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existingFileName, string newFileName, uint flags);
}

public sealed class DirectoryActivationException(string source, string destination, int attempts, TimeSpan elapsed,
    int nativeErrorCode, string owners)
    : IOException($"Directory activation failed (Win32 {nativeErrorCode}: {new Win32Exception(nativeErrorCode).Message}; " +
        $"attempts {attempts}, elapsed {elapsed.TotalSeconds:F1}s). Source: {source}. Destination: {destination}. {owners}",
        new Win32Exception(nativeErrorCode))
{
    public int NativeErrorCode { get; } = nativeErrorCode;
}
