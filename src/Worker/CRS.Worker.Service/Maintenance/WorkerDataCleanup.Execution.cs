using System.Text.Json;
using CRS.Maintenance;
namespace CRS.Worker.Service;

public sealed partial class WorkerDataCleanup
{
    private sealed record Retirement(int Format,Guid OperationId,string SnapshotId,string ArchiveHash,string ManifestHash,bool InPlace=false);
    private void VerifySnapshot(Target target,bool allowMissing,CancellationToken token,Operation? operation=null)
    {
        StorageSecurity.RejectLinks(target.FullPath);
        var expected=target.ExpectedHashes??throw new InvalidDataException("缺少备份文件证明。");var files=Files(target.FullPath,token,operation,countFiles:false);
        if(!allowMissing&&files.Count!=expected.Count)throw new InvalidDataException("备份文件集合已改变。");
        foreach(var file in files)
        {
            var relative=Path.GetRelativePath(target.FullPath,file.FullName).Replace('\\','/');
            if(!expected.TryGetValue(relative,out var hash)||!Hash(file.FullName,token,operation).Equals(hash,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("备份文件已改变或出现未登记文件。");
        }
    }
    private void AddRemainders(List<DataCleanupEntry> entries,List<Target> targets,WorkerUpgradeRecord? current,CancellationToken token,Operation operation)
    {
        Phase(operation,"ScanningRemainders","正在核对上次清理留下的副本与文件。");
        var trash=Child("maintenance/cleanup-trash");if(!Directory.Exists(trash))return;
        foreach(var directory in new DirectoryInfo(trash).EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();StorageSecurity.RejectLinks(directory.FullName);
            var entry=new DataCleanupEntry(directory.Name,"CleanupRemainder","上次清理的残留副本",Path.GetRelativePath(root,directory.FullName),null,null,false,false,"无法核实弃用记录，保留。");
            try
            {
                var receipt=ReadRetirement(directory.FullName);
                if(current?.Stage is not ("Committed" or "RolledBack")||receipt.SnapshotId==current.Id)throw new InvalidDataException("当前维护状态不允许继续清理。");
                var archive=Child("maintenance/"+receipt.SnapshotId+".json");
                if(!Hash(archive,token,operation).Equals(receipt.ArchiveHash,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("历史维护记录已改变。");
                var record=ReadRecord(archive);if(record.BackupManifestHash!=receipt.ManifestHash||record.Stage is not ("Committed" or "RolledBack"))throw new InvalidDataException("弃用副本身份异常。");
                var backup=receipt.InPlace?Child("maintenance/"+receipt.SnapshotId):Path.Combine(directory.FullName,"backup");Target target;
                if(File.Exists(Path.Combine(backup,"snapshot.json")))target=InspectSnapshot(entry,backup,record,receipt.ArchiveHash,token,true,operation);
                else
                {if(Directory.Exists(backup)&&Files(backup,token).Count!=0)throw new InvalidDataException("残留副本缺少清单。");target=new(entry,backup,receipt.ArchiveHash,receipt.ManifestHash,new(StringComparer.OrdinalIgnoreCase));}
                VerifySnapshot(target,true,token,operation);
                entry=target.Entry with{Eligible=true,Selected=true,Bytes=target.Entry.Bytes??0,Files=target.Entry.Files??0,Reason="上次已确认弃用且移出回退位置的副本；可继续清理剩余文件。"};
                if(receipt.InPlace)
                {
                    entry=entry with{Reason="上次已确认弃用并保留清理回执，可继续原地清理。"};
                    if(targets.Any(x=>x.RetirementDirectory is not null&&x.FullPath==backup))continue;
                    targets.RemoveAll(x=>x.Entry.Id==receipt.SnapshotId);
                }
                entries.Add(entry);targets.Add(target with{Entry=entry,RetirementDirectory=directory.FullName});
            }
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException){entries.Add(entry);}
        }
    }
    private Retirement ReadRetirement(string directory)
    {
        var path=Path.Combine(directory,"retired.json");StorageSecurity.RejectLinks(path);
        if(new FileInfo(path).Length>4096)throw new InvalidDataException("弃用记录超限。");
        var receipt=JsonSerializer.Deserialize<Retirement>(File.ReadAllBytes(path),Json)??throw new InvalidDataException("弃用记录缺失。");
        if(receipt.Format!=1||!Guid.TryParseExact(receipt.SnapshotId,"N",out _)||directory!=Child("maintenance/cleanup-trash/"+receipt.OperationId.ToString("N")+"-"+receipt.SnapshotId))throw new InvalidDataException("弃用记录路径不匹配。");
        var auditPath=Child("maintenance/cleanup/"+receipt.OperationId.ToString("N")+".json");
        if(new FileInfo(auditPath).Length>256*1024)throw new InvalidDataException("清理授权记录超限。");
        var audit=JsonSerializer.Deserialize<CleanupAudit>(File.ReadAllBytes(auditPath),Json)??throw new InvalidDataException("缺少已确认的清理记录。");
        if(audit.Format!=1||audit.Id!=receipt.OperationId||!audit.Status.Entries.Any(x=>x.Id==receipt.SnapshotId&&x.Selected&&x.Eligible))throw new InvalidDataException("弃用副本未被原清理操作选中。");
        foreach(var file in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {StorageSecurity.RejectLinks(file.FullName);if(file.Name!="retired.json"&&!(file.Name=="backup"&&file is DirectoryInfo))throw new InvalidDataException("弃用容器出现未知文件。");}
        return receipt;
    }
    private void Execute(Operation operation,Guid previewId,CancellationToken token)
    {
        try
        {
            Phase(operation,"VerifyingCleanup","正在重新核对清理范围与需要保留的副本。");
            StorageSecurity.RejectLinks(root);
            using var maintenanceLock=new FileStream(Child("maintenance.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            var journal=Child("maintenance/upgrade.json");var currentHash=File.Exists(journal)?Hash(journal,token,operation):null;
            if(currentHash!=operation.CurrentJournalHash)throw new InvalidDataException("扫描后维护状态发生变化，请重新扫描。");
            var current=new WorkerUpgradeJournal(root).Read();
            if(operation.Targets.Any(x=>x.Entry.Category is not ("Logs" or DesktopVersionCategory or CleanupAuditCategory or CleanupTaskCategory)))
            {
                if(current?.Stage is not ("Committed" or "RolledBack"))throw new InvalidDataException("当前升级尚未完成。");
                foreach(var retained in operation.Retained)
                {
                    var proof=string.Equals(retained.Entry.Id,current.Id,StringComparison.OrdinalIgnoreCase)?journal:Child("maintenance/"+retained.Entry.Id+".json");
                    if(Hash(proof,token,operation)!=retained.ArchiveHash)throw new InvalidDataException("保留副本的维护记录已改变。");
                    VerifySnapshot(retained,false,token,operation);
                }
            }
            var deferredBackups=0;
            foreach(var target in operation.Targets)
            {
                token.ThrowIfCancellationRequested();StorageSecurity.RejectLinks(target.FullPath);
                if(target.Entry.Category=="Logs")
                {
                    Phase(operation,"Deleting","正在清理已确认过期的后台日志。");CurrentItem(operation,target.FullPath);
                    // 仅删除预览中已关闭、长度和更新时间均未变化的日志；不触及当前日志。
                    using(var input=new FileStream(target.FullPath,FileMode.Open,FileAccess.Read,FileShare.Delete))
                    {if(input.Length!=target.Length||File.GetLastWriteTimeUtc(target.FullPath).Ticks!=target.ModifiedTicks)throw new InvalidDataException("日志在扫描后被更新。");File.Delete(target.FullPath);}
                    Deleted(operation,target.Length);WriteAudit(operation,previewId);continue;
                }
                if(target.Entry.Category==DesktopVersionCategory)
                {
                    Phase(operation,"DeletingDesktopVersions","正在清理已确认的 Desktop 旧版本；保留最新版本和最近一个回滚版本。");
                    CurrentItem(operation,target.FullPath);
                    DeleteDesktopVersion(target);
                    Deleted(operation,target.Length);
                    WriteAudit(operation,previewId);
                    continue;
                }
                if(target.Entry.Category==IncompleteBackupCategory)
                {
                    ExecuteIncompleteSnapshot(operation,target,current!,token);
                    WriteAudit(operation,previewId);continue;
                }
                if(target.Entry.Category=="DetachedUpgradeReceipt")
                {
                    DeleteDetachedUpgradeReceipt(target,current!,token,operation);
                    WriteAudit(operation,previewId);continue;
                }
                if(target.Entry.Category is CleanupAuditCategory or CleanupTaskCategory)
                {
                    Phase(operation,"Deleting","正在清理过期且无引用的历史回执。");
                    DeleteExpiredCleanupHistory(target,token,operation);
                    WriteAudit(operation,previewId);continue;
                }
                Phase(operation,"VerifyingCleanup","正在核对即将清理的历史副本。");
                Target retired=target;string container;
                if(target.Entry.Category=="UpgradeBackup")
                {
                    if(target.Entry.Id==current!.Id)throw new InvalidDataException("禁止清理当前快照。");
                    var archive=Child("maintenance/"+target.Entry.Id+".json");
                    if(Hash(archive,token,operation)!=target.ArchiveHash)throw new InvalidDataException("历史维护记录已改变。");
                    VerifySnapshot(target,target.MissingOriginals,token,operation);
                    container=Child("maintenance/cleanup-trash/"+operation.Id.ToString("N")+"-"+target.Entry.Id);
                    Directory.CreateDirectory(container);StorageSecurity.RejectLinks(container);
                    AtomicJson(Path.Combine(container,"retired.json"),new Retirement(1,operation.Id,target.Entry.Id,target.ArchiveHash!,target.ManifestHash!));
                    var destination=Child(Path.GetRelativePath(root,Path.Combine(container,"backup")));
                    Phase(operation,"RetiringBackup","正在将已核验的历史副本移入清理区。");
                    if(!TryRetireBackup(target.FullPath,destination,operation,token))
                    {
                        // LocalService may delete individual entries even when a directory rename is denied.
                        AtomicJson(Path.Combine(container,"retired.json"),new Retirement(1,operation.Id,target.Entry.Id,target.ArchiveHash!,target.ManifestHash!,InPlace:true));
                        retired=target;
                    }
                    else retired=target with{FullPath=destination};
                }
                else
                {
                    container=target.RetirementDirectory??Directory.GetParent(target.FullPath)!.FullName;var receipt=ReadRetirement(container);
                    if(receipt.SnapshotId==current!.Id)throw new InvalidDataException("禁止清理当前快照。");
                    VerifySnapshot(retired,true,token,operation);
                }
                var files=Files(retired.FullPath,token,operation,countFiles:false);
                if(files.Any(x=>!retired.ExpectedHashes!.ContainsKey(Path.GetRelativePath(retired.FullPath,x.FullName).Replace('\\','/'))))
                    throw new InvalidDataException("弃用副本出现未登记文件。");
                Phase(operation,"Deleting","正在逐文件清理已确认弃用的副本。");
                var blocked=false;
                foreach(var file in files.OrderBy(x=>x.Name=="snapshot.json"?1:0))
                {
                    if(blocked&&file.Name=="snapshot.json")continue;
                    token.ThrowIfCancellationRequested();StorageSecurity.RejectLinks(file.FullName);
                    var relative=Path.GetRelativePath(retired.FullPath,file.FullName).Replace('\\','/');
                    if(!retired.ExpectedHashes!.TryGetValue(relative,out var expected)||Hash(file.FullName,token,operation)!=expected.ToUpperInvariant())throw new InvalidDataException("弃用副本文件发生变化。");
                    var bytes=file.Length;
                    try{File.Delete(file.FullName);Deleted(operation,bytes);}
                    catch(Exception error) when(error is IOException or UnauthorizedAccessException){blocked=true;}
                }
                if(blocked){deferredBackups++;WriteAudit(operation,previewId);continue;}
                Phase(operation,"RemovingDirectories","正在整理已清空的副本目录。");
                RemoveEmptyDirectories(retired.FullPath,token,operation);StorageSecurity.RejectLinks(container);
                File.Delete(Path.Combine(container,"retired.json"));Directory.Delete(container,false);WriteAudit(operation,previewId);
            }
            Phase(operation,"SavingResults","正在保存清理结果。");
            var recovered=operation.RecoveredEvidence==0?"":$" 已从旧快照恢复 {operation.RecoveredEvidence} 份仍被引用的原件。";
            var result=deferredBackups==0?"清理完成。已保留使用中的资料、维护记录和恢复副本。":
                $"已清理其余可处理资料。另有 {deferredBackups} 份历史副本存在暂时无法删除的文件，等待后台重新核对。";
            Update(operation,deferredBackups==0?"Completed":"Interrupted",result+recovered+UnverifiedHint(operation));
        }
        catch(OperationCanceledException){Update(operation,"Interrupted","清理中断；已清理的字节无法恢复，残留副本将在下次扫描中显示。");}
        catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException or OverflowException)
        {Update(operation,"Interrupted","清理未全部完成；部分文件可能已清理。请重新扫描核对剩余项。类别："+error.GetType().Name);}
        finally
        {try{WriteAudit(operation,previewId);}catch(Exception error) when(error is IOException or UnauthorizedAccessException){Update(operation,"Interrupted","清理记录未能保存；请重新扫描核实，不能视为全部成功。");}finally{lock(stateGate){operation.Targets.Clear();operation.Retained.Clear();}}}
    }
    private bool TryRetireBackup(string source,string destination,Operation operation,CancellationToken token)
    {
        for(var attempt=0;attempt<3;attempt++)
        {
            token.ThrowIfCancellationRequested();CurrentItem(operation,source);
            try{Directory.Move(source,destination);return true;}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                if(!Directory.Exists(source)||Directory.Exists(destination))throw;
                if(attempt<2&&token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(250*(attempt+1))))token.ThrowIfCancellationRequested();
            }
        }
        return false;
    }
    private void Deleted(Operation operation,long bytes)
    {lock(stateGate)operation.Status=operation.Status with{DeletedBytes=checked(operation.Status.DeletedBytes+bytes),DeletedFiles=operation.Status.DeletedFiles+1,UpdatedAt=Now};}
    private void RemoveEmptyDirectories(string directory,CancellationToken token,Operation operation)
    {
        if(!Directory.Exists(directory))return;
        var pending=new Stack<string>();var visited=new List<string>();pending.Push(directory);
        while(pending.TryPop(out var parent))
        {token.ThrowIfCancellationRequested();StorageSecurity.RejectLinks(parent);CurrentItem(operation,parent);visited.Add(parent);foreach(var child in Directory.EnumerateDirectories(parent))pending.Push(child);if(visited.Count>MaximumFiles)throw new InvalidDataException("目录数量超限。");}
        foreach(var parent in visited.AsEnumerable().Reverse()){token.ThrowIfCancellationRequested();StorageSecurity.RejectLinks(parent);CurrentItem(operation,parent);Directory.Delete(parent,false);}
    }
}
