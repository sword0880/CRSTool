using System.Text.Json;
using CRS.Installer.Core.Packages;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Core.Transactions;

/// <summary>仅用于已由旧回执和回滚日志确认的 Desktop 暂存载荷。空目录无文件标记。</summary>
public interface ILegacyDesktopStageInspector
{
    (string Identity, bool? Marked) InspectStage(string path);
    void VerifyStageFile(string path, bool marked);
}

public sealed record MaintenanceItem(string Name, string State, string Reason, long Bytes = 0, DateTimeOffset? Due = null);
public sealed record MaintenanceResult(DateTimeOffset At, List<MaintenanceItem> Items)
{
    public long RemovedBytes => Items.Where(i => i.State == "Purged").Sum(i => i.Bytes);
    public long MetadataBytes => Items.Where(i => i.State == "Cleaned").Sum(i => i.Bytes);
    public long IsolatedBytes => Items.Where(i => i.State == "Quarantined").Sum(i => i.Bytes);
    public bool Retry => Items.Any(i => i.State is "Blocked" or "Deferred");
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
    private sealed record Candidate(string Id, string Name, string Path, string Proof, Dictionary<string,string> Files,
        bool AllowSubset = false, bool RolledBack = false, bool LegacyStage = false);
    private readonly ILegacyDesktopStageInspector? stageInspector;
    private readonly Func<DateTimeOffset> isolationTime;
    private readonly Action<string>? protectEvidence;
    private readonly int batchSize;
    private int processed;

    private bool Defer(string name)
    {
        if (!execute || processed<batchSize) return false;
        items.Add(new(name,"Deferred","本轮已达处理上限，下一轮继续"));
        return true;
    }

    public InstallationMaintenance(string program, string protectedLedger, bool execute,
        Func<string,string> inspect, DateTimeOffset now, CancellationToken token, Action<string>? checkpoint = null,
        Action<string>? protectEvidence = null, int batchSize = 2, Func<DateTimeOffset>? isolationTime = null,
        ILegacyDesktopStageInspector? stageInspector = null, Action<string,bool>? inspectMetadata = null)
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
        this.stageInspector = product=="Desktop" ? stageInspector : null;
        this.inspectMetadata = inspectMetadata;
        this.isolationTime = isolationTime ?? (()=>now);
        this.token = token;
        this.checkpoint = checkpoint;
        this.protectEvidence = protectEvidence;
        this.batchSize = batchSize>0 ? batchSize : throw new ArgumentOutOfRangeException(nameof(batchSize));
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

    public MaintenanceResult Desktop(Func<string,bool> shortcutMatches) => DesktopCore(shortcutMatches, null);

    // Windows 自动清理只在当前程序已启动、入口与完整载荷均验证后收敛到一版。
    public MaintenanceResult DesktopCurrentOnly(Func<string,bool> shortcutMatches) =>
        DesktopCore(shortcutMatches, null, retainCurrentOnly: true);

    private MaintenanceResult DesktopCore(Func<string,bool> shortcutMatches, Action<InstallationJournalEntry,InstallationJournalEntry?>? select,
        bool retainCurrentOnly = false)
    {
        var active = new JsonInstallationJournal(root,"desktop-installation.json").ReadAsync(token).GetAwaiter().GetResult();
        if (active is not { Product: "CRS.Desktop.Wpf", Stage: InstallationStage.Committed } ||
            !InstalledDesktopVersions.TryParseVersion(active.CandidateVersion,out _))
            throw new InvalidDataException("桌面版本未提交或快捷方式不一致。");
        var pointsToLatest = shortcutMatches(Child(root,active.CandidateVersion));
        var restored = pointsToLatest ? null : ReadDefaultRollback(active);

        var legacy = new List<(string Id,string Path)>();
        var history = new List<(InstallationJournalEntry Journal,Payload Receipt,string Proof)>();
        foreach (var (id,scope) in Transactions())
        {
            if (id!=active.TransactionId.ToString("N") && VacantTransaction(id,scope)) continue;
            var proofPath = Child(scope,"terminal.json");
            if (!File.Exists(proofPath)) { legacy.Add((id,scope)); continue; }
            var proof = Read<DesktopProof>(proofPath,32768);
            var j = proof.Journal;
            var receiptPath = Child(scope,"payload.json");
            if (j!=null && j.TransactionId.ToString("N")==id && j.TransactionId!=active.TransactionId &&
                j.UpdatedAt<active.UpdatedAt && !File.Exists(receiptPath) &&
                ResumeDesktopRecord(id,scope,proofPath,j)) continue;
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
        var committed = history.Where(h=>h.Journal.Stage==InstallationStage.Committed)
            .OrderByDescending(h=>h.Journal.UpdatedAt).DistinctBy(h=>h.Receipt.Version).ToArray();
        if (committed.Length == 0 || committed[0].Journal != active)
            throw new InvalidDataException("缺少当前目标版本的已提交回执。");

        // 先确定完整、已启动且不同于当前版本的回退目标，再允许任何隔离操作。
        // 首次升级、连续提前退出及旧安装器无回执时，宁可多留版本。
        var current = committed[0].Receipt;
        if (select is null && !Same(Inventory(Child(root,current.Version),false,token), current.Files))
            throw new InvalidDataException("当前桌面版本与回执不符。");
        items.Add(new(current.Version,"Keep","当前已提交版本"));
        var confirmedCurrent = retainCurrentOnly && pointsToLatest && select is null &&
            HasDesktopStartup(active, committed[0].Proof);
        string? rollback = null;
        InstallationJournalEntry? fallback = null;
        string? previous = null;
        var candidates = new List<Candidate>();
        foreach (var (j,receipt,proof) in committed.Skip(1))
        {
            var version = receipt.Version;
            var path = Child(root,version);
            var started = rollback is null && HasDesktopStartup(j,proof);
            if (!confirmedCurrent && (previous is null || started))
            {
                if (!Directory.Exists(path) || !Same(Inventory(path,false,token),receipt.Files))
                {
                    items.Add(new(version,"Review","历史版本不完整或已移走"));
                    continue;
                }
                previous ??= version;
                if (started) { rollback = version; fallback = j; }
                items.Add(new(version,"Keep",started ? (restored is null ? "最近已验证启动的回退版本" : "已回退的默认启动版本") : "最近完整上代，启动待确认"));
            }
            else candidates.Add(new(j.TransactionId.ToString("N"),version,path,proof,receipt.Files));
        }
        // 默认启动版本与最新安装事务分开记录。只有受保护的回退记录与实际快捷方式都匹配才允许清理。
        if (!pointsToLatest && (fallback is null || restored?.Target != fallback.TransactionId ||
            !shortcutMatches(Child(root,fallback.CandidateVersion))))
            throw new InvalidDataException("开始菜单目标与已确认的回退版本不一致。");
        if (select is not null)
        {
            select(active, fallback);
            return new(now,items);
        }
        foreach (var candidate in candidates)
        {
            if (!confirmedCurrent && rollback is null) items.Add(new(candidate.Name,"Keep","缺少已确认启动的回退版本"));
            else Consider(candidate);
        }
        LegacyDesktop(legacy, history.Select(x=>x.Receipt.Version).ToHashSet(),active,confirmedCurrent || rollback is not null);
        foreach (var path in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(path);
            if (InstalledDesktopVersions.TryParseVersion(name,out _) && !committed.Any(x=>x.Receipt.Version==name) &&
                !items.Any(i=>i.Name==name))
                items.Add(new(name,"Review","历史版本待核验，不自动删除"));
        }
        foreach (var (j,receipt,proof) in history.Where(x=>x.Journal is { Stage: InstallationStage.RolledBack, IsRepair:false }))
        {
            var id = j.TransactionId.ToString("N");
            var name = receipt.Version + "/staged";
            if (j.UpdatedAt >= active.UpdatedAt)
                items.Add(new(name,"Keep","尚无后续已提交版本"));
            else Consider(new(id,name,Child(transactions,id+"/staged"),proof,receipt.Files,RolledBack:true));
        }
        CleanupMetadata(active.TransactionId.ToString("N"),confirmedCurrent || rollback is not null);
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
        foreach (var id in WorkerTransactions(data))
        {
            if (id==current.Id || id==first?.TransactionId.ToString("N")) continue;
            try
            {
                var scope = Child(transactions,id);
                if (Directory.Exists(scope) && VacantTransaction(id,scope)) continue;
                var proof = Child(scope,"terminal.json");
                var archive = Child(data,"maintenance/"+id+".json");
                if (!File.Exists(archive))
                {
                    items.Add(new(id,"Review","缺少后台归档"));
                    continue;
                }
                protectEvidence?.Invoke(archive);
                var past = Read<WorkerUpgradeRecord>(archive,16384);
                WorkerUpgradeJournalStore.Validate(past);
                if (past.Id!=id || past.UpdatedUtc==default || past.UpdatedUtc>=current.UpdatedUtc ||
                    past.Stage is not ("Committed" or "RolledBack"))
                    throw new InvalidDataException();
                bool legacy = !File.Exists(proof);
                if (!legacy && (past.ProgramLayout!=1 || past!=Read<WorkerUpgradeRecord>(proof,16384)))
                    throw new InvalidDataException();
                var paths = Paths(root,past);
                var rolledBack = past.Stage=="RolledBack";
                var staged = Directory.Exists(paths.Stage);
                var failed = Directory.Exists(paths.Failed);
                var previous = Directory.Exists(paths.Previous);
                var ledgerFile = Child(ledger,id+".json");
                bool tracked = File.Exists(ledgerFile);
                if (!previous && !staged && !failed && !Directory.Exists(scope) &&
                    !Directory.Exists(Child(quarantine,id)) && tracked &&
                    Read<Ticket>(ledgerFile) is { State:"Purged" } completed && completed.Id==id)
                    continue;
                if ((rolledBack && (previous || staged && failed)) || (!rolledBack && (staged || failed)) ||
                    (past.ProgramLayout==null && Directory.Exists(scope)))
                    throw new InvalidDataException();
                if (!previous && !staged && !failed && !tracked && !Directory.Exists(Child(quarantine,id)))
                {
                    if (Directory.Exists(scope)) items.Add(new(id,"Review","历史程序不在原位置且无隔离记录"));
                    continue;
                }
                // 回滚后只认当时的候选版本。隔离后用账本区分两个固定位置，不接受外部路径。
                var useStage = rolledBack && (staged || (!failed && tracked &&
                    Read<Ticket>(ledgerFile).Name==past.CandidateVersion+"/staged"));
                var path = !rolledBack ? paths.Previous : useStage ? paths.Stage : paths.Failed;
                var version = rolledBack ? past.CandidateVersion : past.PreviousVersion;
                var name = version+(!rolledBack ? "/previous" : useStage ? "/staged" : "/failed");
                if (Directory.Exists(path))
                {
                    if (Defer(name)) continue;
                    await Verify(path,rolledBack ? past.CandidateReleaseHash : past.PreviousReleaseHash,version);
                }
                else if (tracked && !rolledBack && Directory.Exists(Child(quarantine,id)) &&
                    Read<Ticket>(ledgerFile) is { State:"Quarantined", Observe:false })
                {
                    // 旧账本没有等待策略。释放前用独立归档再核对隔离中的完整 Worker。
                    if (Defer(name)) continue;
                    await Verify(Child(quarantine,id),past.PreviousReleaseHash,version);
                }
                Consider(new(id,name,path,Hash(legacy ? archive : proof),
                    Directory.Exists(path) ? Inventory(path,false,token) : [],RolledBack:rolledBack));
            }
            catch (Exception e) when (Expected(e))
            {
                items.Add(new(id,e is IOException ? "Blocked" : "Review","后台归档、版本或文件无法核验"));
            }
        }
        CleanupMetadata(current.Id,true,first?.TransactionId.ToString("N"));
        return new(now,items);
    }
}
