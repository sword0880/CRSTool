using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using CRS.Worker.Ipc;

/// <summary>
/// 本机实测入口：向已安装的 Worker 提交一次富途交易只读诊断，并打印脱敏报告。
/// 需要管理员终端；只提交一次，不自动重试。
/// </summary>
internal static class FutuTradingWorkerTool
{
    private const string Usage = "用法：--futu-trading-worker accounts | trades <账户序号> [HK|US|HKCC] [天数] | cash <账户序号> [天数]";

    internal static async Task<int> RunAsync(string[] args)
    {
        FutuTradeProbeRequest? request = args switch
        {
            ["accounts"] => new("accounts"),
            ["trades", var index] when Int(index) is { } i => new("trades", i),
            ["trades", var index, var market] when Int(index) is { } i => new("trades", i, market.ToUpperInvariant()),
            ["trades", var index, var market, var days] when Int(index) is { } i && Int(days) is { } d => new("trades", i, market.ToUpperInvariant(), d),
            ["cash", var index] when Int(index) is { } i => new("cash", i),
            ["cash", var index, var days] when Int(index) is { } i && Int(days) is { } d => new("cash", i, Days: d),
            _ => null
        };
        if (request is null) { Console.Error.WriteLine(Usage); return 2; }
        var client = new BackgroundPipeClient();
        var message = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "ProbeFutuTrading", Payload: JsonSerializer.Serialize(request));
        Console.WriteLine($"提交富途交易只读诊断 {request.Step}，请求 {message.RequestId}");
        BackgroundResponse reply;
        try { reply = await client.SendAsync(message); }
        catch (BackgroundServiceException error) { Console.Error.WriteLine($"Worker 不可用：{error.Message}"); return 3; }
        if (reply.Code != "Ok" || reply.Payload is null)
        {
            Console.Error.WriteLine(reply.Code == "Forbidden" ? "需要在管理员终端运行。" : $"Worker 返回 {reply.Code}（旧版 Worker 返回 UnknownCommand）。");
            return 3;
        }
        var report = JsonSerializer.Deserialize<FutuTradeProbeReport>(reply.Payload)!;
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return report.Status == "Completed" && report.Endpoints.All(x => x.Status is "Ok" or "NoOrder") ? 0 : 4;
    }

    private static int? Int(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
}
