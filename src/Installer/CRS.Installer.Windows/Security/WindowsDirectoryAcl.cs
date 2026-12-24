using System.Security.AccessControl;
using System.Security.Principal;

namespace CRS.Installer.Windows.Security;

/// <summary>
/// Applies the same least-privilege ACL intent as the legacy installer:
/// SYSTEM and local Administrators retain full control; only the service SID
/// receives program read/execute and data modify permissions.
/// </summary>
public static class WindowsDirectoryAcl
{
    private const string ServiceName = "CRSBackgroundService";
    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";

    public static void ApplyProgramDirectory(string directory) =>
        Apply(directory, FileSystemRights.ReadAndExecute, ResolveServiceSid());

    public static void ApplyDataDirectory(string directory) =>
        Apply(directory, FileSystemRights.Modify, ResolveServiceSid());

    public static void Apply(string directory, FileSystemRights serviceRights, SecurityIdentifier serviceSid)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows directory ACLs are available only on Windows.");
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(serviceSid);

        var fullPath = Path.GetFullPath(directory);
        EnsureNoReparsePoint(fullPath);
        Directory.CreateDirectory(fullPath);
        EnsureNoReparsePoint(fullPath);

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(AdministratorsSid));

        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var propagation = PropagationFlags.None;
        AddRule(security, new SecurityIdentifier(SystemSid), FileSystemRights.FullControl, inheritance, propagation);
        AddRule(security, new SecurityIdentifier(AdministratorsSid), FileSystemRights.FullControl, inheritance, propagation);
        AddRule(security, serviceSid, serviceRights, inheritance, propagation);

        new DirectoryInfo(fullPath).SetAccessControl(security);
        var applied = new DirectoryInfo(fullPath).GetAccessControl(AccessControlSections.Access);
        if (!applied.AreAccessRulesProtected)
            throw new InvalidOperationException("Worker directory ACL inheritance protection was not applied.");
    }

    /// <summary>Creates or checks a directory writable only by SYSTEM and Administrators.</summary>
    public static bool EnsureAdministratorsOnly(string directory, bool create)
    {
        var fullPath = Path.GetFullPath(directory);
        EnsureNoReparsePoint(fullPath);
        if (!Directory.Exists(fullPath))
        {
            if (!create) return false;
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(new SecurityIdentifier(AdministratorsSid));
            var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            AddRule(security, new SecurityIdentifier(SystemSid), FileSystemRights.FullControl, inheritance, PropagationFlags.None);
            AddRule(security, new SecurityIdentifier(AdministratorsSid), FileSystemRights.FullControl, inheritance, PropagationFlags.None);
            new DirectoryInfo(fullPath).Create(security);
        }
        EnsureNoReparsePoint(fullPath);
        var applied = new DirectoryInfo(fullPath).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var trusted = new[] { new SecurityIdentifier(SystemSid), new SecurityIdentifier(AdministratorsSid) };
        const FileSystemRights write = FileSystemRights.WriteData | FileSystemRights.AppendData |
            FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        return applied.AreAccessRulesProtected &&
            applied.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && trusted.Contains(owner) &&
            applied.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().All(rule =>
                rule.AccessControlType == AccessControlType.Deny || (rule.FileSystemRights & write) == 0 ||
                trusted.Contains((SecurityIdentifier)rule.IdentityReference));
    }

    public static SecurityIdentifier ResolveServiceSid() =>
        (SecurityIdentifier)new NTAccount("NT SERVICE", ServiceName).Translate(typeof(SecurityIdentifier));

    private static void AddRule(DirectorySecurity security, SecurityIdentifier sid, FileSystemRights rights,
        InheritanceFlags inheritance, PropagationFlags propagation) =>
        security.AddAccessRule(new FileSystemAccessRule(sid, rights, inheritance, propagation, AccessControlType.Allow));

    private static void EnsureNoReparsePoint(string path)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current) || File.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Worker installation paths must not contain symbolic links or reparse points.");
            }
            current = Path.GetDirectoryName(current);
        }
    }
}
