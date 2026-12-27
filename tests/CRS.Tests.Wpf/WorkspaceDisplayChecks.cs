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

    private static async Task CheckDisplayAsync(MainWindow window, HighContrastPalette palette, string directory, string route)
    {
        var source = (HwndSource)PresentationSource.FromVisual(window);
        var initial = (int)Math.Round(VisualTreeHelper.GetDpi(window).PixelsPerInchX);
        foreach (int dpi in new[] { 120, 144, initial })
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
            Capture(window, Path.Combine(directory, $"{route}-dpi-{dpi}.png"));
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
