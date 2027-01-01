using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CRS.Plugins.XueqiuWatch.Core;

internal static class WatchCoverageChecks
{
    internal static async Task RunAsync(string path, string directory)
    {
        Directory.CreateDirectory(directory);
        var assembly = Assembly.LoadFrom(Path.GetFullPath(path));
        Type Plugin(string name) => assembly.GetType("CRS.Plugins.XueqiuWatch.Wpf." + name, true)!;
        var client = Activator.CreateInstance(Plugin("WorkerWatchClient"), true);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var now = DateTimeOffset.Parse("2026-12-31T06:30:00Z");
        var type = Plugin("LeadCoverageDetails");
        foreach (var portfolios in new[] { false, true })
        {
            // 已取消会话不读取后台。通过正式渲染入口装入合成快照。
            var window = (Window)Activator.CreateInstance(type, flags, null,
                [null, client, new CancellationToken(true), portfolios], null)!;
            window.ShowActivated = false;
            window.Opacity = 0;
            ((Panel)window.Content).Background = window.Background;
            window.Show();
            var grid = (DataGrid)window.FindName("Entries");
            var route = portfolios ? "portfolio" : "author";
            if (portfolios)
            {
                var rowType = Plugin("PortfolioMonitorRow");
                var rows = Array.CreateInstance(rowType, 100);
                for (int i = 0; i < rows.Length; i++)
                    rows.SetValue(Activator.CreateInstance(rowType,
                        new PortfolioHeader($"ZH{i:D6}", Guid.NewGuid(), $"合成组合 {i}", "合成主理人", "已暂停")), i);
                var data = Activator.CreateInstance(Plugin("PortfolioMonitor"), rows, now, null);
                type.GetMethod("ShowPortfolios", flags)!.Invoke(window, [data]);
            }
            else
            {
                var rows = Enumerable.Range(0, 50).Select(i => new CollectionMonitorRow($"demo{i}", $"合成作者 {i}",
                    AuthorPriority.High, CollectionState.Abnormal, now, now, now, 3, null, 429, now, true, 5)).ToArray();
                var data = new CollectionMonitorPage(rows, 100, [new(CollectionState.Abnormal, 100)], now, now,
                    true, null, null) { DemandPagesPerHour = 500, SupplyPagesPerHour = 100 };
                type.GetMethod("ShowAuthors", flags)!.Invoke(window, [data]);
            }
            grid.SelectedIndex = 0;
            window.UpdateLayout();
            WorkspaceWindowChecks.Capture(window, Path.Combine(directory, route + "-normal.png"));
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await window.Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await WorkspaceWindowChecks.CheckCompactDpiAsync(window, directory, route, () =>
            {
                if (grid.ActualHeight < 130 || !grid.EnableRowVirtualization || !grid.EnableColumnVirtualization ||
                    !grid.Columns[0].IsFrozen || grid.ItemContainerGenerator.ContainerFromIndex(49) != null ||
                    grid.ItemContainerGenerator.ContainerFromIndex(1) is not DataGridRow second ||
                    second.TranslatePoint(new Point(0, second.ActualHeight), grid).Y > grid.ActualHeight - 12 ||
                    !((Button)window.FindName("NextButton")).IsEnabled || ((Button)window.FindName("PreviousButton")).IsEnabled)
                    throw new Exception($"{route} 采集表格无法显示两行、分页或虚拟化异常");
                Console.WriteLine($"{route} 表格高度 {grid.ActualHeight}");
            });
            var notice = (TextBlock)window.FindName("Notice");
            notice.Text = string.Concat(Enumerable.Repeat("合成的超长读取失败提示。", 60));
            window.UpdateLayout();
            if (((ScrollViewer)window.FindName("NoticeScroll")).ScrollableHeight <= 0 || grid.ActualHeight < 120)
                throw new Exception("过长反馈挤占明细表格");
            grid.ScrollIntoView(grid.Items[49], grid.Columns[^1]);
            grid.UpdateLayout();
            if (grid.ItemContainerGenerator.ContainerFromIndex(49) is not DataGridRow)
                throw new Exception("无法滚动到第 50 行");
            var tiles = (Panel)window.FindName("SummaryTiles");
            ((Button)tiles.Children[^1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((ComboBox)window.FindName("StateFilter")).SelectedIndex <= 0)
                throw new Exception("已暂停状态按钮未切换筛选");
            window.Close();
        }
        await MessagesAsync(Plugin("LeadPanel"), client!, directory);
    }

    private static Button? FindToggle(DependencyObject root)
    {
        if (root is Button { Content: "收起片段" } button) return button;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindToggle(VisualTreeHelper.GetChild(root, i)) is { } match) return match;
        return null;
    }

    private static async Task MessagesAsync(Type type, object client, string directory)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Func<Func<Task>, Task> ignore = _ => Task.CompletedTask;
        var panel = (UserControl)Activator.CreateInstance(type, flags, null,
            [client, new CancellationToken(true), ignore, (Func<Task>)(() => Task.CompletedTask)], null)!;
        T Field<T>(string name) => (T)type.GetField(name, flags)!.GetValue(panel)!;
        var list = Field<ListBox>("links");
        var row = type.GetNestedType("LeadRow", BindingFlags.NonPublic)!;
        var text = string.Concat(Enumerable.Repeat("合成消息用于验证长正文、折叠和列表滚动。", 20));
        var now = DateTimeOffset.Parse("2026-12-31T06:30:00Z");
        var rows = Enumerable.Range(0, 50).Select(i => Activator.CreateInstance(row, $"合成作者 {i}",
            new PostLead($"demo{i}", "", now, Content: text, PublishedAt: now))).ToArray();
        list.GetType().GetMethod("ShowRows", flags)!.Invoke(list, [rows]);
        var window = new Window { Width=1040, Height=600, ShowInTaskbar=false, ShowActivated=false, Opacity=0, Content=panel };
        panel.Background = (System.Windows.Media.Brush)panel.FindResource("BrandCanvasBrush");
        window.Show();
        try
        {
            window.UpdateLayout();
            WorkspaceWindowChecks.Capture(window, Path.Combine(directory, "recent-normal.png"));
            var dates = Field<ComboBox>("dateFilter");
            if (dates.Text != "今天") throw new Exception("默认日期异常");
            dates.SelectedIndex = 1;
            window.Width=640;
            await window.Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await WorkspaceWindowChecks.CheckCompactDpiAsync(window, directory, "recent", () =>
            {
                if (dates.Text != "近7天") throw new Exception("缩放后日期被重置");
                var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
                var toggle = FindToggle(item) ?? throw new Exception("缺少收起按钮");
                var height = item.ActualHeight;
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                if (item.ActualHeight >= height) throw new Exception("长消息未收起");
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                if (Math.Abs(item.ActualHeight - height) > 1) throw new Exception("长消息未展开");
                if (list.Items.Count != 50 || list.ItemContainerGenerator.ContainerFromIndex(49) != null)
                    throw new Exception("最近消息未按可见区域虚拟化");
            });
        }
        finally
        {
            window.Close();
        }
    }
}
