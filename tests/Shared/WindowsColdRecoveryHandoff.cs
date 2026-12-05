using System.Security.Cryptography;
using System.Text;

internal sealed record WindowsColdRecoveryHandoff(int Format, Guid BundleId, string SourceReleaseSha256, string TransferSha256)
{
    internal const string MetadataName = "handoff.json";
    internal const string TransferName = "windows-transfer.crsw";

    // 仅供空白隔离库生成的合成档案。两个 CI 主机独立得出此值，无需上传恢复秘密。
    internal static byte[] FixtureSecret(Guid bundleId) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"CRS.Worker.CI/SyntheticFixture/v1/{bundleId:D}"));
}
