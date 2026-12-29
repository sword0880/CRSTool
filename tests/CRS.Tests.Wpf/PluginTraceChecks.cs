using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CRS.DesktopClient.Composition;
using CRS.DesktopClient.Services;
using CRS.PluginHost;
using Sample = (string Id, string Kind, string Operation, string Result, int? Rows, System.Guid Request);

// 只在显式指定真实 Worker 验收时运行。使用独立插件目录，只输出计数和状态。
internal static class PluginTraceChecks
{
    public static async Task RunAsync(string bundle, Version version)
    {
        var samples = new ConcurrentQueue<Sample>();
        var storage = Directory.CreateTempSubdirectory("crs-trace-");
        try
        {
            var store = DesktopComposition.CreateSettings(storage.FullName);
            var config = store.Load() with { LoggingEnabled = true, LogLevel = "Debug" };
            await store.SaveAsync(config);
            string[] lines;
            try { await RunPagesAsync(bundle, version, storage.FullName, samples); }
            finally
            {
                await store.SaveAsync(config with { LoggingEnabled = false });
                lines = File.ReadAllLines(Path.Combine(config.LogDirectory, "crs.log"));
                foreach (var line in lines.Where(l => l.Contains("场景="))) Console.WriteLine(line);
            }
            if (lines.Count(l => l.Contains("场景=运行")) != samples.Count ||
                lines.Any(l => l.Contains("未识别") || l.Contains("场景=预检")) ||
                samples.Any(s => s.Kind == "接口" && !lines.Any(l => l.Contains($"请求={s.Request:N}"))))
                throw new Exception("实际日志存在丢失、预检污染或操作名未识别");
            Console.WriteLine("PASS 插件预检、页面操作、真实 Worker 查询及桌面日志落盘");
        }
        finally { storage.Delete(recursive: true); }
    }

    private static async Task RunPagesAsync(string bundle, Version version, string storage,
        ConcurrentQueue<Sample> samples)
    {
        await using var runtime = new PluginRuntime(bundle, storage, hostVersion: version,
            validatePage: async (page, token) =>
            {
                var window = Show(page.Contribution.CreateView(), 0);
                try
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    token.ThrowIfCancellationRequested();
                    if (!samples.IsEmpty) throw new Exception("预检触发了业务请求");
                }
                finally { window.Close(); }
            })
        {
            ObservePage = (id, validating, s) =>
            {
                samples.Enqueue((id, s.Kind, s.Operation, s.Result, s.Rows, s.Request));
                DesktopDiagnostics.PageSample(id, validating, s);
            }
        };
        await runtime.StartAsync();
        await Task.Delay(600);
        if (!samples.IsEmpty) throw new Exception("预检后遗留异步请求");
        foreach (var status in runtime.Statuses)
            if (status.State != PluginState.Started) throw new Exception($"{status.Id} {status.State} {status.Error}");

        var watch = runtime.Pages.Single(p => p.PluginId == "crs.xueqiu-watch").Contribution.CreateView();
        var x = Show(watch, 1);
        try
        {
            await WaitAsync(() => watch.IsEnabled && samples.Any(s => s.Kind == "操作" && s.Operation == "标的跟踪"));
            ((TabControl)watch.FindName("ViewTabs")).SelectedItem = watch.FindName("PortfolioTab");
            await WaitAsync(() => watch.IsEnabled && samples.Any(s => s.Operation == "加载组合"));
            var count = samples.Last(s => s.Operation == "加载组合").Rows;
            var list = (ListBox)watch.FindName("PortfolioList");
            if (count != list.Items.Count)
                throw new Exception("组合条数与列表不符");
            if (count == 0) Console.WriteLine("SKIP 无组合，无法验证持仓和净值");
            else
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (list.SelectedIndex < 0)
                {
                    Console.WriteLine($"手动选择首项，组合页宽度 {((FrameworkElement)watch.FindName("PortfolioView")).ActualWidth}");
                    list.SelectedIndex = 0;
                    await WaitAsync(() => watch.IsEnabled && samples.Any(s => s.Operation == "portfolio-detail"));
                }
                var tabs = (TabControl)watch.FindName("PortfolioTabs");
                var body = (Panel)watch.FindName("PortfolioBody");
                tabs.SelectedIndex = 1;
                var holdings = samples.Last(s => s.Kind == "加载" && s.Operation == "持仓").Rows;
                if (holdings != body.Children.OfType<Grid>().Count(g => g.Children.OfType<Button>().Any()))
                    throw new Exception("持仓与表格不符");
                tabs.SelectedIndex = 2;
                var nav = samples.Last(s => s.Kind == "加载" && s.Operation == "净值").Rows;
                if (nav == null || nav > 0 && !body.Children.OfType<TextBlock>().Any(t => t.Text.StartsWith($"最近 {nav} 个观测日")))
                    throw new Exception("净值与图表不符");
            }
        }
        finally { x.Close(); }

        var research = runtime.Pages.Single(p => p.PluginId == "crs.national-team").Contribution.CreateView();
        var n = Show(research, 1);
        try
        {
            research.GetType().GetMethod("OpenRoute")!.Invoke(research, ["industry-pe"]);
            await WaitAsync(() => samples.Any(s => s.Kind is "解包" or "加载" && s.Operation == "industry-pe-report" && s.Rows >= 0));
        }
        finally { n.Close(); }
        // PostList 在 Unloaded 时取消未完成的正文预读，主查询和列表仍须成功。
        if (samples.Any(s => s.Result != "Ok" && !(s.Result == "取消" && s.Operation is "post-body-info" or "post-body-read")
                              || s.Kind == "接口" && s.Request == Guid.Empty) ||
            runtime.Pages.Any(p => !samples.Any(s => s.Id == p.PluginId && s.Kind == "接口")))
            throw new Exception("接口日志缺失、请求标识为空或查询失败");
    }

    private static Window Show(FrameworkElement view, double opacity)
    {
        var window = new Window { Content = view, Opacity = opacity, ShowActivated = false,
            ShowInTaskbar = false, Left = -12000, Top = 0, Width = 1280, Height = 850 };
        window.Show();
        return window;
    }

    private static async Task WaitAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        while (!ready()) await Task.Delay(50, timeout.Token);
    }
}
