using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Transactions;

/// <summary>Space still needed after extraction. The current program is retained by rename on its own volume.</summary>
public sealed class UpgradeSpacePreflight(Func<string, long>? availableBytes = null)
{
    private const long Reserve = 64L * 1024 * 1024;
    private readonly Func<string, long> available = availableBytes ?? (root => new DriveInfo(root).AvailableFreeSpace);

    public void Check(string program, string data, PackageVerificationResult candidate, CancellationToken ct = default)
    {
        var snapshot = UpgradeFiles.LiveBytes(data, ct);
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
