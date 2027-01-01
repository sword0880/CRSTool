using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using static CRS.Installer.Core.Transactions.UpgradeFiles;
using CRS.Installer.Core.Transactions;

namespace CRS.DesktopClient.Services;

internal sealed record SetupPolicy(int Days=30,int Keep=2,int Grace=7)
{
    internal void Validate()
    {
        if(Days is <7 or >365 || Keep is <2 or >10 || Grace is <7 or >90)throw new InvalidDataException("保留策略超出范围。");
    }
}
internal sealed record SetupRecord(int Format,Guid Id,string Version,SetupIdentity File,DateTimeOffset Verified,
    string Stage,DateTimeOffset Changed,DateTimeOffset? Deadline=null);
internal sealed record SetupReview(SetupRecord Record,string Operation)
{
    public string Description=>$"{Record.Version} · {Record.File.Size/1048576d:N2} MiB · {Operation}";
}
internal sealed record SetupPlan(SetupPolicy Policy,DateTimeOffset At,List<SetupReview> Items,int Blocked,int Completed)
{
    public string Summary=>$"{At.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm}（北京） · 已登记包中可处理 {Items.Count} 项，保留或待核 {Blocked} 项，终态 {Completed} 项。未登记包全部保留。";
}

// 只有经过更新器核验的系统安装包才能进入该状态机。所有路径由规范版本和本地事务编号推导。
internal sealed class SetupRetention(string home,string desktop,TimeProvider clock)
{
    internal static SetupRetention Current()
    {
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var program=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if(!Path.IsPathFullyQualified(local)||!Path.IsPathFullyQualified(program))throw new InvalidDataException();
        return new(Child(local,"CRSTool/DesktopVersions"),Child(program,"CRS/Desktop"),TimeProvider.System);
    }
    private string Store=>Child(home,"maintenance/setup-retention");
    private string RecordPath(Guid id)=>Child(Store,id.ToString("N")+".json");
    private string Source(string version)=>Child(home,$"Downloads/desktop-v{version}/{DesktopRelease.Setup}");
    private string Held(Guid id)=>Child(Store,"held/"+id.ToString("N")+".bin");
    private DateTimeOffset Now=>clock.GetUtcNow();
    // 只在执行前检查回执写入余量，盘点和预览仍可在低空间时使用。
    internal Func<string,long> AvailableBytes {get;init;}=path=>new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
    internal Action<string>? Checkpoint {get;init;}

    internal static bool Unavailable(Exception e)=>e is IOException or UnauthorizedAccessException or
        InvalidDataException or JsonException or ArgumentException or System.Security.SecurityException
        or FormatException or OverflowException or CryptographicException;

    private static void Write<T>(string path,T value)
    {
        RejectLinks(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RejectLinks(path);
        var temp=path+"."+Guid.NewGuid().ToString("N")+".pending";
        using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(stream,value);
            stream.Flush(true);
        }
        // 中断只会留下未提交的 pending，不据此推断任何文件可删。
        File.Move(temp,path,true);
    }

    private void Save(SetupRecord record)
    {
        Write(RecordPath(record.Id),record);
        Checkpoint?.Invoke(record.Stage);
    }

    public SetupPolicy Policy()
    {
        try
        {
            var policy=SetupRecoveryReferences.Read<SetupPolicy>(Child(Store,"policy.json"));
            policy.Validate();
            return policy;
        }
        catch(FileNotFoundException){return new();}
        catch(DirectoryNotFoundException){return new();}
    }

    public void SavePolicy(SetupPolicy policy)
    {
        policy.Validate();
        using var gate=Lock();
        Write(Child(Store,"policy.json"),policy);
    }

    private FileStream Lock()
    {
        Directory.CreateDirectory(Store);
        return new(Child(Store,"operation.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }

    // 下载器刚完成清单核验，登记时仍需确认同一份内容。没有登记的历史文件不猜测归属。
    internal void Register(Version version,string digest,CancellationToken token)
    {
        var tag=version.ToString();
        if(!InstalledDesktopVersions.TryParseVersion(tag,out _))throw new InvalidDataException();
        using var gate=Lock();
        using var lease=new SetupFileLease(Source(tag));
        var file=lease.Identify(token);
        if(!Equal(file.Digest,digest))throw new InvalidDataException("下载内容已变化。");
        var id=new Guid(Convert.FromHexString(file.Digest)[..16]);
        try
        {
            var existing=Read(id);
            if(existing.Stage!="Downloaded" || existing.Version!=tag || existing.File==file)return;
        }
        catch(FileNotFoundException) { }
        Save(new(1,id,tag,file,Now,"Downloaded",Now));
    }

    private SetupRecord Read(Guid id)
    {
        var r=SetupRecoveryReferences.Read<SetupRecord>(RecordPath(id));
        if(r.Format!=1 || r.Id!=id || !InstalledDesktopVersions.TryParseVersion(r.Version??"",out _) ||
            r.File?.Digest is not {Length:64} || new Guid(Convert.FromHexString(r.File.Digest)[..16])!=id ||
            r.Verified==default || r.Changed<r.Verified || r.Changed>Now)throw new InvalidDataException();
        return r;
    }

    private static bool Present(string path)
    {
        try { _=File.GetAttributes(path);return true; }
        catch(FileNotFoundException){return false;}
        catch(DirectoryNotFoundException){return false;}
    }

    private string? Decide(SetupRecord r,SetupPolicy policy)
    {
        if(Now-r.Verified<TimeSpan.FromDays(policy.Days) ||
            !new SetupRecoveryReferences(home,desktop).Allows(Version.Parse(r.Version),policy.Keep))return null;
        var source=Present(Source(r.Version));
        var held=Present(Held(r.Id));
        return (r.Stage,source,held) switch
        {
            ("Downloaded" or "Moving",true,false)=>"隔离",
            ("Moving",false,true)=>"补记隔离",
            ("Held" or "Purging",false,true) when r.Deadline<=Now && Now-r.Changed>=TimeSpan.FromDays(policy.Grace)=>"回收",
            ("Purging",false,false)=>"核对中断",
            _=>null
        };
    }

    private SetupFileLease Open(SetupRecord r,string operation,CancellationToken token)
    {
        var lease=new SetupFileLease(operation=="隔离"?Source(r.Version):Held(r.Id));
        try
        {
            if(lease.Identify(token)!=r.File)throw new InvalidDataException("安装包已改变。");
            return lease;
        }
        catch {lease.Dispose();throw;}
    }

    public SetupPlan Preview(CancellationToken token)
    {
        var plan=new SetupPlan(Policy(),Now,[],0,0);
        if(!Present(Store))return plan;
        int scanned=0;
        foreach(var path in Directory.EnumerateFiles(Store,"*.json"))
        {
            token.ThrowIfCancellationRequested();
            if(++scanned>2048)throw new InvalidDataException("回执过多，请检查维护目录。");
            if(!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out var id))continue;
            try
            {
                var r=Read(id);
                if(r.Stage is "Purged" or "Absent"){plan=plan with{Completed=plan.Completed+1};continue;}
                if(Decide(r,plan.Policy) is {} action)
                {
                    using var lease=action=="核对中断"?null:Open(r,action,token);
                    plan.Items.Add(new(r,action));
                    continue;
                }
            }
            catch(Exception e) when(Unavailable(e)) { }
            plan=plan with{Blocked=plan.Blocked+1};
        }
        return plan;
    }

    public int Execute(SetupPlan plan,CancellationToken token)
    {
        if(plan.Items.Count==0)return 0;
        if(AvailableBytes(home)<4*1024*1024)throw new IOException("维护回执空间不足。");
        using var gate=Lock();
        var policy=Policy();
        if(policy!=plan.Policy || plan.At>Now || Now-plan.At>TimeSpan.FromMinutes(10))
            throw new InvalidDataException("预览已失效。");
        // 与安装器的独占锁互斥，无法取得时不尝试提权。
        using var install=File.OpenRead(Child(desktop,"maintenance/installation.lock"));
        int count=0;
        foreach(var item in plan.Items)
        {
            token.ThrowIfCancellationRequested();
            if(AvailableBytes(home)<4*1024*1024)throw new IOException("维护回执空间不足。");
            var r=Read(item.Record.Id);
            if(r!=item.Record || Decide(r,policy)!=item.Operation)continue;
            if(item.Operation=="核对中断")
            {
                // 文件已不存在时只能确认缺失，不能把未确认结果计为成功删除。
                Save(r with{Stage="Absent",Changed=Now});
                continue;
            }
            using(var file=Open(r,item.Operation,token))
            {
                token.ThrowIfCancellationRequested();
                if(Decide(r,policy)!=item.Operation)continue;
                if(item.Operation=="隔离")
                {
                    Save(r with{Stage="Moving",Changed=Now});
                    file.Isolate(Held(r.Id));
                    Checkpoint?.Invoke("Moved");
                }
                if(item.Operation=="回收")
                {
                    Save(r with{Stage="Purging"});
                    file.Retire();
                }
            }
            if(item.Operation=="回收")
            {
                Checkpoint?.Invoke("Removed");
                if(Present(Held(r.Id)))throw new IOException("尚未确认回收。");
                Save(r with{Stage="Purged",Changed=Now});
            }
            else Save(r with{Stage="Held",Changed=Now,Deadline=Now.AddDays(policy.Grace)});
            count++;
        }
        return count;
    }
}
