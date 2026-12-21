using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Transactions;

internal static class DirectoryActivationChecks
{
    internal static async Task RunAsync(string parent)
    {
        var root = Directory.CreateDirectory(Path.Combine(parent, "activation")).FullName;
        var source = Directory.CreateDirectory(Path.Combine(root, "staged")).FullName;
        var destination = Path.Combine(root, "active");
        var existing = Directory.CreateDirectory(Path.Combine(root, "existing")).FullName;
        File.WriteAllText(Path.Combine(source, "payload.dat"), "candidate");
        File.WriteAllText(Path.Combine(existing, "payload.dat"), "previous");
        try { DirectoryActivation.Move(root, source, existing); throw new Exception("Overwrite accepted."); }
        catch (IOException) { }
        Require(File.ReadAllText(Path.Combine(existing, "payload.dat")) == "previous", "Existing version changed.");
        try { DirectoryActivation.Move(root, source, Path.Combine(parent, "outside")); throw new Exception("Outside path accepted."); }
        catch (InvalidDataException) { }

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = false;
        using var progress = new InstallationProgress(line =>
        {
            if (line.Contains("|WaitingForDirectoryActivation|", StringComparison.Ordinal)) waiting.TrySetResult();
            if (line.Contains("|Activating|", StringComparison.Ordinal)) resumed = true;
        });
        using (var handle = HoldDirectory(source))
        {
            var move = Task.Run(() => DirectoryActivation.Move(root, source, destination, progress,
                timeout: TimeSpan.FromSeconds(5)));
            try
            {
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Require(!move.IsCompleted && Directory.Exists(source) && !Directory.Exists(destination), "Blocked move changed the file tree.");
            }
            finally { handle.Dispose(); }
            await move;
        }
        Require(resumed && File.ReadAllText(Path.Combine(destination, "payload.dat")) == "candidate", "Move did not resume.");
        using (var handle = HoldDirectory(destination))
        {
            try
            {
                DirectoryActivation.Move(root, destination, source, timeout: TimeSpan.FromMilliseconds(350));
                throw new Exception("Blocked directory moved.");
            }
            catch (DirectoryActivationException error)
            {
                Require(error.NativeErrorCode is 5 or 32 or 33, "Unexpected native error.");
                Require(InstallationFailure.From(error).NativeErrorCode == error.NativeErrorCode, "Native code lost.");
                Require(error.Message.Contains(destination) && error.Message.Contains(source), "Paths missing from diagnostic.");
            }
        }
        Require(Directory.Exists(destination) && !Directory.Exists(source), "Timeout changed the file tree.");
        Console.WriteLine("PASS directory activation: native contention, release, timeout, no overwrite, scope validation.");
    }

    internal static SafeFileHandle HoldDirectory(string path)
    {
        var handle = CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
}
