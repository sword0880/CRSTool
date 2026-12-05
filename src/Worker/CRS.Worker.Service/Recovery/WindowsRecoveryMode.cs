using System.Text.Json;
using CRS.Common.Integrity;
using CRS.IO;

namespace CRS.Worker.Service;

internal sealed record WindowsRecoveryMode(int Format, string SourceReleaseSha256)
{
    internal const string Marker = "maintenance/cold-recovery.json";
    internal const string DirectoryName = "BackgroundRecovery";

    internal static WindowsRecoveryMode? Read(string data, string program)
    {
        var marker = PhysicalPathGuard.Child(data, Marker);
        FileStream input;
        try { input = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using (input)
        {
            if (input.Length is < 2 or > 1024) throw new InvalidDataException("冷备维护标记长度无效。");
            var mode = JsonSerializer.Deserialize<WindowsRecoveryMode>(input);
            if (mode is not { Format: 1 } || !ContentFingerprint.IsSha256Hex(mode.SourceReleaseSha256) ||
                !string.Equals(mode.SourceReleaseSha256, WorkerUpgradeJournal.ReleaseHash(program), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("冷备维护标记与已安装的 Windows 发行不符。");
            return mode;
        }
    }
}
