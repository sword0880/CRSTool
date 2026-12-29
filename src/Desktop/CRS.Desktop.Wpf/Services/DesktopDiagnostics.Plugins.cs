using CRS.DesktopClient.Composition;
using CRS.PluginHost;
using CRS.Worker.Ipc;
using Microsoft.Extensions.Logging;

namespace CRS.DesktopClient.Services;

internal static partial class DesktopDiagnostics
{
    // 不能将插件提供的名称、错误正文、请求参数或任意“看起来像代码”的值写入用户日志。
    private static readonly HashSet<string> Operations = new("""
        标的跟踪 最近消息 组合追踪 调仓时间线 持仓 净值 同步记录 雪球设置 切换市场 选择标的
        筛选标的 刷新组合 选择组合 筛选组合 加载标的 加载组合 刷新标的
        author-directory author-save authors browser-cookie catalog collection-frequency-save collection-frequency
        collection-monitor leads login-status login-clear login-save mention-authors mentions opinion-save opinions
        overview post-body-info post-body-read stock-visibility-save stock-visibility portfolio
        portfolio-list portfolio-detail portfolio-other-states portfolio-verify-detail portfolio-preview portfolio-group
        portfolio-follow portfolio-refresh portfolio-read portfolio-pin portfolio-backfill portfolio-pause portfolio-resume portfolio-delete
        RunNow GetCommand GetExecution GetFilteredHistory GetDiagnosticJobs GetPluginPlanOptions AddPluginPlan
        etf-monitor direct-equity southbound-annual industry-pe sector-index
        activity-knowledge activity-review activity-revisions alert-changes alert-channels alert-configuration
        alert-deliveries alert-documents alert-evaluate alert-event alert-event-version alert-events alert-holdings
        alert-inputs alert-metadata alert-metadata-review alert-outbox alert-overview alert-retry alert-settings
        collection-attempts configuration coverage dashboard equity-auto-status equity-direction equity-direction-review
        equity-disclosures equity-events equity-history-documents equity-history-receipt equity-holdings equity-reports
        equity-review-bound equity-sync equity-watch equity-watchlist etf-holder-candidates etf-holding-history
        etf-report-index evidence export export-breadth history hithink-holder-check index-series-report
        index-series-revisions index-series-sync index-valuation-sync industry-pe-report industry-pe-revisions
        joint-exit-study market-activity market-breadth-history market-breadth-receipt market-breadth-review
        market-breadth-submit market-cycle-study market-sync nav-points nav-revisions nav-study points
        query-capabilities release-query research-release research-status review southbound-net-annual
        southbound-net-sync status sync watchlist
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    private static string SafeCode(string value) => value switch
    {
        "Ok" or "取消" or "未完成" or "Accepted" or "AlreadyRunning" or "AlreadyQueued" or "NotFound"
            or "JobUnavailable" or "PluginBusy" or "Busy" or "RateLimited" or "UnknownQuery" or "UnknownCommand"
            or "InvalidRequest" or "Forbidden" or "ProtocolMismatch" or "ServiceUnavailable" or "RequestTimedOut"
            or "CommandOutcomeUnknown" or "ResponseTimedOut" or "ResponseInterrupted" or "AccessDenied"
            or "ServiceIdentityUnavailable" or "ConnectionFailed" or "ResultLimit" or "业务拒绝" or "缺少响应"
            or "PluginUnavailable" or "PluginFailed" or "NotSupportedException" or "EtfContractException"
            or "UnsupportedDashboardException" or "UnsupportedQueryCapabilitiesException" => value,
        _ => Category(value)
    };

    internal static string Failure(Exception error) => error is BackgroundServiceException service
        ? SafeCode(service.Code) : Category(error.GetType().Name);

    internal static void PageSample(string plugin, bool validating,
        (string Kind, string Operation, string Result, long Milliseconds, int? Rows, int Retries, Guid Request) sample)
    {
        if (sample.Kind is not ("导航" or "接口" or "加载" or "操作" or "解包" or "数据块")) return;
        var operation = Operations.Contains(sample.Operation) ? sample.Operation : "未识别";
        var result = SafeCode(sample.Result);
        var success = result is "Ok" or "Accepted" or "AlreadyRunning" or "AlreadyQueued" or "取消";
        var level = !success ? LogLevel.Warning :
            sample.Retries > 0 || sample.Milliseconds >= 2000 ? LogLevel.Information : LogLevel.Debug;
        DesktopComposition.Log.Log(level,
            "插件{Kind:l} 插件={Plugin:l} 场景={Source:l} 操作={Operation:l} 结果={Result:l} 耗时毫秒={Elapsed} 条数={Rows:l} 重试={Retries} 请求={Request:l}",
            sample.Kind, PluginId(plugin), validating ? "预检" : "运行", operation, result, sample.Milliseconds,
            sample.Rows?.ToString() ?? "-", sample.Retries, sample.Request == Guid.Empty ? "-" : sample.Request.ToString("N"));
    }

    internal static void LoadPhase(string id, string phase, long milliseconds, Exception? error) =>
        DesktopComposition.Log.Log(error != null ? LogLevel.Warning : milliseconds >= 1000 ? LogLevel.Information : LogLevel.Debug,
            "插件加载 插件={Plugin:l} 阶段={Phase:l} 耗时毫秒={Elapsed} 结果={Result:l}",
            id.Length == 0 ? "宿主" : PluginId(id), phase, milliseconds, error is null ? "Ok" : Failure(error));

    internal static void HotSwap(string id, PluginHotSwapResult result)
    {
        if (result.State is PluginHotSwapState.Deferred or PluginHotSwapState.NoPending) return;
        DesktopComposition.Log.Log(result.State == PluginHotSwapState.Activated ? LogLevel.Information : LogLevel.Warning,
            "插件热切换 插件={Plugin:l} 结果={State} 类别={Category:l}", PluginId(id), result.State,
            result.Failure is null ? "-" : Failure(result.Failure));
    }
}
