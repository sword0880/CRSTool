using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Core.Diagnostics;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

internal static class SetupRetentionChecks
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern bool CreateHardLink(string path,string existing,IntPtr attributes);
    private sealed class Clock:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private sealed class Interrupted:Exception;
    private static void Check(bool valid,string name)
    {
        if(!valid)throw new Exception(name);
        Console.WriteLine("PASS "+name);
    }

    internal static async Task RunAsync()
    {
        var root=Directory.CreateTempSubdirectory("CRS.Retention.").FullName;
        try
        {
            var clock=new Clock();
            var home=Path.Combine(root,"DesktopVersions");
            var desktop=Path.Combine(root,"Desktop");
            string Put(string relative,string content)
            {
                var path=Path.Combine(root,relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path,content);
                return path;
            }
            var data=Path.Combine(root,"data");
            var id=Guid.NewGuid().ToString("N");
            var activeHash=Hash(Put("Background/release.json","new"));
            var oldHash=Hash(Put("Maintenance/Background/"+id+"/previous/release.json","old"));
            Put("WorkerRecovery/"+activeHash+"/release.json","new");
            var oldCache=Put("WorkerRecovery/"+oldHash+"/release.json","old");
            var manifest=Put("data/maintenance/"+id+"/snapshot.json","snapshot");
            var upgrade=new WorkerUpgradeRecord(1,id,oldHash,activeHash,"2.0.1","2.0.2","Committed",true,clock.Now,Hash(manifest)){ProgramLayout=1};
            await new WorkerUpgradeJournalStore(data).WriteAsync(upgrade,default);
            Put("Maintenance/Background/"+id+"/terminal.json",JsonSerializer.Serialize(upgrade));
            Task<string> Audit()=>WorkerRecoveryInventory.CheckAsync(root,data,[],default);
            Check((await Audit()).Contains("清单引用一致"),"程序、快照和两代恢复缓存引用一致");
            // 模拟连续升级后旧事务混有丢失、破损、已回滚及正常归档，不能跨事务借用证明。
            var history=new List<InstallationDirectoryTransaction>();
            for(var i=0;i<64;i++)
            {
                var key=Guid.NewGuid().ToString("N");
                var path=Put("Maintenance/Background/"+key+"/failed/work","keep");
                history.Add(new("Worker",key,path,null,null,null,null,"","",1,4,[new("failed","Directory",1,4)]));
                var archive="data/maintenance/"+key+".json";
                if(i%4==1)Put(archive,"{");
                if(i%4>=2)Put(archive,JsonSerializer.Serialize(upgrade with{Id=key,Stage=i%4==2?"RolledBack":"Committed"}));
            }
            var scans=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>
                WorkerRecoveryInventory.CheckAsync(root,data,history,default))));
            Check(scans.All(s=>s.Contains("清单引用一致") && s.Contains("归档缺失或异常 32 项") &&
                s.Contains("回滚失败载荷 16 项") && s.Contains("其他旧事务 16 项")) &&
                history.All(item=>File.ReadAllText(item.Path)=="keep"),"四路并发核对 64 代混合归档，遗留载荷全部保留");
            File.WriteAllText(manifest,"partial");
            Check((await Audit()).Contains("未核实"),"快照清单变化时保留全部恢复资料");
            File.WriteAllText(manifest,"snapshot");
            File.Delete(oldCache);
            Check((await Audit()).Contains("未核实"),"缺失上代恢复缓存不可确认");
            var source=Put("DesktopVersions/Downloads/desktop-v1.0.1/CRS-Desktop-Setup-x64.exe","sample");
            Put("Desktop/1.0.8/app","old");
            Put("Desktop/1.0.9/app","current");
            var gate=Put("Desktop/maintenance/installation.lock","");
            var record=new InstallationJournalEntry(1,Guid.NewGuid(),"CRS.Desktop.Wpf","1.0.8","1.0.9",
                new string('A',64),new string('B',64),InstallationStage.Committed,false,clock.Now,clock.Now);
            await new JsonInstallationJournal(desktop,"desktop-installation.json").WriteAsync(record,default);
            var scope="Maintenance/Desktop/"+record.TransactionId.ToString("N");
            var payload=Put(scope+"/payload.json",JsonSerializer.Serialize(new{Format=1,record.TransactionId,Version="1.0.9",ArchiveSha256=record.CandidateManifestSha256}));
            var proof=JsonSerializer.Serialize(new{Format=1,Journal=record,ReceiptHash=Hash(payload)});
            var terminal=Put(scope+"/terminal.json",proof);
            var manager=new SetupRetention(home,desktop,clock);
            bool Blocked()=>manager.Preview(default).Items.Count==0;
            Check(Blocked(),"无下载回执不进入回收范围");
            manager.Register(new(1,0,1),Hash(source),default);
            Check(Blocked(),"未过期安装包保留");
            clock.Now=clock.Now.AddDays(31);
            Check(!Blocked(),"到期可预览");
            var repair=Put("Desktop/maintenance/repair-leases/active","repair");
            Check(Blocked() && File.Exists(source),"修复租约与安装包隔离互斥");
            File.Delete(repair);
            var stale=manager.Preview(default);
            var orphan=Put("Maintenance/Desktop/"+Guid.NewGuid().ToString("N")+"/terminal.json","{");
            try{manager.Execute(stale,default);throw new Exception("未阻断新增的不完整事务");}
            catch(JsonException){}
            Check(Blocked() && File.Exists(source),"预览后新增未完成升级，禁止沿用原预览");
            Directory.Delete(Path.GetDirectoryName(orphan)!,true);
            var ui=new DataCleanupViewModel(null){Retention=()=>manager};
            await ui.PreviewSetupsCommand.ExecuteAsync(null);
            Check(ui.SetupActions.Length==1 && !ui.ApplySetupPlanCommand.CanExecute(null),"只读预览不授权执行");
            ui.SetupConfirmed=true;
            Check(ui.ApplySetupPlanCommand.CanExecute(null),"确认后允许执行本次预览");
            ui.SetupAge=60;
            Check(!ui.ApplySetupPlanCommand.CanExecute(null)&&!ui.SetupConfirmed,"策略编辑清除确认");
            await ui.ApplySetupPlanCommand.ExecuteAsync(null);
            Check(File.Exists(source),"失效预览不移动文件");
            var lowSpace=new SetupRetention(home,desktop,clock){AvailableBytes=_=>4096};
            var lowPlan=lowSpace.Preview(default);
            try{lowSpace.Execute(lowPlan,default);throw new Exception("低磁盘仍执行");}catch(IOException){}
            Check(lowPlan.Items.Count==1 && File.Exists(source),"低磁盘可预览，禁止无回执余量的隔离操作");
            Check(lowPlan.Summary.Contains(clock.Now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm")+"（北京）"),
                "预览统一显示北京时间");
            var expired=manager.Preview(default);
            clock.Now=clock.Now.AddMinutes(11);
            try{manager.Execute(expired,default);throw new Exception("预览超时仍能执行");}catch(InvalidDataException){}
            Check(File.Exists(source),"十分钟过期的预览不能执行");
            var changed=manager.Preview(default);
            var copy=source+".safe";
            File.Move(source,copy);
            File.Copy(copy,source);
            File.SetLastWriteTimeUtc(source,File.GetLastWriteTimeUtc(copy));
            try{manager.Execute(changed,default);throw new Exception("同内容替换未识别");}catch(InvalidDataException){}
            Check(File.Exists(source) && Blocked(),"同路径、时间、大小和内容的替换文件仍受保护");
            File.Delete(source);
            File.Move(copy,source);
            var preview=manager.Preview(default);
            manager.SavePolicy(new(60));
            try{manager.Execute(preview,default);throw new Exception("旧预览未失效");}catch(InvalidDataException){}
            Check(Blocked() && File.Exists(source),"保留策略调整使旧预览失效");
            manager.SavePolicy(new());
            File.WriteAllText(terminal,"{}");
            Check(Blocked(),"安装凭据损坏时阻断");
            File.WriteAllText(terminal,proof);
            var rollback=Put("Desktop/maintenance/desktop-default.json","{}");
            Check(Blocked(),"恢复默认入口时保护所有下载");
            File.Delete(rollback);
            var lease=Put("DesktopVersions/.download-leases/test/lease","");
            Check(Blocked(),"活动下载阻断");
            Directory.Delete(Path.GetDirectoryName(lease)!,true);
            var link=Path.Combine(root,"recovery");
            Check(CreateHardLink(link,source,IntPtr.Zero)&&Blocked(),"文件与恢复目录硬链接时保留");
            File.Delete(link);
            var request=Guid.NewGuid();
            var startup="DesktopVersions/maintenance/startup/"+request.ToString("N");
            Put(startup+"/result.json","{\"State\":\"Ready\"}");
            var req=Put(startup+"/request.json",JsonSerializer.Serialize(new DesktopStartupConfirmation.Attempt(request,
                Path.Combine(desktop,"1.0.1",DesktopRelease.Executable),Path.Combine(desktop,"1.0.9",DesktopRelease.Executable),"1.0.9")));
            Check(Blocked(),"启动回退引用另一目录的旧版本");
            Directory.Delete(Path.GetDirectoryName(req)!,true);
            using(var busy=File.Open(gate,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                try{manager.Execute(manager.Preview(default),default);throw new Exception("升级锁未生效");}catch(IOException){}
            }
            void Crash(string at)
            {
                var broken=new SetupRetention(home,desktop,clock){Checkpoint=stage=>{if(stage==at)throw new Interrupted();}};
                try{broken.Execute(broken.Preview(default),default);throw new Exception("未进入 "+at);}catch(Interrupted){}
            }
            Crash("Moving");
            Check(File.Exists(source),"写隔离意图后中断仍保留原件");
            Crash("Moved");
            var held=Directory.GetFiles(Path.Combine(home,"maintenance","setup-retention","held")).Single();
            Check(!File.Exists(source)&&manager.Preview(default).Items.Single().Operation=="补记隔离","移动完成后中断可补记");
            manager.Execute(manager.Preview(default),default);
            Check(Blocked()&&File.Exists(held),"隔离期不允许提前回收");
            clock.Now=clock.Now.AddDays(8);
            var plan=manager.Preview(default);
            Check(CreateHardLink(link,held,IntPtr.Zero),"模拟预览后硬链接");
            try{manager.Execute(plan,default);throw new Exception("硬链接未阻断");}catch(InvalidDataException){}
            Check(File.Exists(held)&&File.Exists(link),"执行前重新核验硬链接");
            File.Delete(link);
            Crash("Purging");
            Check(File.Exists(held),"回收意图中断保留隔离文件");
            Crash("Removed");
            Check(!File.Exists(held)&&manager.Execute(manager.Preview(default),default)==0 && Blocked(),"删除后断电只记缺失，不重复删除");
            var second=Put("DesktopVersions/Downloads/desktop-v1.0.2/CRS-Desktop-Setup-x64.exe","second");
            manager.Register(new(1,0,2),Hash(second),default);
            clock.Now=clock.Now.AddDays(31);
            Check(manager.Execute(manager.Preview(default),default)==1 && !File.Exists(second),"常规隔离完成");
            clock.Now=clock.Now.AddDays(8);
            var due=manager.Preview(default);
            Check(manager.Execute(due,default)==1 && manager.Preview(default).Completed==2 && Blocked(),"二次预览后正常回收并记录终态");
            Check(!File.Exists(second) && Directory.GetFiles(Path.GetDirectoryName(held)!).Length==0,"未遗留载荷");
        }
        finally {Directory.Delete(root,true);}
    }
}
