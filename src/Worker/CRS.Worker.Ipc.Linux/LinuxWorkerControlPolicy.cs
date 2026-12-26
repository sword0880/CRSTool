using System.Globalization;

namespace CRS.Worker.Ipc;

internal static class LinuxWorkerControlPolicy
{
    internal const int MaximumRequestBytes = 32768;
    internal const string GetFailureNotices = "GetFailureNotices";
    internal const string TestEmailSettings = "TestEmailSettings";
    internal const string TestWebhookSettings = "TestWebhookSettings";

    internal static bool IsMutation(string command) => LinuxXueqiuLoginCommands.IsWrite(command) || command is
        "RunNow" or "CancelRun" or "Pause" or "Resume" or "ChangeSchedule" or TestEmailSettings or TestWebhookSettings or "SaveFutuSettings" or "TestFutuSettings" or "FetchFutuSnapshot" or "SaveFinancialDataSettings" or "TestFinancialDataSettings" or WorkerProtocol.AddPluginPlan;

    internal static string? Validate(BackgroundRequest request) => Validate(request, out _);

    internal static string? Validate(BackgroundRequest request, out BackgroundRequest dispatch)
    {
        dispatch = request;
        if (request.ProtocolVersion != WorkerProtocol.Version) return "ProtocolMismatch";
        if (request.RequestId == Guid.Empty || string.IsNullOrEmpty(request.Command)) return "InvalidRequest";
        if (request.Cursor?.Length > 200 || request.Payload?.Length > 4096 || request.ResultFilter?.Length > 32)
            return "InvalidRequest";

        var basic = new BackgroundRequest(WorkerProtocol.Version, request.RequestId, request.Command);
        if (LinuxWorkerBusinessReads.Handles(request.Command))
            return LinuxWorkerBusinessReads.TryMap(request, basic, out dispatch) ? null : "InvalidRequest";
        if (LinuxXueqiuLoginCommands.Handles(request.Command))
            return LinuxXueqiuLoginCommands.TryMap(request, basic, out dispatch) ? null : "InvalidRequest";
        if (request.Command is "GetFutuSettings" or "TestFutuSettings" or "GetFinancialDataSettings" or "TestFinancialDataSettings") return request==basic?null:"InvalidRequest";
        if (request.Command is "SaveFutuSettings" or "FetchFutuSnapshot" or "SaveFinancialDataSettings" or "FetchFinancialData") return request.Payload is not null && request==basic with {Payload=request.Payload}?null:"InvalidRequest";
        if (request.Command is "GetEmailSettings" or TestEmailSettings) return request == basic ? null : "InvalidRequest";
        if (request.Command is "GetWebhookSettings" or TestWebhookSettings)
            return request.Payload is ("dingtalk" or "wechat") && request == basic with { Payload = request.Payload } ? null : "InvalidRequest";
        if (IsMutation(request.Command)) return ValidateChange(request, basic) ? null : "InvalidRequest";
        return request.Command switch
        {
            "GetCommand" => request.RelatedRequestId is { } related && related != Guid.Empty &&
                request == basic with { RelatedRequestId = related } ? null : "InvalidRequest",
            "GetExecution" => Guid.TryParseExact(request.ExecutionId, "N", out _) &&
                request == basic with { ExecutionId = request.ExecutionId } ? null : "InvalidRequest",
            GetFailureNotices => request.PageSize is >= 1 and <= 10 && IsFailureNoticeCursor(request.Cursor) &&
                request == basic with { Cursor = request.Cursor, PageSize = request.PageSize } ? null : "InvalidRequest",
            "GetJobs" or "GetDiagnosticJobs" or "GetHistoryJobs" or "GetTaskActivity" or WorkerProtocol.GetPluginPlanOptions =>
                request.PageSize is >= 1 and <= 10 && request == basic with { Cursor = request.Cursor, PageSize = request.PageSize }
                    ? null : "InvalidRequest",
            "GetHistory" or "GetFilteredHistory" or "GetHistoryByDate" => ValidateHistory(request, basic) ? null : "InvalidRequest",
            _ => "Forbidden"
        };
    }

    private static bool IsFailureNoticeCursor(string? cursor) => cursor is null ||
        cursor.Length <= 19 && long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var row) && row > 0;

    private static bool ValidateChange(BackgroundRequest request, BackgroundRequest basic)
    {
        if (!IsId(request.PluginId) || !IsId(request.JobId)) return false;
        var job = basic with { PluginId = request.PluginId, JobId = request.JobId };
        return request.Command switch
        {
            "RunNow" => (!request.QueueIfRunning || request.Payload is null) &&
                request == job with { Payload = request.Payload, QueueIfRunning = request.QueueIfRunning },
            "CancelRun" => request == job,
            "Pause" or "Resume" => request.ExpectedRevision is > 0 && request == job with { ExpectedRevision = request.ExpectedRevision },
            "ChangeSchedule" => request.ExpectedRevision is > 0 && request.Cron is { Length: > 0 and <= 120 } &&
                request == job with { Cron = request.Cron, ExpectedRevision = request.ExpectedRevision },
            WorkerProtocol.AddPluginPlan => request.Cron is { Length: > 0 and <= 120 } && request.Payload is ("Enabled" or "Paused") &&
                request == job with { Cron = request.Cron, Payload = request.Payload },
            _ => false
        };
    }

    private static bool ValidateHistory(BackgroundRequest request, BackgroundRequest basic)
    {
        var byDate = request.Command == "GetHistoryByDate";
        if (request.PageSize < 1 || request.PageSize > (byDate ? 50 : 10) || byDate && request.Payload?.Length != 10) return false;
        return (request.PluginId is null || IsId(request.PluginId)) && (request.JobId is null || IsId(request.JobId)) &&
            request == basic with { PluginId = request.PluginId, JobId = request.JobId, Cursor = request.Cursor,
                PageSize = request.PageSize, ResultFilter = request.ResultFilter, Payload = byDate ? request.Payload : null };
    }

    private static bool IsId(string? id) => id is { Length: > 0 and <= 80 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
}
