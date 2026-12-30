using CRS.Common.Net;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.EquityResearch.Jobs.Sources;

/// <summary>Worker 拒绝或限流时中止本轮任务，交给调度器按结果状态处理。</summary>
internal sealed class GatewayStopException(string status) : Exception(status)
{
    public string Status { get; } = status;
}

/// <summary>
/// 包装 Worker 数据网关，统一处理状态值。规则见架构文档 §3.1：
/// 可继续的状态（NotReady、InvalidResponse、Expired）返回 null，由调用方跳过；
/// 需要停止的状态抛出 <see cref="GatewayStopException"/>。
/// </summary>
internal sealed class ResearchGateway(IBackgroundFinancialDatasetContext context)
{
    public int Requests { get; private set; }

    public async Task<byte[]?> FetchAsync(FinancialDatasetRequest request, CancellationToken token)
    {
        Requests++;
        var reply = await context.FetchDatasetAsync(request, token);
        return reply.Status switch
        {
            "Ok" => reply.Response ?? throw new GatewayStopException("InvalidResponse"),
            "NotReady" or "InvalidResponse" => null,
            // 回复超过 80KB 由调用方减半重试，这里用专门的异常区分。
            "PayloadTooLarge" => throw new PayloadTooLargeException(),
            var status => throw new GatewayStopException(status)
        };
    }

    public async Task<FinancialDumpReply?> StageAsync(string dump, CancellationToken token)
    {
        Requests++;
        var reply = await context.StageDumpAsync(new(FinancialDumpRequest.CurrentVersion, dump), token);
        return reply.Status switch
        {
            "Ok" => reply,
            "NotReady" or "InvalidResponse" or "Expired" => null,
            var status => throw new GatewayStopException(status)
        };
    }
}

internal sealed class PayloadTooLargeException() : Exception("PayloadTooLarge");
