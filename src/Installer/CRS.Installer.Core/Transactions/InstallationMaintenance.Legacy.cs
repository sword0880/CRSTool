using System.Text.Json;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Core.Transactions;

public sealed partial class InstallationMaintenance
{
    private sealed record DesktopEvent(DateTimeOffset TimestampUtc, string Event, Guid TransactionId,
        Dictionary<string,JsonElement> Properties);

    // 早期安装只有逐文件回执和事件日志。要求受保护的两份证据相互印证，
    // 不把日志中的路径当作输入，也不伪造或补写新版 terminal.json。
    private Dictionary<Guid,List<DesktopEvent>> LegacyEvents()
    {
        var result = new Dictionary<Guid,List<DesktopEvent>>();
        var path = Child(root,"maintenance/installer.jsonl");
        if (!File.Exists(path)) return result;
        protectEvidence?.Invoke(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("历史事件过大。");
        using var input = new StreamReader(stream);
        while (input.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length == 0) continue;
            var entry = JsonSerializer.Deserialize<DesktopEvent>(line) ?? throw new InvalidDataException();
            if (entry.Event=="DesktopVersionRetentionCompleted") continue;
            if (!result.TryGetValue(entry.TransactionId,out var list)) result.Add(entry.TransactionId,list=[]);
            list.Add(entry);
        }
        return result;
    }

    private void LegacyDesktop(List<(string Id,string Path)> scopes, HashSet<string> reserved,
        InstallationJournalEntry active, bool hasRollback)
    {
        if (scopes.Count==0) return;
        Dictionary<Guid,List<DesktopEvent>> log;
        try { log = LegacyEvents(); }
        catch (Exception e) when (Expected(e))
        {
            items.Add(new("installer.jsonl","Review","历史事件不可核验"));
            return;
        }

        var candidates = new List<(Payload Receipt, string Path, string Name, string Proof, bool Staged)>();
        foreach (var (id,scope) in scopes)
        {
            try
            {
                var file = Child(scope,"payload.json");
                protectEvidence?.Invoke(file);
                var receipt = Read<Payload>(file);
                if (receipt.Format!=1 || receipt.TransactionId.ToString("N")!=id ||
                    !InstalledDesktopVersions.TryParseVersion(receipt.Version,out _) ||
                    receipt.ArchiveSha256 is not {Length:64} || !receipt.ArchiveSha256.All(Uri.IsHexDigit) ||
                    receipt.Files is not {Count:>0 and <=10000} || !receipt.Files.ContainsKey("CRS.Desktop.Wpf.exe") ||
                    !log.TryGetValue(receipt.TransactionId,out var events) ||
                    events.Any(e=>e.Properties==null || e.Properties.GetValueOrDefault("product").ToString()!="CRS.Desktop.Wpf" ||
                        e.Properties.GetValueOrDefault("version").ToString()!=receipt.Version || e.TimestampUtc==default ||
                        e.TimestampUtc>=active.CreatedAt) ||
                    !events.Select(e=>e.TimestampUtc).SequenceEqual(events.Select(e=>e.TimestampUtc).Order()))
                    throw new InvalidDataException();
                var stages = events.Select(e=>(e.Event,e.Properties.GetValueOrDefault("stage").ToString())).ToArray();
                bool staged = stages is [("DesktopInstallPrepared","Prepared"),("DesktopPayloadVerified","Staged"),
                    ("DesktopInstallRecoveredRolledBack","RolledBack")];
                if (!staged && stages is not [("DesktopInstallPrepared","Prepared"),("DesktopPayloadVerified","Staged"),
                    ("DesktopVersionActivated","Switched"),("DesktopShortcutVerified","Healthy"),
                    ("DesktopInstallCommitted","Committed")])
                    throw new InvalidDataException();
                var name = receipt.Version + (staged ? "/staged" : "");
                if (!hasRollback || reserved.Contains(receipt.Version) || receipt.Version==active.PreviousVersion)
                {
                    items.Add(new(name,"Keep","尚未确认两代或仍受版本保护"));
                    continue;
                }
                var path = staged ? Child(scope,"staged") : Child(root,receipt.Version);
                if (!staged && Directory.Exists(Child(scope,"staged"))) throw new InvalidDataException();
                candidates.Add((receipt,path,name,Hash(file),staged));
            }
            catch (Exception e) when (Expected(e))
            {
                items.Add(new(id,"Review","缺少一致的历史回执及安装终态事件"));
            }
        }

        foreach (var (receipt,path,name,proof,staged) in candidates)
        {
            var id = receipt.TransactionId.ToString("N");
            if (candidates.Count(c=>c.Receipt.Version==receipt.Version)!=1)
            {
                items.Add(new(name,"Review","同版本有多个旧事务"));
                continue;
            }
            // 已隔离后仍由原事务驱动复查。旧清理器已完全移除的版本不再反复报错。
            if (!InstallationStateDetector.PathExists(path) && !InstallationStateDetector.PathExists(Child(ledger,id+".json")) &&
                !InstallationStateDetector.PathExists(Child(quarantine,id)))
            {
                // 旧清理器已移除的版本只能依据已核验的历史终态和原始回执结案。
                if (!staged && now-File.GetLastWriteTimeUtc(Child(transactions,id+"/payload.json"))>=Grace)
                    settled[id]=proof;
                continue;
            }
            Consider(new(id,name,path,proof,receipt.Files,AllowSubset:!staged,RolledBack:staged,LegacyStage:staged));
        }
    }

    // 旧布局的 previous 在产品根的同级，必须从受保护的归档重新计算路径。
    // 既不搜索任意版本目录，也不读取或移动 ProgramData 的数据库和备份。
    private IEnumerable<string> WorkerTransactions(string data)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id,_) in Transactions()) ids.Add(id);
        foreach (var path in Directory.EnumerateFiles(Child(data,"maintenance"),"*.json"))
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(path);
            if (Guid.TryParseExact(id,"N",out var guid) && guid!=Guid.Empty && guid.ToString("N")==id)
                ids.Add(id);
        }
        return ids.Order(StringComparer.Ordinal);
    }
}
