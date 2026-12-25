using System.Text.Json;
using CRS.Installer.Core.Packages;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Core.Transactions;

public sealed record MaintenanceItem(string Name, string State, string Reason, long Bytes = 0, DateTimeOffset? Due = null);
public sealed record MaintenanceResult(DateTimeOffset At, List<MaintenanceItem> Items)
{
    public long RemovedBytes => Items.Where(i => i.State == "Purged").Sum(i => i.Bytes);
    public long IsolatedBytes => Items.Where(i => i.State == "Quarantined").Sum(i => i.Bytes);
    public bool Retry => Items.Any(i => i.State == "Blocked");
}

/// <summary>调用方负责固定根、ACL、产品锁与系统占用校验。日志只能提供身份，不能指定删除路径。</summary>
public sealed partial class InstallationMaintenance
{
    private readonly string root, transactions, quarantine, ledger;
    private readonly DateTimeOffset now;
    private readonly bool execute;
    private readonly Func<string,string> inspect;
    private readonly Action<string>? checkpoint;
    private readonly CancellationToken token;
    private readonly List<MaintenanceItem> items = [];
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);
    private sealed record DesktopProof(int Format, InstallationJournalEntry Journal, string ReceiptHash);
    private sealed record Payload(int Format, Guid TransactionId, string Version, string ArchiveSha256,
        Dictionary<string,string> Files);
    private sealed record Candidate(string Id, string Name, string Path, string Proof, Dictionary<string,string> Files);

    public InstallationMaintenance(string program, string protectedLedger, bool execute,
        Func<string,string> inspect, DateTimeOffset now, CancellationToken token, Action<string>? checkpoint = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(program));
        var parent = Path.GetDirectoryName(root)!;
        var product = Path.GetFileName(root);
        if (product is not ("Background" or "Desktop")) throw new InvalidDataException("未知安装产品。");
        transactions = Child(parent, "Maintenance/" + product);
        quarantine = Child(parent, "Maintenance/Quarantine/" + product);
        ledger = Path.GetFullPath(protectedLedger);
        RejectLinks(ledger);
        this.inspect = inspect;
        this.execute = execute;
        this.now = now;
        this.token = token;
        this.checkpoint = checkpoint;
    }

    // 当前日志会被下一次安装覆盖。在锁内绑定事务与逐文件回执，历史事件日志不作为执行凭据。
    public static void RememberDesktop(string root, InstallationJournalEntry? journal)
    {
        if (journal is not { Product: "CRS.Desktop.Wpf", Stage: InstallationStage.Committed or InstallationStage.RolledBack }) return;
        try
        {
            var scope = TransactionProgramRoot(root, journal.TransactionId);
            var receipt = Child(scope, "payload.json");
            var proof = Child(scope, "terminal.json");
            if (File.Exists(receipt) && !File.Exists(proof))
                WriteNewJson(proof, new DesktopProof(1, journal, Hash(receipt)));
        }
        catch (Exception e) when (Expected(e)) { Console.Error.WriteLine("桌面维护凭据留待补录：" + e.GetType().Name); }
    }

    public static void RememberWorker(string root, WorkerUpgradeRecord? journal)
    {
        if (journal is not { Stage: "Committed", ProgramLayout: 1 }) return;
        try
        {
            var scope = TransactionProgramRoot(root, Guid.ParseExact(journal.Id, "N"));
            var proof = Child(scope, "terminal.json");
            if (Directory.Exists(Child(scope, "previous")) && !File.Exists(proof)) WriteNewJson(proof, journal);
        }
        catch (Exception e) when (Expected(e)) { Console.Error.WriteLine("后台维护凭据留待补录：" + e.GetType().Name); }
    }

    private static T Read<T>(string path, long limit = 32 * 1024 * 1024)
    {
        RejectLinks(path);
        using var input = File.OpenRead(path);
        if (input.Length == 0 || input.Length > limit) throw new InvalidDataException("维护凭据大小异常。");
        return JsonSerializer.Deserialize<T>(input) ?? throw new InvalidDataException("维护凭据为空。");
    }

    private static bool Expected(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or FormatException or ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException;

    private IEnumerable<(string Id,string Path)> Transactions()
    {
        if (!Directory.Exists(transactions)) yield break;
        foreach (var path in Directory.EnumerateDirectories(transactions))
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileName(path);
            if (!Guid.TryParseExact(id,"N",out var guid) || guid == Guid.Empty || guid.ToString("N") != id)
            {
                items.Add(new(id,"Review","未知事务目录"));
                continue;
            }
            RejectLinks(path);
            yield return (id,path);
        }
    }

    public MaintenanceResult Desktop(Func<string,bool> shortcutMatches)
    {
        var active = new JsonInstallationJournal(root,"desktop-installation.json").ReadAsync(token).GetAwaiter().GetResult();
        if (active is not { Product: "CRS.Desktop.Wpf", Stage: InstallationStage.Committed } ||
            !InstalledDesktopVersions.TryParseVersion(active.CandidateVersion,out _) ||
            !shortcutMatches(Child(root,active.CandidateVersion)))
            throw new InvalidDataException("桌面版本未提交或快捷方式不一致。");

        var history = new List<(InstallationJournalEntry Journal,Payload Receipt,string Proof)>();
        foreach (var (id,scope) in Transactions())
        {
            var proofPath = Child(scope,"terminal.json");
            if (!File.Exists(proofPath)) { items.Add(new(id,"Review","旧事务缺少独立终态凭据")); continue; }
            var proof = Read<DesktopProof>(proofPath,32768);
            var j = proof.Journal;
            var receiptPath = Child(scope,"payload.json");
            if (proof.Format != 1 || j is not { SchemaVersion: 1, Product: "CRS.Desktop.Wpf" } ||
                j.TransactionId.ToString("N") != id || !InstalledDesktopVersions.TryParseVersion(j.CandidateVersion,out _) ||
                !Equal(Hash(receiptPath),proof.ReceiptHash) || j.UpdatedAt > active.UpdatedAt)
                throw new InvalidDataException("桌面终态凭据不一致。");
            var receipt = Read<Payload>(receiptPath);
            if (receipt.Format != 1 || receipt.TransactionId != j.TransactionId || receipt.Version != j.CandidateVersion ||
                receipt.ArchiveSha256 is not {Length:64} || !receipt.ArchiveSha256.All(Uri.IsHexDigit) ||
                !Equal(receipt.ArchiveSha256,j.CandidateManifestSha256) ||
                receipt.Files is not {Count: > 0 and <= 10000} || !receipt.Files.ContainsKey("CRS.Desktop.Wpf.exe"))
                throw new InvalidDataException("桌面载荷回执不一致。");
            history.Add((j,receipt,Hash(proofPath)));
        }
        var confirmed = history.Where(h=>h.Journal.Stage==InstallationStage.Committed)
            .OrderByDescending(h=>h.Journal.UpdatedAt).DistinctBy(h=>h.Receipt.Version).ToArray();
        if (confirmed.Length == 0 || confirmed[0].Journal != active)
            throw new InvalidDataException("缺少当前目标版本的已提交回执。");
        var retained = 0;
        foreach (var (j,receipt,proof) in confirmed)
        {
            var version = receipt.Version;
            var path = Child(root,version);
            var c = new Candidate(j.TransactionId.ToString("N"),version,path,proof,receipt.Files);
            if (retained < 2)
            {
                // 不把已隔离、残缺或含有新文件的版本计作可用上代。
                if (!Directory.Exists(path) || !Same(Inventory(path,false,token),receipt.Files))
                {
                    if (retained == 0) throw new InvalidDataException("当前桌面版本与回执不符。");
                    items.Add(new(version,"Review","历史版本不完整或已移走"));
                    continue;
                }
                items.Add(new(version,"Keep",retained++ == 0 ? "当前已提交版本" : "最近可用上代"));
            }
            else Consider(c);
        }
        foreach (var path in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(path);
            if (InstalledDesktopVersions.TryParseVersion(name,out _) && !confirmed.Any(x=>x.Receipt.Version==name))
                items.Add(new(name,"Review","历史版本待核验，不自动删除"));
        }
        foreach (var (j,receipt,proof) in history.Where(x=>x.Journal is { Stage: InstallationStage.RolledBack, IsRepair:false }))
        {
            var id = j.TransactionId.ToString("N");
            var name = receipt.Version + "/staged";
            if (now-j.UpdatedAt < Grace || j.UpdatedAt >= active.UpdatedAt)
                items.Add(new(name,"Keep","回滚观察期",0,j.UpdatedAt+Grace));
            else Consider(new(id,name,Child(transactions,id+"/staged"),proof,receipt.Files));
        }
        return new(now,items);
    }

    public async Task<MaintenanceResult> WorkerAsync(string data, Func<Task> verifyHealth)
    {
        var current = await new WorkerUpgradeJournalStore(data).ReadAsync(token);
        var first = await new JsonInstallationJournal(data).ReadAsync(token);
        if (first is { Stage: not (InstallationStage.Committed or InstallationStage.RolledBack) } ||
            InstallationStateDetector.PathExists(Child(data,"maintenance/cold-recovery.json")))
            throw new InvalidDataException("首装未结束或正在冷恢复。");
        if (current is null && first?.Stage==InstallationStage.Committed)
            return new(now,[new("Background","Keep","首装尚无上代")]);
        if (current is not { Stage:"Committed", ProgramLayout:1 })
            throw new InvalidDataException("当前升级未提交或程序布局需要人工检查。");
        var verifier = new WorkerPackageVerifier();
        async Task Verify(string path,string digest,string version)
        {
            var verified = await verifier.VerifyAsync(path,digest,token);
            if (!verified.IsValid || verified.Manifest?.Version != version)
                throw new InvalidDataException("Worker 发行指纹或文件不一致。");
        }
        await Verify(root,current.CandidateReleaseHash,current.CandidateVersion);
        await Verify(Paths(root,current).Previous,current.PreviousReleaseHash,current.PreviousVersion);
        await verifyHealth();
        items.Add(new(current.CandidateVersion,"Keep","当前 Worker"));
        items.Add(new(current.PreviousVersion,"Keep","最近可用上代"));
        foreach (var (id,scope) in Transactions())
        {
            if (current.Id == id) continue;
            var proof = Child(scope,"terminal.json");
            var archive = Child(data,"maintenance/"+id+".json");
            if (!File.Exists(proof) || !File.Exists(archive))
            {
                items.Add(new(id,"Review","缺少已提交的后台归档或独立终态凭据"));
                continue;
            }
            var past = Read<WorkerUpgradeRecord>(proof,16384);
            if (past is not { Format:1, Stage:"Committed", ProgramLayout:1, NewFactsPossible:true } ||
                past.Id != id || past.UpdatedUtc >= current.UpdatedUtc || past != Read<WorkerUpgradeRecord>(archive,16384))
            {
                items.Add(new(id,"Review","后台归档证据不一致"));
                continue;
            }
            var previous = Paths(root,past).Previous;
            if (Directory.Exists(previous))
            {
                await Verify(previous,past.PreviousReleaseHash,past.PreviousVersion);
                Consider(new(id,past.PreviousVersion+"/previous",previous,Hash(proof),Inventory(previous,false,token)));
            }
            else Consider(new(id,past.PreviousVersion+"/previous",previous,Hash(proof),[]));
        }
        return new(now,items);
    }
}
