using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text.Json;
using CRS.Worker.Service;

// 仅用于一次性 Windows 验收机。没有实际 Worker 的调度、联网和激活入口。
internal sealed class WindowsStageProbe : ServiceBase
{
    private readonly string home, hash;
    internal WindowsStageProbe(string home, string hash)
    {
        ServiceName = "CRSBackgroundService";
        AutoLog = false;
        this.home = home;
        this.hash = hash;
    }

    protected override void OnStart(string[] args)
    {
        _ = Task.Run(async () =>
        {
            var result = Path.Combine(home, "status", "result");
            try
            {
                await RunProbe(args.Single());
                File.WriteAllText(result, "PASS");
            }
            catch (Exception ex)
            {
                File.WriteAllText(result, ex.GetType().Name + " " + ex.HResult + " " + ex.Message + " " + ex.StackTrace);
            }
            finally { Stop(); }
        });
    }

    private async Task RunProbe(string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var json = File.ReadAllBytes(Path.Combine(home, WindowsColdRecoveryHandoff.MetadataName));
        if (Convert.ToHexString(SHA256.HashData(json)) != hash) throw new InvalidDataException("来源不符。");
        var info = JsonSerializer.Deserialize<WindowsColdRecoveryHandoff>(json)!;
        using var input = File.OpenRead(Path.Combine(home, WindowsColdRecoveryHandoff.TransferName));
        if (info.Format != 1 || Convert.ToHexString(SHA256.HashData(input)) != info.TransferSha256) throw new InvalidDataException();
        input.Position = 0;
        var secret = WindowsColdRecoveryHandoff.FixtureSecret(info.BundleId);
        var target = File.ReadAllText(Path.Combine(home, "target.txt")).Trim();
        var root = mode switch {
            "cut" or "interrupted" => Path.Combine(home, "cut"),
            "wrong" => Path.Combine(home, "wrong"),
            "full" => @"R:\CRS-Stage",
            "retry" or "verify-retry" => @"R:\CRS-Retry",
            "committed-cut" or "missing-key" or "missing-receipt" or "verify" or
            "activation-full" or "activation-prepare" or "activation-cut" or "activation-verify" => Path.Combine(home, "restore"),
            _ => throw new ArgumentException()
        };
        try
        {
            Task<WindowsSnapshotFacts> Verify(string release) => WindowsRecoveryStaging.VerifyAsync(root, info.BundleId,
                info.SourceReleaseSha256, release, secret, token);
            Task<WindowsSnapshotFacts> Stage() => WindowsRecoveryStaging.StageAsync(input, root, info.BundleId,
                info.SourceReleaseSha256, target, secret, token, mode == "cut" ? () => Environment.Exit(73) : null);
            if (mode.StartsWith("activation-", StringComparison.Ordinal))
            {
                // 真实服务身份先复验原暂存。激活副本仅允许写到本次验收的独立虚拟盘。
                var before = await Verify(target);
                var verified = Path.Combine(root, "verified");
                var output = mode == "activation-full" ? @"R:\ActivationFull" : @"R:\ActivationRetry";
                var request = Guid.ParseExact(File.ReadAllText(Path.Combine(home, "activation-request.txt")).Trim(), "N");
                var digest = await WindowsSnapshotFormat.HashFileAsync(Path.Combine(verified, WindowsSnapshotFormat.Manifest), token);
                var approval = new WindowsActivationChecks.Approval(request, info.BundleId, info.SourceReleaseSha256,
                    target, Convert.ToHexString(digest), before);
                if (mode == "activation-verify")
                {
                    await WindowsActivationChecks.VerifyAsync(output, approval, secret, false, token);
                    return;
                }
                if (mode == "activation-cut")
                {
                    await WindowsActivationChecks.PromoteAsync(output, approval, secret, false, token);
                    Environment.Exit(77);
                }
                var local = ServiceKey.OpenExisting(Path.Combine(verified, "target-key"));
                try
                {
                    await WindowsActivationChecks.PrepareAsync(verified, output, approval, approval, local, secret, false, token);
                    if (mode == "activation-full") throw new Exception("未触发激活副本写满。");
                }
                catch (IOException ex) when (mode == "activation-full" && (ex.HResult & 65535) is 39 or 112) { }
                finally { CryptographicOperations.ZeroMemory(local); }
                if (Path.Exists(Path.Combine(output, "active"))) throw new Exception("授权切换前副本已生效。");
                return;
            }
            if (mode == "wrong") secret[0] ^= 1;
            try
            {
                if (mode == "interrupted")
                {
                    await Verify(target);
                    throw new Exception("中断后错误接受暂存。");
                }
                if (mode is "missing-key" or "missing-receipt")
                {
                    var path = Path.Combine(root, "verified", mode == "missing-key" ? @"target-key\service-key.dpapi" : "receipt.bin");
                    try { await Verify(target); }
                    catch (FileNotFoundException e) when (string.Equals(e.FileName, path, StringComparison.OrdinalIgnoreCase) &&
                        !Path.Exists(path) && File.Exists(path + ".held")) { return; }
                    throw new Exception("缺少目标密钥或回执时仍接受暂存。");
                }
                var verifying = mode is "verify" or "verify-retry";
                if (verifying)
                {
                    try { await Verify(new string('0', 64)); throw new Exception("接受了错误目标版本。"); }
                    catch (CryptographicException) { }
                    try { await Stage(); throw new Exception("允许覆盖暂存。"); }
                    catch (IOException) when (Directory.Exists(Path.Combine(root, "verified"))) { }
                }
                var facts = verifying ? await Verify(target) : await Stage();
                if ((!verifying && mode is not ("committed-cut" or "retry")) || facts is not { TaskPlans: 1, EnabledPlans: 1,
                    BudgetRows: 1, PostLeads: 1, MarketFetches: 1, UnresolvedEvidenceHashes: 0, MarketSourcePolicyRows: 1 })
                    throw new InvalidDataException("合成业务对账不符。");
                // 目录已提交、调用方还未收到结果。下一进程只能凭原暂存复验。
                if (mode == "committed-cut") Environment.Exit(74);
            }
            catch (InvalidDataException) when (mode == "interrupted" && Directory.Exists(Path.Combine(root, "pending"))) { }
            catch (CryptographicException) when (mode == "wrong") { }
            catch (IOException ex) when (mode == "full" && (ex.HResult & 65535) is 39 or 112) { }
            if (mode is "wrong" or "full" or "interrupted" && Directory.Exists(Path.Combine(root, "verified")))
                throw new Exception("失败后出现可用暂存。");
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
