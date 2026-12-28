using CRS.DesktopClient.Composition;
using CRS.PluginHost;
using CRS.Worker.Ipc;
using Microsoft.Extensions.Logging;

namespace CRS.DesktopClient.Services;

/// <summary>只记录固定事件和经过筛选的元数据。不要传入界面文本、异常正文或服务响应正文。</summary>
internal static class DesktopDiagnostics
{
    // 只将已知调用点映射到固定操作名，不输出委托、调用路径或任何参数。
    internal static string Operation(string caller) => caller switch
    {
        "CalculateAsync" => "导入核算",
        "DownloadAsync" => "下载报表",
        "ExportAsync" => "导出表格",
        "ExportDocumentAsync" => "导出文档",
        "ExportEncryptedAsync" => "导出加密底稿",
        "RestoreEncryptedAsync" => "恢复加密底稿",
        "ExportCarryAsync" => "导出结转",
        "TestDatabaseAsync" => "测试数据库",
        "SaveVerificationAsync" => "保存验证方式",
        "SaveDocumentPasswordAsync" => "保存文档加密设置",
        "SaveAsync" => "保存",
        "RefreshAsync" => "刷新历史",
        "OpenAsync" or "OpenResultAsync" => "打开历史结果",
        "CompareGroupAsync" => "对比历史",
        "RecalculateCurrentAsync" => "历史重算",
        "VerifyOriginalsAsync" => "核验原件",
        "ReplayAsync" => "历史回放",
        "ReviewForeignCreditAsync" => "复核境外抵免",
        "AggregateAnnualAsync" => "年度汇总",
        "SetArchivedAsync" or "ToggleArchiveViewAsync" => "历史归档",
        "PreviousPageAsync" or "NextPageAsync" => "历史翻页",
        "ReadAsync" => "读取汇率",
        "Run" => "绩效分析",
        _ => "工作区操作"
    };

    internal static string Category(string type) => type switch
    {
        "InvalidDataException" or "ArgumentException" or "FileNotFoundException" or "BadImageFormatException"
            or "FileLoadException" or "TypeLoadException" or "XamlParseException" or "SocketException" => type,
        _ => SensitiveDiagnostics.FailureCategory(type)
    };

    internal static void Lifecycle(string phase) =>
        DesktopComposition.Log.LogInformation("桌面 阶段={Phase:l} 版本={Version:l} 进程={Pid}",
            phase, DesktopUpdateService.CurrentVersion.ToString(3), Environment.ProcessId);

    internal static void Page(string key) =>
        DesktopComposition.Log.LogDebug("打开页面 页面={Page:l} 进程={Pid}", key, Environment.ProcessId);

    // 清单预检失败时 Id 可能实际是包目录，不能直接输出。
    internal static string PluginId(string id) =>
        id == "crs.demo" || DesktopPluginChannelRegistry.All.Any(c => c.Id == id) ? id : "未识别";

    internal static void Plugins(IReadOnlyList<PluginStatus> statuses, long elapsedMs)
    {
        foreach (var status in statuses)
        {
            var level = status.State == PluginState.Failed ? LogLevel.Error :
                status.RecoveryMessage is not null ? LogLevel.Warning : LogLevel.Debug;
            DesktopComposition.Log.Log(level,
                "桌面插件 插件={Plugin:l} 版本={Version:l} 状态={State} 恢复提示={Recovery} 类别={Category:l}",
                PluginId(status.Id), Version.TryParse(status.Version, out var version) ? version.ToString() : "-",
                status.State, status.RecoveryMessage is not null, status.Error is null ? "-" : Category(status.Error));
        }
        DesktopComposition.Log.LogInformation(
            "插件加载完成 启动={Started} 禁用={Disabled} 失败={Failed} 耗时毫秒={ElapsedMs}",
            statuses.Count(s => s.State == PluginState.Started), statuses.Count(s => s.State == PluginState.Disabled),
            statuses.Count(s => s.State == PluginState.Failed), elapsedMs);
    }
}

/// <summary>每个工作区独立跟踪。忽略采样时间、请求编号和任务数量等正常波动。</summary>
internal sealed class WorkerConnectionLog
{
    private sealed record Snapshot(int Revision, string State, string Version, int? Pid, bool VersionWarning,
        int? FailedPlugins, int? Cooling);
    private Snapshot? last;
    private string? activity;

    internal void Health(BackgroundResponse response)
    {
        var health = response.Code == "Ok" ? response.Health : null;
        var state = response.Code switch
        {
            "ProtocolMismatch" or "ServiceUnavailable" or "AccessDenied" or "Timeout" => response.Code,
            "Ok" when health?.State is "Running" or "Degraded" or "Maintenance" or "StorageFault"
                or "PluginUnresponsive" or "UnresponsivePlugin" => health.State,
            _ => "Unknown"
        };
        Write(new(DesktopComposition.LogRevision, state,
            Version.TryParse(health?.WorkerVersion, out var version) ? version.ToString() : "-", health?.ProcessId,
            WorkerVersionNotice.GetWarning(response) is not null, response.Plugins?.Count(p => p.State == "Failed"),
            health?.Sources?.Count(s => s.State == "Cooldown")));
    }

    internal void Disconnected(Exception error) =>
        Write(new(DesktopComposition.LogRevision, DesktopDiagnostics.Category(error.GetType().Name), "-", null, false, null, null));

    private void Write(Snapshot current)
    {
        if (current == last) return;
        if (last?.Revision != current.Revision || last.Pid != current.Pid) activity = null;
        var normal = current is { State: "Running", VersionWarning: false, FailedPlugins: 0, Cooling: 0 };
        DesktopComposition.Log.Log(normal ? LogLevel.Information : LogLevel.Warning,
            "Worker 健康 状态={State:l} 上次={Previous:l} 版本={Version:l} 进程={Pid} 版本告警={Warning} 插件失败={Failed} 来源冷却={Cooling}",
            current.State, last?.State ?? "-", current.Version, current.Pid, current.VersionWarning,
            current.FailedPlugins, current.Cooling);
        last = current;
    }

    internal void Activity(bool available, Exception? error = null)
    {
        var state = available ? "正常" : error is null ? "无快照" : DesktopDiagnostics.Category(error.GetType().Name);
        if (state == activity) return;
        DesktopComposition.Log.Log(!available ? LogLevel.Warning : activity is null ? LogLevel.Debug : LogLevel.Information,
            "Worker 任务快照 状态={State:l}", state);
        activity = state;
    }
}
