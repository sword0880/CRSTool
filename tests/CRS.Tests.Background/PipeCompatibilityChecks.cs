using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Worker.Ipc;
using CRS.Worker.Service;
using CRS.Plugins.XueqiuWatch.Jobs;

internal static class PipeCompatibilityChecks
{
    public static async Task RunAsync(string package,bool includePlugins=false,bool checkXueqiu=false,bool checkOriginalPage=false,
        string? pluginPackage = null, bool seedDirectory = false, bool seedStorage = false) =>
        await RunIsolatedAsync(package, Path.Combine(Path.GetTempPath(),"CRS.PipeCompatibility",Guid.NewGuid().ToString("N")),
            includePlugins, checkXueqiu, checkOriginalPage, pluginPackage, seedDirectory, seedStorage);

    internal static async Task RunUpgradeAsync(string published, string host, string merged)
    {
        var root = Directory.CreateTempSubdirectory("CRS-Xueqiu-Upgrade-").FullName;
        var probe = new XueqiuRestartChecks();
        foreach (var package in new[] { published, host, merged, merged })
            await RunIsolatedAsync(package, root, true, false, false, null, false, false, probe);
    }

    private static async Task RunIsolatedAsync(string package, string root, bool includePlugins, bool checkXueqiu,
        bool checkOriginalPage, string? pluginPackage, bool seedDirectory, bool seedStorage, XueqiuRestartChecks? probe = null)
    {
        Directory.CreateDirectory(root);
        var plugins=Path.Combine(root,"empty-plugins");Directory.CreateDirectory(plugins);
        var trust=Path.Combine(root,"empty-trust.json");File.WriteAllText(trust,"[]");
        if (includePlugins)
        {
            // 交叉验证两个版本时，插件目录和信任清单必须来自同一个原始发行包。
            var source = Path.GetFullPath(pluginPackage ?? package);
            plugins = Path.Combine(source, "Plugins");
            trust = Path.Combine(source, "trusted-background-plugins.json");
            if (pluginPackage is not null)
            {
                using var runnerCommon = File.OpenRead(Path.Combine(package, "Runner", "CRS.Common.dll"));
                var hostDigest = Convert.ToHexString(SHA256.HashData(runnerCommon));
                using var index = JsonDocument.Parse(File.ReadAllBytes(trust));
                foreach (var entry in index.RootElement.EnumerateArray())
                {
                    if (entry.GetProperty("files").TryGetProperty("CRS.Common.dll", out var hash) &&
                        !string.Equals(hash.GetString(), hostDigest, StringComparison.OrdinalIgnoreCase))
                        Console.Error.WriteLine($"{entry.GetProperty("id").GetString()} 的 CRS.Common.dll 与目标 Runner 指纹不同，请按目标基线构建。");
                }
            }
        }
        if (seedDirectory || seedStorage)
        {
            // 只在新的隔离路径创建合成密钥和加密目录。建库不计入 Worker 拉起耗时。
            var data = Path.Combine(root,"data");
            StorageSecurity.Prepare(data,true);
            var master = ServiceKey.Open(data);
            try
            {
                if (seedStorage)
                {
                    // 只创建测试进程自己的加密双库。目标 Worker 在新进程中首次加载驱动和解密。
                    IWorkerStorageProvider provider = new SqlCipherWorkerStorage("scheduler-config.db", StorageSecurity.RejectLinks);
                    using var scheduler = provider.OpenRepository(data, master);
                    using var budgets = provider.OpenBudgets(data, master);
                    budgets.Save("fixture", new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0));
                }
                var context = new WorkerPluginContext("crs.xueqiu-watch",data,master);
                var key = context.OpenDataKey();
                try
                {
                    using var store = new WatchStore(context.DataDirectory,key);
                    store.SaveStockDirectory(XueqiuStockDirectoryChecks.SyntheticDirectory(),DateTimeOffset.UtcNow,default);
                }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            finally { CryptographicOperations.ZeroMemory(master); }
        }
        var pipe="CRS.PipeCompatibility."+Guid.NewGuid().ToString("N");
        var start=new ProcessStartInfo(Path.Combine(Path.GetFullPath(package),"CRS.Worker.Service.exe"))
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var value in new[]{"--console","--data",Path.Combine(root,"data"),"--plugins",plugins,"--trust",trust,"--pipe",pipe})start.ArgumentList.Add(value);
        var elapsed=Stopwatch.StartNew();
        var phase="GetHealth";
        using var process=Process.Start(start)??throw new Exception("隔离宿主未启动。");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        try
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(checkOriginalPage ? 150 : checkXueqiu || probe != null ? 45 : 20));var client=new BackgroundPipeClient(pipe);
            while(true)
            {
                if(process.HasExited)throw new Exception("隔离宿主退出："+(await stderr));
                try
                {
                    var response=await client.QueryAsync("GetHealth",deadline.Token);
                    if(response.Code!="Ok"||response.Health?.State!="Running")
                        throw new InvalidOperationException($"隔离宿主健康检查失败，{response.Code} / {response.Health?.State}，插件 {JsonSerializer.Serialize(response.Plugins)}");
                    Console.WriteLine($"GetHealth {elapsed.ElapsedMilliseconds} ms");
                    var healthyAt = elapsed.ElapsedMilliseconds;
                    if(includePlugins)
                    {
                        if(response.Plugins?.Any(x=>x.PluginId=="crs.national-team"&&x.State=="Started")!=true)throw new Exception("后台插件未启动。");
                        if(seedDirectory && response.Plugins?.Any(x=>x.PluginId=="crs.xueqiu-watch"&&x.State=="Started")!=true)
                            throw new InvalidOperationException("预置目录的雪球插件未启动");
                        phase="Overview";
                        var overview=await client.SendAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"QueryPlugin","crs.national-team",Payload:"{\"Operation\":\"overview\"}"),deadline.Token);
                        if(overview.Code!="Ok"||overview.Payload is null)throw new Exception("隔离概览失败："+overview.Code);
                        Console.WriteLine($"Overview {elapsed.ElapsedMilliseconds - healthyAt} ms");
                        Console.WriteLine($"PASS 宿主 {response.Health.WorkerVersion} 与{(pluginPackage is null ? "同包" : "独立发行包")}插件，国家队已启动并通过隔离数据库概览查询。");
                        phase="Xueqiu";
                        if (probe != null)
                            await probe.VerifyAsync(client, response, package, Path.Combine(root, "data"), deadline.Token);
                        if (checkXueqiu)
                        {
                            if (response.Plugins?.Any(x => x.PluginId == "crs.xueqiu-watch" && x.State == "Started") != true)
                                throw new InvalidOperationException("雪球后台插件未启动。");
                            await XueqiuPrivateDataChecks.RunAsync(client, Path.Combine(root, "data"), deadline.Token);
                        }
                        if (checkOriginalPage)
                        {
                            phase="OriginalPage";
                            await XueqiuOriginalPageChecks.RunWorkerAsync(client, deadline.Token);
                        }
                    }
                    if(!includePlugins)Console.WriteLine("PASS 旧宿主二进制兼容：替换通信契约及IPC后启动并经真实管道确认Running；未加载业务插件。");
                    Console.WriteLine(JsonSerializer.Serialize(new{ProcessId=process.Id,Data=root,Pipe=pipe,State=response.Health.State,ElapsedMs=elapsed.ElapsedMilliseconds}));break;
                }
                catch(BackgroundServiceException) when(phase=="GetHealth" && !deadline.IsCancellationRequested){await Task.Delay(100,deadline.Token);}
            }
        }
        catch (OperationCanceledException error)
        {
            throw new TimeoutException($"隔离宿主阶段 {phase} 超时，耗时 {elapsed.ElapsedMilliseconds} ms，进程 {process.Id}，已退出 {process.HasExited}，诊断目录 {root}",error);
        }
        finally
        {
            if(!process.HasExited)process.Kill(entireProcessTree:true);await process.WaitForExitAsync();
            Directory.CreateDirectory("artifacts");
            File.WriteAllText(Path.Combine("artifacts","pipe-eof-compat-host.log"),(await stdout)+Environment.NewLine+(await stderr));
        }
    }
}
