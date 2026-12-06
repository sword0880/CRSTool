using System.Security.Cryptography;
using System.Text.Json;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;
using Microsoft.Data.Sqlite;
using Quartz;

if (args is ["--windows-handoff-fixture", var handoff, var target, var fingerprint, var destination])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    await WindowsHandoffFixtureChecks.RunAsync(handoff, target, fingerprint, destination, deadline.Token);
    return;
}

if (args.Length != 0 && args is not ["--business-package", _])
    throw new ArgumentException("预期 --business-package <试运行包路径>。");
// 完整发行用例包含多次 Runner 启停和 SQLCipher 历史库对账，独立于日常诊断快检的时限。
using var timeout = new CancellationTokenSource(args.Length == 0 ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(4));
var workspace = Directory.CreateTempSubdirectory("crs-worker-linux-");
try
{
    var packagePath = args is ["--business-package", var package] ? Path.GetFullPath(package) : null;
    await RunChecksAsync(workspace.FullName, packagePath, timeout.Token);
    if (OperatingSystem.IsLinux())
    {
        await LinuxHealthIpcChecks.RunAsync(workspace.FullName, timeout.Token);
        await LinuxEvidenceLeaseChecks.RunAsync(workspace.FullName, timeout.Token);
    }
    if (packagePath is not null)
        await BusinessPluginOfflineChecks.RunAsync(workspace.FullName, packagePath, timeout.Token);
}
finally
{
    if (OperatingSystem.IsWindows())
    {
        // Windows 在可收集的加载上下文回收前锁定已载入的测试插件 DLL。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
    workspace.Delete(recursive: true);
}
Console.WriteLine($"Worker 平台验证通过 ({System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier})：受信插件、Quartz、SQLCipher、错误密钥拒绝及持久命令回读。");
if (!OperatingSystem.IsLinux()) Console.WriteLine("Linux 宿主、Unix socket 和 Runner 隔离用例需要 Linux，当前平台已跳过。");

static async Task RunChecksAsync(string workspace, string? packagePath, CancellationToken token)
{
    LinuxWorkerControlChecks.CheckPolicy();
    await LinuxFailureNoticeChecks.RunAsync(workspace, token);
    await LinuxSmtpChecks.RunAsync(workspace, token);
    await LinuxWebhookChecks.RunAsync(workspace, token);
    LinuxCredentialAclChecks.Run();
    const string pluginId = "crs.heartbeat";
    const string version = "2.0.0";
    const string assemblyName = "CRS.Plugins.Heartbeat.dll";
    const string manifestName = "plugin.json";
    const string caller = "worker-linux-test";

    var plugins = Path.Combine(workspace, "Plugins");
    var package = Directory.CreateDirectory(Path.Combine(plugins, pluginId, version));
    File.Copy(Path.Combine(AppContext.BaseDirectory, assemblyName), Path.Combine(package.FullName, assemblyName));
    await File.WriteAllTextAsync(Path.Combine(package.FullName, manifestName), JsonSerializer.Serialize(
        new BackgroundManifest(pluginId, version, "2.0", new(assemblyName, "CRS.Plugins.Heartbeat.HeartbeatEntry"))), token);
    var hashes = package.GetFiles().ToDictionary(
        file => file.Name, file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file.FullName))), StringComparer.Ordinal);
    var trust = Path.Combine(workspace, "trusted-background-plugins.json");
    var trusted = new TrustedPackage(pluginId, version, $"{pluginId}/{version}", hashes);
    await File.WriteAllTextAsync(trust, JsonSerializer.Serialize(new[] { trusted }), token);

    var database = Path.Combine(workspace, "scheduler-config.db");
    using var key = new TestKey();
    var requestId = Guid.NewGuid();
    ExecutionRecord execution;
    await using (var catalog = new BackgroundPluginCatalog())
    {
        await catalog.LoadAsync(plugins, trust, token);
        var status = catalog.Statuses.Single();
        Require(status is { PluginId: pluginId, State: "Started" }, $"心跳插件启动失败：{status.ErrorCode}");
        var job = catalog.Jobs.Single();
        await LinuxBusinessSchedulingChecks.RunAsync(workspace, job, key.Bytes, token);
        using var repository = new EncryptedTaskRepository(database, key.Bytes);
        await using var runtime = new BackgroundRuntime(repository, catalog);
        await runtime.StartAsync(token);
        var plan = repository.Plans().Single();
        Require(plan.JobId == "heartbeat" && job.Descriptor.Diagnostic && !plan.Enabled, "心跳任务注册或诊断计划默认状态错误。");

        var zone = TimeZoneInfo.FindSystemTimeZoneById(plan.TimeZoneId);
        var anchor = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        Require(zone.GetUtcOffset(anchor) == TimeSpan.FromHours(8), "现有计划的时区标识没有解析为北京时间。");
        Require(new CronExpression(plan.Cron, zone).GetNextValidTimeAfter(anchor) == anchor.AddMinutes(1), "Quartz 计算的下一次心跳时间错误。");

        var request = new BackgroundRequest(WorkerProtocol.Version, requestId, "RunNow", plan.PluginId, plan.JobId);
        var response = await runtime.HandleAsync(request, new(caller, CanManage: true), token);
        Require(response.Code == "Accepted", "心跳请求没有进入持久队列。");
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (true)
        {
            if (repository.FindCommand(requestId, caller) is { State: "Completed", ExecutionId: { } executionId })
            {
                execution = repository.FindExecution(executionId) ?? throw new InvalidDataException("心跳执行记录未落盘。");
                Require(execution is { Result: "Succeeded", EndedUtc: not null, Checkpoint: not null }, "心跳未成功结束。");
                break;
            }
            await poll.WaitForNextTickAsync(token);
        }
    }

    using (var header = File.OpenRead(database))
    {
        var signature = new byte[16];
        header.ReadExactly(signature);
        Require(!signature.AsSpan().SequenceEqual("SQLite format 3\0"u8), "任务库具有明文 SQLite 文件头。");
    }
    using var wrongKey = new TestKey(key.Bytes.ToArray());
    wrongKey.Bytes[0] ^= 1;
    try
    {
        using var wrongRepository = new EncryptedTaskRepository(database, wrongKey.Bytes);
        throw new InvalidDataException("错误密钥打开了任务库。");
    }
    catch (SqliteException error) when (error.SqliteErrorCode == 26)
    {
        // SQLCipher 无法用错误密钥解码已有库，目标库应仍可以原钥读取。
    }
    using (var reopened = new EncryptedTaskRepository(database, key.Bytes))
    {
        var saved = reopened.FindExecution(execution.ExecutionId);
        Require(saved is not null && (saved with { Progress = null }) == (execution with { Progress = null }), "重开后心跳历史不一致。");
        Require(reopened.FindCommand(requestId, caller) is { State: "Completed", Code: "Succeeded" }, "重开后心跳命令终态不一致。");
        Require(reopened.PendingRuns().Count == 0, "已完成的心跳在重开后再次进入待执行队列。");
    }

    if (OperatingSystem.IsLinux())
    {
        await LinuxWorkerHostChecks.RunAsync(workspace, packagePath, token);
        await LinuxRunnerContainmentChecks.RunAsync(workspace, plugins, trust, trusted, token);
    }

    // 篡改受信清单中记录过的内容，原装载器应隔离整个包。
    await File.AppendAllTextAsync(Path.Combine(package.FullName, manifestName), "\n", token);
    await using var changedCatalog = new BackgroundPluginCatalog();
    await changedCatalog.LoadAsync(plugins, trust, token);
    Require(changedCatalog.Jobs.Count == 0 && changedCatalog.Statuses.Single() is { State: "Failed" }, "装载器接受了散列不匹配的心跳包。");
}

static void Require(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
}

internal sealed class TestKey(byte[]? bytes = null) : IDisposable
{
    public byte[] Bytes { get; } = bytes ?? RandomNumberGenerator.GetBytes(32);
    public void Dispose() => CryptographicOperations.ZeroMemory(Bytes);
}
