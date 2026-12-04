using System.Diagnostics;
using System.Runtime.Versioning;
using CRS.Worker.PluginHost;
using CRS.Worker.Service.Linux;

[SupportedOSPlatform("linux")]
internal static class LinuxRunnerContainmentChecks
{
    internal static async Task RunAsync(string workspace, string plugins, string trust, TrustedPackage package, CancellationToken token)
    {
        var script = Path.Combine(workspace, "leave-descendant.sh");
        await File.WriteAllTextAsync(script, "sleep 60 &\nprintf '%s\\n' \"$!\"\n", token);
        var containment = LinuxRunnerCgroup.OpenDelegation();
        var launch = containment.Prepare("/bin/sh", script, browserProcessTree: false);
        var info = launch.StartInfo;
        info.UseShellExecute = false;
        info.RedirectStandardOutput = true;
        var group = info.ArgumentList[3];
        try
        {
            if (File.ReadAllText(Path.Combine(group, "cpu.max")).Trim() != "100000 100000" ||
                File.ReadAllText(Path.Combine(group, "memory.max")).Trim() != "1073741824" ||
                File.ReadAllText(Path.Combine(group, "memory.oom.group")).Trim() != "1" ||
                File.ReadAllText(Path.Combine(group, "pids.max")).Trim() != "64")
                throw new InvalidOperationException("Runner 进入的组缺少约定的资源限额。");

            using var process = Process.Start(info) ?? throw new IOException("隔离检查进程启动失败。");
            if (!int.TryParse(await process.StandardOutput.ReadLineAsync(token), out var descendant) || descendant <= 0)
                throw new InvalidOperationException("隔离检查未得到实际后代 PID。");
            await process.WaitForExitAsync(token);
            var membership = File.ReadAllText($"/proc/{descendant}/cgroup").Trim();
            if (process.ExitCode != 0 || !membership.EndsWith("/" + Path.GetFileName(group), StringComparison.Ordinal))
                throw new InvalidOperationException("父进程退出后，真实后代须仍归属于原 Runner 组。");
        }
        finally
        {
            await launch.Scope.DisposeAsync();
        }
        if (Directory.Exists(group)) throw new InvalidOperationException("停服后旧 Runner 组仍存在。");

        var groups = new List<string>();
        var runner = Path.Combine(workspace, "Runner", "CRS.Worker.PluginRunner.dll");
        await using (var session = new IsolatedPluginSession(plugins, trust, package, () =>
        {
            var launch = containment.Prepare(Environment.ProcessPath!, runner, browserProcessTree: false);
            groups.Add(launch.StartInfo.ArgumentList[3]);
            return launch;
        }))
        {
            await session.StartAsync(token);
            var oldGroup = groups.Single();
            var oldPid = int.Parse(File.ReadLines(Path.Combine(oldGroup, "cgroup.procs")).Single(), System.Globalization.CultureInfo.InvariantCulture);
            using var oldRunner = Process.GetProcessById(oldPid);
            // 受控故障只作用于该测试刚建立且仅有其 Runner 的 cgroup。
            await File.WriteAllTextAsync(Path.Combine(oldGroup, "cgroup.kill"), "1", token);
            await oldRunner.WaitForExitAsync(token);
            while (!File.ReadLines(Path.Combine(oldGroup, "cgroup.events")).Contains("populated 0"))
                await Task.Delay(25, token);
            var result = await session.ExecuteAsync("heartbeat", token);
            if (result.Status != "Succeeded" || groups.Count != 2 || Directory.Exists(oldGroup))
                throw new InvalidOperationException("Runner 异常退出后未清理旧组再恢复诊断执行。");
        }
        if (groups.Any(Directory.Exists)) throw new InvalidOperationException("隔离会话关闭后仍有 Runner 组。");
        Console.WriteLine("Linux Runner 验证通过：资源限额、父进程退出后的后代回收以及 Runner 异常退出重建。");
    }
}
