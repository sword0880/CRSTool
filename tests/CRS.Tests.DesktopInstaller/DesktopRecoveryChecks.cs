using System.Diagnostics;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Windows.Installation;
using CRS.Installer.Windows.Security;

internal static class DesktopRecoveryChecks
{
    internal static async Task RunAsync(string parent, string packages)
    {
        var sandbox = Path.Combine(parent, "Recovery");
        WindowsDirectoryAcl.EnsureAdministratorsOnly(sandbox, true);
        var root = Path.Combine(sandbox, "Desktop");
        var profile = Directory.CreateDirectory(Path.Combine(sandbox, "TestProfile")).FullName;
        var menu = Directory.CreateDirectory(Path.Combine(sandbox, "StartMenu")).FullName;
        var shortcut = Path.Combine(menu, "小财牛 (CRSTool).lnk");
        const string exe = "CRS.Desktop.Wpf.exe";
        var previous = Path.Combine(root, "7.8.1", exe);

        void Install(string version)
        {
            var zip = Path.Combine(packages, version + ".zip");
            DesktopPackageInstaller.InstallAt(zip, UpgradeFiles.Hash(zip), version, root, menu);
            if (DesktopPackageInstaller.TryShortcutPointsTo(shortcut, Path.Combine(root, version, exe)) != true)
                throw new Exception("安装后测试快捷方式未生效。");
        }

        Process Start(params string[] arguments)
        {
            var start = new ProcessStartInfo(previous) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            return Process.Start(start) ?? throw new Exception("无法启动 WPF 演练进程。");
        }

        async Task<Process> WaitForWindowAsync(DateTimeOffset committed)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(40))
            {
                if (DesktopReadySignal.Observe(previous, committed) is int pid)
                    return Process.GetProcessById(pid);
                await Task.Delay(200);
            }
            throw new TimeoutException("未观察到原版本的认证窗口。");
        }

        async Task CloseAsync(Process process)
        {
            File.WriteAllText(Path.Combine(profile, $"close-{process.Id}"), "");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (process.ExitCode != 0) throw new Exception("认证窗口退出异常。");
        }

        Install("7.8.1");
        var first = await new JsonInstallationJournal(root, "desktop-installation.json").ReadAsync(default)
            ?? throw new Exception("缺少初始事务。");
        using (var initial = Start())
        {
            try
            {
                using var window = await WaitForWindowAsync(first.UpdatedAt);
                if (window.Id != initial.Id) throw new Exception("窗口所属进程不符。");
                if (DesktopReadySignal.Observe(previous, first.UpdatedAt) != initial.Id)
                    throw new Exception("认证窗口第二次检查未通过。");
                Install("7.8.2");
                if (!File.Exists(Path.Combine(UpgradeFiles.TransactionProgramRoot(root, first.TransactionId), "startup.json")))
                    throw new Exception("原版认证窗口没有受保护的启动记录。");
            }
            finally { if (!initial.HasExited) await CloseAsync(initial); }
        }
        void Reject(Action action)
        {
            try { action(); }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException) { return; }
            throw new Exception("不安全的默认切换未被拒绝。");
        }
        void ExpectShortcut(string target)
        {
            if (DesktopPackageInstaller.TryShortcutPointsTo(shortcut,target) != true)
                throw new Exception("开始菜单没有指向预期的版本。");
        }
        foreach (var version in new[] { "7.8.2", "7.8.3" })
        {
            if (version == "7.8.3") Install(version);
            using var monitor = Start("--monitor", version);
            await monitor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (monitor.ExitCode != 0) throw new Exception($"未识别 {version} 的提前退出。");
            using var restored = await WaitForWindowAsync(first.UpdatedAt);
            await CloseAsync(restored);
            var request = File.ReadAllLines(Path.Combine(profile,"restore-" + version));
            var failed = Guid.ParseExact(request[0],"N");
            var current = Path.Combine(root,version,exe);
            void Rollback(Action<string>? checkpoint = null) =>
                DesktopPackageInstaller.RollbackDefaultAt(root,menu,failed,request[1],checkpoint);
            Reject(() => DesktopPackageInstaller.RollbackDefaultAt(root,menu,first.TransactionId,request[1]));
            Reject(() => DesktopPackageInstaller.RollbackDefaultAt(root,menu,failed,"7.8.2"));
            var unexpected = Path.Combine(root,"7.8.1","unexpected.txt");
            File.WriteAllText(unexpected,"unexpected");
            try { Reject(() => Rollback()); }
            finally { File.Delete(unexpected); }
            ExpectShortcut(current);
            Reject(() => Rollback(stage => { if (stage == "RollbackPrepared") throw new IOException("模拟切换前中断"); }));
            ExpectShortcut(current);
            Reject(() => Rollback(stage => { if (stage == "RollbackSwitched") throw new IOException("模拟切换后中断"); }));
            ExpectShortcut(previous);
            Rollback();
            ExpectShortcut(previous);
            Console.WriteLine($"PASS {version} 提前退出，恢复进程 {restored.Id} 显示 7.8.1 认证窗口，默认快捷方式已回退；过期事务、错误版本、损坏及中断重试通过。");
        }
        var preview = new InstallationMaintenance(root, Path.Combine(sandbox, "ledger"), false,
            _ => throw new Exception("受保护版本不应进入隔离检查。"), DateTimeOffset.UtcNow, default)
            .Desktop(dir => DesktopPackageInstaller.TryShortcutPointsTo(shortcut, Path.Combine(dir, exe)) == true);
        foreach (var version in new[] { "7.8.1", "7.8.2", "7.8.3" })
            if (!preview.Items.Any(i => i.Name == version && i.State == "Keep"))
                throw new Exception("连续失败后未保留 " + version);
        Console.WriteLine("PASS 实际安装、快捷方式和连续两次失败后的三版保留。");
    }
}
