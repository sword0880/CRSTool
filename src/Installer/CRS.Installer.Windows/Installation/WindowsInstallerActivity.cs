using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Windows.Security;

namespace CRS.Installer.Windows.Installation;

/// <summary>
/// Heartbeats live outside the Worker data directory so the LocalService Worker cannot forge or remove them.
/// Only SYSTEM and Administrators can write or read them.
/// </summary>
internal static class WindowsInstallerActivity
{
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "CRS", "InstallerActivity");

    internal static bool Mutating(string command) => command is not ("status" or "diagnostics" or "verify" or "help" or "--help" or "-h");

    internal static InstallerActivityRecorder? Start(string command)
    {
        try
        {
            return WindowsDirectoryAcl.EnsureAdministratorsOnly(Root, create: true)
                ? InstallerActivityRecorder.TryStart(Root, command) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<InstallerActivityAssessment> Read()
    {
        try
        {
            return WindowsDirectoryAcl.EnsureAdministratorsOnly(Root, create: false)
                ? InstallerActivityMonitor.Read(Root, DateTimeOffset.UtcNow) : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or System.Security.SecurityException)
        {
            return [];
        }
    }
}
