using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CRS.DesktopClient.Styles;
using CRS.DesktopClient.Views;
using CRS.DesktopClient.Views.Pages;
using CRS.Plugin.Wpf;
using LiveChartsCore.SkiaSharpView.WPF;

internal static partial class WorkspaceWindowChecks
{
    // 与桌面应用共用 PerMonitorV2 清单。给本进程已显示的窗口发送跨屏 DPI 通知，不改用户的系统设置。
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendDpiMessage(nint hwnd, uint message, nint dpi, ref RECT bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private static async Task Settle(Window window)
    {
        await Task.Delay(320);
        await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
    }

    private static void CheckMenuAccessibility()
    {
        var navigation = new PluginSectionNavigation(
            [new("funds", "资金"), new("industry", "行业")],
            [new("etf", "funds", "ETF份额", "份额说明"), new("flows", "funds", "南向资金", "流向说明"),
             new("pe", "industry", "行业估值", "估值说明")]);
        var groups = ((Menu)navigation.Content).Items.Cast<MenuItem>().ToArray();
        var pages = groups.SelectMany(group => group.Items.Cast<MenuItem>()).ToArray();
        static AutomationPeer Peer(MenuItem item) =>
            UIElementAutomationPeer.CreatePeerForElement(item) ?? throw new InvalidOperationException("菜单缺少自动化对象");

        foreach (var (route, group, page) in new[] { ("etf", 0, 0), ("flows", 0, 1), ("pe", 1, 2), ("etf", 0, 0) })
        {
            navigation.Select(route);
            foreach (var item in groups)
            {
                var peer = Peer(item);
                if (peer.GetItemStatus() != (item == groups[group] ? "当前分类" : string.Empty) ||
                    peer.GetPattern(PatternInterface.ExpandCollapse) is not IExpandCollapseProvider)
                    throw new InvalidOperationException("当前分类状态或展开操作不正确");
            }
            foreach (var item in pages)
            {
                var peer = Peer(item);
                if (item.IsChecked != (item == pages[page]) ||
                    peer.GetItemStatus() != (item.IsChecked ? "当前页面" : string.Empty) ||
                    peer.GetName() != (string)item.Header || peer.GetHelpText() != (string)item.ToolTip ||
                    peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider ||
                    peer.GetPattern(PatternInterface.Toggle) != null)
                    throw new InvalidOperationException("页面位置、说明或导航操作不正确");
            }
            Console.WriteLine($"UIA {Peer(groups[group]).GetName()} 当前分类 / {Peer(pages[page]).GetName()} 当前页面");
        }
    }

    // 在隔离窗口复用工作区的 DPI 通知，保留各窗口自己的最小尺寸。
    internal static async Task CheckCompactDpiAsync(Window window, string directory, string route, Action verify)
    {
        System.IO.Directory.CreateDirectory(directory);
        var source = (HwndSource)PresentationSource.FromVisual(window);
        int initial = (int)Math.Round(VisualTreeHelper.GetDpi(window).PixelsPerInchX);
        double width = window.ActualWidth, height = window.ActualHeight;
        foreach (int dpi in new[] { 120, 144, 96 }.Where(value => value != initial).Append(initial))
        {
            var bounds = new RECT { Right = (int)Math.Round(width * dpi / 96), Bottom = (int)Math.Round(height * dpi / 96) };
            SendDpiMessage(source.Handle, 0x02E0, (dpi << 16) | dpi, ref bounds);
            await Settle(window);
            if (source.CompositionTarget.TransformToDevice.M11 != dpi / 96d ||
                Math.Abs(window.ActualWidth - width) > 1 || Math.Abs(window.ActualHeight - height) > 1)
                throw new Exception($"{route} 窗口缩放与预期不符");
            verify();
            Capture(window, System.IO.Path.Combine(directory, $"{route}-dpi-{dpi}.png"));
        }
    }

    private static async Task CheckDisplayAsync(MainWindow window, HighContrastPalette palette, string directory, string route)
    {
        if (route == "performance") CheckMenuAccessibility();
        var source = (HwndSource)PresentationSource.FromVisual(window);
        var initial = (int)Math.Round(VisualTreeHelper.GetDpi(window).PixelsPerInchX);
        foreach (int dpi in new[] { 120, 144, 96 }.Where(value => value != initial).Append(initial))
        {
            var bounds = new RECT { Right = 1040 * dpi / 96, Bottom = 700 * dpi / 96 };
            SendDpiMessage(source.Handle, 0x02E0, (dpi << 16) | dpi, ref bounds);
            await Settle(window);
            var actual = VisualTreeHelper.GetDpi(window);
            var matrix = source.CompositionTarget.TransformToDevice;
            Console.WriteLine($"{route} target={dpi} actual={actual.PixelsPerInchX} scale={matrix.M11} size={window.ActualWidth}x{window.ActualHeight}");
            if (actual.PixelsPerInchX != dpi || actual.PixelsPerInchY != dpi ||
                matrix.M11 != dpi / 96d || matrix.M22 != dpi / 96d ||
                Math.Abs(window.ActualWidth - 1040) > 1 || Math.Abs(window.ActualHeight - 700) > 1)
                throw new InvalidOperationException("实际窗口未完成缩放或尺寸发生偏移");
            if (route == "performance" && Find<CartesianChart>(window) is not { ActualHeight: >= 105 })
                throw new InvalidOperationException("切换 DPI 后绩效图表被挤压");
            if (route == "trades")
            {
                var details = (Border)Find<TradesPage>(window)!.FindName("TradeDetails");
                if (!details.IsVisible || details.TranslatePoint(new(0, details.ActualHeight),window).Y > window.ActualHeight - 28)
                    throw new InvalidOperationException("切换 DPI 后交易详情不可见");
            }
            CheckTaxTable(window, route);
            Capture(window, System.IO.Path.Combine(directory, $"{route}-dpi-{dpi}.png"));
        }

        if (route is not ("trades" or "performance")) return;
        var toggle = (Button)window.FindName("NavigationToggleButton");
        var peer = UIElementAutomationPeer.CreatePeerForElement(toggle) ?? throw new Exception("缺少侧栏自动化对象");
        var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
        foreach (var expanded in new[] { false, true })
        {
            invoke.Invoke();
            await Settle(window);
            if (window.IsNavigationExpanded != expanded || peer.GetName() != (expanded ? "收起侧边栏" : "展开侧边栏"))
                throw new InvalidOperationException("侧栏可访问名称或自动化操作失效");
            Console.WriteLine($"UIA {route} {peer.GetName()}");
        }
        if (route == "trades")
        {
            var table = UIElementAutomationPeer.CreatePeerForElement(Find<DataGrid>(window)!);
            if (table?.GetName() != "交易记录" || table.GetPattern(PatternInterface.Grid) is not IGridProvider grid ||
                grid.RowCount != 32 || grid.ColumnCount < 2)
                throw new InvalidOperationException("交易表格缺少可访问的名称或数据");
            Console.WriteLine($"UIA {table.GetName()} {grid.RowCount}x{grid.ColumnCount}");
        }
        var surface = (Grid)window.Content;
        var original = surface.Background;
        try
        {
            palette.Apply(true);
            await Settle(window);
            if (!Equals(surface.Background, SystemColors.WindowBrush)) throw new InvalidOperationException("系统背景画刷未生效");
            if (!Equals(window.FindResource("BrandMenuHoverBorderBrush"), SystemColors.WindowTextBrush) ||
                !Equals(window.FindResource("BrandPressedSurfaceBrush"), SystemColors.HighlightBrush) ||
                !Equals(window.FindResource("BrandSelectionTextBrush"), SystemColors.HighlightTextBrush))
                throw new InvalidOperationException("菜单的悬停轮廓或按压配色未采用系统画刷");
            if (route == "trades")
            {
                var table = Find<DataGrid>(window)!;
                var row = (DataGridRow)table.ItemContainerGenerator.ContainerFromIndex(table.SelectedIndex);
                var cell = Find<DataGridCell>(row)!;
                if (!Equals(cell.Background, SystemColors.HighlightBrush) ||
                    !Equals(Find<TextBlock>(cell)?.Foreground, SystemColors.HighlightTextBrush))
                    throw new InvalidOperationException("选中行没有配对使用系统高亮背景和文字");
            }
            Capture(window, Path.Combine(directory, $"{route}-system-brushes.png"));
        }
        finally { palette.Apply(SystemParameters.HighContrast); }
        await Settle(window);
        if (!Equals(surface.Background, original)) throw new InvalidOperationException("退出系统配色后没有恢复默认背景");
    }
}
