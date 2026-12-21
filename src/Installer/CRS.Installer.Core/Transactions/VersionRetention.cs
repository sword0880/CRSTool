namespace CRS.Installer.Core.Transactions;

/// <summary>Shared verified deletion boundary. Callers select only journal-confirmed obsolete versions under their own lease.</summary>
public static class VersionRetention
{
    public static void DeleteVerifiedDirectory(string root, string candidate)
    {
        root = Path.GetFullPath(root);
        candidate = Path.GetFullPath(candidate);
        var relative = Path.GetRelativePath(root, candidate);
        if (!string.Equals(UpgradeFiles.Child(root, relative), candidate,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Version directory is outside its maintenance scope.");
        _ = UpgradeFiles.Inventory(candidate, live: false);
        Directory.Delete(candidate, recursive: true);
    }
}
