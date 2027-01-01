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
            "stage" or "verify" => Path.Combine(home, "restore"),
            _ => throw new ArgumentException()
        };
        try
        {
            Task<WindowsSnapshotFacts> Verify(string release) => WindowsRecoveryStaging.VerifyAsync(root, info.BundleId,
                info.SourceReleaseSha256, release, secret, token);
            Task<WindowsSnapshotFacts> Stage() => WindowsRecoveryStaging.StageAsync(input, root, info.BundleId,
                info.SourceReleaseSha256, target, secret, token, mode == "cut" ? () => Environment.Exit(73) : null);
            if (mode == "wrong") secret[0] ^= 1;
            try
            {
                if (mode == "interrupted")
                {
                    await Verify(target);
                    throw new Exception("中断后错误接受暂存。");
                }
                if (mode == "verify")
                {
                    try { await Verify(new string('0', 64)); throw new Exception("接受了错误目标版本。"); }
                    catch (CryptographicException) { }
                    try { await Stage(); throw new Exception("允许覆盖暂存。"); }
                    catch (IOException) when (Directory.Exists(Path.Combine(root, "verified"))) { }
                }
                var facts = mode == "verify" ? await Verify(target) : await Stage();
                if (mode is not ("stage" or "verify") || facts is not { TaskPlans: 1, EnabledPlans: 1,
                    BudgetRows: 1, PostLeads: 1, MarketFetches: 1, UnresolvedEvidenceHashes: 0, MarketSourcePolicyRows: 1 })
                    throw new InvalidDataException("合成业务对账不符。");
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
