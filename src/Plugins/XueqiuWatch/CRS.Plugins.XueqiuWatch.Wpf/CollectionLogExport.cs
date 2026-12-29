using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CRS.Worker.Ipc;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed record CollectionLogReport(string Content, int Count, int Timed, DateTimeOffset Created)
{
    internal async Task<string> SaveAsync(string directory, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new DirectoryNotFoundException();
        var path = Path.Combine(directory, $"雪球采集诊断-{Created:yyyyMMdd-HHmmss-fff}.txt");
        // 同目录先写临时文件，取消或写入失败时不留下残缺的报告，也不覆盖同名文件。
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
                await writer.WriteAsync(Content.AsMemory(), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path);
            return path;
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}

internal static class CollectionLogExport
{
    internal static async Task<CollectionLogReport> ReadAsync(
        Func<BackgroundRequest, CancellationToken, Task<BackgroundResponse>> send,
        DateTimeOffset instant, CancellationToken token)
    {
        var now = instant.ToOffset(TimeSpan.FromHours(8));
        var health = await send(new(WorkerProtocol.Version, Guid.NewGuid(), "GetHealth"), token).ConfigureAwait(false);
        var version = Version.TryParse(health.Health?.WorkerVersion, out var v) ? v.ToString() : "未知";
        var text = new StringBuilder().AppendLine($"雪球采集诊断  |  北京时间 {now:yyyy-MM-dd HH:mm:ss}  |  Worker {version}")
            .AppendLine("任务：发现雪球发言线索。最近 24 小时，按开始时间倒序，最多 500 条。")
            .AppendLine("接口耗时单位为毫秒，斜线后为页数或条数。最慢请求已计入接口耗时。下次等待不计入本轮总耗时。");
        const string plugin = "crs.xueqiu-watch", job = "discover-post-leads";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int timed = 0;
        string? cursor = null;
        for (var page = 0; page < 50; page++)
        {
            var response = await send(new(WorkerProtocol.Version, Guid.NewGuid(), "GetHistory",
                plugin, job, Cursor: cursor, PageSize: 10), token).ConfigureAwait(false);
            if (response.Code != "Ok" || response.History is null) throw new InvalidOperationException("无法读取采集记录。");
            foreach (var row in response.History)
            {
                if (row.PluginId != plugin || row.JobId != job || row.StartedUtc < now.AddDays(-1) || row.StartedUtc > now ||
                    !seen.Add(row.ExecutionId)) continue;
                var started = row.StartedUtc.ToOffset(now.Offset);
                var time = row.EndedUtc is { } end ? (end - started).TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + "秒" : "尚未结束";
                var state = row.Result switch
                {
                    "RetryDeferred" => "等待续跑", "Succeeded" => "成功", "Failed" => "失败",
                    "Cancelled" => "取消", "Running" => "执行中", "Rejected" => "未执行", _ => "其他"
                };
                var details = Extract(row.Checkpoint ?? "");
                if (details.Contains("耗时(ms)", StringComparison.Ordinal)) timed++;
                text.AppendLine().AppendLine($"{started:yyyy-MM-dd HH:mm:ss}  {state}  {time}")
                    .AppendLine(details.Length > 0 ? details : "无可提取的采集摘要");
            }
            cursor = response.NextCursor;
            if (cursor is null || response.History.Count == 0 || response.History.All(x => x.StartedUtc < now.AddDays(-1))) break;
        }
        text.AppendLine().AppendLine($"共 {seen.Count} 条，其中 {timed} 条含分段耗时。");
        if (seen.Count == 0) text.AppendLine("未查到执行记录，请确认本机已启用该任务并在最近一天内运行过。");
        else if (timed == 0) text.AppendLine("这些记录没有分段耗时。旧版仍可分析批次间隔、检查人数和接口限制。");
        return new(text.ToString(), seen.Count, timed, now);
    }

    private static string Extract(string summary)
    {
        // 只允许固定标签、计数和耗时。未知字段、异常原文以及整个原始摘要都不导出。
        const string pattern = @"检查 \d{1,6}/\d{1,6} 位作者|完成 \d{1,6} 位|部分读取 \d{1,6} 位|新增 \d{1,7} 条|剩余 \d{1,6} 位|本批已请求 \d{1,3}/\d{1,3} 页|核对原帖 \d{1,5} 条|取得全文 \d{1,5} 条|读取失败 \d{1,5} 条|历史回补 \d{1,3} 页|HTTP \d{3}\b|雪球 \d{4,6}\b|暂停(?:读取)?至 \d{4}-\d{2}-\d{2} \d{2}:\d{2}|暂无到期作者|动态分批间隔|连接失败|请求超时|到期\d{1,6}|重点检查\d{1,6}/\d{1,6}|待续\d{1,6}|耗时\(ms\) 总计\d{1,8}|(?:历史分页|历史正文|动态|正文)\d{1,8}/\d{1,4}[页条]|(?:最慢请求|主动间隔|写库|其他)\d{1,8}|下次等待\d{1,7}秒";
        var fields = Regex.Matches(summary, pattern, RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
        return string.Join("，", fields.Select(m => m.Value));
    }
}
