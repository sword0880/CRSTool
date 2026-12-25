using CRS.Installer.Core.Transactions;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

internal static class InstallationMaintenanceChecks
{
    public static async Task RunAsync(string parent)
    {
        var root = Path.Combine(parent,"Sandbox","Desktop");
        var ledger = Path.Combine(parent,"Ledger");
        var now = DateTimeOffset.UtcNow;
        var journal = new JsonInstallationJournal(root,"desktop-installation.json");
        static void Check(bool ok,string message)
        {
            if (!ok) throw new Exception("目录维护：" + message);
        }
        string Add(string version, int days, InstallationStage stage, out InstallationJournalEntry record)
        {
            var id = Guid.NewGuid();
            var scope = TransactionProgramRoot(root,id);
            Directory.CreateDirectory(scope);
            var path = stage==InstallationStage.Committed ? Child(root,version) : Child(scope,"staged");
            Directory.CreateDirectory(Path.Combine(path,"lib"));
            File.WriteAllText(Path.Combine(path,"CRS.Desktop.Wpf.exe"),version);
            File.WriteAllText(Path.Combine(path,"lib","busy.dll"),"loaded");
            var archive = new string('A',64);
            WriteNewJson(Child(scope,"payload.json"),new {Format=1,TransactionId=id,Version=version,
                ArchiveSha256=archive,Files=Inventory(path,false)});
            record=new(1,id,"CRS.Desktop.Wpf","",version,"",archive,stage,false,now.AddDays(days),now.AddDays(days));
            InstallationMaintenance.RememberDesktop(root,record);
            return path;
        }
        var old = Add("1.0.2",-4,InstallationStage.Committed,out var previous);
        var back = Add("1.0.3",-3,InstallationStage.Committed,out _);
        var current = Add("1.0.1",-1,InstallationStage.Committed,out var confirmed);
        await journal.WriteAsync(confirmed,default);
        Directory.CreateDirectory(Child(root,"9.9.9"));
        var original = Inventory(old,false);
        string Inspect(string path)
        {
            foreach (var file in Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories))
                using (File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None)) { }
            return "volume_file_id";
        }
        MaintenanceResult Run(bool write,int days=0,string? crash=null) =>
            new InstallationMaintenance(root,ledger,write,Inspect,now.AddDays(days),default,
                stage=> { if (stage==crash) throw new Exception("模拟断电"); }).Desktop(p=>p==current);
        Check(Run(false).Items.Count(i=>i.State=="Eligible")==1 && !Directory.Exists(ledger),"预览不得写盘");
        using (var hold=File.Open(Path.Combine(old,"lib","busy.dll"),FileMode.Open,FileAccess.Read,FileShare.Read))
            Check(Run(true).Retry && Same(original,Inventory(old,false)),"旧版文件占用必须整代保留");
        File.WriteAllText(Path.Combine(old,"unexpected"),"unknown");
        Check(Run(true).Items.Any(i=>i.State=="Review" && i.Name=="1.0.2"),"异常新增文件不得移动");
        File.Delete(Path.Combine(old,"unexpected"));
        void Crash(string stage,int days)
        {
            try { Run(true,days,stage); throw new Exception("未触发断电点"); }
            catch (Exception ex) when (ex.Message=="模拟断电") { }
        }
        Crash("Moved",0);
        var target = Path.Combine(parent,"Sandbox","Maintenance","Quarantine","Desktop",previous.TransactionId.ToString("N"));
        Check(!Directory.Exists(old) && Same(original,Inventory(target,false)),"原子隔离中断未保留完整内容");
        Check(Run(true,1).IsolatedBytes>0 && Run(true,1).RemovedBytes==0,"中断恢复必须重算观察期");
        File.WriteAllText(Path.Combine(target,"unexpected"),"unknown");
        Check(Run(true,2).RemovedBytes==0 && File.Exists(Path.Combine(target,"unexpected")),"隔离期间新增文件必须停止回收");
        File.Delete(Path.Combine(target,"unexpected"));
        Crash("FileDeleted",2);
        Check(Run(true,3).RemovedBytes>0 && !Directory.Exists(target) && Run(true,4).RemovedBytes==0,"清理中断后续作且幂等");
        Check(Directory.Exists(back) && Directory.Exists(current) && Directory.Exists(Child(root,"9.9.9")),"降级保留与未知版本保护");
        var stage = Add("1.0.4",-5,InstallationStage.RolledBack,out _);
        Check(Run(true).IsolatedBytes>0 && !Directory.Exists(stage),"已验证回滚暂存可隔离");
        await journal.WriteAsync(confirmed with {Stage=InstallationStage.Prepared},default);
        try { Run(true,5); throw new Exception("未决事务允许执行"); } catch (InvalidDataException) { }
        Console.WriteLine("PASS 安装目录只读预览、占用、降级、二次核验、隔离、两处断电、幂等与未决保护。");
    }
}
