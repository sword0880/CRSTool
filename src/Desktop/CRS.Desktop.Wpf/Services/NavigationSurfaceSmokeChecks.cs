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
    internal static async Task RunAsync(MainWindow window, Action<string> capture, bool portfolioLocal = false)
    {
        var navigation = (NavigationView)window.FindName("Navigation");
        var surface = (Border)window.FindName("PluginSurface");
        var host = (ContentControl)window.FindName("PluginContent");
        var header = (ContentControl)window.FindName("PluginHeaderContent");
        window.Navigate("history"); await Task.Delay(350);
        var builtIn = Find<NavigationViewContentPresenter>(navigation) ?? throw new InvalidOperationException("没有内置内容容器。");
        if (!builtIn.IsVisible || surface.IsVisible) throw new InvalidOperationException("内置页面未独占显示。");
        var extensions = (NavigationViewItem)window.FindName("ExtensionsGroup");
        var system = (NavigationViewItem)window.FindName("TasksGroup");
        var until = CRS.Timing.BeijingClock.Now.AddSeconds(15);
        while (!system.MenuItems.OfType<NavigationViewItem>().Any(item => Equals(item.Content, "插件管理")))
        { if (CRS.Timing.BeijingClock.Now > until) throw new TimeoutException("插件导航尚未初始化。"); await Task.Delay(100); }
        var research = navigation.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Content, "市场研究"));
        if (!Equals(research.Tag, "crs.national-team:national-team-workspace") || research.MenuItems.Count != 0)
            throw new InvalidOperationException("市场研究没有直达研究工作台。");
        var pages = extensions.MenuItems.OfType<NavigationViewItem>().Where(item => item.Tag is string).Prepend(research).ToArray();
        if (pages.Length < 2) throw new InvalidOperationException("导航回归需要发行包中的两个实际插件。");
        var index = 0;
        var portfolioChecked = false;
        foreach (var item in pages)
        {
            item.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, item));
            await Task.Delay(350); var original = host.Content;
            if (original is null) throw new InvalidOperationException("实际插件页面未打开。");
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
        capture("plugin-management-collapsed");
        window.IsNavigationExpanded = true; window.Navigate("history");
        Console.Error.WriteLine("smoke: 两个真实插件反复折叠/展开、内置页面互斥、管理表格版本及启停图标通过");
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
            Console.Error.WriteLine("smoke: 组合四个页签、窄屏返回列表与重新选中通过");
        }
        var toggle = (ButtonBase)view.FindName("DiagnosticToggle");
        toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));
        await Ready();
        var state = (System.Windows.Controls.TextBlock)view.FindName("PortfolioState");
        var login = (System.Windows.Controls.TextBlock)view.FindName("PortfolioLogin");
        var records = (ItemsControl)view.FindName("PortfolioHistory");
        if (!portfolio.IsVisible || stocks.IsVisible || ((FrameworkElement)view.FindName("MessagesHost")).IsVisible ||
            !((FrameworkElement)view.FindName("PortfolioVerify")).IsVisible || !((FrameworkElement)view.FindName("PortfolioLoginButton")).IsVisible ||
            login.Text == "登录状态待确认" || state.Text.Contains("无法确认") || state.Text.Contains("升级"))
            throw new InvalidOperationException("组合页状态或布局异常。");
        Console.Error.WriteLine($"smoke: {login.Text}，{state.Text}，历史记录 {records.Items.Count} 条");
        capture("portfolio-diagnostics");
        var gear = (ButtonBase)view.FindName("WatchSettings");
        gear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, gear));
        var menu = gear.ContextMenu ?? throw new InvalidOperationException("未打开观点追踪设置。");
        var entry = menu.Items.OfType<System.Windows.Controls.MenuItem>().Single(x => Equals(x.Header, "雪球登录设置"));
        menu.IsOpen = false;
        entry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent, entry));
        var deadline = DateTime.UtcNow.AddSeconds(35);
        while (true)
        {
            await Task.Delay(100);
            var dialog = window.OwnedWindows.OfType<Window>().FirstOrDefault(w => w.Title == "雪球登录设置");
            if (dialog != null)
            {
                var hasInput = Find<System.Windows.Controls.PasswordBox>(dialog) != null;
                dialog.Close();
                if (!hasInput) throw new InvalidOperationException("缺少登录输入框。");
                break;
            }
            if (DateTime.UtcNow > deadline) throw new TimeoutException("无法从设置菜单打开雪球登录。");
        }
        await Ready();
        ((System.Windows.Controls.TabControl)view.FindName("ViewTabs")).SelectedIndex = 0;
        await Ready();
        if (portfolio.IsVisible || !stocks.IsVisible) throw new InvalidOperationException("未正确返回标的跟踪。");
        Console.Error.WriteLine("smoke: 组合追踪、常驻登录菜单、登录窗口、返回标的跟踪通过");
    }

    private static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (Find<T>(VisualTreeHelper.GetChild(parent, index)) is { } child) return child;
        return null;
    }
}
