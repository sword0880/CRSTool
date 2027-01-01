using System.IO;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Transactions;

namespace CRS.DesktopClient.Services;

// 只返回固定分类及统计。文件名、账户路径和安装日志不进入页面或遥测。
internal sealed record StorageBucket(string Area, string Location, string Policy, bool Review, long Bytes, int Files)
{
    public string Size => $"{Bytes / 1048576d:N2} MiB · {Files:N0} 个文件";
    public string Status => Review ? "待核 · 保留" : "保护";
}

internal sealed record StorageInventory(DateTimeOffset At, IReadOnlyList<StorageBucket> Rows,
    int Skipped, int MissingRoots, string Maintenance)
{
    public long Protected => Rows.Where(x=>!x.Review).Sum(x=>x.Bytes);
    public long Review => Rows.Where(x=>x.Review).Sum(x=>x.Bytes);
    public string Summary => $"{At:yyyy-MM-dd HH:mm:ss zzz} · 已统计 {(Protected+Review)/1048576d:N1} MiB，保护 {Protected/1048576d:N1} MiB，待核 {Review/1048576d:N1} MiB。"
        + (Skipped>0 ? $" 未完整统计，跳过 {Skipped} 项或目录。" : "")
        + (MissingRoots>0 ? $" {MissingRoots} 个存储根不存在。" : "");
}

internal sealed class StorageInventoryReader
{
    private sealed record Rule(string Area,string Policy,bool Review=false);
    private static readonly Rule Unknown=new("其他及未识别资料","用途未经确认，全部保留。",true);
    private static readonly Rule ProtectedSetup=new("需保留的安装包","当前或上代版本、占用、下载租约或安装状态未确认。");
    private static readonly Rule CurrentBackup=new("关联升级快照","当前升级回执引用的恢复点，必须由后台核验及保护。");
    private static readonly Rule Setup=new("版本安装包","需核对版本、下载租约、占用及回退引用，未授权回收。",true);
    private static readonly Rule Isolated=new("安装包隔离区","等待隔离期和二次确认，禁止按目录删除。");
    private static readonly Rule Active=new("安装和下载工作区","维护期间可能仍在使用，交由安装器核对。",true);
    private static readonly Rule Snapshots=new("升级快照","当前及未核实的快照必须保留。旧副本仅由后台按清单预览。",true);
    private static readonly Rule Archives=new("安装事务与隔离区","由安装器核对回执、回滚链和保留期，缺少证据时保留。",true);
    private static readonly Rule Logs=new("运行日志","按保留期和占用复核，用户日志不随后台清理。",true);
    private static readonly Rule Browser=new("浏览器与登录资料","缓存与登录态共存，不按目录删除。");
    private static readonly Rule Business=new("用户数据和插件","保护业务原件、密钥、插件及恢复资料。");
    private static readonly Rule Service=new("后台数据和配置","保护数据库、密钥、插件和在用配置。");
    private static readonly Rule Evidence=new("维护记录与工作区","保留回执、安装日志和待恢复资料。");
    private static readonly Rule Recovery=new("恢复缓存","可能包含硬链接，保留当前及上代恢复材料。");
    private static readonly Rule Sandbox=new("数据库测试环境","设置页正在使用的独立运行环境。");
    private static readonly Rule Runtime=new("程序和安装器","现行与旧版程序由安装器负责版本保留。");

    private static Rule Classify(int domain, string relative, string? currentBackup)
    {
        var parts=relative.Replace('\\','/').ToLowerInvariant().Split('/');
        var first=parts[0];
        return domain switch
        {
            0 when parts is ["desktopversions","downloads",var tag,"crs-desktop-setup-x64.exe"]
                && tag.StartsWith("desktop-v",StringComparison.Ordinal) && InstalledDesktopVersions.TryParseVersion(tag[9..],out _) => Setup,
            0 when parts is ["desktopversions","maintenance","setup-retention","held",_] => Isolated,
            0 when first is "installerdownloads" or "desktopversions" => Active,
            1 when first=="logs" => Logs,
            1 when first is "webview2" or "googlealertsbrowser" => Browser,
            1 when first is "ai" or "data" or "exchange-rates" or "plugins" or "signing" or "xueqiu" or "xueqiuwatch" => Business,
            2 when first=="background" && parts.Length>=3 && parts[1]=="maintenance" =>
                parts[2]==currentBackup ? CurrentBackup : Guid.TryParseExact(parts[2],"N",out _) ? Snapshots : Evidence,
            2 when first=="background" && parts.Length>=2 && parts[1]=="logs" => Logs,
            2 when first=="background" => Service,
            2 when first is "installationmaintenance" or "installeractivity" => Evidence,
            3 when first=="workerrecovery" => Recovery,
            3 when first=="databasesandbox" => Sandbox,
            3 when first=="maintenance" => Archives,
            3 when first is "background" or "desktop" or "workerinstaller" => Runtime,
            _ => Unknown
        };
    }

    private static readonly string[] Labels=["%LOCALAPPDATA%/CRSTool","%LOCALAPPDATA%/CRS","%ProgramData%/CRS","%ProgramFiles%/CRS"];
    public static Task<StorageInventory> ReadAsync(CancellationToken token) =>
        ReadRootsAsync(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),token);

    internal static async Task<StorageInventory> ReadRootsAsync(string local,string common,string program,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(local)||!Path.IsPathFullyQualified(common)||!Path.IsPathFullyQualified(program))
            throw new InvalidDataException("存储根目录不可用。");
        string[] roots=[Path.Combine(local,"CRSTool"),Path.Combine(local,"CRS"),Path.Combine(common,"CRS"),Path.Combine(program,"CRS")];
        var desktop=Path.Combine(roots[3],"Desktop");
        var downloads=Path.Combine(roots[0],"DesktopVersions");
        string? currentBackup=null;
        Version? olderThan=null;
        try
        {
            var journal=await new WorkerUpgradeJournalStore(Path.Combine(roots[2],"Background")).ReadAsync(token).ConfigureAwait(false);
            currentBackup=journal?.Id.ToLowerInvariant();
        }
        catch(Exception error) when(ReceiptUnavailable(error)) { /* 不能认领的快照仍全部保留。 */ }
        try
        {
            var install=await new JsonInstallationJournal(desktop,"desktop-installation.json").ReadAsync(token).ConfigureAwait(false);
            if (install is {Product:"CRS.Desktop.Wpf",Stage:InstallationStage.Committed} &&
                InstalledDesktopVersions.TryParseVersion(install.CandidateVersion,out var active))
            {
                UpgradeFiles.RejectLinks(desktop);
                var versions=Directory.EnumerateDirectories(desktop).Select(path=>
                {
                    UpgradeFiles.RejectLinks(path);
                    return InstalledDesktopVersions.TryParseVersion(Path.GetFileName(path),out var v) ? v : null;
                }).OfType<Version>().OrderDescending().ToArray();
                if (versions.Length>=2 && versions[0]==active && !HasLease(downloads))
                {
                    olderThan=versions[1];
                    if (InstalledDesktopVersions.TryParseVersion(install.PreviousVersion??"",out var prior) && prior<olderThan)
                        olderThan=prior;
                }
            }
        }
        catch(Exception error) when(ReceiptUnavailable(error)) { /* 缺少安装依据时保护全部安装包。 */ }
        var rows=new List<StorageBucket>();
        int skipped=0,missing=0;
        for(int i=0;i<roots.Length;i++)
        {
            var root=roots[i];
            var totals=new Dictionary<Rule,(long Bytes,int Files)>();
            var pending=new Stack<string>();
            pending.Push(root);
            int remaining=250000;
            while(pending.TryPop(out var folder))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    UpgradeFiles.RejectLinks(folder);
                    foreach(var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        if (--remaining<0) { skipped++;pending.Clear();break; }
                        if ((entry.Attributes & FileAttributes.ReparsePoint)!=0) { skipped++;continue; }
                        if (entry is DirectoryInfo) { pending.Push(entry.FullName);continue; }
                        if (entry is not FileInfo file) { skipped++;continue; }
                        var rule=Classify(i,Path.GetRelativePath(root,file.FullName),currentBackup);
                        if(rule==Setup && !Reviewable(file,olderThan)) rule=ProtectedSetup;
                        var sum=totals.GetValueOrDefault(rule);
                        totals[rule]=(checked(sum.Bytes+file.Length),sum.Files+1);
                    }
                }
                catch(DirectoryNotFoundException) when(folder==root) { missing++; }
                catch(Exception error) when(Inaccessible(error)) { skipped++; }
            }
            foreach(var (rule,total) in totals.OrderByDescending(x=>x.Value.Bytes))
                rows.Add(new(rule.Area,Labels[i],rule.Policy,rule.Review,total.Bytes,total.Files));
        }
        string maintenance;
        try
        {
            var result=await new InstallationDirectoryAuditReader().ReadAsync(Path.Combine(roots[3],"Background"),
                Path.Combine(roots[2],"Background"),Path.Combine(roots[3],"Desktop"),token).ConfigureAwait(false);
            var review=result.Transactions.Count(t=>t.Classification=="TerminalNeedsRetentionReview"&&t.InventoryStatus=="Complete");
            var recovery=await WorkerRecoveryInventory.CheckAsync(roots[3],Path.Combine(roots[2],"Background"),
                result.Transactions,token).ConfigureAwait(false);
            maintenance=$"安装事务 {result.Transactions.Count} 项，终态待复核 {review} 项，其他保留 {result.Transactions.Count-review} 项，告警 {result.Warnings.Count} 条。\n{recovery}";
        }
        catch(Exception error) when(ReceiptUnavailable(error))
        {
            maintenance="安装事务不可核验，相关资料全部保留。";
            skipped++;
        }
        return new(DateTimeOffset.Now,rows,skipped,missing,maintenance);
    }

    // 即使是旧包也只能进入待核清单。路径身份、硬链接、回滚引用、独占锁必须在维护事务内重新确认。
    private static bool Reviewable(FileInfo file,Version? olderThan)
    {
        if(olderThan is null || !InstalledDesktopVersions.TryParseVersion(file.Directory!.Name[9..],out var version)
            || version>=olderThan) return false;
        try
        {
            UpgradeFiles.RejectLinks(file.FullName);
            using var handle=File.OpenHandle(file.FullName,FileMode.Open,FileAccess.Read,FileShare.Read);
            return SetupFileLease.SingleLink(handle) && RandomAccess.GetLength(handle)==file.Length;
        }
        catch(Exception error) when(Inaccessible(error)) { return false; }
    }

    private static bool HasLease(string downloads)
    {
        var leases=Path.Combine(downloads,".download-leases");
        UpgradeFiles.RejectLinks(leases);
        try { return Directory.EnumerateFileSystemEntries(leases).Any(); }
        catch(DirectoryNotFoundException) { return false; }
    }

    private static bool ReceiptUnavailable(Exception error) =>
        Inaccessible(error) || error is System.Text.Json.JsonException or ArgumentException or FormatException;

    private static bool Inaccessible(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or System.Security.SecurityException or OverflowException;
}
