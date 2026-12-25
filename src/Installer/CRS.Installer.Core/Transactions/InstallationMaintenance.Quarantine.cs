using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Core.Transactions;

public sealed partial class InstallationMaintenance
{
    private sealed record Ticket(int Format, string Id, string Name, string Proof, string Identity,
        string State, DateTimeOffset At, Dictionary<string,string> Files);

    private void Consider(Candidate candidate)
    {
        try { Reconcile(candidate); }
        catch (Exception e) when (Expected(e))
        {
            items.Add(new(candidate.Name,e is IOException ? "Blocked" : "Review",
                e is IOException ? "文件被占用或暂不可用" : "身份、权限或清单核验失败"));
        }
    }

    private void Reconcile(Candidate c)
    {
        token.ThrowIfCancellationRequested();
        var target = Child(quarantine,c.Id);
        var path = Child(ledger,c.Id+".json");
        var ticket = File.Exists(path) ? Read<Ticket>(path) : null;
        if (ticket != null && (ticket.Format != 1 || ticket.Id != c.Id || ticket.Name != c.Name ||
            !Equal(ticket.Proof,c.Proof) || ticket.Files is not { Count: > 0 } || ticket.At > now ||
            (c.Files.Count > 0 && !Same(c.Files,ticket.Files))))
            throw new InvalidDataException("隔离记录与安装回执不符。");
        bool sourceExists = InstallationStateDetector.PathExists(c.Path);
        bool moved = InstallationStateDetector.PathExists(target);
        if (ticket?.State == "Purged" && !sourceExists && !moved) return;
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
            var identity = inspect(c.Path);
            if ((ticket != null && identity!=ticket.Identity) || !Same(Inventory(c.Path,false,token),c.Files))
                throw new InvalidDataException("隔离前内容发生变化。");
            var size = c.Files.Keys.Sum(k=>new FileInfo(Child(c.Path,k)).Length);
            if (!execute) { Note("Eligible","可隔离",size); return; }

            Directory.CreateDirectory(quarantine);
            Directory.CreateDirectory(ledger);
            ticket = new(1,c.Id,c.Name,c.Proof,identity,"Planned",now,c.Files);
            Save(ticket);
            if (inspect(c.Path) != identity) throw new InvalidDataException();
            // 同卷原子改名。失败后保留整个源，严禁回退为复制或递归删除。
            Directory.Move(c.Path,target);
            checkpoint?.Invoke("Moved");
            try
            {
                if (inspect(target) != identity || !Same(Inventory(target,false,token),c.Files))
                    throw new InvalidDataException("隔离后内容已改变。");
            }
            catch
            {
                if (!InstallationStateDetector.PathExists(c.Path) && Directory.Exists(target))
                    Directory.Move(target,c.Path);
                throw;
            }
            Save(ticket with {State="Quarantined"});
            Note("Quarantined","整目录隔离，等待复核",size,now+Grace);
            return;
        }

        if (ticket is null || ticket.State is not ("Planned" or "Quarantined" or "Purging") ||
            inspect(target)!=ticket.Identity) throw new InvalidDataException("隔离身份异常。");
        var actual = Inventory(target,false,token);
        // 只有持久化了 Purging 的事务可以在断电后接受已登记文件的严格子集。
        if ((ticket.State!="Purging" && actual.Count!=ticket.Files.Count) ||
            actual.Any(f=>!ticket.Files.TryGetValue(f.Key,out var expected) || !Equal(f.Value,expected)))
            throw new InvalidDataException("隔离目录内容变化。");
        var bytes = actual.Keys.Sum(k=>new FileInfo(Child(target,k)).Length);
        if (ticket.State=="Planned")
        {
            if (execute) Save(ticket with {State="Quarantined",At=now});
            Note("Quarantined","中断恢复，重新计算观察期",bytes,now+Grace);
            return;
        }
        if (!execute || now-ticket.At < Grace)
        {
            Note("Quarantined","等待到期复核",bytes,ticket.At+Grace);
            return;
        }
        if (ticket.State!="Purging") Save(ticket with {State="Purging"});
        long removed = 0;
        foreach (var (key,digest) in actual)
        {
            token.ThrowIfCancellationRequested();
            var file = Child(target,key);
            if (!Equal(Hash(file),digest)) throw new InvalidDataException();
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
        if (inspect(target)!=ticket.Identity) throw new InvalidDataException();
        Directory.Delete(target);
        Save(ticket with {State="Purged",At=now});
        Note("Purged","已回收",removed);
    }
}
