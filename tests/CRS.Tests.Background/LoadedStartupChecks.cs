using System.Diagnostics;
using System.Text.Json;
using CRS.Worker.Ipc;

internal static class LoadedStartupChecks
{
    // 两个隔离控制台同时首次建库。独立数据、密钥、插件会话和管道，不改变全机调度参数。
    internal static async Task RunAsync(string package)
    {
        var bin = Path.GetFullPath(package);
        var tasks = Enumerable.Range(1, 2).Select(i => SampleAsync(bin, i)).ToArray();
        await Task.WhenAll(tasks);
    }

    private static async Task SampleAsync(string package, int index)
    {
        var root = Directory.CreateTempSubdirectory("CRS.LoadedStartup-");
        var pipe = "CRS.LoadedStartup." + Guid.NewGuid().ToString("N");
        var info = new ProcessStartInfo(Path.Combine(package, "CRS.Worker.Service.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var value in new[] { "--console", "--data", root.FullName, "--plugins", Path.Combine(package, "Plugins"), "--pipe", pipe })
            info.ArgumentList.Add(value);
        info.Environment["DOTNET_PROCESSOR_COUNT"] = "2";
        var timer = Stopwatch.StartNew();
        using var child = Process.Start(info)!;
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        try
        {
            var client = new BackgroundPipeClient(pipe);
            var health = await WorkerProcessReadiness.WaitAsync(client, child);
            var elapsed = timer.ElapsedMilliseconds;
            var plugins = string.Join(",", health.Plugins?.Select(p => $"{p.PluginId}={p.State}") ?? []);
            Console.WriteLine($"sample={index} health={health.Health?.State} elapsedMs={elapsed} plugins={plugins}");
            if (health.Health?.ProcessId != child.Id || health.Health.State != "Running" ||
                health.Plugins?.Count(p => p.State == "Started") != 3 || elapsed > 30000)
                throw new InvalidOperationException("高负载管道或插件就绪门禁不通过。");
            Console.WriteLine($"PASS concurrent={index} elapsedMs={elapsed} plugins=3");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            var logs = Path.Combine(root.FullName, "logs");
            if (Directory.Exists(logs))
                foreach (var file in Directory.EnumerateFiles(logs, "service-*.jsonl"))
                    foreach (var line in File.ReadLines(file))
                    {
                        try
                        {
                            using var item = JsonDocument.Parse(line);
                            if (item.RootElement.GetProperty("category").GetString() == "PluginLifecycle")
                                Console.WriteLine($"sample={index} {item.RootElement.GetProperty("job").GetString()} {item.RootElement.GetProperty("result").GetString()}");
                            if (item.RootElement.GetProperty("category").GetString() == "Startup")
                                Console.WriteLine($"sample={index} {item.RootElement.GetProperty("result").GetString()}");
                        }
                        catch (JsonException) { } // 终止进程时最后一条日志可能尚未写完。
                    }
            root.Delete(true);
        }
    }
}
