using System.IO;
using CRS.Plugins.XueqiuWatch.Wpf;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

internal static class XueqiuCollectionLogChecks
{
    internal static async Task RunAsync()
    {
        var now = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
        const string plugin = "crs.xueqiu-watch", job = "discover-post-leads";
        ExecutionRecord Row(string id, int hours, string summary, string task = job) =>
            new(id, plugin, task, now.AddHours(hours), now.AddHours(hours), now.AddHours(hours).AddSeconds(2),
                "RetryDeferred", summary, 1);
        var first = Row("one", -1, "检查 9/26 位作者，HTTP 405，耗时(ms) 总计2111，动态1899/2页，写库12，Cookie=secret https://example.com/1234567890");
        var calls = 0;
        Task<BackgroundResponse> Send(BackgroundRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls++;
            if (request.Command == "GetHealth")
                return Task.FromResult(new BackgroundResponse(request.ProtocolVersion, request.RequestId, "Ok"));
            if (request is not { Command: "GetHistory", PluginId: plugin, JobId: job, PageSize: 10 })
                throw new Exception("日志导出只能读取目标任务");
            ExecutionRecord[] rows = request.Cursor switch
            {
                null => [first, Row("other", -1, "HTTP 567", "sync-portfolios")],
                "next" => [first, Row("two", -24, "暂无到期作者"), Row("old", -25, "HTTP 429")],
                _ => throw new Exception("超过时间范围后继续翻页")
            };
            return Task.FromResult(new BackgroundResponse(request.ProtocolVersion, request.RequestId, "Ok",
                History: rows, NextCursor: request.Cursor == null ? "next" : null));
        }
        var report = await CollectionLogExport.ReadAsync(Send, now, default);
        if (calls != 3 || report.Count != 2 || report.Timed != 1 ||
            !report.Content.Contains("16:00:00") || !report.Content.Contains("动态1899/2页") ||
            !report.Content.Contains("HTTP 405") || !report.Content.Contains("暂无到期作者") ||
            new[] { "HTTP 429", "HTTP 567", "Cookie", "secret", "https", "1234567890" }.Any(report.Content.Contains))
            throw new Exception("采集记录筛选、去重、北京时间或脱敏失败");
        var dir = Directory.CreateTempSubdirectory("CRS.CollectionLogs-");
        try
        {
            var file = await report.SaveAsync(dir.FullName, default);
            try { await report.SaveAsync(dir.FullName, default); throw new Exception("重复导出覆盖了原文件"); }
            catch (IOException) { }
            try { await (report with { Created = now.AddSeconds(1) }).SaveAsync(dir.FullName, new(true)); throw new Exception("未响应取消"); }
            catch (OperationCanceledException) { }
            if (dir.GetFiles().Length != 1 || await File.ReadAllTextAsync(file) != report.Content)
                throw new Exception("日志内容错误或生成了残缺文件");
        }
        finally { dir.Delete(true); }
        Console.WriteLine("PASS 采集日志的只读分页、脱敏、时间范围、重复文件保护和取消清理");
    }
}
