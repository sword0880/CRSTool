using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Core.Transactions;

public sealed partial class InstallationMaintenance
{
    private sealed record StartupProof(int Format, Guid TransactionId, string Version, string TerminalHash, int ProcessId);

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
