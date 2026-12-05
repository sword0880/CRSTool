using System.Security.Cryptography;
using System.Text.Json;
using CRS.Common.Integrity;
using CRS.IO;
using CRS.Worker.Service.Linux;
using static WindowsSnapshotAuditChecks;

internal static class WindowsHandoffFixtureChecks
{
    internal static async Task RunAsync(string artifact, string target, string fingerprint, string output, CancellationToken token)
    {
        artifact = PhysicalPathGuard.RejectLinks(artifact);
        target = PhysicalPathGuard.RejectLinks(target);
        output = PhysicalPathGuard.RejectLinks(output);
        if (Path.Exists(output)) throw new IOException("恢复试运行夹具必须使用新目录。");
        WindowsSnapshotAudit.RequireEntries(artifact, [WindowsColdRecoveryHandoff.TransferName, WindowsColdRecoveryHandoff.MetadataName]);
        var metadata = JsonSerializer.Deserialize<WindowsColdRecoveryHandoff>(
            await WindowsSnapshotAudit.ReadMetadataAsync(artifact, WindowsColdRecoveryHandoff.MetadataName, 1024, token));
        if (metadata is not { Format: 1 } || metadata.BundleId == Guid.Empty ||
            !ContentFingerprint.IsSha256Hex(metadata.SourceReleaseSha256) || !ContentFingerprint.IsSha256Hex(metadata.TransferSha256))
            throw new InvalidDataException("Windows 合成档案交接清单无效。");

        var scratch = Directory.CreateTempSubdirectory("crs-windows-handoff-").FullName;
        var secret = WindowsColdRecoveryHandoff.FixtureSecret(metadata.BundleId);
        try
        {
            var received = PrivateDirectory(Path.Combine(scratch, "received"));
            var transfer = Path.Combine(received, WindowsColdRecoveryHandoff.TransferName);
            var original = PhysicalPathGuard.Child(artifact, WindowsColdRecoveryHandoff.TransferName);
            WindowsSnapshotAudit.RequireEntry(original, directory: false);
            File.Copy(original, transfer);
            await using (var input = File.OpenRead(transfer))
                if (!Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(metadata.TransferSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Windows 合成档案与交接指纹不符。");

            var staging = PrivateDirectory(Path.Combine(scratch, "staging"));
            var id = metadata.BundleId;
            var release = metadata.SourceReleaseSha256;
            var receipt = OperatingSystem.IsLinux()
                ? await ReadCommandAsync<WindowsSnapshotStageReceipt>(target, secret, token, "--stage-windows-transfer",
                    transfer, id.ToString("D"), release, staging, fingerprint)
                : await WindowsSnapshotStaging.StageTransferAsync(transfer, id, release, staging, target, fingerprint, secret, token);
            RequireSourceFacts(receipt);

            var staged = Path.Combine(staging, id.ToString("N"));
            if (OperatingSystem.IsWindows())
            {
                // Windows 可执行相同的解包及对账代码，真实 systemd 凭据和首次启动由 Linux 验收。
                var preview = PrivateDirectory(Path.Combine(scratch, "preview"));
                var prepared = await WindowsRestoreMaterializer.PrepareAsync(staged, id, release, preview, target, fingerprint, secret,
                    (key, path, cancellation) =>
                    {
                        VerifyInterruptedWork(preview, key);
                        VerifyRestoredFailureNotice(preview, key);
                        return File.WriteAllTextAsync(path, "synthetic protector", cancellation);
                    }, token);
                if (prepared.Staging != receipt || prepared.RestoredFacts != (receipt.SourceAudit.Facts with { EnabledPlans = 0, PendingCommands = 0 }))
                    throw new InvalidDataException("Windows 合成档案经恢复准备后的历史对账不符。");
            }
            await WriteServiceFixtureAsync(output, staged, id, release, secret, token);
            Console.WriteLine("Windows 实际冷备进程生成的合成档案已经目标验证入口接受，对账通过。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            Directory.Delete(PhysicalPathGuard.RejectLinks(scratch), recursive: true);
        }
    }

    private static void RequireSourceFacts(WindowsSnapshotStageReceipt receipt)
    {
        if (receipt.SourceAudit is not { Files: 6, VerifiableRawFiles: 1,
            Facts: { TaskPlans: 1, EnabledPlans: 1, PendingCommands: 2, ExecutionRows: 2, BudgetRows: 1,
                Authors: > 0, PostLeads: 1, MarketFetches: 1, UnresolvedEvidenceHashes: 0, MarketSourcePolicyRows: 1 } })
            throw new InvalidDataException("Windows 合成档案未保留约定的计划、回执、线索及原件。");
    }
}
