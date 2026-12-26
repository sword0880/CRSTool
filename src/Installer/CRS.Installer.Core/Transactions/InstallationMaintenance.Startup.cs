using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Core.Transactions;

public sealed partial class InstallationMaintenance
{
    private sealed record StartupProof(int Format, Guid TransactionId, string Version, string TerminalHash, int ProcessId);
    private sealed record DefaultRollback(int Format, Guid Failed, Guid Target);

    private string DefaultFile => Child(root,"maintenance/desktop-default.json");

    private DefaultRollback ReadDefaultRollback(InstallationJournalEntry active)
    {
        if (!File.Exists(DefaultFile)) throw new InvalidDataException("开始菜单不指向当前安装，缺少回退记录。");
        protectEvidence?.Invoke(DefaultFile);
        var receipt = Read<DefaultRollback>(DefaultFile, 4096);
        if (receipt.Format != 1 || receipt.Failed != active.TransactionId || receipt.Target == Guid.Empty)
            throw new InvalidDataException("默认启动记录已过期。");
        return receipt;
    }

    // 管理器持有安装锁时调用。选择规则与维护保留规则共用，不能由调用方指定任意回退路径。
    public string PrepareDefaultRollback(Guid expected, string previousVersion, Func<string,bool> matches,
        Action<string> validateTarget)
    {
        if (execute || expected == Guid.Empty) throw new InvalidOperationException("回退不得执行清理。");
        string? target = null;
        DesktopCore(matches, (active, fallback) =>
        {
            if (active.TransactionId != expected || fallback is null || fallback.CandidateVersion != previousVersion ||
                fallback.UpdatedAt >= active.UpdatedAt || Version.Parse(previousVersion) >= Version.Parse(active.CandidateVersion))
                throw new InvalidOperationException("安装事务已变化或旧版缺少启动确认。");
            if (InstallationStateDetector.PathExists(Child(TransactionProgramRoot(root,expected),"startup.json")))
                throw new InvalidOperationException("新版已有启动凭据，拒绝自动回退。");
            target = Child(root,previousVersion);
            foreach (var entry in new[] { active, fallback })
            {
                var scope = TransactionProgramRoot(root,entry.TransactionId);
                protectEvidence?.Invoke(Child(scope,"terminal.json"));
                protectEvidence?.Invoke(Child(scope,"payload.json"));
            }
            validateTarget(target);
            if (matches(target)) return; // 中断后重试已完成的原子切换。
            if (!matches(Child(root,active.CandidateVersion))) throw new InvalidOperationException("开始菜单目标已变化。");
            // 先写意图，替换快捷方式为提交点。旧快捷方式仍在时清理继续按原版处理。
            var temporary = DefaultFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            WriteNewJson(temporary,new DefaultRollback(1,expected,fallback.TransactionId));
            File.Move(temporary,DefaultFile,true);
        });
        return target ?? throw new InvalidOperationException("未找到默认回退目标。");
    }

    /// <summary>仅由持有安装锁的管理器调用。终态摘要绑定安装日志、归档及逐文件清单。</summary>
    public static bool RecordDesktopStartup(string root, InstallationJournalEntry active,
        Func<string, DateTimeOffset, int?> observe, Action<string>? protect = null, CancellationToken token = default)
    {
        if (active is not { Product: "CRS.Desktop.Wpf", Stage: InstallationStage.Committed, SchemaVersion: 1 } ||
            !InstalledDesktopVersions.TryParseVersion(active.CandidateVersion, out _)) return false;
        var scope = TransactionProgramRoot(root, active.TransactionId);
        var marker = Child(scope, "startup.json");
        if (File.Exists(marker)) return false;
        var directory = Child(root, active.CandidateVersion);
        var executable = Child(directory, "CRS.Desktop.Wpf.exe");
        if (observe(executable, active.UpdatedAt) is not int pid || pid <= 0) return false;
        var terminal = Child(scope, "terminal.json");
        var payload = Child(scope, "payload.json");
        protect?.Invoke(terminal);
        protect?.Invoke(payload);
        var proof = Read<DesktopProof>(terminal, 32768);
        var receipt = Read<Payload>(payload);
        if (proof.Format != 1 || proof.Journal != active || !Equal(proof.ReceiptHash, Hash(payload)) ||
            receipt.Format != 1 || receipt.TransactionId != active.TransactionId ||
            receipt.Version != active.CandidateVersion || !Equal(receipt.ArchiveSha256, active.CandidateManifestSha256) ||
            receipt.Files is not { Count: > 0 and <= 10000 } || !receipt.Files.ContainsKey("CRS.Desktop.Wpf.exe") ||
            !Same(receipt.Files, Inventory(directory, false, token)))
            throw new InvalidDataException("启动进程的安装载荷无法核验。");
        WriteNewJson(marker, new StartupProof(1, active.TransactionId, active.CandidateVersion, Hash(terminal), pid));
        return true;
    }

    private bool HasDesktopStartup(InstallationJournalEntry journal, string terminalHash)
    {
        var marker = Child(TransactionProgramRoot(root, journal.TransactionId), "startup.json");
        if (!File.Exists(marker)) return false;
        protectEvidence?.Invoke(marker);
        var record = Read<StartupProof>(marker, 4096);
        if (record.Format != 1 || record.ProcessId <= 0 || record.TransactionId != journal.TransactionId ||
            record.Version != journal.CandidateVersion || !Equal(record.TerminalHash, terminalHash))
            throw new InvalidDataException("桌面启动确认与安装事务不匹配，已停止回收。");
        return true;
    }
}
