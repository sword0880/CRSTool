using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views.Pages;

/// <summary>无 IPC 的后台状态页视觉回归，覆盖正常/未知/故障语义与紧凑宽度。</summary>
internal static class WorkerStatusPreview
{
    public static void Run(string directory)
    {
        Exception? failure=null;
        var thread=new Thread(() =>
        {
            try
            {
                var application=new Application();
                application.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary{Theme=Wpf.Ui.Appearance.ApplicationTheme.Light});
                application.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
                application.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/BrandPalette.xaml")});
                application.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/SharedStyles.xaml")});
                Directory.CreateDirectory(directory);
                foreach(var sample in new[]
                {
                    (Name:"running",Tone:"Success",Label:"运行正常",Message:"后台服务正常；公开任务独立于窗口与税务登录运行。"),
                    (Name:"unavailable",Tone:"Warning",Label:"无法确认服务状态",Message:"后台服务不可用或响应超时；所列内容为上次状态快照。"),
                    (Name:"storage-fault",Tone:"Error",Label:"后台存储故障",Message:"后台存储故障，已停止新任务；请修复并重启服务核验。")
                })
                {
                    var model=new BackgroundServiceViewModel(CancellationToken.None)
                    {
                        HealthTone=sample.Tone, HealthLabel=sample.Label,ServiceStatus=sample.Message,
                        SnapshotTime="状态采样：2026-10-21 11:00:00 · 合成数据"
                    };
                    model.InstallationTransactions.Add(new("Desktop", "CRS.Desktop.Wpf", "preview", "1.0.8", "1.0.9",
                        "Staged", false, null, DateTimeOffset.UtcNow, ["DesktopRecover"]));
                    var page=new BackgroundServicePage(model);
                    if (sample.Name == "running")
                    {
                        model.GitHubUpdateStatus = "正在下载后台 2.0.7……";
                        model.WorkerUpdateProgressVisible = true;
                        model.WorkerUpdateProgressPercent = 42;
                        model.WorkerUpdateProgressText = "42%  ·  52.5 / 125.0 MB";
                    }
                    page.ShowServiceStatus();
                    foreach(var width in new[]{760d,960d,1180d})
                    {
                        page.Measure(new Size(width,780));
                        page.Arrange(new Rect(0,0,width,780));
                        page.UpdateLayout();
                        if(page.ActualWidth<=0||page.ActualHeight<=0)
                            throw new InvalidOperationException("服务状态页布局失败。");
                        var table = Descendants(page).OfType<DataGrid>().Single(x => ReferenceEquals(x.ItemsSource, model.InstallationTransactions));
                        if (table.Columns.Any(x => x.ActualWidth < 95) || table.Columns[1].Header?.ToString() != "操作" || table.Columns[1].ActualWidth < 126)
                            throw new InvalidOperationException($"安装记录列被压缩或恢复操作离开首屏：{width}");
                        var labels=Descendants(page).OfType<TextBlock>().ToArray();
                        var updateProgress = Descendants(page).OfType<ProgressBar>().Single(x =>
                            System.Windows.Automation.AutomationProperties.GetName(x) == "后台更新进度");
                        var progressPanel = (StackPanel)VisualTreeHelper.GetParent(updateProgress);
                        if (sample.Name == "running" ? progressPanel.Visibility != Visibility.Visible ||
                            updateProgress.Value != 42 || updateProgress.IsIndeterminate ||
                            !labels.Any(x => x.Text == model.WorkerUpdateProgressText && x.Visibility == Visibility.Visible)
                            : progressPanel.Visibility != Visibility.Collapsed)
                            throw new InvalidOperationException($"Worker update progress visibility or value is incorrect: {sample.Name}, {width}");
                        if(!Descendants(page).OfType<Button>().Any(x=>Equals(x.Content,"打开恢复工具") && x.Visibility==Visibility.Visible))
                            throw new InvalidOperationException($"安装事务恢复按钮未显示：{sample.Name}, {width}");
                        if(!labels.Any(x=>x.Text=="安装与更新管理" && x.Visibility==Visibility.Visible))
                            throw new InvalidOperationException($"统一安装诊断区域未显示：{sample.Name}, {width}");
                        if(!labels.Any(x=>x.Text==sample.Label && x.Visibility==Visibility.Visible) || !labels.Any(x=>x.Text==sample.Message && x.Visibility==Visibility.Visible))
                            throw new InvalidOperationException($"健康状态或反馈未呈现：{sample.Name}, {width}; labels={string.Join(" | ",labels.Select(x=>x.Text).Where(x=>!string.IsNullOrWhiteSpace(x)).Take(16))}");
                        var bitmap=new RenderTargetBitmap((int)width,780,96,96,PixelFormats.Pbgra32);
                        bitmap.Render(page);
                        var encoder=new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var output=File.Create(Path.Combine(directory,$"worker-status-{sample.Name}-{(int)width}.png"));
                        encoder.Save(output);
                    }
                }
                Console.WriteLine("PASS 后台服务状态页：三种语义状态、统一安装诊断区域、恢复入口、760/960/1180宽度、无需连接Windows服务。");
            }
            catch(Exception error){failure=error;}
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if(failure is not null)throw failure;
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i);
            yield return child;
            foreach(var nested in Descendants(child))yield return nested;
        }
    }
}
