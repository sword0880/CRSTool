using System.IO;
using System.Windows;
using CRS.Worker.Ipc;

namespace CRS.Xueqiu.Settings;

internal partial class WatchSettingsWindow
{
    private string? exportedLog;

    private async void ExportCollectionLog(object sender, RoutedEventArgs e)
    {
        if (!ExportCollectionLogButton.IsEnabled || lifetime.IsCancellationRequested) return;
        ExportCollectionLogButton.IsEnabled = false;
        CopyCollectionLogButton.Visibility = Visibility.Collapsed;
        exportedLog = null;
        LogExportFile.Text = "";
        LogExportStatus.Text = "正在读取最近 24 小时的采集记录…";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        try
        {
            var report = await client.ReadCollectionLogAsync(timeout.Token);
            LogExportStatus.Text = "正在保存到桌面…";
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            exportedLog = await report.SaveAsync(desktop, timeout.Token);
            LogExportFile.Text = Path.GetFileName(exportedLog);
            LogExportStatus.Text = report switch
            {
                { Count: 0 } => "已导出空报告。最近 24 小时没有执行记录，请检查后台采集任务是否启用。",
                { Timed: 0 } => $"已导出 {report.Count} 条记录到桌面。当前记录没有分段耗时。",
                _ => $"已导出 {report.Count} 条记录到桌面，其中 {report.Timed} 条包含分段耗时。"
            };
            CopyCollectionLogButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested) LogExportStatus.Text = "导出超时，请稍后重试。";
        }
        catch (Exception ex) when (ex is BackgroundServiceException or IOException or InvalidOperationException
            or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.SecurityException)
        {
            LogExportStatus.Text = ex switch
            {
                BackgroundServiceException or InvalidOperationException or System.Text.Json.JsonException =>
                    "无法读取采集记录，请检查本机后台服务后重试。",
                _ => "无法保存日志，请检查桌面写入权限和磁盘空间。"
            };
        }
        finally { ExportCollectionLogButton.IsEnabled = true; }
    }

    private void CopyCollectionLog(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(exportedLog))
        {
            CopyCollectionLogButton.Visibility = Visibility.Collapsed;
            LogExportStatus.Text = "文件已被移动或删除，请重新导出。";
            return;
        }
        try
        {
            Clipboard.SetFileDropList([exportedLog]);
            LogExportStatus.Text = "文件已复制，可粘贴到聊天窗口。请同时说明变慢的大致时段。";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            LogExportStatus.Text = "剪贴板暂不可用，请直接从桌面发送文件。";
        }
    }
}
