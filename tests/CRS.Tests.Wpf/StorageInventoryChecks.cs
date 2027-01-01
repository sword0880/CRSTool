using System.IO;
using CRS.Installer.Core.Transactions;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;

internal static class StorageInventoryChecks
{
    // 仅显式本机验收调用，不接收外部路径，不提交后台预览和执行命令。
    internal static async Task InspectLocalAsync()
    {
        var snapshot=await StorageInventoryReader.ReadAsync(default);
        Console.WriteLine(snapshot.Summary);
        Console.WriteLine(snapshot.Maintenance);
        foreach(var row in snapshot.Rows)
            Console.WriteLine($"{row.Location} {row.Area} {row.Size} {row.Status}");
    }

    internal static async Task RunAsync()
    {
        var root=Directory.CreateTempSubdirectory("CRS.Inventory.").FullName;
        var local=Path.Combine(root,"local");
        var common=Path.Combine(root,"common");
        var program=Path.Combine(root,"program");
        var link=Path.Combine(local,"CRS","junction");
        var madeLink=false;
        string Put(string parent,string relative,int size)
        {
            var path=Path.Combine(parent,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path,new byte[size]);
            return path;
        }
        Task<StorageInventory> Read(CancellationToken token)=>StorageInventoryReader.ReadRootsAsync(local,common,program,token);
        try
        {
            var missing=await Read(default);
            Check(missing.MissingRoots==4 && missing.Rows.Count==0 && !Directory.Exists(local),"缺失目录不创建");
            var setup=Put(local,"CRSTool/DesktopVersions/Downloads/desktop-v1.0.7/CRS-Desktop-Setup-x64.exe",70);
            Put(local,"CRSTool/DesktopVersions/.download-leases/pending",10);
            Put(local,"CRS/WebView2/private-cookie",4);
            Put(local,"CRS/data/private-ledger.db-wal",6);
            Put(local,"CRS/logs/old.log",9);
            Put(local,"CRS/unclassified",2);
            Put(common,"CRS/Background/maintenance/"+Guid.NewGuid().ToString("N")+"/snapshot/store",50);
            Put(common,"CRS/Background/service-key.dpapi",5);
            Put(program,"CRS/DatabaseSandbox/db",7);
            Put(program,"CRS/WorkerRecovery/package",8);
            Put(program,"CRS/Maintenance/Background/incomplete-test/failed",11);
            var outside=Put(root,"outside/foreign",1000);
            using var lease=new FileStream(setup,FileMode.Open,FileAccess.Read,FileShare.None);
            var first=await Read(default);
            Check(first.Protected==100 && first.Review==82 && first.Skipped==0,"分域加总，使用中、未知、日志、升级和恢复资料保留");
            Check(first.Rows.Single(x=>x.Area=="需保留的安装包").Bytes==70 && first.Rows.All(x=>!x.ToString().Contains("private-")),"固定分类不显示用户文件名");
            Check(File.Exists(setup) && File.Exists(outside) && lease.Length==70,"盘点不移动或修改安装包");
            try
            {
                Directory.CreateSymbolicLink(link,Path.GetDirectoryName(outside)!);
                madeLink=true;
            }
            catch(UnauthorizedAccessException) { Console.WriteLine("SKIP 无创建符号链接权限"); }
            if(madeLink)
            {
                var linked=await Read(default);
                Check(linked.Skipped>0 && linked.Protected+linked.Review==182,"拒绝越界目录链接并报告不完整");
            }
            var desktop=Path.Combine(program,"CRS","Desktop");
            Directory.CreateDirectory(Path.Combine(desktop,"1.0.9"));
            Directory.CreateDirectory(Path.Combine(desktop,"1.0.8"));
            var journal=new JsonInstallationJournal(desktop,"desktop-installation.json");
            var now=DateTimeOffset.UtcNow;
            var record=new InstallationJournalEntry(1,Guid.NewGuid(),"CRS.Desktop.Wpf","1.0.8","1.0.9",
                new string('A',64),new string('B',64),InstallationStage.Committed,false,now,now);
            await journal.WriteAsync(record,default);
            Put(local,"CRSTool/DesktopVersions/Downloads/desktop-v1.0.8/CRS-Desktop-Setup-x64.exe",5);
            Put(local,"CRSTool/DesktopVersions/Downloads/desktop-v1.0.9/CRS-Desktop-Setup-x64.exe",5);
            Check((await Read(default)).Rows.Single(x=>x.Area=="需保留的安装包").Bytes==80,"活动下载期间全部保护");
            File.Delete(Path.Combine(local,"CRSTool/DesktopVersions/.download-leases/pending"));
            Check((await Read(default)).Rows.Single(x=>x.Area=="需保留的安装包").Bytes==80,"独占文件不会被误判为空闲");
            lease.Dispose();
            var released=await Read(default);
            Check(released.Rows.Single(x=>x.Area=="版本安装包").Bytes==70 &&
                released.Rows.Single(x=>x.Area=="需保留的安装包").Bytes==10,"只将比上代更早的空闲安装包列入待核");
            await journal.WriteAsync(record with{Stage=InstallationStage.RolledBack},default);
            Check((await Read(default)).Rows.All(x=>x.Area!="版本安装包"),"回滚后无旧安装包候选");
            File.WriteAllText(Path.Combine(desktop,"maintenance","desktop-installation.json"),"{");
            Check((await Read(default)).Rows.All(x=>x.Area!="版本安装包"),"损坏回执下保留全部安装包");
            var model=new DataCleanupViewModel(null){ReadInventory=Read};
            await model.InspectStorageCommand.ExecuteAsync(null);
            Check(model.HasStorageRows && !model.SubmitTaskCommand.CanExecute(null) && !model.ExecuteCommand.CanExecute(null),
                "无后台管理权限仍可盘点，不能提交清理");
            var stalled=new DataCleanupViewModel(null){ReadInventory=async token=>{
                await Task.Delay(Timeout.Infinite,token);
                return first;
            }};
            var waiting=stalled.InspectStorageCommand.ExecuteAsync(null);
            Check(!stalled.InspectStorageCommand.CanExecute(null),"盘点期间不接受重复请求");
            stalled.InspectStorageCommand.Cancel();
            await waiting;
            Check(!stalled.HasStorageRows && stalled.InventorySummary.Contains("已停止"),"取消不展示部分结果");
        }
        finally
        {
            if(madeLink)Directory.Delete(link);
            Directory.Delete(root,true);
        }
    }
    private static void Check(bool passed,string description)
    {
        if(!passed)throw new InvalidOperationException(description);
        Console.WriteLine("PASS "+description);
    }
}
