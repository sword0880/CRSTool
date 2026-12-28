using System.IO;
using CRS.DesktopClient.Services;
using CRS.Installer.Core.Transactions;
using CRS.PluginHost;
using static CRS.DesktopClient.Services.DesktopStartupConfirmation;

internal static class DesktopStartupConfirmationChecks
{
    private static readonly string ProbeRoot = Path.Combine(Path.GetTempPath(), "CRS-DesktopStartupTests");
    internal static bool ExitBeforeRender(Guid id) => File.Exists(Path.Combine(ProbeRoot, id.ToString("N"), "exit-before-render"));

    // 在独立的测试进程中实际触发 WPF 的首次渲染，不创建或读取用户保险库。
    internal static async Task RenderAsync(Guid id)
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new System.Windows.Window { Style = null, Width = 100, Height = 80, ShowInTaskbar = false,
            ShowActivated = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000, Top = -20000, Content = new System.Windows.Controls.TextBlock { Text = "启动检查" } };
        window.ContentRendered += (_, _) => shown.TrySetResult();
        window.Show();
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(15));
        new DesktopStartupConfirmation(ProbeRoot).ReportReady(new(id, Environment.ProcessId,
            Environment.ProcessPath!, DesktopUpdateService.CurrentVersion.ToString(3)));
        window.Close();
    }

    private static void CheckChild(bool crash)
    {
        var host = Path.Combine(AppContext.BaseDirectory, "CRS.Tests.Wpf.exe");
        var request = new Attempt(Guid.NewGuid(), host, host, DesktopUpdateService.CurrentVersion.ToString(3));
        var path = Path.Combine(ProbeRoot, request.Id.ToString("N"));
        UpgradeFiles.RejectLinks(path);
        var folder = Directory.CreateDirectory(path);
        try
        {
            var restores = 0;
            var monitor = new DesktopStartupConfirmation(ProbeRoot, _ => () => restores++);
            UpgradeFiles.WriteNewJson(Path.Combine(path, "request.json"), request);
            if (crash) File.WriteAllText(Path.Combine(path, "exit-before-render"), "");
            if (monitor.Launch(request) != (crash ? Outcome.Exited : Outcome.Ready))
                throw new Exception("新进程首次渲染或提前退出状态判断错误。");
            if (restores != (crash ? 1 : 0)) throw new Exception("默认版本回退触发次数错误。");
            try { monitor.Launch(request); throw new Exception("同一启动请求被重复执行。"); }
            catch (IOException) { }
            Console.WriteLine(crash ? "PASS 独立子进程提前异常退出并拉起恢复入口。" : "PASS 独立 WPF 子进程首次渲染、启动回读与重复启动拦截。");
        }
        finally { folder.Delete(true); }
    }

    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("crs-desktop-startup-");
        try
        {
            var root = temp.FullName;
            CheckPersonalRollback(root);
            var target = Path.Combine(root, DesktopRelease.Executable);
            var source = typeof(DesktopUpdateService).Assembly.Location;
            File.Copy(source, Path.ChangeExtension(target, ".dll"));
            File.WriteAllText(target, "test");
            var monitor = new DesktopStartupConfirmation(root);
            var pid = Environment.ProcessId;
            var version = DesktopUpdateService.CurrentVersion;
            var request = monitor.Prepare(Environment.ProcessPath!, target, version);
            var other = monitor.Prepare(Environment.ProcessPath!, target, version);
            var receipt = new Receipt(request.Id, pid, target, version.ToString(3));
            if (ParseAttempt([Argument, request.Id.ToString("N")]) != request.Id ||
                ParseAttempt([Argument, "../request"]) is not null || ParseAttempt([Argument, Guid.Empty.ToString("N")]) is not null)
                throw new Exception("桌面启动参数未限定为独立尝试 ID。");
            if (monitor.Inspect(request, pid, false, TimeSpan.Zero) != Outcome.Waiting ||
                monitor.Inspect(request, pid, true, TimeSpan.Zero) != Outcome.Exited ||
                monitor.Inspect(request, pid, false, TimeSpan.FromSeconds(90)) != Outcome.TimedOut)
                throw new Exception("桌面启动等待、闪退和超时未正确区分。");
            Reject(() => monitor.ReportReady(receipt with { Version = "99.99.99" }));
            Reject(() => monitor.ReportReady(receipt with { Executable = Path.Combine(root, "other.exe") }));
            monitor.ReportReady(receipt);
            if (monitor.Inspect(request, pid, false, TimeSpan.Zero) != Outcome.Ready ||
                monitor.Inspect(request, pid + 1, false, TimeSpan.Zero) != Outcome.Invalid ||
                monitor.Inspect(other, pid, false, TimeSpan.Zero) != Outcome.Waiting)
                throw new Exception("启动回执未正确绑定进程或尝试。");
            var dir = Path.Combine(root, request.Id.ToString("N"));
            var plugins = Path.Combine(dir, "plugins.json");
            if (File.Exists(plugins)) throw new Exception("未解锁前不应报告插件已验证。");
            Reject(() => monitor.ReportPlugins(receipt with { Version = "99.99.99" }, []));
            Reject(() => monitor.ReportPlugins(receipt with { ProcessId = pid + 1 }, []));
            Reject(() => monitor.ReportPlugins(receipt with { Executable = "other.exe" }, []));
            if (File.Exists(plugins)) throw new Exception("错误的进程身份不得写入插件清单。");
            var detail = monitor.ReportPlugins(receipt, [
                new PluginStatus("crs.xueqiu-watch", "雪球") { State = PluginState.Started, Version = "1.2.3" },
                new PluginStatus("crs.national-team", "国家队") { State = PluginState.Disabled },
                new PluginStatus("unknown", "测试") { State = PluginState.Failed, Error = "private-error" }
            ]);
            var json = File.ReadAllText(plugins);
            if (!json.Contains("crs.xueqiu-watch") || !json.Contains(request.Id.ToString()) ||
                !detail.Contains("已启动 1.2.3") || !detail.Contains("已禁用") || !detail.Contains("启动失败") ||
                detail.Contains("private-error") || json.Contains("private-error"))
                throw new Exception("核验结果未区分实际版本、禁用和失败，或暴露异常正文。");
            var unavailable = receipt with { Id = other.Id };
            monitor.ReportReady(unavailable);
            if (!monitor.ReportPlugins(unavailable, null).Contains("宿主启动失败"))
                throw new Exception("宿主不可用不得标记为插件已启动。");
            var empty = receipt with { Id = monitor.Prepare(Environment.ProcessPath!, target, version).Id };
            monitor.ReportReady(empty);
            if (!monitor.ReportPlugins(empty, []).Contains("未检测到"))
                throw new Exception("没有加载插件时应单独说明。");
            Console.WriteLine("PASS 更新后核对桌面进程与插件版本，区分禁用、失败、空清单和宿主不可用。");
            File.WriteAllText(Path.Combine(dir, "ready.json"), "{");
            if (monitor.Inspect(request, pid, false, TimeSpan.Zero) != Outcome.Invalid)
                throw new Exception("损坏回执不得确认新版。");
            Console.WriteLine("PASS 桌面启动回执、进程和目录绑定、闪退、超时及解锁后插件清单。");
        }
        finally { temp.Delete(true); }
        CheckChild(crash: false);
        CheckChild(crash: true);

        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new Exception("错误的启动身份没有被拒绝。");
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetShortPathName(string path, System.Text.StringBuilder buffer, int length);

    private static void CheckPersonalRollback(string root)
    {
        root = Directory.CreateDirectory(Path.Combine(root, "桌面回退 验证")).FullName;
        var menu = Path.Combine(root, "isolated-menu");
        string Stub(string version)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root,version));
            var exe = Path.Combine(folder.FullName,DesktopRelease.Executable);
            File.Copy(Environment.ProcessPath!,exe);
            File.Copy(typeof(DesktopUpdateService).Assembly.Location, Path.ChangeExtension(exe,".dll"));
            return exe;
        }
        // 无论测试卷是否支持 8.3，始终覆盖本机传统代码页不能完整表示的可执行文件路径。
        var unicode = Stub("回退 Ω 🐂");
        DesktopUpdateVerifier.UpdateStartMenuShortcut(unicode, menu);
        Console.WriteLine("PASS Unicode 快捷方式写入、目标与工作目录回读。");
        var previous = Stub("7.1.1");
        var next = Stub("7.1.2");
        var other = Stub("7.1.3");
        // 只有卷实际启用短文件名时才能构造 8.3 别名。使用未被 DirectoryInfo 展开的原始输入。
        var shortRoot = new System.Text.StringBuilder(32768);
        var length = GetShortPathName(root, shortRoot, shortRoot.Capacity);
        if (length > 0 && length < shortRoot.Capacity && !string.Equals(root, shortRoot.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            var alias = Path.Combine(shortRoot.ToString(), "7.1.2", DesktopRelease.Executable);
            DesktopUpdateVerifier.UpdateStartMenuShortcut(next, menu);
            DesktopUpdateVerifier.RestoreStartMenuShortcut(previous, menu, alias);
            Console.WriteLine("PASS 8.3 别名与长路径指向同一目标时允许回退。");
        }
        DesktopUpdateVerifier.UpdateStartMenuShortcut(unicode, menu);
        DesktopUpdateVerifier.RestoreStartMenuShortcut(previous, menu, unicode);
        var request = new Attempt(Guid.NewGuid(),previous,next,"7.1.2");
        DesktopUpdateVerifier.UpdateStartMenuShortcut(next,menu);
        var restore = DesktopDefaultRollback.CapturePersonal(request,root,menu)
            ?? throw new Exception("无法绑定个人安装恢复目标。");
        restore();
        var shortcut = Path.Combine(menu,"小财牛 (CRSTool).lnk");
        var hash = UpgradeFiles.Hash(shortcut);
        try { restore(); throw new Exception("重复回退覆盖原快捷方式。"); }
        catch (InvalidOperationException) { }
        if (UpgradeFiles.Hash(shortcut) != hash) throw new Exception("重复回退改变快捷方式。");
        DesktopUpdateVerifier.UpdateStartMenuShortcut(other,menu);
        hash = UpgradeFiles.Hash(shortcut);
        try { restore(); throw new Exception("回退覆盖后续升级。"); }
        catch (InvalidOperationException) { }
        if (UpgradeFiles.Hash(shortcut) != hash) throw new Exception("后续升级的快捷方式被改写。");
        DesktopUpdateVerifier.UpdateStartMenuShortcut(next,menu);
        File.Delete(shortcut);
        try { restore(); throw new Exception("回退重建了用户删除的快捷方式。"); }
        catch (InvalidOperationException) { }
        if (File.Exists(shortcut)) throw new Exception("已删除的快捷方式被重建。");
        DesktopUpdateVerifier.UpdateStartMenuShortcut(next,menu);
        File.AppendAllText(previous,"changed");
        try { restore(); throw new Exception("恢复了被修改的旧版。"); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS 个人默认入口回退、重复请求、后续版本保护、用户删除及原版篡改。");
    }
}
