using System.Text;
using CRS.Plugins.XueqiuWatch.Wpf;
using CRS.Worker.Ipc;

// 仅使用任务中心的本机只读接口，不读取私有插件数据、文件日志、正文或用户目录清单。
Console.OutputEncoding = Encoding.UTF8;
try
{
    Console.WriteLine("正在读取本机最近 24 小时的雪球采集记录。只生成本地文本，不会上传。");
    var pipe = new BackgroundPipeClient();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
    var report = await CollectionLogExport.ReadAsync(pipe.SendAsync, DateTimeOffset.UtcNow, timeout.Token);
    var path = await report.SaveAsync(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), timeout.Token);
    Console.WriteLine($"已导出 {report.Count} 条，含分段耗时 {report.Timed} 条。\n请检查后只发送桌面的 {Path.GetFileName(path)}，并说明变慢的时段。");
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
