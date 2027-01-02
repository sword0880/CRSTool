using System.Text.Json;
using System.Text.Json.Serialization;
using CRS.Domain.Performance;
using CRS.Infrastructure;

// 仅给联合恢复验收子进程使用。只在既有的随机临时根内操作固定名称的合成保险库。
internal static class JointVaultFixture
{
    private const string Password = "Synthetic-Joint-Vault-2027!";
    private const string RestoredPassword = "Synthetic-Joint-Restored-2027!";

    internal static async Task RunAsync(Guid id, string phase)
    {
        var root = Path.Combine(Path.GetTempPath(), "CRS.Activation-" + id.ToString("N"));
        if (!Directory.Exists(root) || id == Guid.Empty) throw new InvalidDataException();
        var archive = Path.Combine(root, "vault.crsbak");
        var source = Path.Combine(root, "source-vault");
        var pending = Path.Combine(root, "cut", "pending", "desktop");
        var active = Path.Combine(root, "cut", "active", "desktop");
        var account = id.ToString("N");
        using var vault = new VaultManager();
        switch (phase)
        {
            case "create":
                await vault.CreateAsync(source, Password);
                await TestStores.Enroll(vault);
                var first = new DateOnly(2024, 12, 31);
                var last = new DateOnly(2025, 12, 31);
                ValuationSnapshot Nav(string row, DateOnly day, decimal cash) =>
                    new(row, account, new(day.ToDateTime(new(23, 59, 59)), TimeSpan.Zero), day,
                        ValuationMoment.EndOfDay, [new("Cash", "USD", cash)], new("SYNTHETIC", row), PerformanceQuality.Verified);
                var data = new PerformanceData
                {
                    Accounts = [new(account, "IBKR", "合成联合恢复", "USD", first)],
                    Valuations = [Nav("OPEN", first, 10000), Nav("END", last, 11000)],
                    Coverage = [new(account, first, last, true, new("SYNTHETIC", "coverage"), IncomeComplete:true, CostsComplete:true)]
                };
                var cases = vault.CreatePerformanceUseCases(false);
                Require(await cases.ImportManualAsync(JsonSerializer.Serialize(data,
                    new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } })));
                var run = await cases.CalculateAsync(new([account], first, last, "USD"));
                Require(run.Result.Metrics.Single(m => m.Id == "Profit").Value == 1000);
                await File.WriteAllTextAsync(Path.Combine(root, "run-id"), run.Id);
                // 在真实在线备份步进后注入磁盘满错误，确认未发布容器、未遗留快照，再用相同路径重试。
                var hit = false;
                try
                {
                    await vault.BackupCoreAsync(archive, default, _ =>
                    {
                        hit = true;
                        throw new IOException("Synthetic disk full", unchecked((int)0x80070070));
                    });
                    throw new Exception("故障备份返回成功。");
                }
                catch (IOException e) when (hit && (e.HResult & 65535) == 112) { }
                Require(!File.Exists(archive) && !Directory.EnumerateFiles(source, ".backup-*").Any());
                await vault.BackupAsync(archive);
                break;
            case "restore-cut":
                await vault.RestoreAsync(archive, pending, Password, false, RestoredPassword);
                Environment.Exit(78);
                break;
            case "pending":
            case "active":
            case "source":
                // 身份验证写入的状态仅落在复验副本，不改写待切换或已提交的目录。
                var origin = phase switch { "source" => source, "pending" => pending, _ => active };
                var check = Directory.CreateDirectory(Path.Combine(root, "check-" + Guid.NewGuid().ToString("N"))).FullName;
                foreach (var file in Directory.EnumerateFiles(origin))
                    File.Copy(file, Path.Combine(check, Path.GetFileName(file)));
                await vault.UnlockAsync(check, phase == "source" ? Password : RestoredPassword);
                await TestStores.Authenticate(vault);
                var history = vault.CreatePerformanceUseCases(false);
                var saved = await history.OpenRunAsync(await File.ReadAllTextAsync(Path.Combine(root, "run-id")));
                Require(saved.Input.Accounts.Single().Id == account && saved.Result.Metrics.Single(m => m.Id == "Profit").Value == 1000);
                var replay = await history.ReplayAsync(saved.Id);
                Require(replay.ParentId == saved.Id && replay.InputHash == saved.InputHash &&
                    JsonSerializer.Serialize(replay.Result) == JsonSerializer.Serialize(saved.Result));
                break;
            default: throw new ArgumentException("未知联合验收阶段。");
        }
    }

    private static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException("合成保险库的冻结输入、金额或备份状态不符。");
    }
}
