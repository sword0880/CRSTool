using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;
using CRS.Worker.Service.Linux;

internal static class BusinessPluginOfflineChecks
{
    private const string NationalTeam = "crs.national-team";
    private const string NationalName = "迁移试运行 ETF";
    private const string WatchNote = "本地离线迁移检查";
    private static readonly JsonSerializerOptions TrustJson = new() { PropertyNameCaseInsensitive = true };

    internal static async Task RunAsync(string workspace, string release, CancellationToken token)
    {
        var plugins = Path.Combine(release, "Plugins");
        var trust = Path.Combine(release, "trusted-background-plugins.json");
        var packages = JsonSerializer.Deserialize<TrustedPackage[]>(await File.ReadAllTextAsync(trust, token), TrustJson)
            ?? throw new InvalidDataException("后台包索引缺失。");
        var national = packages.Single(x => x.Id == NationalTeam);
        var watch = packages.Single(x => x.Id == WatchProtocol.PluginId);
        using var key = new TestKey();
        var data = Directory.CreateDirectory(Path.Combine(workspace, "business")).FullName;
        using var sources = new SourceBudgetRegistry(new SqliteSourceBudgetStore(data, key.Bytes));

        // 真实环境的离线宿主仍需接受国家队启动时的本地退避登记。用同一 Runner 入口对照缺库与已配置两种情况。
        if (OperatingSystem.IsWindows())
        {
            var unconfigured = new WorkerPluginContext(national.Id, Path.Combine(workspace, "missing-source-budget"), key.Bytes);
            await using var missing = Create(release, plugins, trust, national, unconfigured);
            try
            {
                await missing.StartAsync(token);
                throw new InvalidOperationException("缺少宿主来源预算时，国家队 Runner 意外启动。");
            }
            catch (RunnerCallException error) when (error.Code == nameof(InvalidDataException))
            { Console.WriteLine("真实国家队 Runner 在缺少来源预算时拒绝启动。"); }
        }

        // 直接调用真实业务会话的离线操作，避免 Quartz 启动触发网络采集。
        var nationalContext = new WorkerPluginContext(national.Id, data, key.Bytes, sources: sources);
        EtfConfiguration original;
        await using (var first = Create(release, plugins, trust, national, nationalContext))
        {
            await first.StartAsync(token);
            Require(File.Exists(Path.Combine(data, "source-budgets.db")), "真实国家队 Runner 未获得本地来源预算。");
            original = (await ConfigurationAsync(first, token)).First();
            var payload = JsonSerializer.Serialize(new EtfRequest("watchlist", original.Market, original.Ticker,
                Name: NationalName, Index: original.IndexGroup, Active: original.Active, Reason: "迁移测试", ConfigurationRevision: original.Revision));
            var command = Guid.NewGuid();
            Require((await first.ExecuteAsync("watchlist", payload, token, command)).Status == "Succeeded", "ETF 私有验证池配置写入失败。");
        }
        await using (var reopened = Create(release, plugins, trust, national, nationalContext))
        {
            await reopened.StartAsync(token);
            var saved = (await ConfigurationAsync(reopened, token)).Single(row => row.Market == original.Market && row.Ticker == original.Ticker);
            Require(saved.Name == NationalName && saved.Revision > original.Revision, "ETF 配置在 Runner 停止并重开后丢失。");
        }
        Require(HasPlainSqliteHeader(Path.Combine(nationalContext.DataDirectory, "data", "market.db")), "国家队公开市场库格式发生变化。");

        var watchContext = new WorkerPluginContext(watch.Id, data, key.Bytes);
        string account;
        await using (var first = Create(release, plugins, trust, watch, watchContext))
        {
            await first.StartAsync(token);
            Require(first.SupportsPrivateData, "雪球 Runner 未报告私有数据能力。");
            var author = (await ReadWatchAsync(first, new("authors"), token)).Authors!.First();
            account = author.Account;
            var update = new WatchRequest("author-save", Author: author with { Note = WatchNote }, ChangeId: Guid.NewGuid());
            Require((await ReadWatchAsync(first, update, token)).Error is null, "雪球作者备注写入失败。");
        }
        Require(!HasPlainSqliteHeader(Path.Combine(watchContext.DataDirectory, "opinions.db")), "雪球观点库具有明文 SQLite 文件头。");
        await using (var reopened = Create(release, plugins, trust, watch, watchContext))
        {
            await reopened.StartAsync(token);
            var author = (await ReadWatchAsync(reopened, new("authors"), token)).Authors!.Single(x => x.Account == account);
            Require(author.Note == WatchNote, "雪球作者备注在加密库重开后丢失。");
        }

        if (OperatingSystem.IsLinux())
            await LinuxRejectsUnindexedNativeAsync(workspace, release, plugins, watch, key.Bytes, token);
        if (OperatingSystem.IsWindows())
            await VerifyScheduledBusinessAsync(release, plugins, trust, data, key.Bytes, sources, token);
        await WindowsSnapshotAuditChecks.RunAsync(workspace, release, data, key.Bytes, token);
        Console.WriteLine("真实后台插件离线验证通过：国家队验证池、雪球私有加密库及 Runner 重启回读。");
    }

    private static async Task VerifyScheduledBusinessAsync(string release, string plugins, string trust, string data,
        byte[] key, SourceBudgetRegistry sources, CancellationToken token)
    {
        await using var catalog = new BackgroundPluginCatalog(processSessions: package => Create(release, plugins, trust,
            package, new WorkerPluginContext(package.Id, data, key, sources: sources)));
        await catalog.LoadSingleAsync(plugins, trust, NationalTeam, token);
        await catalog.LoadSingleAsync(plugins, trust, WatchProtocol.PluginId, token);
        Require(catalog.Statuses is [{ State: "Started" }, { State: "Started" }], "业务调度的真实 Runner 未启动。");

        using var repository = new EncryptedTaskRepository(Path.Combine(data, "scheduled-fixture.db"), key);
        BackgroundRuntime.RegisterPausedLinuxDefaults(repository, catalog.Jobs);
        var plans = repository.Plans();
        Require(catalog.Jobs.Where(job => job.Descriptor.EnabledByDefault && !job.Descriptor.RequiresPlanCreation).All(job =>
            plans.Any(plan => plan.PluginId == job.PluginId && plan.JobId == job.Descriptor.JobId && !plan.Enabled)),
            "业务调度启动前存在尚未暂停的自动任务。");
        await using var runtime = new BackgroundRuntime(repository, catalog, sources: sources);
        await runtime.StartAsync(token);

        const string caller = "scheduled-business-check";
        var etfRead = await ReadBusinessAsync("GetEtfWatchlist");
        var etfPage = JsonSerializer.Deserialize<EtfQueryPage>(etfRead.Payload!)!;
        Require(JsonSerializer.Deserialize<EtfConfiguration[]>(etfPage.Items)!.Length > 0, "本机只读入口未回读真实 ETF 跟踪池。");
        var authorRead = WatchProtocol.Decode<WatchReply>((await ReadBusinessAsync("GetXueqiuAuthors")).Payload!);
        Require(authorRead.Authors!.Any(a => a.Note == WatchNote), "本机只读入口未回读真实雪球作者资料。");
        var leadsRead = WatchProtocol.Decode<WatchReply>((await ReadBusinessAsync("GetXueqiuLeads")).Payload!);
        Require(leadsRead.Leads?.AppliedPublishedOn == WatchProtocol.BeijingToday, "本机线索查询未默认筛选北京时间当天。");

        Require(await ChangeLoginAsync(LinuxXueqiuLoginCommands.Status) == "Ok", "无法读取雪球登录状态。");
        Require(await ChangeLoginAsync(LinuxXueqiuLoginCommands.Set, "invalid-fixture") == "InvalidXueqiuLogin", "无效雪球登录配置没有被拒绝。");
        Require(await ChangeLoginAsync(LinuxXueqiuLoginCommands.Set, "xq_a_token=linux-offline-fixture+; xq_is_login=1; u=1",
            configured: true) == "Ok", "未保存有效的合成登录配置。");
        Require(await ChangeLoginAsync(LinuxXueqiuLoginCommands.Status, configured: true) == "Ok", "未回读已保存的合成登录配置状态。");
        Require(await ChangeLoginAsync(LinuxXueqiuLoginCommands.Clear) == "Ok", "未清除合成登录配置。");

        var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow", NationalTeam, "evidence-integrity");
        var accepted = await runtime.HandleAsync(request, new(caller, CanManage: true), token);
        Require(accepted.Code == "Accepted", "Quartz 未受理暂停计划的单次业务任务。");
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (await poll.WaitForNextTickAsync(token))
        {
            if (repository.FindCommand(request.RequestId, caller) is not { State: "Completed" } receipt) continue;
            Require(receipt.Code == "Succeeded" && repository.History() is
                [{ PluginId: NationalTeam, JobId: "evidence-integrity", Result: "Succeeded" }],
                "真实证据巡检失败或发生意外自动执行。");
            break;
        }
        Console.WriteLine("业务 Quartz 离线验证通过：真实插件默认暂停，管理员只读查询和手动证据巡检正常。");

        async Task<BackgroundResponse> ReadBusinessAsync(string command)
        {
            var lookup = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), command);
            Require(LinuxWorkerControlPolicy.Validate(lookup, out var adapted) is null, "本机管理员查询未通过白名单。");
            var reply = await runtime.HandleAsync(adapted, new(caller, CanManage: true), token);
            Require(reply is { Code: "Ok", Payload: not null } && reply.RequestId == lookup.RequestId, "真实插件只读查询失败。");
            return reply;
        }

        async Task<string> ChangeLoginAsync(string command, string? cookie = null, bool configured = false)
        {
            var lookup = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), command, Payload: cookie);
            Require(LinuxWorkerControlPolicy.Validate(lookup, out var adapted) is null, "本机登录操作未通过白名单。");
            var forbidden = await runtime.HandleAsync(adapted, new(caller, CanManage: false), token);
            Require(forbidden.Code == "Forbidden", "未经授权的调用可访问登录设置。");
            var privateReply = await runtime.HandleAsync(adapted, new(caller, CanManage: true), token);
            var reply = LinuxXueqiuLoginCommands.FilterReply(lookup, privateReply);
            if (reply.Code != "Ok") return reply.Code;
            using var status = JsonDocument.Parse(reply.Payload!);
            Require(status.RootElement.EnumerateObject().Count() == 2 &&
                status.RootElement.GetProperty("updatedAt").ValueKind == (configured ? JsonValueKind.String : JsonValueKind.Null) &&
                status.RootElement.TryGetProperty("restrictedUntil", out _), "登录状态返回了凭据内容或丢失了状态元数据。");
            return reply.Code;
        }
    }

    private static IsolatedPluginSession Create(string release, string plugins, string trust, TrustedPackage package,
        WorkerPluginContext context, string? extraLibraryPath = null)
    {
        if (OperatingSystem.IsLinux())
            return CreateLinux(release, plugins, trust, package, context, extraLibraryPath);
        return new IsolatedPluginSession(Path.Combine(release, "Runner", "CRS.Worker.PluginRunner.exe"), plugins, trust, package, context, ReportLifecycle);
    }

    [SupportedOSPlatform("linux")]
    private static IsolatedPluginSession CreateLinux(string release, string plugins, string trust, TrustedPackage package,
        WorkerPluginContext context, string? extraLibraryPath)
    {
        var containment = LinuxRunnerCgroup.OpenDelegation();
        var dotnet = Environment.ProcessPath ?? throw new InvalidOperationException("缺少 dotnet 宿主路径。");
        var runner = Path.Combine(release, "Runner", "CRS.Worker.PluginRunner.dll");
        return new IsolatedPluginSession(plugins, trust, package, () =>
        {
            var launch = containment.Prepare(dotnet, runner, browserProcessTree: false);
            if (extraLibraryPath is not null) launch.StartInfo.Environment["LD_LIBRARY_PATH"] = extraLibraryPath;
            return launch;
        }, context, ReportLifecycle);
    }

    [SupportedOSPlatform("linux")]
    private static async Task LinuxRejectsUnindexedNativeAsync(string workspace, string release, string sourcePlugins,
        TrustedPackage source, byte[] key, CancellationToken token)
    {
        var sourceDir = CRS.IO.PhysicalPathGuard.Child(sourcePlugins, source.Directory);
        var native = $"runtimes/{RuntimeInformation.RuntimeIdentifier}/native/libe_sqlcipher.so";
        Require(source.Files.ContainsKey(native), "Linux 正例包索引缺少目标 SQLCipher。");
        var libraryPath = Path.GetDirectoryName(CRS.IO.PhysicalPathGuard.Child(sourceDir, native))!;
        var plugins = Path.Combine(workspace, "without-native");
        var target = CRS.IO.PhysicalPathGuard.Child(plugins, source.Directory);
        var files = source.Files.Where(file => file.Key != native)
            .ToDictionary(file => file.Key, file => file.Value, StringComparer.Ordinal);
        var package = source with { Files = files };
        foreach (var relative in package.Files.Keys)
        {
            var path = CRS.IO.PhysicalPathGuard.Child(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(CRS.IO.PhysicalPathGuard.Child(sourceDir, relative), path);
        }
        var trust = Path.Combine(plugins, "trusted-background-plugins.json");
        await File.WriteAllTextAsync(trust, JsonSerializer.Serialize(new[] { package }), token);
        var context = new WorkerPluginContext(package.Id, Path.Combine(workspace, "native-rejected-data"), key);
        await using var session = CreateLinux(release, plugins, trust, package, context, libraryPath);
        try { await session.StartAsync(token); }
        catch (RunnerCallException error) when (error.Code == nameof(InvalidDataException))
        {
            Require(!File.Exists(Path.Combine(context.DataDirectory, "opinions.db")), "缺少受信原生库时产生了业务库。");
            Console.WriteLine("缺少已登记原生库时拒绝启动，即使系统搜索路径可找到同一 SQLCipher。");
            return;
        }
        throw new InvalidOperationException("Runner 使用了清单外的原生库。");
    }

    private static async Task<EtfConfiguration[]> ConfigurationAsync(IsolatedPluginSession session, CancellationToken token)
    {
        var payload = await session.QueryAsync(JsonSerializer.Serialize(new EtfRequest("configuration")), token);
        var page = JsonSerializer.Deserialize<EtfQueryPage>(payload) ?? throw new InvalidDataException("验证池响应为空。");
        return JsonSerializer.Deserialize<EtfConfiguration[]>(page.Items) ?? throw new InvalidDataException("验证池数据为空。");
    }

    private static async Task<WatchReply> ReadWatchAsync(IsolatedPluginSession session, WatchRequest request, CancellationToken token) =>
        WatchProtocol.Decode<WatchReply>(await session.AccessPrivateDataAsync(WatchProtocol.Encode(request), token));

    private static bool HasPlainSqliteHeader(string path)
    {
        using var input = File.OpenRead(path);
        Span<byte> header = stackalloc byte[16];
        input.ReadExactly(header);
        return header.SequenceEqual("SQLite format 3\0"u8);
    }

    private static void Require(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private static void ReportLifecycle(string plugin, string phase, string code)
    {
        if (phase is "Start" or "RunnerStart") Console.WriteLine($"{plugin} {phase} {code}");
    }
}
