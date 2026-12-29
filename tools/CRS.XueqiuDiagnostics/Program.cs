using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CRS.Worker.Ipc;

// 仅使用任务中心的本机只读接口，不读取私有插件数据、文件日志、正文或用户目录清单。
Console.OutputEncoding = Encoding.UTF8;
try
{
    Console.WriteLine("正在读取本机最近 24 小时的雪球采集记录。只生成本地文本，不会上传。");
    var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
    var pipe = new BackgroundPipeClient();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
    var health = await pipe.QueryAsync("GetHealth", timeout.Token);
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
        var response = await pipe.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(), "GetHistory",
            plugin, job, Cursor: cursor, PageSize: 10), timeout.Token);
        if (response.Code != "Ok" || response.History is null) throw new InvalidOperationException();
        foreach (var row in response.History)
        {
            if (row.PluginId != plugin || row.JobId != job || row.StartedUtc < now.AddDays(-1) ||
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
    var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    var path = Path.Combine(desktop, $"雪球采集诊断-{now:yyyyMMdd-HHmmss-fff}.txt");
    await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    await using (var output = new StreamWriter(file, new UTF8Encoding(true)))
        await output.WriteAsync(text.ToString());
    Console.WriteLine($"已导出 {seen.Count} 条，含分段耗时 {timed} 条。\n请检查后只发送桌面的 {Path.GetFileName(path)}，并说明变慢的时段。");
}
catch (Exception)
{
    Console.Error.WriteLine("导出未完成。请检查本机 CRS 后台服务和桌面写入权限，也可在任务中心 → 执行记录 → 发现雪球发言线索 → 查看日志 → 复制全部。");
    Environment.ExitCode = 1;
}
if (!Console.IsInputRedirected && !Console.IsOutputRedirected)
{
    Console.WriteLine("按回车键关闭。");
    Console.ReadLine();
}

static string Extract(string summary)
{
    // 只允许固定标签、计数和耗时。未知字段、异常原文以及整个原始摘要都不导出。
    const string pattern = @"检查 \d{1,6}/\d{1,6} 位作者|完成 \d{1,6} 位|部分读取 \d{1,6} 位|新增 \d{1,7} 条|剩余 \d{1,6} 位|本批已请求 \d{1,3}/\d{1,3} 页|核对原帖 \d{1,5} 条|取得全文 \d{1,5} 条|读取失败 \d{1,5} 条|历史回补 \d{1,3} 页|HTTP \d{3}\b|雪球 \d{4,6}\b|暂停(?:读取)?至 \d{4}-\d{2}-\d{2} \d{2}:\d{2}|暂无到期作者|动态分批间隔|连接失败|请求超时|到期\d{1,6}|重点检查\d{1,6}/\d{1,6}|待续\d{1,6}|耗时\(ms\) 总计\d{1,8}|(?:历史分页|历史正文|动态|正文)\d{1,8}/\d{1,4}[页条]|(?:最慢请求|主动间隔|写库|其他)\d{1,8}|下次等待\d{1,7}秒";
    var fields = Regex.Matches(summary, pattern, RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    return string.Join("，", fields.Select(m => m.Value));
}
