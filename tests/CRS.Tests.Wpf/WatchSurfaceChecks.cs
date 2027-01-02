using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CRS.Plugins.XueqiuWatch.Core;

internal static class WatchSurfaceChecks
{
    internal static async Task RunAsync(string path,string directory)
    {
        Directory.CreateDirectory(directory);
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var plugin=Assembly.LoadFrom(Path.GetFullPath(path));
        Type Plugin(string name)=>plugin.GetType("CRS.Plugins.XueqiuWatch.Wpf."+name,true)!;
        var type=Plugin("MarketStockSection");
        var section=(UserControl)Activator.CreateInstance(type)!;
        section.Background=(Brush)section.FindResource("BrandCanvasBrush");
        var window=new Window { Width=360,Height=480,Content=section,Opacity=0,ShowInTaskbar=false,ShowActivated=false };
        var stocks=(ListBox)section.FindName("Stocks");
        var more=(Button)section.FindName("LoadMoreButton");
        var rows=Enumerable.Range(0,100).Select(i=>new StockSummary(new Security("港股",$"{i:D5}",
            $"合成标的 {i} · 较长的证券名称用于验证省略提示","样本"),0,0,0,0,DateTimeOffset.UtcNow){Mentions=10000+i}).ToArray();
        WatchOverview Data(StockSummary[] items,bool allow=true)=>new(items,[],101,0,null,null,null){StockVisibilitySupported=allow};
        void Show(StockSummary[] items,bool allow)
        {
            type.GetMethod("ShowStocks",flags)!.Invoke(section,[items,items.Length,Data(items,allow),items.FirstOrDefault()]);
            window.UpdateLayout();
        }
        var hidden=0;
        type.GetEvent("StockHidden",flags)!.GetAddMethod(true)!.Invoke(section,[new Action<Security>(_=>hidden++)]);
        window.Show();
        Show(rows,true);
        ListBoxItem First()=>(ListBoxItem)stocks.ItemContainerGenerator.ContainerFromIndex(0);
        var menu=First().ContextMenu ?? throw new Exception("缺少股票菜单");
        var cmd=(MenuItem)menu.Items[0];
        cmd.DataContext=rows[0];
        cmd.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        if(hidden!=1) throw new Exception("允许隐藏时未收到操作");
        Show(rows,false);
        cmd.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        if(hidden!=1 || First().ContextMenu!=null) throw new Exception("后台不再支持隐藏时旧菜单仍能发出操作");
        Show([rows[1]],true);
        cmd.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        if(hidden!=1) throw new Exception("刷新后仍能对原批次中的旧行发出操作");
        Show(rows,true);
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,"stocks",()=>
        {
            if(!more.IsVisible || stocks.SelectedIndex!=0 || stocks.ItemContainerGenerator.ContainerFromIndex(99)!=null ||
                AutomationProperties.GetName(First())!=rows[0].Security.Name) throw new Exception("股票清单状态错误");
        });
        type.GetMethod("AppendStocks",flags)!.Invoke(section,[Data([rows[0]])]);
        if(stocks.Items.Count!=100 || more.IsVisible)throw new Exception("追加去重或末页状态错误");
        Show([],false);
        if(!((TextBlock)section.FindName("EmptyMessage")).IsVisible)throw new Exception("缺少空清单反馈");
        window.Close();

        // 已取消会话必须在初始化 WebView2 环境和请求凭据之前停止。
        Window CreateBrowser(CancellationToken token) => (Window)Activator.CreateInstance(Plugin("PostBrowser"),flags,null,
            [null,"https://xueqiu.com/123456/987654",Activator.CreateInstance(Plugin("WorkerWatchClient"),true),Array.Empty<string>(),token],null)!;
        var browser = CreateBrowser(new CancellationToken(true));
        browser.Opacity=0;
        browser.ShowActivated=false;
        browser.Width=420;
        browser.Height=300;
        ((Panel)browser.Content).Background=browser.Background;
        browser.Show();
        await browser.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
        await WorkspaceWindowChecks.CheckCompactDpiAsync(browser,directory,"cancelled-browser",()=>
        {
            var status=WatchEditorChecks.Elements<TextBlock>(browser).Single(t=>t.Text.Contains("会话已结束"));
            var buttons=WatchEditorChecks.Elements<Button>(browser).ToArray();
            if (AutomationProperties.GetLiveSetting(status)!=AutomationLiveSetting.Polite ||
                buttons.Length!=2 || buttons.Any(b=>b.IsEnabled)) throw new Exception("失效会话仍允许打开原帖");
            if (!buttons.Select(AutomationProperties.GetName).SequenceEqual(new[]{"后退","刷新"}) ||
                buttons.Any(b => !b.IsTabStop || !b.Focusable || b.ActualWidth < 32 || b.ActualHeight < 32 ||
                    !ToolTipService.GetShowOnDisabled(b) || !Equals(b.ToolTip,AutomationProperties.GetName(b)) ||
                    b.Style != browser.FindResource("UiToolbarIconButton") || b.Content is not Wpf.Ui.Controls.SymbolIcon))
                throw new Exception("原帖导航图标、样式或可访问属性异常");
        });
        browser.Close();

        // 仅模拟导航按钮已启用，不加载 WebView2 环境。取消来自后台线程，必须在 UI 线程生效。
        using var session = new CancellationTokenSource();
        var pending = CreateBrowser(session.Token);
        var content = (DockPanel)pending.Content;
        var actions = ((StackPanel)content.Children[0]).Children.OfType<Button>().ToArray();
        foreach (var action in actions) action.IsEnabled = true;
        await Task.Run(session.Cancel);
        await pending.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
        Plugin("PostBrowser").GetMethod("ShowStatus",flags)!.Invoke(pending,["正在加载页面…"]);
        if (actions.Length != 2 || actions.Any(b=>b.IsEnabled) || content.Children[2].Visibility != Visibility.Collapsed ||
            !((TextBlock)content.Children[1]).Text.Contains("会话已结束"))
            throw new Exception("后台撤销后仍可导航或过期回调覆盖状态");
        pending.Close();
        Console.WriteLine("PASS 原帖导航图标、预取消与跨线程撤销、过期反馈隔离");
    }
}
