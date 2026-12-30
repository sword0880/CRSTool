using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CRS.DesktopClient.Views;
using CRS.DesktopClient.Views.Pages;
using Wpf.Ui.Controls;

namespace CRS.DesktopClient.Services;

/// <summary>重现历史页、插件页与侧栏折叠的组合，验证实际可见内容互斥。</summary>
internal static class NavigationSurfaceSmokeChecks
{
    internal static async Task RunAsync(MainWindow window, Action<string> capture, bool portfolioLocal = false, bool watchLocal = false, bool hostOnly = false)
    {
        var navigation = (NavigationView)window.FindName("Navigation");
        var surface = (Border)window.FindName("PluginSurface");
        var host = (ContentControl)window.FindName("PluginContent");
        var header = (ContentControl)window.FindName("PluginHeaderContent");
        window.Navigate("history"); await Task.Delay(350);
        var builtIn = Find<NavigationViewContentPresenter>(navigation) ?? throw new InvalidOperationException("没有内置内容容器。");
        if (!builtIn.IsVisible || surface.IsVisible) throw new InvalidOperationException("内置页面未独占显示。");
        var extensions = (NavigationViewItem)window.FindName("ExtensionsGroup");
        var investment = (NavigationViewItem)window.FindName("InvestmentResearchGroup");
        var system = (NavigationViewItem)window.FindName("TasksGroup");
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (!system.MenuItems.OfType<NavigationViewItem>().Any(item => Equals(item.Content, "插件管理")))
        {
            if (wait.Elapsed >= TimeSpan.FromSeconds(15))
            {
                Console.Error.WriteLine($"smoke: plugin navigation timeout elapsedMs={wait.ElapsedMilliseconds}");
                throw new TimeoutException("插件导航尚未初始化。");
            }
            await Task.Delay(100);
        }
        Console.Error.WriteLine($"smoke: plugin navigation ready elapsedMs={wait.ElapsedMilliseconds}");
        if (hostOnly)
        {
            var entry = system.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Content, "插件管理"));
            entry.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, entry));
            await Task.Delay(350);
            window.UpdateLayout();
            if (host.Content is not PluginManagementPage { Rows.Count: 0 } || !surface.IsVisible || builtIn.IsVisible ||
                navigation.MenuItems.OfType<NavigationViewItem>().Any(item => item.Content is "市场研究" or "观点追踪"))
                throw new InvalidOperationException("纯宿主的插件管理或导航异常。");
            Console.Error.WriteLine("smoke: 纯宿主历史页和空插件管理通过");
            return;
        }
        var research = navigation.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Content, "市场研究"));
        if (!Equals(research.Tag, "crs.national-team:national-team-workspace") || research.MenuItems.Count != 0)
            throw new InvalidOperationException("市场研究没有直达研究工作台。");
        // 两个正式插件都提供一级导航。演示扩展不能代替缺失的雪球插件通过验收。
        var opinions = navigation.MenuItems.OfType<NavigationViewItem>()
            .SingleOrDefault(item => Equals(item.Tag, "crs.xueqiu-watch:opinions"))
            ?? throw new InvalidOperationException("未找到雪球观点追踪的一级入口。");
        var screening = investment.MenuItems.OfType<NavigationViewItem>()
            .SingleOrDefault(item => Equals(item.Tag, "crs.equity-research:value-dividend"));
        if ((screening is null) != (investment.Visibility == Visibility.Collapsed))
            throw new InvalidOperationException("投资研究分组可见性与选股插件状态不符。");
        var pages = extensions.MenuItems.OfType<NavigationViewItem>()
            .Concat(investment.MenuItems.OfType<NavigationViewItem>()).Where(item => item.Tag is string)
            .Prepend(opinions).Prepend(research).ToArray();
        var index = 0;
        var portfolioChecked = false;
        foreach (var item in pages)
        {
            var opening = System.Diagnostics.Stopwatch.StartNew();
            item.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, item));
            if (item == opinions && host.Content is FrameworkElement watch)
            {
                var created = opening.ElapsedMilliseconds;
                long loaded = -1;
                watch.Loaded += (_, _) => loaded = opening.ElapsedMilliseconds;
                await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var layout = opening.ElapsedMilliseconds;
                while (!watch.IsEnabled && opening.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(25);
                if (!watch.IsEnabled) throw new TimeoutException("观点追踪首屏未完成");
                Console.Error.WriteLine($"smoke: watch createdMs={created} layoutMs={layout} enabledMs={opening.ElapsedMilliseconds} loadedMs={loaded}");
                if (watchLocal) await CheckWatchOpeningAsync(watch);
            }
            await Task.Delay(350); var original = host.Content;
            if (original is null) throw new InvalidOperationException("实际插件页面未打开。");
            if (item == screening)
            {
                if (original is not FrameworkElement equity || equity.FindName("Stocks") is not System.Windows.Controls.DataGrid ||
                    equity.FindName("Checklist") is not System.Windows.Controls.DataGrid)
                    throw new InvalidOperationException("价值红利清单或人工检查表未挂载。");
                Console.Error.WriteLine("smoke: 价值红利选股页面已挂载");
            }
            if(original is CRS.Plugin.Wpf.IPluginShellHeader provider && !ReferenceEquals(header.Content,provider.HeaderContent))
                throw new InvalidOperationException("插件顶栏未移交窗口，或出现重复菜单。");
            foreach (var expanded in new[] { false, true, false, true })
            {
                window.IsNavigationExpanded = expanded; await Task.Delay(350); window.UpdateLayout();
                var left = surface.TranslatePoint(new Point(), window).X - navigation.TranslatePoint(new Point(), window).X;
                if (!surface.IsVisible || builtIn.IsVisible || !ReferenceEquals(original, host.Content)
                    || Math.Abs(left - (expanded ? navigation.OpenPaneLength : navigation.CompactPaneLength)) > 1)
                    throw new InvalidOperationException("插件页面与历史页重叠，或侧栏切换后内容位置错误。");
                if (!expanded) capture($"plugin-{index}-collapsed");
            }
            if (portfolioLocal && original is FrameworkElement view && view.FindName("PortfolioTab") is TabItem tab)
            {
                await CheckPortfolioAsync(window, view, tab, capture);
                portfolioChecked = true;
            }
            window.Navigate("history"); await Task.Delay(350); window.UpdateLayout();
            if (!builtIn.IsVisible || surface.IsVisible || host.Content is not null || header.Content is not null) throw new InvalidOperationException("返回内置页面后仍有插件遮罩或顶栏。");
            index++;
        }
        if (portfolioLocal && !portfolioChecked) throw new InvalidOperationException("未找到组合追踪页签。");
        var management = system.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Content, "插件管理"));
        Console.Error.WriteLine("smoke: 两个插件折叠/展开互斥通过，打开插件管理");
        management.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, management)); await Task.Delay(350); window.UpdateLayout();
        // 等待侧栏选中项和表格星号列完成布局，避免截取动画中间帧。
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (!system.IsExpanded || !management.IsActive || !management.IsVisible)
            throw new InvalidOperationException("插件管理未在系统管理下展开并选中。");
        var page = host.Content as PluginManagementPage ?? throw new InvalidOperationException("插件表格未打开。");
        Console.Error.WriteLine($"smoke: management rows={page.Rows.Count}, versions={string.Join(',',page.Rows.Select(item=>item.Version))}, oldPageVisible={builtIn.IsVisible}");
        if (page.Rows.Count < 2 || page.Rows.Any(row => row.Version == "未确定") || builtIn.IsVisible)
            throw new InvalidOperationException("插件表格缺少实际版本或仍显示旧页面。");
        var row = page.Rows[0]; var state = row.StateLabel; var action = row.ActionLabel;
        // 保持选中行再截图，覆盖用户反馈的深色选中背景与文字不清晰场景。
        var table = (System.Windows.Controls.DataGrid)page.FindName("PluginTable");
        table.SelectedItem = row; table.Focus();
        row.ToggleCommand.Execute(null);
        if (row.StateLabel != state || row.ActionLabel == action || !row.NextLabel.Contains("重启后生效"))
            throw new InvalidOperationException("启停图标没有准确显示待生效状态。");
        window.UpdateLayout(); capture("plugin-management-pending");
        row.ToggleCommand.Execute(null); // 还原隔离冒烟目录的下次启动设置。
        window.UpdateLayout(); capture("plugin-management");
        var failed = new PluginManagementRow(new("fixture.failure", "保存失败夹具"), (_, _) => throw new IOException(), true);
        failed.ToggleCommand.Execute(null);
        if (!failed.NextLabel.Contains("保存失败") || failed.ActionLabel != "下次启动禁用") throw new InvalidOperationException("保存失败伪装成待生效成功。");
        window.IsNavigationExpanded = false; await Task.Delay(350); window.UpdateLayout();
        if (builtIn.IsVisible || !surface.IsVisible) throw new InvalidOperationException("管理页折叠侧栏后出现历史页。");
        if (!system.IsActive || ((NavigationViewItem)window.FindName("RecordsGroup")).IsActive)
            throw new InvalidOperationException("插件管理折叠后没有保持正确的分类高亮。");
        capture("plugin-management-collapsed");
        window.IsNavigationExpanded = true; window.Navigate("history");
        Console.Error.WriteLine("smoke: 两个真实插件反复折叠/展开、内置页面互斥、管理表格版本及启停图标通过");
    }

    // 仅在显式本机测试中校验真实数据和延迟创建的页面。输出仅含计数，不记录订阅内容。
    private static async Task CheckWatchOpeningAsync(FrameworkElement view)
    {
        async Task Ready()
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!view.IsEnabled && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(25);
            if (!view.IsEnabled) throw new TimeoutException("切换观点追踪页面超时");
            await view.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        var authors = (FrameworkElement)view.FindName("AuthorFilter");
        var options = (Array)authors.GetType().GetProperty("Items")!.GetValue(authors)!;
        var markets = (TabControl)view.FindName("MarketTabs");
        var stockHost = (ContentControl)view.FindName("StockListHost");
        var first = (FrameworkElement)stockHost.Content;
        var stocks = (System.Windows.Controls.ListBox)first.FindName("Stocks");
        var details = (System.Windows.Controls.ListBox)view.FindName("Details");
        var messages = (ContentControl)view.FindName("MessagesHost");
        if (options.Length <= 1 || stocks.Items.Count == 0 || stocks.SelectedItem == null || details.Items.Count == 0 ||
            messages.Content != null || markets.Items.OfType<TabItem>().Skip(1).Any(tab => tab.Tag != null))
            throw new InvalidOperationException("作者、股票或正文未就绪，或隐藏面板已提前创建");
        Console.Error.WriteLine($"smoke: watch authors={options.Length - 1} stocks={stocks.Items.Count} details={details.Items.Count}");
        var selected = stocks.SelectedIndex;
        markets.SelectedIndex = 1;
        await Ready();
        if (ReferenceEquals(first, stockHost.Content)) throw new InvalidOperationException("第二市场未创建");
        markets.SelectedIndex = 0;
        await Ready();
        if (!ReferenceEquals(first, stockHost.Content) || selected != stocks.SelectedIndex)
            throw new InvalidOperationException("市场返回后丢失选择");
        var views = (TabControl)view.FindName("ViewTabs");
        views.SelectedIndex = 1;
        await Ready();
        var panel = messages.Content;
        if (panel == null || !messages.IsVisible) throw new InvalidOperationException("消息面板未打开");
        var dateFilter = Find<System.Windows.Controls.ComboBox>(messages, box =>
            System.Windows.Automation.AutomationProperties.GetName(box) == "最近消息日期范围（北京时间）");
        if (dateFilter is not { IsVisible: true, Text: "今天" })
            throw new InvalidOperationException("最近消息的发布日期未默认选择今天。");
        dateFilter.SelectedIndex = 1;
        await Ready();
        views.SelectedIndex = 0;
        views.SelectedIndex = 1;
        await Ready();
        if (!ReferenceEquals(panel, messages.Content)) throw new InvalidOperationException("消息面板重复创建");
        if (dateFilter.Text != "近7天") throw new InvalidOperationException("切换页签丢失了手动选择的发布日期。");
        views.SelectedIndex = 0;
        Console.Error.WriteLine("smoke: 真实首屏、市场切换、最近消息默认今天及保留手动日期通过");
    }

    // 仅显式的本机验收读取 Worker 状态，不填写凭据，不触发组合验证。
    private static async Task CheckPortfolioAsync(MainWindow window, FrameworkElement view, TabItem tab, Action<string> capture)
    {
        async Task Ready()
        {
            var until = DateTime.UtcNow.AddSeconds(45);
            while (!view.IsEnabled)
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("等待观点追踪加载超时。");
                await Task.Delay(100);
            }
            await Task.Delay(150);
            window.UpdateLayout();
        }
        await Ready();
        tab.IsSelected = true;
        await Ready();
        var portfolio = (FrameworkElement)view.FindName("PortfolioView");
        var stocks = (FrameworkElement)view.FindName("StockView");
        var list = (System.Windows.Controls.ListBox)view.FindName("PortfolioList");
        var tabs = (System.Windows.Controls.TabControl)view.FindName("PortfolioTabs");
        if (!list.IsVisible || !((System.Windows.Controls.TextBlock)view.FindName("PortfolioCount")).Text.Contains("未读"))
            throw new InvalidOperationException("组合工作区加载失败。");
        if (list.Items.Count > 0 && list.SelectedIndex < 0)
        {
            list.SelectedIndex = 0;
            await Ready();
        }
        capture("portfolio");
        if (list.Items.Count > 0)
        {
            if (!tabs.IsVisible) throw new InvalidOperationException("未能读取组合详情。");
            foreach (var index in new[] { 1, 2, 3, 0 })
            {
                tabs.SelectedIndex = index;
                await Ready();
                if (((System.Windows.Controls.Panel)view.FindName("PortfolioBody")).Children.Count == 0)
                    throw new InvalidOperationException("组合详情为空。");
                if (index > 0) capture("portfolio-" + new[] { "", "holdings", "nav", "sync" }[index]);
                if (index == 1)
                {
                    var body = (System.Windows.Controls.Panel)view.FindName("PortfolioBody");
                    var related = body.Children.OfType<System.Windows.Controls.Grid>()
                        .SelectMany(row => row.Children.OfType<ButtonBase>()).FirstOrDefault();
                    if (related?.Tag is not string code) continue;
                    related.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, related));
                    await Ready();
                    var search = (System.Windows.Controls.TextBox)view.FindName("PortfolioSearch");
                    if (search.Text != code || list.Items.Count == 0 || tabs.SelectedIndex != 1)
                        throw new InvalidOperationException("按持仓检索未保留当前页签。");
                    capture("portfolio-related");
                    var clear = (ButtonBase)view.FindName("ClearPortfolioButton");
                    clear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, clear));
                    await Ready();
                    if (search.Text.Length != 0 || !tabs.IsVisible) throw new InvalidOperationException("持仓检索清除失败。");
                    Console.Error.WriteLine("smoke: 按持仓证券查找组合、返回清单通过");
                }
            }
            var back = (ButtonBase)view.FindName("PortfolioBack");
            portfolio.Width = 650;
            await Ready();
            if (!back.IsVisible || list.IsVisible) throw new InvalidOperationException("窄屏详情显示错误。");
            capture("portfolio-narrow");
            back.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, back));
            await Ready();
            if (back.IsVisible || !list.IsVisible) throw new InvalidOperationException("窄屏返回组合列表失败。");
            list.SelectedIndex = 0;
            await Ready();
            portfolio.ClearValue(FrameworkElement.WidthProperty);
            await Ready();
            if (!list.IsVisible || !tabs.IsVisible) throw new InvalidOperationException("恢复双栏失败。");
            if (view.FindName("AsOfDate") != null || view.FindName("PortfolioFilter") != null ||
                view.FindName("PortfolioSearch") is not System.Windows.Controls.TextBox { IsVisible: true })
                throw new InvalidOperationException("组合筛选区异常。");
            Console.Error.WriteLine("smoke: 组合四个页签、窄屏返回列表与重新选中通过");
        }
        var markets = (TabControl)view.FindName("PortfolioMarkets");
        if (!markets.Items.Cast<string>().SequenceEqual(new[] { "全部", "A股", "港股", "美股" }) ||
            view.FindName("ArchiveToggle") != null) throw new InvalidOperationException("组合市场或归档入口异常。");
        foreach (var index in new[] { 1, 2, 3, 0 })
        {
            markets.SelectedIndex = index;
            await Ready();
            var count = ((System.Windows.Controls.TextBlock)view.FindName("PortfolioCount")).Text;
            if (!count.StartsWith(index == 0 ? "我的组合" : (string)markets.SelectedItem) || tabs.IsVisible != (list.Items.Count > 0))
                throw new InvalidOperationException("组合市场切换后清单与详情不一致。");
        }
        Console.Error.WriteLine("smoke: 组合市场分类和清单切换通过");
        if (new[] { "LoginButton", "AuthorsButton", "PortfolioLoginButton", "StockVisibilityButton", "DiagnosticToggle" }
            .Any(name => view.FindName(name) != null))
            throw new InvalidOperationException("仍存在分散的雪球设置入口。");
        var gear = (ButtonBase)view.FindName("WatchSettings");
        _ = window.Dispatcher.InvokeAsync(() => gear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, gear)));
        var deadline = DateTime.UtcNow.AddSeconds(45);
        Window? dialog;
        while ((dialog = window.OwnedWindows.OfType<Window>().FirstOrDefault(w => w.Title == "雪球设置")) == null)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("无法打开雪球设置。");
            await Task.Delay(100);
        }
        try
        {
            var body = (FrameworkElement)dialog.FindName("SettingsBody");
            var nav = (System.Windows.Controls.TreeView)dialog.FindName("SectionNavigation");
            var search = (System.Windows.Controls.TextBox)dialog.FindName("SectionSearchBox");
            var items = nav.Items.OfType<System.Windows.Controls.TreeViewItem>()
                .SelectMany(x => x.Items.OfType<System.Windows.Controls.TreeViewItem>()).ToArray();
            async Task LoadedSection(string title)
            {
                var until = DateTime.UtcNow.AddSeconds(45);
                do
                {
                    await Task.Delay(100);
                    if (DateTime.UtcNow > until) throw new TimeoutException($"等待雪球设置分类超时 {title}");
                } while (!body.IsEnabled || ((System.Windows.Controls.TextBlock)dialog.FindName("Heading")).Text != title);
                dialog.UpdateLayout();
            }
            if (items.Length != 7) throw new InvalidOperationException("雪球设置分类不完整。");
            await LoadedSection("组合管理");
            if (!((FrameworkElement)dialog.FindName("PortfolioCode")).IsVisible ||
                !((FrameworkElement)dialog.FindName("ImportPortfolioFile")).IsVisible ||
                !((FrameworkElement)dialog.FindName("DestinationGroup")).IsVisible)
                throw new InvalidOperationException("缺少组合添加、Excel 导入或分组入口。");
            capture("portfolio-manager");
            var scope = (System.Windows.Controls.ComboBox)dialog.FindName("ManageScope");
            foreach (var archived in new[] { true, false })
            {
                scope.SelectedIndex = archived ? 1 : 0;
                dialog.UpdateLayout();
                if (((FrameworkElement)dialog.FindName("ArchiveSelected")).IsVisible == archived ||
                    ((FrameworkElement)dialog.FindName("RestoreArchived")).IsVisible != archived ||
                    ((FrameworkElement)dialog.FindName("DeleteArchived")).IsVisible != archived)
                    throw new InvalidOperationException("组合归档管理操作显示异常。");
            }
            items.Single(x => Equals(x.Header, "雪球登录")).IsSelected = true;
            await LoadedSection("雪球登录");
            if (Find<System.Windows.Controls.PasswordBox>(dialog) is not { } password || password.SecurePassword.Length > 0)
                throw new InvalidOperationException("登录表单缺失或回填了凭据。");
            capture("portfolio-settings");
            search.Text = "不存在的分类";
            if (!((FrameworkElement)dialog.FindName("NoMatches")).IsVisible)
                throw new InvalidOperationException("缺少空搜索提示。");
            search.Text = "频率";
            await LoadedSection("后台采集");
            await Task.Delay(250);
            var form = (ContentControl)dialog.FindName("FormHost");
            if (Find<System.Windows.Controls.TextBox>(form) is not { } interval)
                throw new InvalidOperationException("采集表单缺失。");
            capture("portfolio-collection");
            var original = interval.Text;
            interval.Text = "123";
            var toggle = (ButtonBase)dialog.FindName("ToggleSettingsNavigation");
            var width = form.ActualWidth;
            foreach (var expanded in new[] { false, true })
            {
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));
                dialog.UpdateLayout();
                if (!toggle.IsVisible || nav.IsVisible != expanded || search.IsVisible != expanded ||
                    search.Text != "频率" || !interval.IsVisible || interval.Text != "123" ||
                    (!expanded && form.ActualWidth <= width + 100))
                    throw new InvalidOperationException("雪球目录收展未保留分类、检索和草稿。");
            }
            search.Clear();
            foreach (var title in new[] { "作者管理", "股票显示", "原帖浏览器", "组合接口诊断", "后台采集" })
            {
                items.Single(x => Equals(x.Header, title)).IsSelected = true;
                await LoadedSection(title);
                if (title is "作者管理" or "股票显示")
                {
                    if (Find<System.Windows.Controls.DataGrid>(form) is not { IsVisible: true, ActualHeight: > 60 })
                        throw new InvalidOperationException($"{title}没有内嵌可用的表格。");
                    capture(title == "作者管理" ? "author-management" : "stock-visibility");
                }
                if (title == "原帖浏览器")
                {
                    if (Find<System.Windows.Controls.CheckBox>(form) == null) throw new InvalidOperationException("浏览器选项缺失。");
                    capture("portfolio-browser");
                }
                if (title != "组合接口诊断") continue;
                var state = (System.Windows.Controls.TextBlock)dialog.FindName("PortfolioState");
                var records = (ItemsControl)dialog.FindName("PortfolioHistory");
                if (!((FrameworkElement)dialog.FindName("PortfolioVerify")).IsVisible ||
                    state.Text.Contains("无法确认") || state.Text.Contains("升级") || state.Text.Contains("正在读取"))
                    throw new InvalidOperationException("组合诊断状态异常。");
                Console.Error.WriteLine($"smoke: {state.Text}，历史记录 {records.Items.Count} 条");
                capture("portfolio-diagnostics");
            }
            if (interval.Text != "123" || !interval.IsVisible) throw new InvalidOperationException("切换丢失未保存的输入。");
            interval.Text = original;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));
            Console.Error.WriteLine("smoke: 雪球设置七个分类、关键词搜索、保留草稿和只读诊断通过");
        }
        finally { dialog.Close(); }
        await Ready();
        if (view.TryFindResource("CRS.Preferences.Read.v1") is not Func<string,CancellationToken,Task<string?>> read ||
            await read("settings.navigation.collapsed", default) != "1")
            throw new InvalidOperationException("插件未通过宿主偏好接口保存目录状态。");
        Console.Error.WriteLine("smoke: 雪球设置收展偏好经宿主隔离保险库回读通过");
        ((System.Windows.Controls.TabControl)view.FindName("ViewTabs")).SelectedIndex = 0;
        await Ready();
        if (portfolio.IsVisible || !stocks.IsVisible) throw new InvalidOperationException("未正确返回标的跟踪。");
        Console.Error.WriteLine("smoke: 组合追踪、统一设置窗口、返回标的跟踪通过");
    }

    private static T? Find<T>(DependencyObject parent, Predicate<T>? matches = null) where T : DependencyObject
    {
        if (parent is T match && (matches == null || matches(match))) return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (Find(VisualTreeHelper.GetChild(parent, index), matches) is { } child) return child;
        return null;
    }
}
