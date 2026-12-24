using System.Runtime.InteropServices;
using CRS.Installer.Core.Packages;
using CRS.Installer.Windows.Security;

namespace CRS.Installer.Windows.Installation;

/// <summary>Administrator-only cache beside, not inside, the Worker program directory.</summary>
internal static class WindowsRecoveryCache
{
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "CRS", "WorkerRecovery");

    internal static WorkerRecoveryCache Create() => new(Root,
        (existing, link) => CreateHardLink(link, existing, IntPtr.Zero),
        trustedRoot: WindowsDirectoryAcl.EnsureAdministratorsOnly);

    /// <summary>Call only while holding the deployment mutex. Never fails the caller.</summary>
    internal static void Refresh(string program, string data)
    {
        if (Create().RefreshAsync(program, data).GetAwaiter().GetResult())
            Console.Error.WriteLine("Worker 本地恢复缓存已核验。");
    }

    internal static string[] Entries()
    {
        try
        {
            return Directory.Exists(Root)
                ? Directory.EnumerateDirectories(Root).Select(Path.GetFileName).OfType<string>()
                    .Where(x => x.Length == 64 && x.All(char.IsAsciiHexDigit)).Order(StringComparer.Ordinal).ToArray()
                : [];
        }
        catch (UnauthorizedAccessException) { return []; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);
}
