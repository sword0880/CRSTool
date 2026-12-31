using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;

/// <summary>
/// 用已发布的 Worker 包验证价值红利选股插件：真实 Runner 进程加载、任务登记、
/// 经 Runner 通道调用 Worker 数据网关并按插件 ID 授权。同花顺使用模拟 HTTP，不联网。
/// </summary>
internal static class EquityResearchRunnerChecks
{
    public static async Task RunAsync(string package, string? fixtures = null)
    {
        var plugins = Path.Combine(package, "Plugins");
        var trust = Path.Combine(package, "trusted-background-plugins.json");
        var runner = Path.Combine(package, "Runner", "CRS.Worker.PluginRunner.exe");
        if (!File.Exists(runner)) runner = Path.Combine(AppContext.BaseDirectory, "Runner", "CRS.Worker.PluginRunner.exe");
        var root = Path.Combine(Path.GetTempPath(), "CRS.EquityRunner", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var repo = new EncryptedTaskRepository(Path.Combine(root, "scheduler-config.db"), key);
            repo.SaveFinancialData(new(true, 0, "synthetic-runner-key"));
            using var sources = new SourceBudgetRegistry(new SqliteSourceBudgetStore(root, key));
            var handler = new Handler(fixtures);
            var data = new FinancialDataService(repo, sources, new HithinkHttpClient(new HttpClient(handler, false)), dumps: new HithinkDumpClient(handler), exchangeClient: new HttpClient(handler, false));
            var packages = JsonSerializer.Deserialize<TrustedPackage[]>(File.ReadAllText(trust), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            var equity = packages.Single(p => p.Id == "crs.equity-research");
            var context = new WorkerPluginContext(equity.Id, root, key, sources: sources, financialData: data);
            await using var session = new IsolatedPluginSession(runner, plugins, trust, equity, context);
            await session.StartAsync(default);
            var jobs = session.DescribeJobs();
            Check(jobs.Select(j => j.JobId).SequenceEqual(["sync-universe", "sync-dumps", "sync-dumps-full", "sync-financials", "screen-hk", "sync-hk-fundamentals", "run-screening", "verify-filings"]),
                "Runner 加载插件并登记八个任务");
            Check((await session.ExecuteAsync("verify-filings",default)).Status=="Succeeded","空队列无下载");
            Check((await context.FetchDatasetAsync(new(1,"filings",["HK.00700/.."],Period:"2025-01-01"),default)).Status=="InvalidRequest" &&
                (await context.FetchDatasetAsync(new(1,"filing-pages",[],Offset:0,Tag:"filing-"+new string('a',32)),default)).Status=="Expired","无效股票和伪造下载编号被拒绝");
            Check(session.SupportsPrivateData, "人工检查走私有数据通道");

            var none = await session.QueryAsync("""{"version":1,"operation":"GetRun"}""", default);
            Check(none.Contains("\"version\":1") && !none.Contains("\"error\""), "Runner 内查询协议可用");

            var result = await session.ExecuteAsync("sync-universe", default);
            Check(result.Status == "Failed" && result.Checkpoint!.Contains("证券表数量异常偏少") && handler.Paths.Any(p => p.StartsWith("/api/meta/tickers/list?")),
                "任务经 Runner 通道调用 Worker 数据网关：" + result.Status + " " + result.Checkpoint);
            Check(handler.Keys.All(k => k == "synthetic-runner-key"), "密钥只在 Worker 侧附加");

            if (fixtures is not null)
            {
                var imported = await session.ExecuteAsync("sync-dumps", default);
                Check(imported.Status == "Succeeded" && imported.Checkpoint!.Contains("日线 1 行") &&
                    imported.Checkpoint.Contains("公司行动 1 条"), "隔离进程必须能够实际解码两种 Parquet 文件");
                Console.WriteLine("PASS 发布包 Runner 实际导入日线和公司行动");
            }

            var hk = await session.ExecuteAsync("screen-hk", default);
            Check(hk.Status == "AccessBlocked" && hk.Checkpoint!.Contains("1500"), "真实 Runner 无富途权限时只接受港元股票目录");
            var status = await session.QueryAsync("""{"version":1,"operation":"GetHongKong"}""", default);
            Check(status.Contains("hk-directory") && status.Contains("NotConfigured"), "未把未授权当作筛选成功");
            Console.WriteLine("PASS 发布包 Runner 港交所目录、港元柜台过滤与未授权提示");
            var other = new WorkerPluginContext("crs.xueqiu-watch", root, key, sources: sources, financialData: data);
            Check((await other.FetchDatasetAsync(new(1, "tickers", []), default)).Status == "Forbidden", "其他插件仍被拒绝");
            await session.StopAsync(default);
            Console.WriteLine("PASS 价值红利选股：发布包经真实 Runner 加载、登记任务、经数据网关请求并按插件授权");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static byte[] DirectoryWorkbook()
    {
        using var output = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            using (var strings = new StreamWriter(archive.CreateEntry("xl/sharedStrings.xml").Open()))
                strings.Write($"<sst xmlns='{ns}'/>");
            using var writer = new StreamWriter(archive.CreateEntry("xl/worksheets/sheet1.xml").Open());
            writer.Write($"<worksheet xmlns='{ns}'><sheetData>");
            void Row(int n, string code, string name, string group, string type, string currency)
            {
                writer.Write("<row>");
                foreach (var (column, text) in new[] { ("A", code), ("B", name), ("C", group), ("D", type), ("Q", currency) })
                    writer.Write($"<c r='{column}{n}' t='inlineStr'><is><t>{text}</t></is></c>");
                writer.Write("</row>");
            }
            Row(1, "股份代號", "股份名稱", "分類", "次分類", "交易貨幣");
            for (int i = 1; i <= 1500; i++) Row(i + 1, $"{i:D5}", "合成股票", "股本", "股本證券(主板)", "HKD");
            Row(1502, "80001", "双柜台", "股本", "股本證券(主板)", "RMB");
            Row(1503, "20001", "权证", "衍生品", "权证", "HKD");
            writer.Write("</sheetData></worksheet>");
        }
        return output.ToArray();
    }

    private sealed class Handler(string? fixtures) : HttpMessageHandler
    {
        public readonly List<string> Paths = [];
        public readonly List<string> Keys = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            if (request.RequestUri.Host == "www.hkex.com.hk")
            {
                Check(!request.Headers.Contains("X-api-key") && !request.Headers.Contains("Authorization"), "交易所请求不带密钥");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(DirectoryWorkbook()) });
            }
            if (fixtures is not null && request.RequestUri.Host == "o.thsi.cn")
            {
                Check(!request.Headers.Contains("X-api-key"), "文件下载不得带 API 密钥");
                var file = request.RequestUri.AbsolutePath == "/action" ? "action.parquet" : "bar.parquet";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StreamContent(File.OpenRead(Path.Combine(fixtures, file))) });
            }
            Keys.Add(request.Headers.GetValues("X-api-key").Single());
            if (fixtures is not null && request.RequestUri.AbsolutePath.EndsWith("/download-url", StringComparison.Ordinal))
            {
                var name = request.RequestUri.AbsolutePath.Contains("adjustment-factors") ? "action" : "bar";
                var json = JsonSerializer.Serialize(new { code = 0, data = new {
                    presigned_url = "https://o.thsi.cn/" + name, presigned_url_expires_at = DateTimeOffset.UtcNow.AddMinutes(5) } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }
            // 只返回 2 只证券，任务应判定证券表不完整并失败，不覆盖已有数据。
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":0,"data":{"item":[{"thscode":"600000.SH","name":"甲","asset_type":"a-share","list_date":"2000-01-01"},{"thscode":"000001.SZ","name":"乙","asset_type":"a-share","list_date":"2000-01-01"}]}}""")
            });
        }
    }

    private static void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException("价值红利 Runner 断言失败：" + name); }
}
