namespace CRS.Installer.Core.Transactions;

/// <summary>各入口共用的规范桌面版本目录名。</summary>
public static class InstalledDesktopVersions
{
    public static bool TryParseVersion(string value, out Version? version) =>
        Version.TryParse(value, out version) && version.Build >= 0 && version.Revision < 0 &&
        value == version.ToString(3);
}
