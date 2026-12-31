using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Common.Net;
using CRS.Worker.Ipc;
using CRS.Worker.Service;

/// <summary>研究数据集网关：白名单、参数校验、插件授权、全市场文件下载边界。全部使用模拟 HTTP，不联网。</summary>
internal static class FinancialDatasetChecks
{
    // 标题摘自 2026 年披露易目录。半年度报告、说明会、演示材料、董事会日期、预告和快报不归入年报或全年业绩。
    private static void CheckHongKongTitles()
    {
        foreach (var title in new[] { "海外監管公告2026年半年度報告", "2026半年度報告", "關於召開2025年度業績說明會的公告", "2025年年度業績演示材料",
            "董事會召開日期（2025年全年業績）", "內幕消息2025年度業績預增公告", "公告2025年度業績快報",
            "海外監管公告-東方電氣股份有限公司關於向特定對象發行股票所涉收購標的2025年度業績實現情況的審核報告" })
            if (FinancialDataService.HongKongKind(title) is "Annual" or "Results") throw new InvalidOperationException("误归类：" + title);
        foreach (var (title, kind) in new[] { ("截至2025年12月31日止年度之年度業績公告(更新)", "Results"), ("二零二五年年報", "Annual"),
            ("2025年度報告", "Annual"), ("截至二零二五年十二月三十一日止年度業績公佈", "Results"), ("2025年全年業績-經審核", "Results"),
            ("2025&#x2f;26年報", "Annual"), ("2025年末期股息-股息貨幣選擇表格", "Distribution"), ("關連交易-認購合營公司股份", "Related") })
            if (FinancialDataService.HongKongKind(title) != kind) throw new InvalidOperationException("未识别：" + title);
        Console.WriteLine("PASS 披露易标题分类排除半年度、说明会、预告和快报");
    }

    private const string Secret = "synthetic-dataset-key";
    private const string DumpHost = "dumps.example.test";

    public static async Task RunAsync()
    {
        CheckPaths();
        CheckHongKongTitles();
        var root = Path.Combine(Path.GetTempPath(), "CRS.FinancialDataset", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var repo = new EncryptedTaskRepository(Path.Combine(root, "scheduler-config.db"), key);
            repo.SaveFinancialData(new(true, 0, Secret));
            await CheckDatasetsAsync(repo, root, key);
            await CheckDumpsAsync(repo, root, key);
            CheckSweep(root);
            await CheckAuthorizationAsync(repo, root, key);
            await CheckProbeAsync(repo, root, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS 研究数据集：白名单路径、参数校验、80KB 上限、插件授权、预签名下载不带密钥、超限清理与探测脱敏");
    }

    private static void CheckPaths()
    {
        FinancialDatasetRequest R(string dataset, string[]? codes = null, string? report = null, string? period = null,
            int? limit = null, int? offset = null, string? tag = null) => new(1, dataset, codes ?? [], report, period, limit, offset, tag);
        var ten = Enumerable.Range(1, 10).Select(i => $"6000{i:00}.SH").ToArray();
        var expected = new (FinancialDatasetRequest Request, string Path)[]
        {
            (R("tickers"), "/api/meta/tickers/list?asset_type=a-share&limit=1000&offset=0"),
            (R("tickers", limit: 500, offset: 1000), "/api/meta/tickers/list?asset_type=a-share&limit=500&offset=1000"),
            (R("valuations", ["600000.SH", "000001.SZ"]), "/api/a-share/valuations/snapshot?thscodes=600000.SH,000001.SZ"),
            (R("income", ten, period: "annual", limit: 5), "/api/a-share/financials/income-statements-batch?thscodes=" + string.Join(',', ten) + "&period=annual&limit=5"),
            (R("balance", ["600000.SH"], period: "annual", limit: 1), "/api/a-share/financials/balance-sheets-batch?thscodes=600000.SH&period=annual&limit=1"),
            (R("cashflow", ["600000.SH"], period: "annual", limit: 3), "/api/a-share/financials/cash-flow-statements-batch?thscodes=600000.SH&period=annual&limit=3"),
            (R("indicators", ["600000.SH"], report: "2026-4"), "/api/a-share/financials/indicators?thscode=600000.SH&report=2026-4"),
            (R("index-catalog", tag: "industry"), "/api/a-share-index/catalog/ths-index-list?tag=industry"),
            (R("index-members", ["881155.TI"]), "/api/a-share-index/constituents/ths-stock-list?thscode=881155.TI"),
        };
        foreach (var (request, path) in expected)
            Check(FinancialDataService.DatasetPath(request) == path, "白名单路径 " + request.Dataset);

        var invalid = new[]
        {
            R("unknown"), R("tickers", ["600000.SH"]), R("tickers", limit: 1001), R("tickers", limit: 0), R("tickers", offset: -1),
            R("tickers", tag: "industry"), R("valuations"), R("valuations", Enumerable.Range(0, 101).Select(i => $"{600000 + i}.SH").ToArray()),
            R("valuations", ["600000.SH", "600000.SH"]), R("valuations", ["600000.BJ"]), R("valuations", ["600000.SH&x=1"]),
            R("valuations", ["../x"]), R("valuations", ["600000.sh"]), R("valuations", ["600000.SH"], limit: 1),
            R("income", ten.Append("600011.SH").ToArray(), period: "annual", limit: 5), R("income", ["600000.SH"], period: "quarterly", limit: 5),
            R("income", ["600000.SH"], period: "annual"), R("income", ["600000.SH"], period: "annual", limit: 6),
            R("income", ["600000.SH"], period: "annual", limit: 5, report: "2026-4"),
            R("indicators", ["600000.SH", "000001.SZ"], report: "2026-4"), R("indicators", ["600000.SH"]),
            R("indicators", ["600000.SH"], report: "2026-5"), R("indicators", ["600000.SH"], report: "2026-4&x=1"),
            R("index-catalog"), R("index-catalog", tag: "cn_concept"), R("index-members", ["600000.SH"]), R("index-members", ["881155.TI", "881156.TI"]),
        };
        foreach (var request in invalid)
            Check(FinancialDataService.DatasetPath(request) is null, "拒绝参数 " + JsonSerializer.Serialize(request));
    }

    private static async Task CheckDatasetsAsync(EncryptedTaskRepository repo, string root, byte[] key)
    {
        var handler = new Handler();
        using var sources = Budget(root, key);
        var service = Service(repo, sources, handler);
        handler.Api = """{"code":0,"data":{"item":[{"thscode":"600000.SH","pe_ttm":5.1}]}}""";
        var reply = await service.FetchDatasetAsync("crs.equity-research", new(1, "valuations", ["600000.SH"]), default);
        Check(reply.Status == "Ok" && reply.Response is not null && handler.ApiCalls == 1, "数据集请求成功");
        Check(handler.LastApi!.AbsolutePath == "/api/a-share/valuations/snapshot" && handler.LastApi.Query == "?thscodes=600000.SH", "按白名单路径请求");

        handler.Api = """{"code":0,"data":[{"thscode":"600000.SH"}]}""";
        Check((await service.FetchDatasetAsync("crs.equity-research", new(1, "valuations", ["600000.SH"]), default)).Status == "Ok", "研究数据集允许 data 为数组");

        var before = handler.ApiCalls;
        Check((await service.FetchDatasetAsync("crs.equity-research", new(2, "valuations", ["600000.SH"]), default)).Status == "UnsupportedVersion", "未知版本拒绝");
        Check((await service.FetchDatasetAsync("crs.equity-research", new(1, "valuations", ["bad"]), default)).Status == "InvalidRequest", "非法参数拒绝");
        Check(handler.ApiCalls == before, "拒绝的请求不访问网络");

        handler.Api = """{"code":0,"data":{"item":[""" + string.Join(',', Enumerable.Repeat("""{"x":"0123456789"}""", 6000)) + "]}}";
        Check((await service.FetchDatasetAsync("crs.equity-research", new(1, "valuations", ["600000.SH"]), default)).Status == "PayloadTooLarge", "超过 80KB 返回 PayloadTooLarge");

        handler.Api = """{"code":4040,"data":null}""";
        Check((await service.FetchDatasetAsync("crs.equity-research", new(1, "valuations", ["600000.SH"]), default)).Status == "NotReady", "4040 映射为 NotReady");

        handler.Api = """{"code":0,"data":{}}""";
        var legacy = await service.FetchAsync("test", new("holders", "510300.SH"), default);
        Check(legacy.Status == "Ok" && handler.LastApi!.AbsolutePath == "/api/fund/holders/top", "原有 holders 接口不受影响");
    }

    private static async Task CheckDumpsAsync(EncryptedTaskRepository repo, string root, byte[] key)
    {
        var plugin = Path.Combine(root, "plugins", "crs.equity-research");
        var datasets = Path.Combine(plugin, "datasets");
        var handler = new Handler();
        using var sources = Budget(root, key);
        FinancialDataService For(long max = HithinkDumpClient.MaximumBytes) =>
            new(repo, sources, new HithinkHttpClient(new HttpClient(handler, false)), dumps: new HithinkDumpClient(handler, new HashSet<string>([DumpHost])));
        string Link(string host = DumpHost, int minutes = 5, string scheme = "https", string port = "") =>
            $$$"""{"code":0,"data":{"presigned_url":"{{{scheme}}}://{{{host}}}{{{port}}}/daily.parquet?X-Amz-Signature=abc","presigned_url_expires_at":"{{{DateTimeOffset.UtcNow.AddMinutes(minutes):O}}}"}}""";

        handler.Api = Link();
        handler.Dump = Encoding.UTF8.GetBytes("PAR1synthetic-parquet-bytes");
        var staged = await For().StageDumpAsync("crs.equity-research", plugin, new(1, "daily-k-10d"), default);
        Check(staged.Status == "Ok" && staged.Length == handler.Dump.Length && staged.FileName is { Length: 40 }, "下载成功并返回文件名");
        var file = Path.Combine(datasets, staged.FileName!);
        Check(File.ReadAllBytes(file).SequenceEqual(handler.Dump) && staged.Sha256 == Convert.ToHexString(SHA256.HashData(handler.Dump)), "文件内容与摘要一致");
        Check(handler.LastApi!.AbsolutePath == "/api/dump/market-dumps/daily-k-10d/download-url", "下载链接接口在白名单内");
        Check(handler.DumpCalls == 1 && !handler.DumpCarriedKey, "下载请求不带同花顺密钥");
        Check(!Directory.EnumerateFiles(datasets, "*.partial").Any(), "完成后不留临时文件");

        foreach (var (body, status) in new[]
        {
            (Link(host: "evil.example.test"), "HostNotAllowed"), (Link(scheme: "http"), "InvalidUrl"), (Link(port: ":8443"), "InvalidUrl"),
            (Link(host: "user@" + DumpHost), "InvalidUrl"), (Link(host: DumpHost + ".evil.test"), "HostNotAllowed"),("""{"code":0,"data":{"presigned_url":"https://x"}}""", "InvalidResponse")
        })
        {
            handler.Api = body;
            var calls = handler.DumpCalls;
            var reply = await For().StageDumpAsync("crs.equity-research", plugin, new(1, "daily-k"), default);
            Check(reply.Status == status && handler.DumpCalls == calls, "拒绝链接 " + status);
        }

        handler.Api = Link(minutes: -1);
        var apiBefore = handler.ApiCalls;
        Check((await For().StageDumpAsync("crs.equity-research", plugin, new(1, "daily-k"), default)).Status == "Expired" && handler.ApiCalls == apiBefore + 2,
            "过期链接只重新取一次");

        Check((await For().StageDumpAsync("crs.equity-research", plugin, new(1, "other"), default)).Status == "InvalidRequest", "未知文件类型拒绝");
        Check((await For().StageDumpAsync("crs.equity-research", plugin, new(9, "daily-k"), default)).Status == "UnsupportedVersion", "未知版本拒绝");

        handler.Api = Link();
        handler.DumpStatus = HttpStatusCode.InternalServerError;
        Check((await For().StageDumpAsync("crs.equity-research", plugin, new(1, "daily-k"), default)).Status == "Unavailable", "下载失败返回 Unavailable");
        Check(sources.Snapshot().Single(x => x.Source == "HITHINK-DUMP").State == "Cooldown" &&
              sources.Snapshot().Single(x => x.Source == "HITHINK").State != "Cooldown", "下载失败只冷却下载来源");
        Check(!Directory.EnumerateFiles(datasets, "*.partial").Any(), "失败后删除临时文件");

        using var fresh = Budget(root, key);
        handler.DumpStatus = HttpStatusCode.OK;
        handler.Dump = new byte[4096];
        var client = new HithinkDumpClient(handler, new HashSet<string>([DumpHost]));
        try { await client.DownloadAsync(new Uri($"https://{DumpHost}/x"), datasets, default, maximumBytes: 1024); throw new Exception("超限未拒绝"); }
        catch (HithinkFinanceException error) { Check(error.Status == 413, "超过大小上限中止"); }
        Check(!Directory.EnumerateFiles(datasets, "*.partial").Any(), "超限后删除临时文件");
    }

    private static void CheckSweep(string root)
    {
        var directory = Path.Combine(root, "sweep");
        Directory.CreateDirectory(directory);
        string Make(string name, TimeSpan age)
        {
            var path = Path.Combine(directory, name);
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
            return path;
        }
        var id = () => Guid.NewGuid().ToString("N");
        var partial = Make(id() + ".parquet.partial", TimeSpan.Zero);
        var stale = Make(id() + ".parquet", TimeSpan.FromHours(49));
        var fresh = Make(id() + ".parquet", TimeSpan.FromHours(1));
        var foreign = Make("notes.parquet", TimeSpan.FromHours(100));
        Check(HithinkDumpClient.Sweep(directory, DateTimeOffset.UtcNow, TimeSpan.FromHours(48)) == 2 &&
              !File.Exists(partial) && !File.Exists(stale) && File.Exists(fresh) && File.Exists(foreign), "清理只删除本模块生成的过期文件");
    }

    private static async Task CheckAuthorizationAsync(EncryptedTaskRepository repo, string root, byte[] key)
    {
        var handler = new Handler { Api = """{"code":0,"data":{"item":[]}}""" };
        using var sources = Budget(root, key);
        var service = Service(repo, sources, handler);
        var master = RandomNumberGenerator.GetBytes(32);
        var research = new WorkerPluginContext("crs.equity-research", root, master, sources: sources, financialData: service);
        var national = new WorkerPluginContext("crs.national-team", root, master, sources: sources, financialData: service);
        var other = new WorkerPluginContext("crs.xueqiu-watch", root, master, sources: sources, financialData: service);
        var request = new FinancialDatasetRequest(1, "valuations", ["600000.SH"]);
        Check((await research.FetchDatasetAsync(request, default)).Status == "Ok", "研究插件可用数据集");
        var calls = handler.ApiCalls;
        Check((await national.FetchDatasetAsync(request, default)).Status == "Forbidden" &&
              (await other.FetchDatasetAsync(request, default)).Status == "Forbidden" &&
              (await other.StageDumpAsync(new(1, "daily-k"), default)).Status == "Forbidden" && handler.ApiCalls == calls, "其他插件被拒绝且不访问网络");
        Check((await research.FetchFinancialDataAsync(new("holders", "510300.SH"), default)).Status == "Unavailable", "研究插件不能使用国家队 holders 接口");
        Check((await new WorkerPluginContext("crs.equity-research", root, master).FetchDatasetAsync(request, default)).Status == "Unavailable", "未接入数据服务时返回 Unavailable");
        CryptographicOperations.ZeroMemory(master);
    }

    private static async Task CheckProbeAsync(EncryptedTaskRepository repo, string root, byte[] key)
    {
        var handler = new Handler();
        using var sources = Budget(root, key);
        var service = Service(repo, sources, handler);
        handler.Api = """{"code":0,"data":{"timestamp":1,"item":[{"thscode":"600000.SH","item":[{"fiscal_year":2025,"cash":1.5,"note":null},{"fiscal_year":2024,"cash":null}]}]}}""";
        var report = await service.ProbeDatasetAsync(new(1, "income", ["600000.SH"], Period: "annual", Limit: 5), default);
        var cash = report.Fields!.Single(x => x.Name == "cash");
        Check(report.Status == "Ok" && report.Records == 2 && cash.Count == 2 && cash.Nulls == 1 && cash.Samples.SequenceEqual(["1.5"]) &&
              report.TopLevel!.SequenceEqual(["timestamp", "item"]), "探测展开批量结构并统计空值");

        handler.Api = $$$"""{"code":0,"data":{"presigned_url":"https://{{{DumpHost}}}/a.parquet?X-Amz-Signature=secret-signature","presigned_url_expires_at":"2026-12-30T10:00:00Z"}}""";
        report = await service.ProbeDatasetAsync(new(1, "daily-k", []), default);
        var text = JsonSerializer.Serialize(report);
        Check(report.LinkHost == DumpHost && !text.Contains("secret-signature") && !text.Contains("a.parquet") && handler.DumpCalls == 0,
            "探测只回传下载主机名，不回传签名链接，也不下载");
        Check((await service.ProbeDatasetAsync(new(1, "daily-k", ["600000.SH"]), default)).Status == "InvalidRequest", "文件探测拒绝附加参数");
        Check((await service.ProbeDatasetAsync(new(1, "daily-k", [], Tag: "stage"), default)).Status == "InvalidRequest" && handler.DumpCalls == 0,
            "探测不暂存 10 年日线");
        Check((await service.ProbeDatasetAsync(new(1, "daily-k-10d", [], Tag: "stage"), default)).Status == "Unavailable" && handler.DumpCalls == 0,
            "未配置数据目录时不暂存");
        var staging = new FinancialDataService(repo, sources, new HithinkHttpClient(new HttpClient(handler, false)),
            dumps: new HithinkDumpClient(handler, new HashSet<string>([DumpHost])), dataRoot: root);
        handler.Api = $$$"""{"code":0,"data":{"presigned_url":"https://{{{DumpHost}}}/a.parquet?sig=x","presigned_url_expires_at":"{{{DateTimeOffset.UtcNow.AddMinutes(5):O}}}"}}""";
        handler.Dump = "PAR1probe"u8.ToArray();
        var staged = await staging.ProbeDatasetAsync(new(1, "adjustment-factors", [], Tag: "stage"), default);
        Check(staged is { Status: "Ok", StagedBytes: 9, StagedFile.Length: 40 } &&
              File.Exists(Path.Combine(root, "plugins", "crs.equity-research", "datasets", staged.StagedFile)), "探测把小文件暂存到研究插件目录");
        Check(HithinkDumpClient.Hosts.SetEquals(["o.thsi.cn"]), "下载白名单只含实测主机");
        Check(!text.Contains(Secret), "探测报告不含密钥");
    }

    private static SourceBudgetRegistry Budget(string root, byte[] key)
    {
        var directory = Path.Combine(root, "budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new(new SqliteSourceBudgetStore(directory, key));
    }

    private static FinancialDataService Service(EncryptedTaskRepository repo, SourceBudgetRegistry sources, Handler handler) =>
        new(repo, sources, new HithinkHttpClient(new HttpClient(handler, false)), dumps: new HithinkDumpClient(handler, new HashSet<string>([DumpHost])));

    private sealed class Handler : HttpMessageHandler
    {
        public string Api = """{"code":0,"data":{}}""";
        public byte[] Dump = [];
        public HttpStatusCode DumpStatus = HttpStatusCode.OK;
        public int ApiCalls, DumpCalls;
        public bool DumpCarriedKey;
        public Uri? LastApi;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == HithinkHttpClient.Host)
            {
                ApiCalls++;
                LastApi = uri;
                Check(request.Headers.GetValues("X-api-key").Single() == Secret && !uri.ToString().Contains(Secret), "API 请求只在请求头带密钥");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Api) });
            }
            Check(uri.Host == DumpHost, "只访问白名单下载主机");
            DumpCalls++;
            DumpCarriedKey |= request.Headers.Contains("X-api-key") || request.Headers.Authorization is not null;
            return Task.FromResult(new HttpResponseMessage(DumpStatus) { Content = new ByteArrayContent(Dump) });
        }
    }

    private static void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException("研究数据集断言失败：" + name); }
}
