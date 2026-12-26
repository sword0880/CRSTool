using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CRS.DesktopClient.Charts;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;
using CRS.Domain;
using CRS.Domain.Performance;

/// <summary>显示真实主窗体，跳过个人保险库与后台连接，使用可复核的合成数据。</summary>
internal static class WorkspaceWindowChecks
{
    internal static async Task RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
            ((SolidColorBrush)Application.Current.FindResource("BrandAccentBrush")).Color,
            Wpf.Ui.Appearance.ApplicationTheme.Light);
        var shell = new ShellViewModel(new FakeUseCases(), new SilentInteraction(),
            performance: new PerformanceInteractionChecks.Cases());
        var window = new MainWindow(shell, startWorkspace: false) { ShowActivated = false };
        window.Show();
        window.IsNavigationExpanded = true;
        try
        {
            foreach (var route in new[] { "performance", "trades", "dashboard", "history", "import", "tax", "review", "reports", "fifo", "rates", "ai-history" })
            {
                if (!window.Navigate(route)) throw new InvalidOperationException("路由不可达 " + route);
                await Task.Delay(450);
                if (route == "performance")
                {
                    shell.Performance.From = new(2025, 1, 1);
                    shell.Performance.To = new(2025, 12, 19);
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Populate(shell.Performance);
                }
                if (route == "trades")
                {
                    shell.Results.Trades = Enumerable.Range(0, 32).Select(TradeRow).ToArray();
                    shell.Results.TradesHint = "合成样例  ·  共 32 笔交易";
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    var grid = Find<DataGrid>(window) ?? throw new InvalidOperationException("交易表格未加载");
                    grid.SelectedIndex = 2;
                }
                foreach (int width in new[] { 1280, 1040 })
                {
                    window.Width = width;
                    window.Height = width == 1040 ? 700 : 880;
                    await Task.Delay(350);
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    if (!window.IsVisible || PresentationSource.FromVisual(window) == null)
                        throw new InvalidOperationException("未连接实际窗口");
                    var dpi = VisualTreeHelper.GetDpi(window);
                    var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
                        (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                    image.Render(window);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using var file = File.Create(Path.Combine(directory, $"{route}-{width}.png"));
                    encoder.Save(file);
                    Console.WriteLine($"{route} {window.ActualWidth}x{window.ActualHeight} DPI={dpi.PixelsPerInchX}");
                }
            }
        }
        finally { window.PrepareLock(); window.Close(); }
    }

    private static T? Find<T>(DependencyObject root) where T : FrameworkElement
    {
        if (root is T { IsVisible: true } target) return target;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Find<T>(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private static Trade TradeRow(int i)
    {
        var symbol = new[] { "AAPL", "NVDA", "MSFT", "SPY", "TSLA" }[i % 5];
        var price = 112.51m + (i * 37 % 149);
        var size = (i % 7 + 1) * 20;
        var sell = i % 3 == 1;
        return new(new("成长账户", symbol, "USD", "IBKR"), symbol,
            new DateTimeOffset(2025, 12, 19, 15, 42, 12, TimeSpan.Zero).AddMinutes(-i * 6),
            true, sell ? "SELL" : "BUY", size, price, price * size, 1.25m,
            (sell ? 1 : -1) * price * size - 1.25m, i.ToString(), "合成交易明细-202512.xml", i + 1, "STK", null);
    }

    private static void Populate(PerformanceViewModel vm)
    {
        vm.Currency = "CNY";
        vm.Summary = "合成样例  ·  5 个账户  ·  以人民币计价";
        vm.Metrics.Add(new("期末净资产", "1,546,020.88 CNY", "已核对", "按报告日历史汇率折算") { Id = "EndingNav", Direction = 0 });
        vm.Metrics.Add(new("区间投资损益", "126,020.88 CNY", "已核对", "扣除外部净投入") { Id = "Profit", Direction = 1 });
        vm.Metrics.Add(new("TWR（区间累计）", "9.1280%", "已核对", "精确流量时点") { Id = "Twr", Direction = 1 });
        vm.Metrics.Add(new("区间外部净投入", "58,000.00 CNY", "已核对", "仅外部流量") { Id = "NetInvestment", Direction = 0 });
        vm.AccountResults.Add(new("核心组合","富途证券",420000,538432.18m,31984,0,50000,68432.18m,"CNY"));
        vm.AccountResults.Add(new("成长账户","盈透证券",362000,421800.25m,16124,8500,20000,39800.25m,"CNY"));
        vm.AccountResults.Add(new("港股账户","富途证券",265000,258179.60m,8251,0,0,-6820.4m,"CNY"));
        vm.AccountResults.Add(new("稳健组合","华泰证券",186000,190408.60m,28480,0,-12000,16408.6m,"CNY"));
        vm.AccountResults.Add(new("指数账户","中信证券",129000,137200.25m,2150,0,0,8200.25m,"CNY"));
        var random = new Random(42);
        var points = Enumerable.Range(0, 118).Select(i =>
        {
            var t = i / 117d;
            var wave = (Math.Sin(7 * Math.PI * t) + random.NextDouble() - .5) * Math.Sin(Math.PI * t);
            return new PerformanceCurvePoint(new DateOnly(2025,1,1).AddDays(i*3),
                1362000 + (decimal)(184020.88*t + wave*20000), (decimal)(100 + 9.128*t + wave*2),
                (decimal)(100 + 4.26*t + wave));
        }).ToArray();
        var curve = new PerformanceCurve(points, "上证指数", "合成样例");
        vm.ComparisonChart = DesktopChartAdapter.Comparison(curve);
        vm.NetAssetsChart = DesktopChartAdapter.NetAssets(curve, "CNY");
        vm.ComparisonStatus = "组合按 TWR 计算，基准为同币种价格回报，起点 100。";
        vm.NetAssetsStatus = "以人民币计价";
        vm.HasNetAssetsPoints = vm.HasComparisonPoints = true;
    }
}
