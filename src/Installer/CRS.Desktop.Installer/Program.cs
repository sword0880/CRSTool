using System.Text.Json;
using CRS.Installer.Windows.Installation;

try
{
    if (args.Length != 6 || args[0] != "desktop-install" ||
        args[2] != "--archive-sha256" || args[4] != "--version")
        throw new ArgumentException("desktop-install <archive> --archive-sha256 <trusted-sha256> --version <x.y.z>");

    using var mutex = new Mutex(false, @"Global\CRS.DesktopWindowsDeployment");
    bool acquired;
    try { acquired = mutex.WaitOne(0); }
    catch (AbandonedMutexException) { acquired = true; }
    if (!acquired) throw new InvalidOperationException("Another CRS Desktop installation is in progress.");
    try { DesktopPackageInstaller.Install(args[1], args[3], args[5]); }
    finally { mutex.ReleaseMutex(); }
    Console.WriteLine(JsonSerializer.Serialize(new { Success = true, InstalledVersion = args[5] }));
}
catch (Exception error)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new
    {
        Success = false,
        Error = error.Message,
        ExceptionType = error.GetType().Name,
        NativeErrorCode = (error as System.ComponentModel.Win32Exception)?.NativeErrorCode
    }));
    Environment.ExitCode = 1;
}
