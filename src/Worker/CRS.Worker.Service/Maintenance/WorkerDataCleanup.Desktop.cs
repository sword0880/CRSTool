using CRS.Maintenance;

namespace CRS.Worker.Service;

public sealed partial class WorkerDataCleanup
{
    private const string DesktopVersionCategory = "DesktopVersion";

    // LocalService 不负责程序代次。即使旧客户端请求全选，也不生成可执行目标。
    private void ScanDesktopVersions(List<DataCleanupEntry> entries, CancellationToken token, Operation operation)
    {
        if (!Directory.Exists(desktopInstallRoot)) return;
        Phase(operation, "ScanningDesktopVersions", "查看 Desktop 版本，安装目录由安装器维护。");
        try
        {
            StorageSecurity.RejectLinks(desktopInstallRoot);
            foreach (var path in Directory.EnumerateDirectories(desktopInstallRoot))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (!Version.TryParse(name, out var version) || version.Build < 0 ||
                    version.Revision >= 0 || name != version.ToString(3)) continue;
                entries.Add(new("desktop:" + name, DesktopVersionCategory, "Desktop " + name,
                    "ProgramFiles/CRS/Desktop/" + name, 0, 0, false, false,
                    "仅供查看。由桌面安装器核验占用、版本回执和恢复引用后维护。"));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // 无权读取安装树时，仍可处理业务日志。
        }
    }
}
