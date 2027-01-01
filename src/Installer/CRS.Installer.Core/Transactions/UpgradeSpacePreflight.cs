using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Transactions;

/// <summary>Space still needed after extraction. The current program is retained by rename on its own volume.</summary>
public sealed class UpgradeSpacePreflight(Func<string, long>? availableBytes = null)
{
    private const long Reserve = 64L * 1024 * 1024;
    private readonly Func<string, long> available = availableBytes ?? (root => new DriveInfo(root).AvailableFreeSpace);

    // 运行中的 SQLite 在事务结束时会移除回滚日志。仅重试完整测量，不能跳过文件或复用部分大小。
    public static long MeasureRunningData(Func<long> measure, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return measure(); }
            catch (FileNotFoundException error) when (attempt < 2 &&
                error.FileName?.EndsWith(".db-journal", StringComparison.OrdinalIgnoreCase) == true)
            {
                // 下次重新枚举。连续变化时仍阻断升级。
            }
        }
    }

    public void Check(string program, string data, PackageVerificationResult candidate, CancellationToken ct = default) =>
        Check(program, data, candidate, ct, serviceRunning: false);

    internal void Check(string program, string data, PackageVerificationResult candidate, CancellationToken ct,
        bool serviceRunning)
    {
        var snapshot = serviceRunning
            ? MeasureRunningData(() => UpgradeFiles.LiveBytes(data, ct), ct)
            : UpgradeFiles.LiveBytes(data, ct);
        var staging = candidate.VerifiedFiles.Append("release.json").Sum(relative =>
        {
            ct.ThrowIfCancellationRequested();
            return new FileInfo(UpgradeFiles.Child(candidate.PackageDirectory, relative)).Length;
        });
        CheckVolumes(Path.GetPathRoot(Path.GetFullPath(program))!, Path.GetPathRoot(Path.GetFullPath(data))!,
            staging, snapshot, ReleaseUpgradePolicy.MigrationBudget(candidate) > TimeSpan.Zero);
    }

    public void CheckVolumes(string programVolume, string dataVolume, long staging, long snapshot, bool migration)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(staging);
        ArgumentOutOfRangeException.ThrowIfNegative(snapshot);
        var dataBytes = checked(snapshot * (migration ? 2 : 1));
        if (string.Equals(programVolume, dataVolume, StringComparison.OrdinalIgnoreCase))
            Require(programVolume, checked(staging + dataBytes));
        else
        {
            Require(programVolume, staging);
            Require(dataVolume, dataBytes);
        }
    }

    private void Require(string volume, long bytes)
    {
        var required = checked(bytes + Reserve);
        var free = available(volume);
        if (free < required)
            throw new IOException($"Worker 升级磁盘空间不足。卷 {volume} 需要 {required:N0} 字节，可用 {free:N0} 字节。");
    }
}
