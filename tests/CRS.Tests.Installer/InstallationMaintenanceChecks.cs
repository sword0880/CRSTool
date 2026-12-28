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
        var back = Add("1.0.3",-3,InstallationStage.Committed,out var backEntry);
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
        Check(!Run(false).Items.Any(i=>i.State=="Eligible") && !Directory.Exists(ledger),
            "连续提交但没有启动证据时，预览必须保留历史版本");
        Check(!InstallationMaintenance.RecordDesktopStartup(root, backEntry, (_,_)=>null),
            "启动提前退出不得写确认");
        Check(InstallationMaintenance.RecordDesktopStartup(root, backEntry, (exe,at)=>
            exe==Child(back,"CRS.Desktop.Wpf.exe") && at==backEntry.UpdatedAt ? 101 : null),
            "启动确认绑定版本路径和提交时间");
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
        var normal = Add("1.0.0",-7,InstallationStage.Committed,out var ordinary);
        var steps = new List<string>();
        var fast = new InstallationMaintenance(root,ledger,true,Inspect,now,default,steps.Add,batchSize:1)
            .Desktop(p=>p==current);
        Check(fast.RemovedBytes>0 && fast.IsolatedBytes==0 && !fast.Retry && !Directory.Exists(normal) &&
            !Directory.Exists(Child(parent,"Sandbox/Maintenance/Quarantine/Desktop/"+ordinary.TransactionId.ToString("N"))) &&
            steps.SequenceEqual(["Planned","Moved","Quarantined","Purging","FileDeleted","FileDeleted","DirectoryDeleted","Purged","ReceiptDeleted"]) &&
            !Directory.Exists(TransactionProgramRoot(root,ordinary.TransactionId)),
            "正常旧版本必须整代隔离并复核，同轮回收，只占一个处理名额");
        var pending = Add("1.0.5",-6,InstallationStage.Committed,out var pendingEntry);
        Crash("Quarantined",0);
        var isolated = Child(parent,"Sandbox/Maintenance/Quarantine/Desktop/"+pendingEntry.TransactionId.ToString("N"));
        var ticketPath = Child(ledger,pendingEntry.TransactionId.ToString("N")+".json");
        var oldTicket = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ticketPath))!.AsObject();
        oldTicket.Remove("Observe");
        oldTicket.Remove("Bytes");
        File.WriteAllText(ticketPath,oldTicket.ToJsonString());
        Check(!Directory.Exists(pending) && Run(false).Items.Any(i=>i.Name=="1.0.5" &&
            i.State=="Quarantined" && i.Due==null) && Directory.Exists(isolated),"旧账本预览不得提前删除");
        File.WriteAllText(Child(isolated,"extra.txt"),"user");
        Check(Run(true).RemovedBytes==0 && File.Exists(Child(isolated,"extra.txt")),"复核出现新增文件不得立即回收");
        File.Delete(Child(isolated,"extra.txt"));
        Crash("DirectoryDeleted",0);
        Check(Run(true).RemovedBytes==0 && !Directory.Exists(isolated) && File.ReadAllText(ticketPath).Contains("Purged"),
            "旧账本应立即回收，末次目录删除后中断可恢复");
        var stage = Add("1.0.4",-5,InstallationStage.RolledBack,out _);
        Check(Run(true).IsolatedBytes>0 && !Directory.Exists(stage),"已验证回滚暂存可隔离");
        // 旧版只有清单和安装日志。模拟残缺、回滚暂存、缺证据及跨轮续作。
        string Legacy(string version, bool staged=false, bool incomplete=false)
        {
            var dir = Add(version,-8,staged ? InstallationStage.RolledBack : InstallationStage.Committed,out var entry);
            File.Delete(Child(TransactionProgramRoot(root,entry.TransactionId),"terminal.json"));
            var rows = new List<(string Event,string Stage)> {
                ("DesktopInstallPrepared","Prepared"),("DesktopPayloadVerified","Staged") };
            if (staged) rows.Add(("DesktopInstallRecoveredRolledBack","RolledBack"));
            else if (!incomplete) rows.AddRange([("DesktopVersionActivated","Switched"),
                ("DesktopShortcutVerified","Healthy"),("DesktopInstallCommitted","Committed")]);
            foreach (var row in rows)
                File.AppendAllText(Child(root,"maintenance/installer.jsonl"),System.Text.Json.JsonSerializer.Serialize(
                    new { TimestampUtc=entry.UpdatedAt,row.Event,entry.TransactionId,
                        Properties=new { product=entry.Product,version,stage=row.Stage } })+"\n");
            File.AppendAllText(Child(root,"maintenance/installer.jsonl"),System.Text.Json.JsonSerializer.Serialize(
                new { TimestampUtc=entry.UpdatedAt,Event="DesktopVersionRetentionCompleted",entry.TransactionId,
                    Properties=new { removedDirectories=1,retainedDirectories=2 } })+"\n");
            return dir;
        }
        Check(Run(true,5).RemovedBytes>0,"先回收上一个用例中已到期的暂存目录");
        var partial = Legacy("0.9.1");
        File.Delete(Child(partial,"CRS.Desktop.Wpf.exe"));
        var full = Legacy("0.9.2");
        var rolled = Legacy("0.9.3",true);
        var extra = Legacy("0.9.4");
        File.WriteAllText(Child(extra,"unregistered.txt"),"private");
        var changed = Legacy("0.9.5");
        File.WriteAllText(Child(changed,"lib/busy.dll"),"changed");
        var unknown = Legacy("0.9.6",incomplete:true);
        var preview = Run(false,6);
        Check(preview.Items.Count(x=>x.State=="Eligible")==3 && Directory.Exists(rolled) &&
            Directory.Exists(partial),"历史预览必须核对完整清单或严格子集且不移动");
        var firstBatch = Run(true,6);
        Check(firstBatch.Items.Any(x=>x.State=="Deferred") && firstBatch.Retry &&
            new[]{partial,full,rolled}.Count(Directory.Exists)==1,"历史清理每轮至多两代");
        var secondBatch = Run(true,6);
        Check(secondBatch.IsolatedBytes>0 && !Directory.Exists(partial) && !Directory.Exists(full) &&
            !Directory.Exists(rolled),"旧代残留与已回滚暂存应续作隔离");
        Check(firstBatch.RemovedBytes+secondBatch.RemovedBytes>0 &&
            firstBatch.Items.Concat(secondBatch.Items).Any(x=>x.Name=="0.9.2" && x.State=="Purged"),
            "完整旧版即使使用历史回执也应同轮释放");
        var partialTicket = Directory.EnumerateFiles(ledger,"*.json").Single(p=>File.ReadAllText(p).Contains("0.9.1"));
        var legacyTicket = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(partialTicket))!.AsObject();
        legacyTicket.Remove("Observe");
        File.WriteAllText(partialTicket,legacyTicket.ToJsonString());
        var beforeDue = new InstallationMaintenance(root,ledger,true,Inspect,now.AddDays(7).AddTicks(-1),default)
            .Desktop(p=>p==current);
        Check(beforeDue.RemovedBytes==0 && beforeDue.Items.Count(i=>i.State=="Quarantined" &&
            i.Due==now.AddDays(7))==2,"旧账本残缺版本和回滚暂存必须观察整整 24 小时");
        Check(Run(true,7).Items.Count(i=>i.State=="Purged")==2 &&
            Run(true,8).RemovedBytes==0,"历史异常期满复核并幂等回收");
        Check(Directory.Exists(extra) && Directory.Exists(changed) && Directory.Exists(unknown) &&
            Directory.Exists(back) && Directory.Exists(current),"不明文件、已变更、未决、当前和上代不得移除");
        var stageInspector = new StageInspector();
        MaintenanceResult MarkedRun(int days) => new InstallationMaintenance(root,ledger,true,Inspect,
            now.AddDays(days),default,stageInspector:stageInspector).Desktop(p=>p==current);
        var markedStage = Legacy("0.9.7",true);
        var damagedStage = Legacy("0.9.8",true);
        File.Delete(Child(damagedStage,"lib/busy.dll"));
        var markedBatch = MarkedRun(10);
        Check(!Directory.Exists(markedStage) && Directory.Exists(damagedStage) &&
            markedBatch.Items.Any(i=>i.Name=="0.9.7/staged" && i.Due==now.AddDays(11)) &&
            markedBatch.Items.Any(i=>i.Name=="0.9.8/staged" && i.State=="Review"),
            "仅允许完整已回滚暂存载荷携带已核验标记");
        Check(MarkedRun(10).RemovedBytes==0 && Run(true,11).RemovedBytes==0,
            "观察期未满或缺少标记检查器时不能回收");
        stageInspector.Marked=false;
        Check(MarkedRun(11).RemovedBytes==0,"标记消失时不得回收");
        stageInspector.Marked=true;
        Check(MarkedRun(11).RemovedBytes>0 && stageInspector.VerifiedFiles==2 && MarkedRun(12).RemovedBytes==0,
            "带来源标记的完整暂存目录期满逐文件复核后回收一次");
        Console.WriteLine("PASS 历史暂存来源标记、完整性要求、观察期与删除前复核。");
        string Temp(string prefix)
        {
            var f=prefix+"."+Guid.NewGuid().ToString("N")+".tmp";
            File.WriteAllText(f,"");
            File.SetLastWriteTimeUtc(f,now.AddDays(-2).UtcDateTime);
            return f;
        }
        var metadata=Child(root,"maintenance/desktop-installation.json");
        var expired=Temp(metadata);
        var fresh=Temp(metadata);
        File.SetLastWriteTimeUtc(fresh,now.AddHours(-1).UtcDateTime);
        var foreign=Temp(Child(root,"maintenance/other.json"));
        var nonempty=Temp(metadata);
        File.WriteAllText(nonempty,"unknown");
        File.SetLastWriteTimeUtc(nonempty,now.AddDays(-2).UtcDateTime);
        var empty=TransactionProgramRoot(root,Guid.NewGuid());
        Directory.CreateDirectory(empty);
        Directory.SetLastWriteTimeUtc(empty,now.AddDays(-3).UtcDateTime);
        var never=Child(root,"maintenance/installation.lock");
        File.WriteAllText(never,"");
        var previewMetadata=Run(false);
        Check(previewMetadata.Items.Any(i=>i.State=="EligibleMetadata") && File.Exists(expired) &&
            Directory.Exists(empty),"预览不得清理记录或空目录");
        using (File.Open(expired,FileMode.Open,FileAccess.Read,FileShare.None))
            Check(Run(true).Retry && File.Exists(expired),"锁定的临时文件不得清理");
        Run(true);
        Check(!Directory.Exists(empty) && !File.Exists(expired) && File.Exists(fresh) &&
            File.Exists(nonempty) && File.Exists(foreign) && File.Exists(never) && File.Exists(metadata),
            "只清理确定来源的过期空临时文件和空事务目录");
        Add("0.8.1",-10,InstallationStage.Committed,out var interrupted);
        var pendingRecords=TransactionProgramRoot(root,interrupted.TransactionId);
        Crash("ReceiptDeleted",15);
        Check(File.Exists(Child(pendingRecords,"terminal.json")) && !File.Exists(Child(pendingRecords,"payload.json")),
            "回执清理断电后终态应保持可核验");
        Run(true,15);
        Check(!Directory.Exists(pendingRecords) && Directory.Exists(TransactionProgramRoot(root,confirmed.TransactionId)),
            "清理中断恢复只应处理结案事务");
        Console.WriteLine("PASS 历史安装回执、未知内容保护、临时文件、空目录、预览与中断续作。");
        Console.WriteLine("PASS 历史桌面残缺版本、完整版本、暂存、冲突证据和分批回收。");
        await journal.WriteAsync(confirmed with {Stage=InstallationStage.Prepared},default);
        try { Run(true,5); throw new Exception("未决事务允许执行"); } catch (InvalidDataException) { }
        Console.WriteLine("PASS 安装目录只读预览、占用、降级、二次核验、隔离、两处断电、幂等与未决保护。");

        // 独立目录模拟 A 正常运行、B/C 安装成功但连续提前退出、D 恢复正常。
        root = Path.Combine(parent,"StartupSandbox","Desktop");
        ledger = Path.Combine(parent,"StartupLedger");
        journal = new JsonInstallationJournal(root,"desktop-installation.json");
        var a = Add("3.0.1",-5,InstallationStage.Committed,out var first);
        var b = Add("3.0.2",-4,InstallationStage.Committed,out var second);
        current = Add("3.0.3",-3,InstallationStage.Committed,out var third);
        await journal.WriteAsync(third,default);
        var fake = Child(root,"maintenance/ready.json");
        WriteNewJson(fake,new {Version="3.0.2", ProcessId=101});
        Check(Run(true).RemovedBytes==0 && Directory.Exists(a),"用户回执不能授权回收 A");
        var file = Child(a,"lib/busy.dll");
        File.WriteAllText(file,"damaged");
        try { InstallationMaintenance.RecordDesktopStartup(root,first,(_,_)=>101); throw new Exception("损坏版本允许确认"); }
        catch (InvalidDataException) { }
        File.WriteAllText(file,"loaded");
        Check(InstallationMaintenance.RecordDesktopStartup(root,first,(_,_)=>101) &&
            !InstallationMaintenance.RecordDesktopStartup(root,first,(_,_)=>102),"启动回执不可覆盖");
        var proofA = Child(TransactionProgramRoot(root,first.TransactionId),"startup.json");
        var proofB = Child(TransactionProgramRoot(root,second.TransactionId),"startup.json");
        File.Copy(proofA,proofB);
        try { Run(true); throw new Exception("跨事务复用启动确认"); } catch (InvalidDataException) { }
        File.Delete(proofB);
        Check(Run(true).Items.Any(i=>i.Name=="3.0.1" && i.State=="Keep") &&
            Directory.Exists(a) && Directory.Exists(b) && Directory.Exists(current),"B/C 连续失败必须保留 A");
        current = Add("3.0.4",-2,InstallationStage.Committed,out var fourth);
        await journal.WriteAsync(fourth,default);
        Check(Run(true).RemovedBytes>0 && !Directory.Exists(b) && Directory.Exists(a),
            "可回收中间未确认版本但不可淘汰 A");
        Check(InstallationMaintenance.RecordDesktopStartup(root,fourth,(_,_)=>104),"确认 D");
        try
        {
            new InstallationMaintenance(root,ledger,false,_=>throw new Exception("回退选择不应触发清理"),
                DateTimeOffset.UtcNow,default).PrepareDefaultRollback(fourth.TransactionId,"3.0.1",
                    path => path == current,_=>throw new Exception("已启动的新版本不应回退"));
            throw new Exception("允许回退已确认启动的版本");
        }
        catch (InvalidOperationException) { }
        Check(!File.Exists(Child(root,"maintenance/desktop-default.json")),"已确认启动的新版不得触发默认回退");
        Check(Run(true).RemovedBytes==0 && Directory.Exists(a),"当前 D 不能充当自身回退版本");
        current = Add("3.0.5",-1,InstallationStage.Committed,out var fifth);
        await journal.WriteAsync(fifth,default);
        File.WriteAllText(Child(root,"3.0.4/lib/busy.dll"),"damaged");
        Check(Run(true).Items.Any(i=>i.Name=="3.0.4" && i.State=="Review") && Directory.Exists(a),
            "已确认的 D 损坏时仍应保护 A");
        File.WriteAllText(Child(root,"3.0.4/lib/busy.dll"),"loaded");
        Run(true);
        Check(!Directory.Exists(a) && !File.Exists(proofA) && Directory.Exists(Child(root,"3.0.4")) &&
            Directory.Exists(current) && Run(true).RemovedBytes==0,"D 可用后回收 A 及其凭据，重复执行幂等");
        Console.WriteLine("PASS 连续启动失败、伪造回执、载荷损坏、回退保护及确认轮换。");
        MaintenanceResult Single(bool write) =>
            new InstallationMaintenance(root,ledger,write,Inspect,now,default).DesktopCurrentOnly(p => p == current);
        var previousPath = Child(root, "3.0.4");
        Check(Single(true).RemovedBytes == 0 && Directory.Exists(previousPath), "新版尚未确认时保留回退能力");
        Check(InstallationMaintenance.RecordDesktopStartup(root, fifth, (_,_) => 105), "确认 E");
        Check(Single(false).Items.Any(i=>i.Name=="3.0.4" && i.State=="Eligible") && Directory.Exists(previousPath),
            "单版本预览不写盘");
        using (File.OpenRead(Child(previousPath, "lib/busy.dll")))
            Check(Single(true).Retry && Directory.Exists(previousPath), "旧版被使用时不清理");
        Check(Single(true).RemovedBytes > 0 && !Directory.Exists(previousPath) &&
            Directory.Exists(current) && Single(true).RemovedBytes == 0, "启动确认后只保留当前版本，清理幂等");
        Console.WriteLine("PASS 单版本保留、启动确认、占用保护、预览和重复清理。");
    }

    private sealed class StageInspector : ILegacyDesktopStageInspector
    {
        public bool Marked { get; set; } = true;
        public int VerifiedFiles { get; private set; }
        public (string Identity,bool? Marked) InspectStage(string path) =>
            ("stage-id",Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Any() ? Marked : null);
        public void VerifyStageFile(string path,bool marked)
        {
            if (!marked || !Marked || !File.Exists(path)) throw new InvalidDataException();
            VerifiedFiles++;
        }
    }
}
