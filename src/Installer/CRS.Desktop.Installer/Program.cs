using System.Text.Json;
using CRS.Installer.Windows.Installation;
using CRS.Installer.Core.Diagnostics;

using var progress = InstallationProgress.Extract(ref args);
try
{
    var maintenance = new WindowsDirectoryMaintenance(true);
    if (args is ["maintenance-cleanup", ..])
    {
        maintenance.Run(args, path => DesktopPackageInstaller.TryShortcutPointsTo(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),"小财牛 (CRSTool).lnk"),
            Path.Combine(path,"CRS.Desktop.Wpf.exe")) == true);
        return;
    }
    var recovery = (args.Length == 1 || (args.Length == 5 && args[1] == "--transaction-id" && args[3] == "--expected-stage"))
        && args[0] == "recover";
    var rollback = args is ["rollback-default", "--transaction-id", _, "--previous-version", _];
    Guid? expectedTransactionId = recovery && args.Length == 5 ? Guid.Parse(args[2]) : null;
    var expectedStage = recovery && args.Length == 5 ? args[4] : null;
    if (!recovery && !rollback && (args.Length != 6 || args[0] != "desktop-install" ||
        args[2] != "--archive-sha256" || args[4] != "--version"))
        throw new ArgumentException("desktop-install <archive> --archive-sha256 <trusted-sha256> --version <x.y.z> | recover");
    if (recovery && progress is not null) throw new ArgumentException("Progress is supported for desktop-install.");
    progress?.Report(InstallationProgressStage.Checking);

    using var mutex = new Mutex(false, @"Global\CRS.DesktopWindowsDeployment");
    bool acquired;
    try { acquired = mutex.WaitOne(0); }
    catch (AbandonedMutexException) { acquired = true; }
    if (!acquired) throw new InvalidOperationException("Another CRS Desktop installation is in progress.");
    try
    {
        if (rollback)
        {
            DesktopPackageInstaller.RollbackDefault(Guid.ParseExact(args[2],"N"), args[4]);
            Console.WriteLine(JsonSerializer.Serialize(new { Success = true, DefaultVersion = args[4] }));
            return;
        }
        if (recovery)
        {
            var transaction = DesktopPackageInstaller.Recover(expectedTransactionId, expectedStage);
            Console.WriteLine(JsonSerializer.Serialize(new { Success = true, ReadOnly = false, Transaction = transaction }));
        }
        else
        {
            DesktopPackageInstaller.Install(args[1], args[3], args[5], progress);
            Console.WriteLine(JsonSerializer.Serialize(new { Success = true, InstalledVersion = args[5] }));
        }
    }
    finally { mutex.ReleaseMutex(); }
    maintenance.Register();
    progress?.Report(InstallationProgressStage.Completed);
}
catch (Exception error)
{
    progress?.Report(InstallationProgressStage.Failed);
    Console.Error.WriteLine(JsonSerializer.Serialize(InstallationFailure.From(error)));
    Environment.ExitCode = 1;
}
