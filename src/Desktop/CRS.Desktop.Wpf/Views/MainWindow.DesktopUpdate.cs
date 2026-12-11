using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using MessageBox = System.Windows.MessageBox;

namespace CRS.DesktopClient.Views;

public partial class MainWindow
{
    private bool desktopUpdateRunning;

    private async void OnDesktopUpdate(object sender, RoutedEventArgs e)
    {
        if (desktopUpdateRunning || forceClose) return;
        CloseCompactNavigation();
        desktopUpdateRunning = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(taskPageLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        const string title = "桌面更新";
        try
        {
            DesktopUpdateItem.Content = "正在检查桌面更新…";
            var update = DesktopUpdateService.Shared;
            var current = DesktopUpdateService.CurrentVersion.ToString(3);
            var release = await update.CheckAsync(timeout.Token);
            if (release is null)
            {
                MessageBox.Show(this, $"当前版本 {current}。未发现可安装的新桌面正式版。", title);
                return;
            }

            var confirmation = $"当前版本 {current}，可更新至 {release.Version}。\n\n" +
                $"发行说明 {release.Page}\n\n" +
                "下载并验证签名后，新版本将安装到当前用户目录，原程序目录保留。现在安装吗？";
            if (MessageBox.Show(this, confirmation, title, MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes) return;

            DesktopUpdateItem.Content = "正在下载并验证桌面更新…";
            var executable = await update.InstallAsync(release, timeout.Token);
            if (forceClose) return;
            const string ready = "新版本已安装。以后可从开始菜单打开「小财牛 (CRSTool)」。";
            if (DataContext is not ShellViewModel shell || !shell.State.IsIdle)
            {
                MessageBox.Show(this, ready + "\n请完成当前操作后关闭旧版，再打开新版本。", title);
                return;
            }

            if (MessageBox.Show(this, ready + "\n现在关闭旧版并启动新版本吗？", title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes && shell.State.IsIdle)
            {
                ((App)System.Windows.Application.Current).RestartWithDesktopUpdate(executable);
                Close();
            }
        }
        catch (OperationCanceledException) when (taskPageLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (forceClose) return;
            var message = error switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests }
                    => "GitHub 暂时拒绝或限制请求。请稍后重试，或从发行页手动下载。",
                HttpRequestException => "无法连接 GitHub 或下载发行文件。请检查网络后重试。",
                OperationCanceledException => "检查或下载桌面更新超时，请重试。",
                InvalidDataException or InvalidOperationException => error.Message,
                _ => "桌面更新未能完成。请检查磁盘空间、目录权限或该版本是否已经安装。"
            };
            MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            DesktopUpdateItem.Content = "检查桌面更新";
            desktopUpdateRunning = false;
        }
    }
}
