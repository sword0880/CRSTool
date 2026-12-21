namespace CRS.Installer.Core.Transactions;

public enum InstalledProgramState { New, Healthy, RepairRequired, RecoveryRequired }

/// <summary>Classification only: never mutates an installation or treats access denied as absence.</summary>
public static class InstallationStateDetector
{
    public static InstalledProgramState Classify(bool registrationExists, bool programExists,
        bool payloadVerified, bool unresolvedTransaction, bool confirmedInstallation = false) =>
        unresolvedTransaction ? InstalledProgramState.RecoveryRequired :
        registrationExists && programExists && payloadVerified ? InstalledProgramState.Healthy :
        !registrationExists && !programExists && !confirmedInstallation ? InstalledProgramState.New :
        InstalledProgramState.RepairRequired;

    public static bool PathExists(string path)
    {
        UpgradeFiles.RejectLinks(path);
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
