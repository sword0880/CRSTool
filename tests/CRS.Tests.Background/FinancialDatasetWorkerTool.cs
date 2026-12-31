using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using CRS.Common.Net;
using CRS.Worker.Ipc;

/// <summary>
/// P0 实测入口：向已安装的 Worker 提交一次研究数据集探测，打印字段结构。
/// 需要管理员终端。每次只提交一个请求，不自动重试；报告不含密钥和签名链接。
/// </summary>
internal static class FinancialDatasetWorkerTool
{
    private const string Usage = """
        用法：--financial-dataset-worker <数据集> [参数]
          tickers [limit] [offset]
          valuations <代码,...>
          income|balance|cashflow <代码,...> [期数]
          indicators <代码> <报告期，如 2025-4>
          index-catalog
          index-members <指数代码，如 881155.TI>
          daily-k | daily-k-10d | adjustment-factors   （只取下载链接主机名，不下载）
          daily-k-10d stage | adjustment-factors stage （下载到研究插件 datasets 目录，返回文件名）
          hk-fundamentals <HK.xxxxx> income|balance|cashflow|indicators|dividends （富途港股年报字段）
        """;

    internal static async Task<int> RunAsync(string[] args)
    {
        static string[] Codes(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        static int? Int(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        FinancialDatasetRequest? request = args switch
        {
            ["tickers"] => new(1, "tickers", []),
            ["tickers", var limit] when Int(limit) is { } l => new(1, "tickers", [], Limit: l),
            ["tickers", var limit, var offset] when Int(limit) is { } l && Int(offset) is { } o => new(1, "tickers", [], Limit: l, Offset: o),
            ["valuations", var codes] => new(1, "valuations", Codes(codes)),
            [var s, var codes] when s is "income" or "balance" or "cashflow" => new(1, s, Codes(codes), Period: "annual", Limit: 5),
            [var s, var codes, var n] when s is "income" or "balance" or "cashflow" && Int(n) is { } periods => new(1, s, Codes(codes), Period: "annual", Limit: periods),
            ["indicators", var code, var period] => new(1, "indicators", [code], Report: period),
            ["index-catalog"] => new(1, "index-catalog", [], Tag: "industry"),
            ["index-members", var index] => new(1, "index-members", [index]),
            [var dump] when dump is "daily-k" or "daily-k-10d" or "adjustment-factors" => new(1, dump, []),
            [var dump, "stage"] when dump is "daily-k-10d" or "adjustment-factors" => new(1, dump, [], Tag: "stage"),
            ["hk-fundamentals", var code, var kind] => new(1, "hk-fundamentals", [code], Tag: kind),
            _ => null
        };
        if (request is null) { Console.Error.WriteLine(Usage); return 2; }
        var client = new BackgroundPipeClient();
        var message = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "ProbeFinancialDataset", Payload: JsonSerializer.Serialize(request));
        Console.WriteLine($"提交同花顺数据集探测 {request.Dataset}，请求 {message.RequestId}");
        BackgroundResponse reply;
        try { reply = await client.SendAsync(message); }
        catch (BackgroundServiceException error) { Console.Error.WriteLine($"Worker 不可用：{error.Message}"); return 3; }
        if (reply.Code != "Ok" || reply.Payload is null)
        {
            Console.Error.WriteLine(reply.Code switch
            {
                "Forbidden" => "需要在管理员终端运行。",
                "UnknownCommand" or "InvalidRequest" => $"Worker 返回 {reply.Code}，已安装的 Worker 可能还不支持该命令。",
                _ => $"Worker 返回 {reply.Code}。"
            });
            return 3;
        }
        var report = JsonSerializer.Deserialize<FinancialDatasetProbeReport>(reply.Payload)!;
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return report.Status == "Ok" ? 0 : 4;
    }
}
