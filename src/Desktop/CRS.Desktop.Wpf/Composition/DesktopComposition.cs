using CRS.Application.Abstractions;
using CRS.AI.Models;
using System.IO;
using CRS.Infrastructure;
using CRS.Worker.Ipc;
using Microsoft.Extensions.Logging;
namespace CRS.DesktopClient.Composition;
/// <summary>桌面启动组合根，基础设施类型只在此处装配。</summary>
internal static class DesktopComposition
{
    private static readonly DesktopLogging Logging = new();
    internal static ILogger Log { get; } = Logging.Factory.CreateLogger("Desktop");
    internal static int LogRevision => Volatile.Read(ref logRevision);
    private static int logRevision;
    private static readonly VaultStorageProviders StorageProviders = new(loggerFactory: Logging.Factory);

    internal static void ConfigureLogging(IDesktopSettingsService settings) => Logging.Configure(settings.Load());

    public static IVaultService CreateVault()=>new VaultManager(new WindowsHelloVerifier(),VaultStorageProviders.ConfiguredProvider(),StorageProviders);
    public static IDesktopSettingsService CreateSettings(string? directory = null) => new DesktopSettingsStore(directory, settings =>
    {
        Logging.Configure(settings);
        Interlocked.Increment(ref logRevision);
        Log.LogInformation("桌面日志设置已应用。级别={Level:l} 版本={Version:l} 进程={Pid}",
            settings.LogLevel, Services.DesktopUpdateService.CurrentVersion.ToString(3), Environment.ProcessId);
    });

    public static DesktopRuntime Create(bool smoke,IVaultService? vault=null,IDesktopSettingsService? userSettings=null)
    {
        var directory = smoke ? Path.Combine(Path.GetTempPath(),"CRS.DesktopClient-smoke",Guid.NewGuid().ToString("N")) : null;
        var settingsStore = userSettings??CreateSettings(directory);
        var settings = settingsStore.Load();
        // 冒烟也使用独立加密库；生产启动必须先完成主密码解锁，不能自动创建空数据库。
        if(smoke) {var synthetic=DesktopSmokeVault.CreateAsync(directory!,StorageProviders).GetAwaiter().GetResult(); vault=synthetic; settings=settings with {DatabaseDirectory=((LocalStore)synthetic.Repository).DirectoryPath}; settingsStore.SaveAsync(settings).GetAwaiter().GetResult();}
        if(vault is null || !vault.IsUnlocked) throw new InvalidOperationException("保险库未解锁。");
        var manager=(VaultManager)vault;
        var repository = manager.Repository;
        var workspace = (repository as LocalStore)?.OpenWorkspace(settings.Workspace);
        Logging.Configure(settings);
        var officialRates = smoke ? null : new OfficialAnnualExchangeRates(CRS.DesktopClient.Services.WorkerExchangeRatesGateway.ReadAsync, CRS.DesktopClient.Services.WorkerExchangeRatesGateway.RefreshAsync, CRS.DesktopClient.Services.WorkerExchangeRatesGateway.ReadLegacySnapshotAsync, CRS.DesktopClient.Services.WorkerExchangeRatesGateway.ReadLegacyAsync, CRS.DesktopClient.Services.WorkerExchangeRatesGateway.ImportLegacyAsync);
        var operations = new DesktopOperations(repository,Path.Combine(AppContext.BaseDirectory,"config"),manager,officialRates,Logging.Factory);
        // 冒烟使用临时配置目录，不读取真实 Windows 用户的模型密钥。
        var aiModels = smoke ? new AiModelService(directory) :
            new AiModelService(directory, (node, token) => WorkerVpnClient.OpenAsync(new(), node, token));
        return new(new DesktopWorkflow(operations,smoke?null:new CRS.DesktopClient.Services.WorkerNotificationSettingsGateway()),operations,settings.DatabaseDirectory,settingsStore,vault,manager.CreatePerformanceUseCases(!smoke,officialRates,smoke?null:new CRS.DesktopClient.Services.WorkerFinancialDataGateway()),aiModels,
            workspace?.ChatHistory, workspace is null ? null : workspace.Plugin);
    }
    public static void LogFailure(string phase, Exception error) =>
        Log.LogError("桌面操作失败 阶段={Phase:l} 类别={Category:l} 进程={Pid}",
            phase, Services.DesktopDiagnostics.Category(error.GetType().Name), Environment.ProcessId);
    internal static void LogRuntimeFailure(string phase, Exception error, string? plugin = null)
    {
        try
        {
            // 异常消息、文件路径、堆栈和页面内容均不得写入。只记录已验证的插件标识和固定类别。
            var category = error is ArgumentException ? nameof(ArgumentException) :
                Services.DesktopDiagnostics.Category(error.GetType().Name);
            Log.LogCritical(
                "桌面异常 阶段={Phase:l} 类别={Category:l} 插件={Plugin:l} 版本={Version:l} 进程={Pid}",
                phase, category, plugin ?? "-", typeof(DesktopComposition).Assembly.GetName().Version?.ToString(3), Environment.ProcessId);
        }
        catch (Exception) { /* 异常记录失败不能覆盖原始错误。 */ }
    }
    public static void Shutdown() => Logging.Dispose();
}
internal sealed record DesktopRuntime(IDesktopUseCases UseCases, IDesktopOperations Operations, string DirectoryPath,
    IDesktopSettingsService Settings,IVaultService Vault,CRS.Application.Performance.IPerformanceUseCases Performance,
    IAiModelService AiModels, IAiChatHistory? AiHistory, Func<string, IWorkspacePreferences>? PluginPreferences);
