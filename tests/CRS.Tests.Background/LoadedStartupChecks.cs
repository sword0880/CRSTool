using System.Diagnostics;
using System.Text.Json;
using CRS.Worker.Ipc;
using CRS.Plugins.XueqiuWatch.Core;

internal static class LoadedStartupChecks
{
    // 显式压测模式。只约束测试进程及其子进程，最多占用四个已获准的逻辑处理器。
    internal static async Task RunWithContentionAsync(string package, int count)
    {
        if (count is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(count));
        using var process = Process.GetCurrentProcess();
        var previous = process.ProcessorAffinity;
        const int mask = 0xf0;
        if (((long)previous & mask) != mask)
            throw new InvalidOperationException("该对照用例需要逻辑处理器 4 至 7 可用");
        using var pressure = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var workers = new List<Thread>();
        try
        {
            process.ProcessorAffinity = (IntPtr)mask;
            for (var i = 0; i < count; i++)
            {
                var worker = new Thread(() =>
                {
                    while (!pressure.IsCancellationRequested)
                    {
                        var start = Stopwatch.GetTimestamp();
                        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 85) Thread.SpinWait(100);
                        Thread.Sleep(15);
                    }
                }) { IsBackground = true };
                worker.Start();
                workers.Add(worker);
            }
            await RunAsync(package);
            if (pressure.IsCancellationRequested) throw new TimeoutException("压测负载提前结束");
        }
        finally
        {
            pressure.Cancel();
            foreach (var worker in workers) worker.Join();
            process.ProcessorAffinity = previous;
        }
    }

    // 两个隔离控制台同时首次建库。独立数据、密钥、插件会话和管道，不改变全机调度参数。
    internal static async Task RunAsync(string package, bool measureDirectory = false)
    {
        var bin = Path.GetFullPath(package);
        var roots = new List<DirectoryInfo>();
        try
        {
            for (var i = 0; i < 2; i++) roots.Add(Directory.CreateTempSubdirectory("CRS.LoadedStartup-"));
            foreach (var phase in new[] { "fresh", "reopen" })
            {
                Console.WriteLine($"phase={phase}");
                await Task.WhenAll(roots.Select((root, i) => SampleAsync(bin, root, i + 1, measureDirectory)));
            }
        }
        finally { foreach (var root in roots) root.Delete(true); }
    }

    private static async Task SampleAsync(string package, DirectoryInfo root, int index, bool measureDirectory)
    {
        // 第二轮直接复用首次建库的数据，仅统计这次进程追加的日志。
        var logs = Path.Combine(root.FullName, "logs");
        var offsets = Directory.Exists(logs)
            ? Directory.EnumerateFiles(logs, "service-*.jsonl").ToDictionary(file => file, file => new FileInfo(file).Length)
            : new Dictionary<string, long>();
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
            if (measureDirectory)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var payload = WatchProtocol.Encode(new WatchRequest("author-directory", new()));
                AuthorDirectoryPage? first = null;
                for (var pass = 1; pass <= 2; pass++)
                {
                    var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(),
                        WorkerProtocol.PrivatePluginData, WatchProtocol.PluginId, Payload: payload);
                    var watch = Stopwatch.StartNew();
                    var result = await client.SendAsync(request, limit.Token);
                    var rpc = watch.ElapsedMilliseconds;
                    if (result.Code != "Ok" || result.Payload is null)
                        throw new InvalidOperationException($"作者目录未返回有效数据 {result.Code}");
                    var reply = WatchProtocol.DecodeDirectory(result.Payload);
                    if (reply.Error != null || reply.AuthorDirectory is not { Authors.Length: > 0 } page ||
                        page.Coverage.Length != 0 || first != null && !first.Authors.SequenceEqual(page.Authors))
                        throw new InvalidDataException("首次和再次读取作者目录结果不一致");
                    first = page;
                    Console.WriteLine($"sample={index} directory={pass} rpcMs={rpc} count={page.Authors.Length}");
                }
            }
            Console.WriteLine($"PASS concurrent={index} elapsedMs={elapsed} plugins=3");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            if (Directory.Exists(logs))
                foreach (var file in Directory.EnumerateFiles(logs, "service-*.jsonl"))
                {
                    using var stream = File.OpenRead(file);
                    stream.Position = offsets.GetValueOrDefault(file);
                    using var reader = new StreamReader(stream);
                    while (reader.ReadLine() is { } line)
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
                }
        }
    }
}
