using CRS.Update;
using CRS.Worker.PluginHost;

internal static class RunnerIntegrityChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("CRS.RunnerIntegrity.");
        try
        {
            var program = Path.Combine(root.FullName, "Background");
            var runner = Path.Combine(program, "Runner");
            Directory.CreateDirectory(runner);
            var exe = Path.Combine(runner, RunnerRestartGuard.Executable);
            // 原版文件存在、摘要校验可通过时，重启操作仍会打到同路径的新文件。
            File.WriteAllText(exe, "fixture");
            foreach (var path in new[] { exe, @"\??\" + exe.ToUpperInvariant(), @"!\\?\" + exe,
                @"\??\" + runner, program + "\\", exe.Replace('\\','/') })
            {
                try
                {
                    RunnerRestartGuard.Check(program, ["", "unrelated", path, ""]);
                    throw new Exception("未拦截待重启路径。");
                }
                catch (InvalidOperationException error) when (error.Message.StartsWith(RunnerRestartGuard.Pending, StringComparison.Ordinal)) { }
            }
            RunnerRestartGuard.Check(program, [exe+".old", program+"-previous", "", Path.Combine(root.FullName,"WorkerRecovery",RunnerRestartGuard.Executable)]);
            if (File.ReadAllText(exe)!="fixture") throw new Exception("只读预检改变了文件。");
            File.Delete(exe);
            var package = WorkerRemediationChecks.Package(Path.Combine(root.FullName,"fixture"),("crs.admission","AdmissionFailureEntry"));
            await using var catalog = new BackgroundPluginCatalog(processSessions:
                p=>new IsolatedPluginSession(exe, package.Root, package.Trust, p));
            await catalog.LoadAsync(package.Root, package.Trust, default);
            if (catalog.Statuses.Single() is not { State:"Failed", ErrorCode:"RunnerExecutableMissing" } ||
                catalog.Jobs.Count!=0 || File.Exists(exe))
                throw new Exception("运行程序缺失时未隔离插件并给出准确原因。");
            Console.WriteLine("PASS 重启路径冲突、无关路径、只读预检及真实缺失进程启动诊断。");
        }
        finally { root.Delete(recursive:true); }
    }
}
