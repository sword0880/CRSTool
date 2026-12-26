using System.Security.Cryptography;
using System.Text;
using CRS.AI.Contracts;

namespace CRS.AI.Query;

/// <summary>单进程准入与两阶段审计。审计成功后才访问 Worker 或返回结果。</summary>
internal sealed class AiReadPolicyGateway : IAiReadGateway
{
    private readonly IAiReadGateway _inner;
    private readonly BoundedAiAuditWriter _audit;
    private readonly AiReadBudget _budget;
    private readonly SemaphoreSlim _slots;

    public AiReadPolicyGateway(IAiReadGateway inner, IAiReadAuditSink audit, AiReadPolicyLimits limits)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.MaxCallsPerMinute is < 1 or > 10000 ||
            limits.MaxConcurrent is < 1 or > 256 ||
            limits.MaxSubjects is < 1 or > 100000 ||
            limits.MaxTotalCallsPerMinute is < 1 or > 100000)
            throw new ArgumentOutOfRangeException(nameof(limits));
        _inner = inner;
        _audit = new(audit);
        _budget = new(limits, TimeProvider.System);
        _slots = new SemaphoreSlim(limits.MaxConcurrent, limits.MaxConcurrent);
    }

    public IReadOnlyList<AiTool> Tools => _inner.Tools;

    public async Task<AiResult> ExecuteAsync(AiCaller caller, AiCall call, CancellationToken token)
    {
        var safeTool = call is not null && AiCatalog.Tools.Any(t =>
            string.Equals(t.Name, call.Tool, StringComparison.Ordinal))
            ? call.Tool : "unlisted";
        // 先限制准入，再写持久审计，避免拒绝流量耗尽文件容量或占用全部写入机会。
        if (caller is null || !caller.PublicResearchAuthorized ||
            string.IsNullOrWhiteSpace(caller.Subject) || caller.Subject.Length > 256)
            return AiResult.Reject(safeTool, "Unauthorized");
        if (token.IsCancellationRequested)
            return AiResult.Reject(safeTool, "Cancelled");
        if (!_slots.Wait(0))
            return AiResult.Reject(safeTool, "ConcurrencyExceeded");

        try
        {
            var subjectHash = Fingerprint(caller.Subject);
            if (!_budget.TryReserve(subjectHash)) return AiResult.Reject(safeTool, "BudgetExceeded");
            var start = new AiReadAuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow,
                subjectHash, safeTool, "Attempt", "Received", ArgumentsFingerprint(call));
            if (!await _audit.WriteAsync(start)) return AiResult.Reject(safeTool, "AuditUnavailable");

            AiResult result;
            try
            {
                token.ThrowIfCancellationRequested();
                result = call is null || safeTool == "unlisted"
                    ? AiResult.Reject(safeTool, "UnknownTool")
                    : await _inner.ExecuteAsync(caller, call, token);
            }
            catch (OperationCanceledException)
            {
                result = AiResult.Reject(safeTool, token.IsCancellationRequested ? "Cancelled" : "UpstreamTimeout");
            }
            catch (Exception)
            {
                // 上游异常只映射为固定代码，不回显原始错误信息。
                result = AiResult.Reject(safeTool, "UpstreamFailure");
            }
            if (token.IsCancellationRequested) result = AiResult.Reject(safeTool, "Cancelled");
            var finished = await FinishAsync(start, result);
            // 取消也可能发生在结果审计期间，审计失败仍保留明确的失败原因。
            return token.IsCancellationRequested && finished.Code != "AuditUnavailable"
                ? AiResult.Reject(safeTool, "Cancelled") : finished;
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<AiResult> FinishAsync(AiReadAuditEvent start, AiResult result)
    {
        var entry = start with
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Phase = "Outcome",
            Decision = result.Status == "Rejected" ? result.Code ?? "Rejected" : result.Status
        };
        return await _audit.WriteAsync(entry) ? result : AiResult.Reject(start.Tool, "AuditUnavailable");
    }

    private static string ArgumentsFingerprint(AiCall? call)
    {
        if (call is null) return "invalid";
        try
        {
            var raw = call.Arguments.GetRawText();
            return raw.Length <= 4096 ? Fingerprint(raw) : "oversize";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return "invalid";
        }
    }

    private static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
