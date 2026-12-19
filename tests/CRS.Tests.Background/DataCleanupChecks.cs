using System.Security.Cryptography;
using System.Text.Json;
using CRS.Maintenance;
using CRS.Worker.Service;

internal static class DataCleanupChecks
{
    internal sealed class Clock:TimeProvider{public DateTimeOffset Value=new(2026,10,27,12,0,0,TimeSpan.FromHours(8));public override DateTimeOffset GetUtcNow()=>Value.ToUniversalTime();}
    private static int passed;
    private static void Check(bool condition,string text){if(!condition)throw new Exception("清理验收失败："+text);Console.WriteLine("PASS "+text);passed++;}
    private static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Put(string path,string value){Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,value);}
    internal sealed record Fixture(string Root,string Current,string[] Old,Clock Clock);
    internal static Fixture Create(string parent)
    {
        var root=Path.Combine(parent,Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var clock=new Clock();
        Put(Path.Combine(root,"scheduler-config.db"),"live database");Put(Path.Combine(root,"scheduler-config.db-wal"),"uncheckpointed facts");Put(Path.Combine(root,"scheduler-config.db-shm"),"shared");Put(Path.Combine(root,"service-key.dpapi"),"synthetic key only");Put(Path.Combine(root,"plugins/crs.national-team/raw/evidence.pdf"),"original evidence");
        var ids=Enumerable.Range(0,5).Select(_=>Guid.NewGuid().ToString("N")).ToArray();
        for(var i=0;i<ids.Length;i++)
        {
            var folder=Path.Combine(root,"maintenance",ids[i]);var files=new Dictionary<string,string>();
            foreach(var name in new[]{"service-key.dpapi","scheduler-config.db","plugins/crs.national-team/raw/captured.txt"}){var path=Path.Combine(folder,"snapshot",name);Put(path,"synthetic backup "+name);files.Add(name,Hash(path));}
            var release=new string('A',64);Put(Path.Combine(folder,"snapshot.json"),JsonSerializer.Serialize(new{Format=1,ReleaseHash=release,Files=files}));
            var record=new WorkerUpgradeRecord(1,ids[i],release,new string('B',64),"1.0.0","1.1.0","Committed",true,clock.Value.AddDays(-i),Hash(Path.Combine(folder,"snapshot.json")));
            Put(Path.Combine(root,"maintenance",i==0?"upgrade.json":ids[i]+".json"),JsonSerializer.Serialize(record));
        }
        var old=Path.Combine(root,"logs/service-20260901.jsonl");Put(old,"expired log");File.SetLastWriteTimeUtc(old,clock.Value.UtcDateTime.AddDays(-50));
        Put(Path.Combine(root,"logs/service-20261027.jsonl"),"today");Put(Path.Combine(root,"logs/unknown.tmp"),"unknown retain");
        Put(Path.Combine(root,"MaintenanceBackups/unknown.db"),"unknown preserve");
        return new(root,ids[0],ids.Skip(1).ToArray(),clock);
    }
    private static async Task DesktopVersionCleanupAsync(string parent)
    {
        Directory.CreateDirectory(parent);
        var dataRoot=Path.Combine(parent,"worker-data");
        var desktopRoot=Path.Combine(parent,"ProgramFiles","CRS","Desktop");
        Directory.CreateDirectory(dataRoot);
        foreach(var version in new[]{"1.0.5","1.0.6","1.0.7","1.0.8"})
        {
            var directory=Path.Combine(desktopRoot,version);
            Put(Path.Combine(directory,"CRS.Desktop.Wpf.exe"),new string('x',1024));
        }
        await using(var cleanup=new WorkerDataCleanup(dataRoot,new Clock(),null,desktopRoot))
        {
            var preview=cleanup.Audit(new());
            var desktop=preview.Entries.Where(x=>x.Category=="DesktopVersion").ToArray();
            Check(desktop.Length==4&&desktop.Count(x=>x.Eligible&&x.Selected)==2,
                "后台资料清理识别 Desktop 旧版本，只选中最新两版之外的版本");
            Check(desktop.Single(x=>x.Id=="desktop:1.0.8").Eligible==false&&
                desktop.Single(x=>x.Id=="desktop:1.0.7").Eligible==false,
                "后台资料清理始终保护最新 Desktop 和最近一个回滚版本");
            var submitted=cleanup.BeginPreview(Guid.NewGuid(),"admin",new());
            var ready=await Wait(cleanup,submitted);
            var result=await Wait(cleanup,cleanup.BeginExecute(Guid.NewGuid(),ready.OperationId,"admin"));
            Check(result.State=="Completed"&&result.DeletedFiles==2,
                "后台资料清理实际删除两份过旧 Desktop 版本");
            Check(Directory.Exists(Path.Combine(desktopRoot,"1.0.7"))&&Directory.Exists(Path.Combine(desktopRoot,"1.0.8"))&&
                !Directory.Exists(Path.Combine(desktopRoot,"1.0.5"))&&!Directory.Exists(Path.Combine(desktopRoot,"1.0.6")),
                "后台清理完成后仅保留最新版本和最近一个回滚版本");
        }

        Directory.CreateDirectory(Path.Combine(desktopRoot,"1.0.9"));
        await using(var cleanup=new WorkerDataCleanup(dataRoot,new Clock(),null,desktopRoot))
        {
            var preview=await Wait(cleanup,cleanup.BeginPreview(Guid.NewGuid(),"admin",new()));
            var oldest=preview.Entries.Single(x=>x.Id=="desktop:1.0.7");
            var rollback=preview.Entries.Single(x=>x.Id=="desktop:1.0.8");
            var latest=preview.Entries.Single(x=>x.Id=="desktop:1.0.9");
            Check(oldest.Eligible&&!rollback.Eligible&&!latest.Eligible,
                "新增更高版本后，重新预览只保护新的最新版本与回滚版本");
            var lockPath=Path.Combine(desktopRoot,"maintenance","installation.lock");
            using(var installerLock=new FileStream(lockPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                var locked=cleanup.Audit(new());
                Check(locked.Entries.Where(x=>x.Category=="DesktopVersion").All(x=>!x.Eligible),
                    "Desktop安装进行中时后台清理不选择任何桌面版本");
                var result=await Wait(cleanup,cleanup.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));
                Check(result.State=="Interrupted"&&Directory.Exists(Path.Combine(desktopRoot,"1.0.7")),
                    "扫描后安装锁被占用时执行拒绝删除");
            }
            Put(Path.Combine(desktopRoot,"maintenance","desktop-installation.json"),"{\"Stage\":\"Prepared\"}");
            var pending=cleanup.Audit(new());
            Check(pending.Entries.Where(x=>x.Category=="DesktopVersion").All(x=>!x.Eligible),
                "未完成或无法核验的桌面事务保护全部版本");
            Put(Path.Combine(desktopRoot,"maintenance","desktop-installation.json"),System.Text.Json.JsonSerializer.Serialize(new
            {
                SchemaVersion=1, TransactionId=Guid.NewGuid(), Product="CRS.Desktop.Wpf",
                CandidateVersion="1.0.7", CandidateManifestSha256=new string('A',64), Stage="Committed"
            }));
            var committed=cleanup.Audit(new());
            Check(!committed.Entries.Single(x=>x.Id=="desktop:1.0.7").Eligible,
                "即使已确认安装的版本不在最高两版中，也保留该版本");
        }
    }

    private static Dictionary<string,string> Fingerprints(string root)=>Directory.GetFiles(root,"*",SearchOption.AllDirectories).ToDictionary(x=>Path.GetRelativePath(root,x),Hash);
    private static async Task<DataCleanupStatus> Wait(WorkerDataCleanup service,DataCleanupStatus status,string sid="admin")
    {
        var until=DateTimeOffset.UtcNow.AddSeconds(20);
        while(status.State is "Scanning" or "Running"){if(DateTimeOffset.UtcNow>until)throw new TimeoutException();await Task.Delay(10);status=service.Status(status.OperationId,sid);}return status;
    }
    private static async Task<DataCleanupStatus> Preview(WorkerDataCleanup service,bool backups=true)=>await Wait(service,service.BeginPreview(Guid.NewGuid(),"admin",new(14,2,backups)));
    private static async Task Denied(Action action,string name)
    {await Task.Yield();try{action();}catch(Exception error) when(error is InvalidDataException or UnauthorizedAccessException or InvalidOperationException){Check(true,name);return;}throw new Exception("预期拒绝："+name);}
    public static async Task RunAsync()
    {
        var parent=Path.Combine(Path.GetTempPath(),"CRS.DataCleanup",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(parent);
        await DesktopVersionCleanupAsync(Path.Combine(parent,"desktop-retention"));
        VerifyServiceLog(Path.Combine(parent,"service-log"));
        await IncompleteRollback(parent);
        await RedactedBackupsAndReceipts(parent);
        await CleanupHistoryRetention(parent);
        var f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var before=Fingerprints(f.Root);var directories=Directory.GetDirectories(f.Root,"*",SearchOption.AllDirectories).Length;
            var audit=service.Audit(new());var after=Fingerprints(f.Root);
            Check(before.Count==after.Count&&before.All(x=>after[x.Key]==x.Value)&&directories==Directory.GetDirectories(f.Root,"*",SearchOption.AllDirectories).Length,"扫描完全只读，不写目录或记录");
            Check(audit.Progress is{ScannedFiles:23,VerifiedFiles:>0,VerifiedBytes:>0}
                &&audit.Progress.ScannedBytes==audit.Entries.Sum(x=>x.Bytes??0),"扫描如实累计文件数、大小与校验读取量，统计不依赖删除数量");
            Check(audit.Entries.Count(x=>x.Selected)==5&&audit.Entries.Count(x=>x.Category=="UpgradeBackup"&&x.Selected)==4,"默认选中过期日志与四份历史副本");
            Check(!audit.Entries.Single(x=>x.Id==f.Current).Eligible,"当前维护引用的快照始终保护");
            Check(audit.Entries.Count(x=>x.Category=="UpgradeBackup"&&x.Eligible)==4,"当前快照验证通过时默认只保留这一份");
            await Denied(()=>service.Audit(new(0,2,true)),"拒绝非法日志保留期");await Denied(()=>service.Audit(new(14,-1,true)),"拒绝负数的额外保留量");
            var scanning=service.BeginPreview(Guid.NewGuid(),"admin",new(14,2,true));
            Check(scanning is{State:"Scanning",Progress:not null}&&scanning.DeletedFiles==0,"异步扫描受理时立即提供独立扫描进度");
            var preview=await Wait(service,scanning);await Denied(()=>service.Status(preview.OperationId,"another-sid"),"预览按实际调用者身份隔离");
            var executeId=Guid.NewGuid();var running=service.BeginExecute(executeId,preview.OperationId,"admin");var complete=await Wait(service,running);
            Check(complete.State=="Completed"&&complete.DeletedFiles==9,"只清理一个过期日志和两份各四文件的旧快照");
            Check(complete.Progress is{ScannedFiles:0,VerifiedBytes:>0},"清理阶段重新计量校验读取，保留实际删除进度");
            Check(!Directory.Exists(Path.Combine(f.Root,"maintenance",f.Old[2]))&&!Directory.Exists(Path.Combine(f.Root,"maintenance",f.Old[3])),"旧快照已从回退位置弃用并完成清理");
            Check(Directory.Exists(Path.Combine(f.Root,"maintenance",f.Current))&&f.Old.Take(2).All(x=>Directory.Exists(Path.Combine(f.Root,"maintenance",x))),"保留当前和最近两份回退快照");
            Check(before.Where(x=>!x.Key.StartsWith("maintenance",StringComparison.OrdinalIgnoreCase)&&!x.Key.EndsWith("20260901.jsonl")).All(x=>File.Exists(Path.Combine(f.Root,x.Key))&&Hash(Path.Combine(f.Root,x.Key))==x.Value),"活动数据库、WAL/SHM、密钥、原件和未知资料字节未改变");
            Check(f.Old.All(x=>File.Exists(Path.Combine(f.Root,"maintenance",x+".json"))),"历史维护记录始终保留");
            Check(service.BeginExecute(executeId,preview.OperationId,"admin").DeletedFiles==complete.DeletedFiles,"同一操作编号重试不重复清理");
            await Denied(()=>service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"),"已使用的预览不能重复提交新清理");
        }
        await using(var restart=new WorkerDataCleanup(f.Root,f.Clock))Check(restart.Status(Directory.GetFiles(Path.Combine(f.Root,"maintenance/cleanup"),"*.json").Select(Path.GetFileNameWithoutExtension).Select(x=>Guid.ParseExact(x!,"N")).Single(),"admin").State=="Completed","完成结果经后台重启仍可查询");
        var interrupted=Guid.NewGuid();Put(Path.Combine(f.Root,"maintenance/cleanup",interrupted.ToString("N")+".json"),JsonSerializer.Serialize(new{Format=1,Id=interrupted,Sid="admin",PreviewId=Guid.NewGuid(),Status=new DataCleanupStatus(interrupted,"Running",f.Clock.Value,null,[],0,0,"synthetic crash")}));
        await using(var restart=new WorkerDataCleanup(f.Root,f.Clock)){var status=restart.Status(interrupted,"admin");Check(status.State=="Interrupted"&&!status.CountsComplete,"重启遇到在途记录时数量保持未知，不能报告删除零个");}
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            Put(Path.Combine(f.Root,"maintenance",f.Old[0],"snapshot/service-key.dpapi"),"damaged");var result=service.Audit(new(14,2,true));
            Check(!result.Entries.Single(x=>x.Id==f.Old[0]).Eligible&&result.Entries.Count(x=>x.Category=="UpgradeBackup"&&x.Eligible)==1,"损坏副本不计入保留两份，改保留后续完整副本");
            var preview=await Preview(service);f.Clock.Value=f.Clock.Value.AddMinutes(16);await Denied(()=>service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"),"过期预览不能执行");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var preview=await Wait(service,service.BeginPreview(Guid.NewGuid(),"admin",new()));
            Put(Path.Combine(f.Root,"maintenance",f.Current,"snapshot/service-key.dpapi"),"damaged after preview");
            var result=await Wait(service,service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));
            Check(result.State=="Interrupted"&&result.DeletedFiles==0,"只保留的一份快照发生变化时拒绝删除");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var preview=await Preview(service);Put(Path.Combine(f.Root,"maintenance/upgrade.json"),"changed after preview");var result=await Wait(service,service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));
            Check(result.State=="Interrupted"&&result.DeletedFiles==0&&File.Exists(Path.Combine(f.Root,"logs/service-20260901.jsonl")),"维护状态改变会在删除前拒绝整次清理");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var preview=await Preview(service);using var lease=new FileStream(Path.Combine(f.Root,"maintenance.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            var result=await Wait(service,service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));Check(result.State=="Interrupted"&&result.DeletedFiles==0,"升级维护锁被占用时不清理");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var preview=await Preview(service,false);Put(Path.Combine(f.Root,"logs/service-20260901.jsonl"),"new write after preview");
            var result=await Wait(service,service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));Check(result.State=="Interrupted"&&result.DeletedFiles==0,"扫描后日志被写入时保留，不能误删");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var preview=await Preview(service);Put(Path.Combine(f.Root,"maintenance",f.Old[0],"snapshot/service-key.dpapi"),"damaged after preview");
            var result=await Wait(service,service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));Check(result.State=="Interrupted"&&result.DeletedFiles==0,"准备保留的副本损坏时，在任何删除前拒绝执行");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var preview=await Preview(service);var added=Path.Combine(f.Root,"maintenance",f.Old[2],"snapshot/unknown-new.bin");Put(added,"new unknown data");
            var result=await Wait(service,service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));Check(result.State=="Interrupted"&&result.DeletedFiles==1&&File.Exists(added),"扫描后出现未知文件时保留整个副本，如实报告前面已删日志");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var currentPath=Path.Combine(f.Root,"maintenance/upgrade.json");var current=JsonSerializer.Deserialize<WorkerUpgradeRecord>(File.ReadAllText(currentPath))!;
            Put(currentPath,JsonSerializer.Serialize(current with{Stage="Prepared",NewFactsPossible=false}));var result=service.Audit(new(14,2,true));
            Check(!result.Entries.Any(x=>x.Category=="UpgradeBackup"&&x.Eligible),"未完成维护状态下所有历史副本均保留");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var outside=Path.Combine(parent,"outside-original");Directory.CreateDirectory(outside);Put(Path.Combine(outside,"do-not-touch"),"outside evidence");
            Directory.CreateSymbolicLink(Path.Combine(f.Root,"logs/linked-directory"),outside);
            // 日志范围从不递归扫描子目录；备份内的链接则直接保护该副本。
            Directory.CreateSymbolicLink(Path.Combine(f.Root,"maintenance",f.Old[2],"snapshot/linked-directory"),outside);
            var result=service.Audit(new(14,2,true));Check(!result.Entries.Single(x=>x.Id==f.Old[2]).Eligible&&File.ReadAllText(Path.Combine(outside,"do-not-touch"))=="outside evidence","备份链接不被遍历或选中，外部原件保留");
        }
        f=Create(parent);
        await using(var service=new WorkerDataCleanup(f.Root,f.Clock))
        {
            var preview=await Preview(service);var path=Path.Combine(f.Root,"maintenance",f.Old[2],"snapshot/scheduler-config.db");
            using(var locked=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
            {var result=await Wait(service,service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));Check(result.State=="Interrupted","文件占用时如实报告未完成");}
            var next=await Preview(service);Check(next.Entries.Any(x=>x.Category=="CleanupRemainder"&&x.Selected),"中断后识别已确认弃用的残留副本");
            var result2=await Wait(service,service.BeginExecute(Guid.NewGuid(),next.OperationId,"admin"));Check(result2.State=="Completed"&&!Directory.EnumerateDirectories(Path.Combine(f.Root,"maintenance/cleanup-trash")).Any(),"重新扫描后完成残留副本清理");
        }
        Console.WriteLine($"资料清理隔离验证通过：{passed} 项。隔离资料：{parent}");
    }
    private static async Task CleanupHistoryRetention(string parent)
    {
        var f=Create(parent);
        var maintenance=Path.Combine(f.Root,"maintenance");
        var old=f.Clock.Value.AddDays(-21);
        var expiredAudit=Guid.NewGuid();
        var referencedAudit=Guid.NewGuid();
        var recentAudit=Guid.NewGuid();
        var expiredTask=Guid.NewGuid();
        var indexedTask=Guid.NewGuid();
        var queuedTask=Guid.NewGuid();
        var reindexedTask=Guid.NewGuid();
        foreach(var id in new[]{expiredAudit,referencedAudit,recentAudit})
        {
            var at=id==recentAudit?f.Clock.Value.AddDays(-1):old;
            var status=new DataCleanupStatus(id,"Completed",at,null,[],0,0,"synthetic audit");
            WriteHistory("cleanup",id,new{Format=1,Id=id,Sid="admin",PreviewId=Guid.NewGuid(),Status=status},at);
        }
        Directory.CreateDirectory(Path.Combine(maintenance,"cleanup-trash",referencedAudit.ToString("N")+"-"+f.Old[0]));
        foreach(var id in new[]{expiredTask,indexedTask,queuedTask,reindexedTask})
        {
            var queued=id==queuedTask;
            var task=new DataCleanupTask(id,"Manual",queued?"Queued":"Completed",old,old,queued?null:old,0,0,true,"synthetic task");
            WriteHistory("cleanup-tasks",id,new{Format=1,Sid="admin",Task=task,AcknowledgedBy=Array.Empty<string>()},old);
        }
        var index=Path.Combine(maintenance,"cleanup-tasks/index.json");
        Put(index,JsonSerializer.Serialize(new{Format=1,Ids=new[]{indexedTask}}));
        await using var service=new WorkerDataCleanup(f.Root,f.Clock);
        var preview=await Wait(service,service.BeginPreview(Guid.NewGuid(),"admin",new(14,0,false)));
        Check(preview.Entries.Single(x=>x.Category=="ExpiredCleanupAudits").Files==1&&
            preview.Entries.Single(x=>x.Category=="ExpiredCleanupTasks").Files==2,"仅预览过期无引用的审计与已完成的脱离索引任务");
        Put(index,JsonSerializer.Serialize(new{Format=1,Ids=new[]{indexedTask,reindexedTask}}));
        var result=await Wait(service,service.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));
        Check(result.State=="Completed"&&result.DeletedFiles==3&&!Exists("cleanup",expiredAudit)&&!Exists("cleanup-tasks",expiredTask)&&
            Exists("cleanup",referencedAudit)&&Exists("cleanup",recentAudit)&&Exists("cleanup-tasks",indexedTask)&&
            Exists("cleanup-tasks",queuedTask)&&Exists("cleanup-tasks",reindexedTask),
            "后台清理执行前重新核对索引并保留引用中的审计及未完成任务");

        void WriteHistory(string category,Guid id,object value,DateTimeOffset at)
        {
            var path=Path.Combine(maintenance,category,id.ToString("N")+".json");
            Put(path,JsonSerializer.Serialize(value));
            File.SetLastWriteTimeUtc(path,at.UtcDateTime);
        }
        bool Exists(string category,Guid id)=>File.Exists(Path.Combine(maintenance,category,id.ToString("N")+".json"));
    }
    private static async Task IncompleteRollback(string parent)
    {
        var f=Create(parent);
        var id=Guid.NewGuid().ToString("N");
        var old=Path.Combine(f.Root,"maintenance",id);
        var snapshot=Path.Combine(old,"snapshot");
        var raw="plugins/crs.national-team/raw";
        var body="still referenced PDF bytes";
        var needed=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));
        var unusedBody="unused original bytes";
        var unused=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(unusedBody)));
        Put(Path.Combine(snapshot,raw,needed+".raw"),body);
        Put(Path.Combine(snapshot,raw,unused+".raw"),unusedBody);
        Put(Path.Combine(snapshot,"service-key.dpapi"),"synthetic backup service-key.dpapi");
        var protectedPath=Path.Combine(snapshot,"plugins/crs.national-team/storage-migrations/legacy.db");
        Put(protectedPath,"unknown archived original");
        var archive=Path.Combine(f.Root,"maintenance",id+".json");
        var record=new WorkerUpgradeRecord(1,id,new string('A',64),new string('B',64),"1.0.0","1.1.0","RolledBack",false,f.Clock.Value.AddDays(-20),null);
        Put(archive,JsonSerializer.Serialize(record));
        var database=Path.Combine(f.Root,"plugins/crs.national-team/data/market.db");
        Directory.CreateDirectory(Path.GetDirectoryName(database)!);
        SQLitePCL.Batteries_V2.Init();
        using(var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command=connection.CreateCommand();
            command.CommandText=$"CREATE VIEW worker_retained_raw_hash_v1 AS SELECT '{needed}' AS hash";
            command.ExecuteNonQuery();
        }
        var destination=Path.Combine(f.Root,raw,needed+".raw");
        await using var service=new WorkerDataCleanup(f.Root,f.Clock);
        var preview=service.Audit(new());
        var item=preview.Entries.Single(x=>x.Id==id);
        Check(item is{Category:"IncompleteUpgradeBackup",Selected:true,Files:3}&&!File.Exists(destination),"回滚残缺快照可预览，预览不恢复或删除原件");
        var scheduled=service.TryStartAutomatic(default,AutomaticCleanupSchedule.Default with{DutyCycle=1})
            ??throw new InvalidOperationException("自动清理任务未启动。");
        var completed=await scheduled;
        Check(completed.State=="Completed"&&completed.Message.Contains("恢复 1 份")&&Hash(destination)==needed
            &&!File.Exists(Path.Combine(snapshot,raw,needed+".raw"))&&!File.Exists(Path.Combine(f.Root,raw,unused+".raw"))
            &&File.Exists(protectedPath)&&File.Exists(archive),"后台清理恢复当前引用，清理可证明的回滚残留并保护未知迁移归档");
        Check(!service.Audit(new()).Entries.Single(x=>x.Id==id).Eligible,"后续自动扫描不重复弃用已清理的文件");
        File.Delete(destination);
        Put(Path.Combine(snapshot,raw,needed+".raw"),body);
        Put(Path.Combine(f.Root,"plugins/crs.national-team",NationalTeamRawRetention.DisabledMarker),"discard-v1");
        var second=await Preview(service);
        var afterOptOut=await Wait(service,service.BeginExecute(Guid.NewGuid(),second.OperationId,"admin"));
        Check(afterOptOut.State=="Completed"&&!File.Exists(destination)&&!File.Exists(Path.Combine(snapshot,raw,needed+".raw")),
            "永久弃用原件后清理旧快照不会把原件恢复到活动目录");
    }
    private static async Task RedactedBackupsAndReceipts(string parent)
    {
        var f=Create(parent);
        var maintenance=Path.Combine(f.Root,"maintenance");
        var marker="plugins/crs.national-team/"+NationalTeamRawRetention.DisabledMarker;
        Put(Path.Combine(f.Root,marker),"discard-v1");
        var markerCopy=Path.Combine(maintenance,f.Current,"snapshot",marker);
        Put(markerCopy,"discard-v1");
        Amend(f.Current,"upgrade.json",marker,Hash(markerCopy));
        var raw="plugins/crs.national-team/raw/"+new string('A',64)+".raw";
        Amend(f.Old[0],f.Old[0]+".json",raw,new string('A',64));
        Amend(f.Old[0],f.Old[0]+".json","logs/service-20260901.jsonl",new string('C',64));
        Amend(f.Old[1],f.Old[1]+".json","backup/missing.db",new string('B',64));
        var id=Guid.NewGuid().ToString("N");
        var detached=Path.Combine(maintenance,id+".json");
        var prior=JsonSerializer.Deserialize<WorkerUpgradeRecord>(File.ReadAllText(Path.Combine(maintenance,f.Old[0]+".json")))!;
        Put(detached,JsonSerializer.Serialize(prior with{Id=id,UpdatedUtc=f.Clock.Value.AddDays(-60)}));
        File.SetLastWriteTimeUtc(detached,f.Clock.Value.UtcDateTime.AddDays(-60));
        await using var cleanup=new WorkerDataCleanup(f.Root,f.Clock);
        var preview=await Wait(cleanup,cleanup.BeginPreview(Guid.NewGuid(),"admin",new()));
        Check(preview.Entries.Single(x=>x.Id==f.Old[0]).Selected&&!preview.Entries.Single(x=>x.Id==f.Old[1]).Eligible
            &&preview.Entries.Any(x=>x.Id==id&&x.Category=="DetachedUpgradeReceipt"&&x.Selected),
            "新回退点已验证原件停用时，区分可弃用快照、缺少数据库的快照和过期无关联回执");
        var result=await Wait(cleanup,cleanup.BeginExecute(Guid.NewGuid(),preview.OperationId,"admin"));
        Check(result.State=="Completed"&&!Directory.Exists(Path.Combine(maintenance,f.Old[0]))&&!File.Exists(detached)
            &&Directory.Exists(Path.Combine(maintenance,f.Old[1]))&&Directory.Exists(Path.Combine(maintenance,f.Current)),
            "清理后保留当前回退点和缺少重要资料的历史快照");

        void Amend(string snapshotId,string journalName,string relative,string hash)
        {
            var manifestFile=Path.Combine(maintenance,snapshotId,"snapshot.json");
            var document=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestFile))!;
            document["Files"]![relative]=hash;
            Put(manifestFile,document.ToJsonString());
            var journalPath=Path.Combine(maintenance,journalName);
            var journal=JsonSerializer.Deserialize<WorkerUpgradeRecord>(File.ReadAllText(journalPath))!;
            Put(journalPath,JsonSerializer.Serialize(journal with{BackupManifestHash=Hash(manifestFile)}));
        }
    }

    private static void VerifyServiceLog(string root)
    {
        var clock = new Clock { Value = new(2026, 10, 27, 23, 59, 0, TimeSpan.FromHours(8)) };
        var logs = Path.Combine(root, "logs");
        var unknown = Path.Combine(logs, "service-unknown1.jsonl");
        Put(unknown, "unknown file");
        for (var days = 1; days <= 15; days++)
            Put(Path.Combine(logs, $"service-{clock.Value.AddDays(-days):yyyyMMdd}.jsonl"), "old log");

        var first = Path.Combine(logs, "service-20261027.jsonl");
        var next = Path.Combine(logs, "service-20261028.jsonl");
        using (var log = new ServiceEventLog(root, clock))
        {
            log.Write("Started", "service", "line 1\r\nline 2");
            clock.Value = clock.Value.AddMinutes(2);
            var nearLimit = new string('x', 1024 * 1024);
            for (var entry = 0; entry < 6; entry++) log.Write("Diagnostic", "service", nearLimit);
            log.Write("Overflow", "service", "should be suppressed");
        }

        using var record = JsonDocument.Parse(File.ReadLines(first).Single());
        var fields = record.RootElement;
        var timestamp = fields.GetProperty("time").GetDateTimeOffset();
        Check(timestamp.Offset == TimeSpan.FromHours(8) && timestamp.Day == 27
            && fields.GetProperty("category").GetString() == "Started" && fields.GetProperty("job").GetString() == "service"
            && fields.GetProperty("result").GetString() == "line 1\r\nline 2", "服务日志使用北京时间和兼容的单行 JSON 字段");
        Check(File.ReadLines(next).Count() == 5, "北京时间跨日写入新文件，达到每日容量后停止追加");
        Check(File.Exists(unknown) && Directory.GetFiles(logs, "*.jsonl").Length == 18,
            "写日志和跨日轮转只追加文件，保留期统一交给资料清理");
    }
}
