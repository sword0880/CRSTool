using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Windows.Security;
using Microsoft.Win32.SafeHandles;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Windows.Installation;

/// <summary>两个安装器共享的 Windows 适配层。所有写入都以固定的机器目录为边界。</summary>
internal sealed class WindowsDirectoryMaintenance(bool desktop)
{
    private readonly string product = desktop ? "Desktop" : "Background";
    private readonly string task = desktop ? "DesktopMaintenance" : "WorkerMaintenance";
    private static string Programs => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"CRS");
    private static string Data => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"CRS");
    private string Manager => Child(Programs,desktop ? "Desktop/maintenance/CRS.Desktop.Installer.exe" :
        "WorkerInstaller/CRS.Installer.Windows.exe");
    private string Schedule => desktop ? "04:00" : "04:15";
    private const string Arguments = "maintenance-cleanup --scheduled";

    private static void RequireAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("安装目录维护需要管理员权限。");
    }

    private static dynamic Scheduler()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        service.Connect();
        return service;
    }

    public void Register(bool remove=false)
    {
        try
        {
            RequireAdministrator();
            dynamic service = Scheduler();
            dynamic folder;
            try { folder = service.GetFolder(@"\CRS"); }
            catch (Exception e) when (!remove && (e.HResult & 0xffff) is 2 or 3) { folder = service.GetFolder(@"\").CreateFolder("CRS"); }
            dynamic? previous = null;
            try { previous = folder.GetTask(task); }
            catch (Exception e) when ((e.HResult & 0xffff) is 2 or 3) { }
            if (previous != null)
            {
                dynamic actions = previous.Definition.Actions;
                if (actions.Count != 1 || actions[1].Type != 0 || !Equal((string)actions[1].Path,Manager) ||
                    (string)actions[1].Arguments != Arguments) throw new InvalidDataException("计划任务名称已被占用。");
                if (remove) { folder.DeleteTask(task,0); return; }
            }
            if (remove) return;
            // 仅在确认部署了本代安装器后才注册高权限任务，保留用户暂停状态。
            var name = Environment.ProcessPath ?? throw new InvalidOperationException();
            if (!Equal(Hash(Manager),Hash(name))) throw new InvalidDataException("请先更新已安装的管理器。");
            if (!desktop && !Equal(Hash(Path.ChangeExtension(Manager,".dll")),Hash(Path.ChangeExtension(name,".dll"))))
                throw new InvalidDataException("管理器版本不匹配。");
            RequireProtected(new DirectoryInfo(Programs));
            RequireProtected(new DirectoryInfo(Path.GetDirectoryName(Manager)!));
            RequireProtected(new FileInfo(Manager));
            dynamic def = service.NewTask(0);
            def.RegistrationInfo.Description = "小财牛安装目录维护，核验版本后整目录隔离，到期复查回收。";
            def.Settings.StartWhenAvailable = true;
            def.Settings.AllowDemandStart = true;
            def.Settings.DisallowStartIfOnBatteries = false;
            def.Settings.StopIfGoingOnBatteries = false;
            def.Settings.ExecutionTimeLimit = "PT10M";
            def.Settings.MultipleInstances = 2;
            def.Settings.RestartCount = 3;
            def.Settings.RestartInterval = "PT15M";
            def.Settings.Enabled = previous is null || (bool)previous.Enabled;
            dynamic trigger = def.Triggers.Create(2);
            trigger.StartBoundary = DateTime.Today.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture)+"T"+Schedule+":00";
            trigger.DaysInterval = 1;
            dynamic action = def.Actions.Create(0);
            action.Path = Manager;
            action.Arguments = Arguments;
            action.WorkingDirectory = Path.GetDirectoryName(Manager);
            dynamic registered = folder.RegisterTaskDefinition(task,def,6,"SYSTEM",null,5,
                "D:P(A;;FA;;;SY)(A;;FA;;;BA)");
            if (registered.Enabled && File.Exists(Child(Programs,"Background/installation-maintenance.v1")) ||
                registered.Enabled && desktop && !Directory.Exists(Child(Programs,"Background")))
                registered.Run(null);
        }
        catch (Exception e)
        {
            // 计划注册失败不改变已提交的安装结果。
            Console.Error.WriteLine($"安装目录维护未就绪：{e.Message}");
        }
    }

    public void Run(string[] args, Func<string,bool>? shortcut=null, Func<Task>? health=null)
    {
        if (args is not ["maintenance-cleanup","--scheduled" or "--preview"])
            throw new ArgumentException("maintenance-cleanup --preview | --scheduled");
        bool execute = args[1]=="--scheduled";
        RequireAdministrator();
        if (execute && !Equal(Environment.ProcessPath, Manager))
            throw new InvalidOperationException("请使用已安装的维护入口。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        var root = Child(Programs,product);
        var data = Child(Data,"Background");
        var ledger = Child(Data,"InstallationMaintenance/"+product);
        using var mutex = new Mutex(false,desktop ? @"Global\CRS.DesktopWindowsDeployment" : @"Global\CRS.WorkerWindowsDeployment");
        bool held;
        try { held = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) throw new IOException("正在部署，稍后重试。");
        try
        {
            var leasePath = desktop ? Child(root,"maintenance/installation.lock") : Child(data,"maintenance.lock");
            using var lease = new FileStream(leasePath,FileMode.Open,FileAccess.Read,FileShare.None);
            RequireProtected(new DirectoryInfo(Programs));
            RequireProtected(new DirectoryInfo(root));
            if (execute && !Directory.Exists(Child(Programs,"Maintenance")))
                Directory.CreateDirectory(Child(Programs,"Maintenance"));
            RequireProtected(new DirectoryInfo(Child(Programs,"Maintenance")));
            foreach (var name in new[] {"Maintenance/Quarantine","Maintenance/Quarantine/"+product})
                if (Directory.Exists(Child(Programs,name))) RequireProtected(new DirectoryInfo(Child(Programs,name)));
            if (Directory.Exists(Child(Programs,"Maintenance/"+product)))
                RequireProtected(new DirectoryInfo(Child(Programs,"Maintenance/"+product)));
            if (!desktop && !File.Exists(Child(root,"installation-maintenance.v1")))
                throw new InvalidOperationException("后台还未切换到只读安装目录协议。");
            if (desktop && Directory.Exists(Child(Programs,"Background")) &&
                !File.Exists(Child(Programs,"Background/installation-maintenance.v1")))
                throw new InvalidOperationException("请先升级后台，避免旧清理入口并发执行。");
            var store = Child(Data,"InstallationMaintenance");
            if (execute || Directory.Exists(store))
            {
                if (!WindowsDirectoryAcl.EnsureAdministratorsOnly(store,execute) ||
                    ((execute || Directory.Exists(ledger)) && !WindowsDirectoryAcl.EnsureAdministratorsOnly(ledger,execute)))
                    throw new UnauthorizedAccessException("隔离记录目录权限异常。");
            }
            var job = new InstallationMaintenance(root,ledger,execute,Inspect,DateTimeOffset.UtcNow,ct);
            MaintenanceResult result;
            try { result = desktop ? job.Desktop(shortcut!) : job.WorkerAsync(data,health!).GetAwaiter().GetResult(); }
            catch (Exception e) when (execute)
            {
                Console.Error.WriteLine(e.Message);
                result = new(DateTimeOffset.UtcNow,[new(product,"Blocked","状态或文件无法核验，已保留。"+e.GetType().Name)]);
            }
            Console.WriteLine(JsonSerializer.Serialize(result));
            if (execute)
            {
                var report = Child(Programs,"Maintenance/"+product+"-maintenance.json");
                var temp = report+"."+Guid.NewGuid().ToString("N")+".new";
                WriteNewJson(temp,result);
                File.Move(temp,report,true);
                if (result.Retry) Environment.ExitCode = 3;
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static void RequireProtected(FileSystemInfo info)
    {
        RejectLinks(info.FullName);
        FileSystemSecurity acl = info is DirectoryInfo dir ? dir.GetAccessControl() : ((FileInfo)info).GetAccessControl();
        static bool Trusted(string? sid) => sid is "S-1-5-18" or "S-1-5-32-544" or
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        const FileSystemRights modify = FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        if (!Trusted(acl.GetOwner(typeof(SecurityIdentifier))?.Value) ||
            acl.GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r =>
                r.AccessControlType==AccessControlType.Allow && !r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
                (r.FileSystemRights & modify)!=0 && !Trusted(r.IdentityReference.Value)))
            throw new UnauthorizedAccessException("安装目录或文件存在非管理主体写权限。");
    }

    private static string Inspect(string path)
    {
        RejectLinks(path);
        RequireProtected(new DirectoryInfo(path));
        var prefix = Path.TrimEndingDirectorySeparator(path)+Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcesses())
        using (process)
        {
            if (!process.ProcessName.StartsWith("CRS.",StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                foreach (ProcessModule module in process.Modules)
                    if (module.FileName.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                        throw new IOException("程序或模块仍被使用。");
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            { if (!process.HasExited) throw new IOException("无法确认进程占用。",e); }
        }
        using var dir = CreateFile(path,0,7,IntPtr.Zero,3,0x02000000 | 0x00200000,IntPtr.Zero);
        if (dir.IsInvalid || !GetFileInformationByHandle(dir,out var data)) throw new IOException("无法确认目录身份。");
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        int entries = 0;
        while (pending.TryPop(out var current))
        foreach (var entry in current.EnumerateFileSystemInfos())
        {
            if (++entries>100000 || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            RequireProtected(entry);
            if (entry is DirectoryInfo child) { pending.Push(child); continue; }
            RejectAdditionalStreams(entry.FullName);
            using var file = File.OpenHandle(entry.FullName,FileMode.Open,FileAccess.Read,FileShare.None);
            if (!GetFileInformationByHandle(file,out var info) || info.Links!=1) throw new InvalidDataException("文件存在硬链接或不可核验。");
        }
        return $"{data.Volume:X8}-{data.High:X8}{data.Low:X8}";
    }

    private static void RejectAdditionalStreams(string path)
    {
        var first = FindFirstStreamW(path,0,out var stream,0);
        if (first == new IntPtr(-1)) throw new IOException("无法检查文件流。");
        try
        {
            if (stream.Name != "::$DATA" || FindNextStreamW(first,out _) || Marshal.GetLastWin32Error()!=38)
                throw new InvalidDataException("安装文件含额外数据流或枚举不完整。");
        }
        finally { FindClose(first); }
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct StreamInfo
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=296)] public string Name;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    private static extern IntPtr FindFirstStreamW(string name,int level,out StreamInfo data,int flags);
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    private static extern bool FindNextStreamW(IntPtr handle,out StreamInfo data);
    [DllImport("kernel32.dll")]
    private static extern bool FindClose(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh,
            Volume, SizeHigh, SizeLow, Links, High, Low;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr sa,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInfoByHandle info);
}
