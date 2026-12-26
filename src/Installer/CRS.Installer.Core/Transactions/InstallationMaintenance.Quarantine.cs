using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Core.Transactions;

public sealed partial class InstallationMaintenance
{
    private sealed record Ticket(int Format, string Id, string Name, string Proof, string Identity,
        string State, DateTimeOffset At, Dictionary<string,string> Files, long Bytes = 0, bool Observe = false,
        bool AsiaIdentifier = false);

    private void Consider(Candidate candidate)
    {
        try { Reconcile(candidate); }
        catch (Exception e) when (Expected(e))
        {
            items.Add(new(candidate.Name,e is IOException ? "Blocked" : "Review",
                e is IOException ? "文件被占用或暂不可用" : "身份、权限或清单核验失败"));
        }
    }

    private static bool Matches(Candidate c, Dictionary<string,string> actual) =>
        c.AllowSubset ? actual.Count>0 && actual.All(f=>c.Files.TryGetValue(f.Key,out var digest) &&
            Equal(f.Value,digest)) : Same(actual,c.Files);

    private void Reconcile(Candidate c)
    {
        token.ThrowIfCancellationRequested();
        var target = Child(quarantine,c.Id);
        var path = Child(ledger,c.Id+".json");
        var ticket = File.Exists(path) ? Read<Ticket>(path) : null;
        var stage = c.LegacyStage ? stageInspector : null;
        if (ticket?.AsiaIdentifier==true && stage==null) throw new InvalidDataException("缺少暂存标记检查器。");
        bool marked = ticket?.AsiaIdentifier==true;
        string InspectTree(string directory)
        {
            if (stage==null) return inspect(directory);
            var result = stage.InspectStage(directory);
            if (ticket!=null && result.Marked is bool present && present!=ticket.AsiaIdentifier)
                throw new InvalidDataException("隔离期间文件来源标记发生变化。");
            if (ticket==null) marked = result.Marked==true;
            return result.Identity;
        }
        if (ticket != null && (ticket.Format != 1 || ticket.Id != c.Id || ticket.Name != c.Name ||
            !Equal(ticket.Proof,c.Proof) || ticket.Files is not { Count: > 0 } || ticket.At > now ||
            (c.Files.Count > 0 && !Matches(c,ticket.Files))))
            throw new InvalidDataException("隔离记录与安装回执不符。");
        bool sourceExists = InstallationStateDetector.PathExists(c.Path);
        bool moved = InstallationStateDetector.PathExists(target);
        if (!sourceExists && !moved && ticket?.State=="Purged")
        {
            settled[c.Id]=c.Proof;
            return;
        }
        if (!sourceExists && !moved && ticket?.State=="Purging")
        {
            // 最后一个空目录已删除，写入完成回执前中断。只补状态，不重复计入回收量。
            if (execute)
            {
                Save(ticket with {State="Purged",At=now});
                settled[c.Id]=c.Proof;
            }
            Note("Purged","隔离目录已清空");
            return;
        }
        if (sourceExists == moved || (moved && ticket is null))
            throw new InvalidDataException("源与隔离目标状态不明确。");

        void Save(Ticket value)
        {
            var temp = Child(ledger,Guid.NewGuid().ToString("N")+".new");
            WriteNewJson(temp,value);
            File.Move(temp,path,true);
            checkpoint?.Invoke(value.State);
        }
        void Note(string state,string reason,long bytes=0,DateTimeOffset? due=null)
            => items.Add(new(c.Name,state,reason,bytes,due));

        if (sourceExists)
        {
            if (ticket is {State:not "Planned"} || c.Files.Count==0) throw new InvalidDataException();
            if (Defer(c.Name)) return;
            var identity = InspectTree(c.Path);
            var observed = Inventory(c.Path,false,token);
            if ((ticket != null && (identity!=ticket.Identity || !Same(observed,ticket.Files))) || !Matches(c,observed))
                throw new InvalidDataException("隔离前内容发生变化。");
            // 保留原回执供跨版本判定。残缺版本只登记实际通过清单核验的文件。
            var observe = c.RolledBack || observed.Count!=c.Files.Count || ticket?.Observe==true;
            var size = observed.Keys.Sum(k=>new FileInfo(Child(c.Path,k)).Length);
            if (!execute)
            {
                Note("Eligible",marked ? "已核验 Asia.Identifier，隔离后观察 24 小时" :
                    observe ? "隔离后观察 24 小时" : "隔离复核后立即回收",size);
                return;
            }

            Directory.CreateDirectory(quarantine);
            Directory.CreateDirectory(ledger);
            ticket = new(1,c.Id,c.Name,c.Proof,identity,"Planned",now,observed,size,observe,marked);
            Save(ticket);
            if (InspectTree(c.Path) != identity) throw new InvalidDataException();
            // 同卷原子改名。失败后保留整个源，严禁回退为复制或递归删除。
            Directory.Move(c.Path,target);
            checkpoint?.Invoke("Moved");
            try
            {
                if (InspectTree(target) != identity || !Same(Inventory(target,false,token),observed))
                    throw new InvalidDataException("隔离后内容已改变。");
            }
            catch
            {
                if (!InstallationStateDetector.PathExists(c.Path) && Directory.Exists(target))
                    Directory.Move(target,c.Path);
                throw;
            }
            ticket = ticket with {State="Quarantined",At=isolationTime()};
            Save(ticket);
            // 正常版本在同一把锁内继续执行下方复核和回收，整代只占一个批次名额。
        }

        // 旧账本没有 Observe。用原始完整回执识别历史残缺版本，沿用第一次隔离时间。
        var needsGrace = c.RolledBack || ticket?.Observe==true ||
            (c.AllowSubset && ticket!=null && ticket.Files.Count!=c.Files.Count);
        // 未到期时只展示已登记状态，实际删除前仍要独立检查身份、占用和每个文件。
        if (execute && needsGrace && ticket is {State:"Quarantined"} && now-ticket.At<Grace)
        {
            if (sourceExists) processed++;
            Note("Quarantined","异常残留观察 24 小时",ticket.Bytes,ticket.At+Grace);
            return;
        }
        if (Defer(c.Name)) return;
        if (ticket is null || ticket.State is not ("Planned" or "Quarantined" or "Purging") ||
            InspectTree(target)!=ticket.Identity) throw new InvalidDataException("隔离身份异常。");
        var actual = Inventory(target,false,token);
        // 只有持久化了 Purging 的事务可以在断电后接受已登记文件的严格子集。
        if ((ticket.State!="Purging" && actual.Count!=ticket.Files.Count) ||
            actual.Any(f=>!ticket.Files.TryGetValue(f.Key,out var expected) || !Equal(f.Value,expected)))
            throw new InvalidDataException("隔离目录内容变化。");
        var bytes = actual.Keys.Sum(k=>new FileInfo(Child(target,k)).Length);
        if (ticket.State=="Planned")
        {
            var at = isolationTime();
            if (execute)
            {
                Save(ticket with {State="Quarantined",At=at,Bytes=bytes,Observe=true});
                processed++;
            }
            Note("Quarantined","中断恢复，重新计算观察期",bytes,at+Grace);
            return;
        }
        if (!execute)
        {
            var waiting = needsGrace && ticket.State!="Purging" && now-ticket.At<Grace;
            Note("Quarantined",waiting ? "异常残留观察 24 小时" : "复核后立即回收",bytes,
                waiting ? ticket.At+Grace : null);
            return;
        }
        if (ticket.State!="Purging") Save(ticket with {State="Purging"});
        long removed = 0;
        foreach (var (key,digest) in actual)
        {
            token.ThrowIfCancellationRequested();
            var file = Child(target,key);
            if (!Equal(Hash(file),digest)) throw new InvalidDataException();
            stage?.VerifyStageFile(file,ticket.AsiaIdentifier);
            var length = new FileInfo(file).Length;
            File.Delete(file);
            removed += length;
            checkpoint?.Invoke("FileDeleted");
        }
        // 只删登记文件的空父目录，绝不跟随新增加的子目录。
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in ticket.Files.Keys)
        {
            var dir = Path.GetDirectoryName(Child(target,key))!;
            while (!string.Equals(dir,target,StringComparison.OrdinalIgnoreCase))
            {
                parents.Add(dir);
                dir = Path.GetDirectoryName(dir)!;
            }
        }
        foreach (var dir in parents.OrderByDescending(x=>x.Length))
        {
            RejectLinks(dir);
            if (Directory.Exists(dir)) Directory.Delete(dir);
        }
        if (InspectTree(target)!=ticket.Identity) throw new InvalidDataException();
        Directory.Delete(target);
        checkpoint?.Invoke("DirectoryDeleted");
        Save(ticket with {State="Purged",At=isolationTime()});
        settled[c.Id]=c.Proof;
        processed++;
        Note("Purged","已回收",removed);
    }
}
