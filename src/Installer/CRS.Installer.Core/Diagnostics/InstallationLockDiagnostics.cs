using System.Runtime.InteropServices;
using System.Text;

namespace CRS.Installer.Core.Diagnostics;

// Restart Manager is advisory only: never request shutdown or restart of an owner.
internal static class InstallationLockDiagnostics
{
    internal static string DescribeOwners(string path) => Describe(() => Query([path]));

    // Restart Manager registers files, not directory handles. This bounded sample is advisory.
    internal static string DescribeDirectoryOwners(string directory) => Describe(() =>
    {
        var files = Directory.EnumerateFiles(directory).Take(128)
            .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(path => Path.GetExtension(path) is ".exe" or ".dll")
            .Take(32).ToArray();
        return files.Length == 0 ? null : Query(files);
    });

    private static string Describe(Func<string?> run)
    {
        const string unknown = "Lock holder could not be identified automatically.";
        try
        {
            var query = Task.Run(run);
            return query.Wait(TimeSpan.FromSeconds(3)) ? query.Result ?? unknown : unknown;
        }
        catch (Exception) { return unknown; }
    }

    private static string? Query(string[] paths)
    {
        if (!OperatingSystem.IsWindows() || RmStartSession(out var session, 0, new StringBuilder(33)) != 0) return null;
        try
        {
            if (RmRegisterResources(session, (uint)paths.Length, paths, 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return null;
            uint count = 0, reason = 0;
            if (RmGetList(session, out var needed, ref count, null, ref reason) != 234 || needed is 0 or > 128) return null;
            count = needed;
            var items = new ProcessInfo[count];
            if (RmGetList(session, out _, ref count, items, ref reason) != 0 || count == 0) return null;
            return "Possible lock holders: " + string.Join(", ", items.Take((int)count).Select(x =>
                $"{new string((x.Name ?? "").Where(c => !char.IsControl(c)).Take(80).ToArray())} (PID {x.Process.Id})")) + ".";
        }
        finally { _ = RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess
    {
        public int Id;
        public System.Runtime.InteropServices.ComTypes.FILETIME Started;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public UniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
        public int Type;
        public uint Status, Session;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] paths, uint processes, IntPtr processList, uint services, IntPtr serviceList);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? items, ref uint reason);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
