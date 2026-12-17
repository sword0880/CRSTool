using CRS.Maintenance;

namespace CRS.Worker.Service;

public sealed partial class WorkerDataCleanup
{
    private const string CleanupAuditCategory="ExpiredCleanupAudits";
    private const string CleanupTaskCategory="ExpiredCleanupTasks";

    private void AddExpiredCleanupHistory(List<DataCleanupEntry> entries,List<Target> targets,
        CancellationToken token,Operation operation)
    {
        var cutoff=Now.AddDays(-operation.Options.LogRetentionDays);
        Add(CleanupAuditCategory,"maintenance/cleanup","过期清理审计记录",RetirementAuditIds());
        try
        {
            if(File.Exists(TaskIndexPath))
                Add(CleanupTaskCategory,"maintenance/cleanup-tasks","过期且已移出索引的清理任务回执",ReadTaskIndex().Ids.ToHashSet());
        }
        catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException){}

        void Add(string category,string relative,string name,HashSet<Guid> retained)
        {
            var directory=Child(relative);
            if(!Directory.Exists(directory))return;
            var hashes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            long bytes=0;
            foreach(var file in new DirectoryInfo(directory).EnumerateFiles("*.json").OrderBy(x=>x.LastWriteTimeUtc))
            {
                token.ThrowIfCancellationRequested();
                if(file.LastWriteTimeUtc>=cutoff.UtcDateTime||!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name),"N",out var id)
                    ||retained.Contains(id)||file.Name!=id.ToString("N")+".json")continue;
                try
                {
                    StorageSecurity.RejectLinks(file.FullName);
                    if(!IsExpiredFinishedRecord(category,id,file,cutoff))continue;
                    hashes.Add(file.Name,Hash(file.FullName,token,operation));
                    bytes=checked(bytes+file.Length);
                }
                catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException){}
            }
            if(hashes.Count==0)return;
            var entry=new DataCleanupEntry(category,category,name,relative,bytes,hashes.Count,true,true,
                "已过保留期且无当前任务或回退清理引用。");
            entries.Add(entry);targets.Add(new(entry,directory,null,null,hashes));
        }
    }

    private bool IsExpiredFinishedRecord(string category,Guid id,FileInfo file,DateTimeOffset cutoff)
    {
        if(category==CleanupTaskCategory)
        {
            var task=ReadTaskRecord(id).Task;
            return !TaskActive(task)&&task.FinishedAt<cutoff&&task.UpdatedAt<cutoff;
        }
        if(file.Length>256*1024)return false;
        var audit=System.Text.Json.JsonSerializer.Deserialize<CleanupAudit>(File.ReadAllBytes(file.FullName),Json);
        return audit is {Format:1}&&audit.Id==id&&audit.Status.OperationId==id&&
            audit.Status.State is ("Completed" or "Interrupted" or "Unavailable")&&audit.Status.UpdatedAt<cutoff;
    }

    private HashSet<Guid> RetirementAuditIds()
    {
        var ids=new HashSet<Guid>();
        var trash=Child("maintenance/cleanup-trash");
        if(Directory.Exists(trash))
            foreach(var directory in new DirectoryInfo(trash).EnumerateDirectories())
                if(directory.Name.Length>=33&&directory.Name[32]=='-'&&Guid.TryParseExact(directory.Name.AsSpan(0,32),"N",out var id))
                    ids.Add(id);
        return ids;
    }

    private void DeleteExpiredCleanupHistory(Target target,CancellationToken token,Operation operation)
    {
        var category=target.Entry.Category;
        var cutoff=Now.AddDays(-operation.Options.LogRetentionDays);
        // 回退清理与执行共用维护锁。任务索引则在状态锁内最终复查。
        var audits=category==CleanupAuditCategory?RetirementAuditIds():null;
        foreach(var (name,expected) in target.ExpectedHashes!)
        {
            token.ThrowIfCancellationRequested();
            var path=Child(target.Entry.RelativePath+"/"+name);
            var id=Guid.ParseExact(Path.GetFileNameWithoutExtension(name),"N");
            CurrentItem(operation,path);
            lock(stateGate)
            {
                if((audits?.Contains(id)??(!File.Exists(TaskIndexPath)||ReadTaskIndex().Ids.Contains(id)))||
                    operations.TryGetValue(id,out var ongoing)&&ongoing.Task is {IsCompleted:false})continue;
                var file=new FileInfo(path);
                if(!file.Exists||file.LastWriteTimeUtc>=cutoff.UtcDateTime||Hash(path,token)!=expected||
                    !IsExpiredFinishedRecord(category,id,file,cutoff))continue;
                var bytes=file.Length;
                File.Delete(path);
                Deleted(operation,bytes);
            }
        }
    }
}
