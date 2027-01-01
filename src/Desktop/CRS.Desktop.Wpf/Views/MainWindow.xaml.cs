using System.ComponentModel;
using CRS.DesktopClient.Services;
using CRS.Plugin.Wpf;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views.Pages;
using CRS.DesktopClient.Views.Pages.AI;
using Wpf.Ui.Controls;
using Microsoft.Extensions.Logging;
namespace CRS.DesktopClient.Views;
/// <summary>导航壳只管理页面缓存和窗口生命周期。</summary>
public partial class MainWindow : FluentWindow
{
    private const string MarketResearchRoute = "crs.national-team:national-team-workspace";
    private bool forceClose;
    private Task closeCleanup = Task.CompletedTask;
    internal Task CloseCleanup => closeCleanup;
    private CRS.PluginHost.PluginRuntime? plugins;
    private CRS.PluginHost.IPluginHotSwapHost? pluginHotSwapHost;
    private readonly CancellationTokenSource taskPageLifetime=new();
    private BackgroundServiceViewModel? backgroundServiceModel;
    private BackgroundServicePage? taskCenterPage;
    private Task? pluginStartup;
    private System.Windows.UIElement? builtInContent;
    private readonly List<NavigationViewItem> pluginItems = [];
    private string? activeHostedPluginId;
    private string? hotSwitchingPluginId;
    private readonly PageProvider pageProvider;
    private static readonly Dictionary<string,IReadOnlySet<string>> startupEnablement=[];
    internal Action<SettingsWindow>? ShowSettings {get;set;}
    public event Action? LockRequested;
    private void OnLock(object sender,System.Windows.RoutedEventArgs e){CloseCompactNavigation();LockRequested?.Invoke();}
    /// <summary>安全锁定独立于普通关闭，取消请求、清空令牌并解除敏感页面引用。</summary>
    public void PrepareLock(SettingsWindow? restoring=null)
    {
        forceClose=true;CloseCompactNavigation();
        if(DataContext is ShellViewModel activeShell)activeShell.StatusBar.Stop();
        taskPageLifetime.Cancel();
        plugins?.Cancel(); HidePlugin();
        // 换手机限制会话与系统锁屏可能先后触发，已清理窗口应允许重复关闭。
        if(DataContext is not ShellViewModel shell) return;
        foreach(var settings in OwnedWindows.OfType<SettingsWindow>().ToArray())
            if(settings!=restoring) settings.AbortForLock();
        shell.Settings?.Cleanup.StopTaskMonitoring();
        shell.Settings?.ClearSecurityInputs();
        shell.Reports.ClearSensitiveInputs(); // 锁定也清空导出密码，不能随页面缓存继续保留。
        shell.Accounts.ClearForLock();
        shell.Performance.ClearForLock(); // 绩效与税务同样属于敏感会话，锁定时取消并清理。
        shell.Dashboard.ClearForLock();
        CloseAiForLock(shell);
        shell.State.UseCases.EndSession(); shell.Import.CancelCommand.Execute(null); shell.History.CancelOperationCommand.Execute(null);
        shell.Import.Token=""; shell.State.Clear(); DataContext=null;
    }
    public static readonly IReadOnlyDictionary<string, Type> PageTypes = new Dictionary<string, Type>
    {
        ["dashboard"] = typeof(DashboardPage), ["import"] = typeof(ImportPage), ["trades"] = typeof(TradesPage),
        ["fifo"] = typeof(FifoPage), ["rates"] = typeof(ExchangeRatesPage), ["tax"] = typeof(TaxCalculationPage),
        ["review"] = typeof(ReconciliationPage), ["reports"] = typeof(ReportsPage), ["history"] = typeof(HistoryPage),
        ["accounts"] = typeof(InvestmentAccountsPage), ["performance"] = typeof(PerformancePage), ["ai-history"] = typeof(AiChatHistoryPage)
    };
    private readonly Action<bool> saveNavigationPreference;

    public MainWindow(ShellViewModel shell,bool startWorkspace=true)
        : this(shell, startWorkspace, ReadNavigationPreference, SaveNavigationPreference) { }

    // 合成窗口使用独立的偏好存储，避免读取或覆盖当前 Windows 用户的真实选择。
    internal MainWindow(ShellViewModel shell, bool startWorkspace, Func<bool?> readPane, Action<bool> savePane)
    {
        saveNavigationPreference = savePane;
        InitializeComponent(); StartupWindowSizing.Attach(this); DataContext = shell;
        pageProvider = new(shell);
        Navigation.SetPageProviderService(pageProvider);
        InitializeAiAssistant(shell);
        shell.NavigateRequested += page =>
        {
            if (page == "worker-health") _ = NavigateWorkerHealthAsync();
            else Navigate(page);
        };
        if(startWorkspace)Loaded += (_, _) => Navigate("dashboard"); Closing += OnClosing;
        // 子菜单也要接回普通页面，避免插件遮罩挡住切换后的业务内容。
        foreach(var item in NavigationEntries().Where(x=>x.TargetPageType is not null)) item.Click+=(_,_)=>HidePlugin();
        foreach(var item in Navigation.FooterMenuItems.OfType<NavigationViewItem>().Where(x=>x.TargetPageType is not null)) item.Click+=(_,_)=>HidePlugin();
        InitializeCompactNavigation();
        if (readPane() is bool expanded) IsNavigationExpanded = expanded;
        // 首次测量前尚无选中页面，折叠侧栏不能为内联子菜单预留高度。
        RecordsGroup.IsExpanded = Navigation.IsPaneOpen;
        if(startWorkspace)Loaded+=(_,_)=>{shell.StatusBar.Start(taskPageLifetime.Token);shell.Settings?.Cleanup.StartTaskMonitoring(taskPageLifetime.Token);pluginStartup=StartPluginsAsync();};
        Closed+=(_,_)=>closeCleanup=CleanupClosedWorkspaceAsync(shell);
    }

    private async Task CleanupClosedWorkspaceAsync(ShellViewModel shell)
    {
        shell.Accounts.ClearForLock();
        forceClose=true;shell.StatusBar.Stop();shell.Settings?.Cleanup.StopTaskMonitoring();taskPageLifetime.Cancel();
        ClearPluginHeader();PluginContent.Content=null;ExtensionsGroup.MenuItems.Clear();
        InvestmentResearchGroup.MenuItems.Clear();
        foreach (var item in pluginItems)
        {
            Navigation.MenuItems.Remove(item);
            TasksGroup.MenuItems.Remove(item);
        }
        pluginItems.Clear();
        if(plugins is not null)await plugins.DisposeAsync();
    }
    /// <summary>扩展页与内置页互斥显示；隐藏原内容但保留布局，避免收窄侧栏露出旧页面。</summary>
    private void ShowHostedPage(System.Windows.UIElement page, string? pluginId = null)
    {
        Navigation.ApplyTemplate();
        builtInContent??=FindNavigationContent(Navigation)??throw new InvalidOperationException("导航内容容器未初始化。");
        builtInContent.Visibility=System.Windows.Visibility.Hidden;
        CurrentNavigationPath.Text = string.Empty;
        ClearPluginHeader();PluginContent.Content=page;SetPluginHeader(page);activeHostedPluginId=pluginId;
        PluginSurface.Visibility=System.Windows.Visibility.Visible;
    }
    private void HidePlugin()
    {
        ClearPluginHeader();PluginContent.Content=null;PluginSurface.Visibility=System.Windows.Visibility.Collapsed;activeHostedPluginId=null;
        if(builtInContent is not null)builtInContent.Visibility=System.Windows.Visibility.Visible;
    }
    /// <summary>按公开控件类型定位内容区，不依赖主题模板的私有字段和元素名称。</summary>
    private static System.Windows.UIElement? FindNavigationContent(System.Windows.DependencyObject parent)
    {
        if(parent is NavigationViewContentPresenter content)return content;
        for(var index=0;index<System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);index++)
            if(FindNavigationContent(System.Windows.Media.VisualTreeHelper.GetChild(parent,index)) is { } child)return child;
        return null;
    }
    private async Task StartPluginsAsync()
    {
        var loading = System.Diagnostics.Stopwatch.StartNew();
        Composition.DesktopComposition.Log.LogDebug("开始加载桌面插件");
        // 登录后才建立插件会话；启停快照冻结到进程启动，重新解锁不提前应用禁用设置。
        var root=System.IO.Path.Combine(AppContext.BaseDirectory,"Plugins");
        var smoke=Environment.GetCommandLineArgs().Contains("--smoke-test");
        var storage=smoke
            ?System.IO.Path.Combine(System.IO.Path.GetTempPath(),"CRS.Plugin-smoke",Guid.NewGuid().ToString("N"))
            :System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CRS","plugins");
        try
        {
            // 插件启动前验证视觉资源契约，阻止缺失资源的皮肤进入工作区。
            PluginUiResources.Validate(System.Windows.Application.Current.Resources);
            if(!startupEnablement.TryGetValue(storage,out var enablement)) startupEnablement[storage]=enablement=CRS.PluginHost.PluginRuntime.ReadStartupEnablement(storage);
            desktopPluginUpdates = !smoke && System.Windows.Application.Current is App app ? app.GetDesktopPluginUpdates(storage) : null;
            DesktopDiagnostics.LoadPhase("", "检查资源与配置", loading.ElapsedMilliseconds, null);
            async Task RefreshBeforeLoadAsync(CancellationToken token)
            {
                if (desktopPluginUpdates is null) return;
                // Refresh the administrator feed before loading plugin code. Offline startup keeps the last verified cache.
                using var revocationTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                revocationTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var refresh = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await DesktopPluginReleaseService.Shared.RefreshRevocationsAsync(desktopPluginUpdates.Values, revocationTimeout.Token);
                    DesktopDiagnostics.LoadPhase("", "刷新撤销目录", refresh.ElapsedMilliseconds, null);
                }
                catch (Exception error) when (error is System.Net.Http.HttpRequestException or System.IO.IOException or System.IO.InvalidDataException or
                    System.Text.Json.JsonException or OperationCanceledException)
                {
                    DesktopDiagnostics.LoadPhase("", "刷新撤销目录", refresh.ElapsedMilliseconds, error);
                    if (!token.IsCancellationRequested)
                        Composition.DesktopComposition.Log.LogWarning("插件撤销目录刷新失败，沿用已验证缓存 类别={Category:l}",
                            DesktopDiagnostics.Category(error.GetType().Name));
                }
            }
            plugins=new(root,storage,enablement,ValidatePluginPageAsync,DesktopUpdateService.CurrentVersion,desktopPluginUpdates)
                { BeforeFirstPluginLoadAsync = RefreshBeforeLoadAsync, ObserveLoad = DesktopDiagnostics.LoadPhase,
                    ObservePage = DesktopDiagnostics.PageSample };
            pluginHotSwapHost=plugins;
            await plugins.StartAsync();
            if(forceClose) {await plugins.DisposeAsync();return;}
            var registering = System.Diagnostics.Stopwatch.StartNew();
            foreach(var page in plugins.Pages) RegisterHostedPluginNavigation(page);
            DesktopDiagnostics.LoadPhase("", "挂载菜单", registering.ElapsedMilliseconds, null);
            DesktopDiagnostics.Plugins(plugins.Statuses, loading.ElapsedMilliseconds);
            ReportStartup(plugins.Statuses);
            var management=CreateMenuItem("插件管理",SymbolRegular.Settings24);management.ToolTip="插件启停在下次启动时生效";
            management.Click+=(_,_)=>{OpenNavigationGroup(TasksGroup);ShowPluginManagement();};RegisterNavigationLeaf(management);pluginItems.Add(management);TasksGroup.MenuItems.Add(management);
            _ = MonitorDesktopPluginUpdatesAsync();
        }
        catch(Exception error)
        {
            if (forceClose) return;
            Composition.DesktopComposition.LogFailure("启动插件宿主", error);
            ReportStartup(null);
            System.Windows.MessageBox.Show(this,"插件宿主不可用，现有工作区可继续使用；类别："+error.GetType().Name,"插件状态");
        }

        void ReportStartup(IEnumerable<CRS.PluginHost.PluginStatus>? statuses)
        {
            if (smoke || System.Windows.Application.Current is not App runningApp) return;
            runningApp.ReportStartupPlugins(statuses);
            SetValue(DesktopStartupDetailProperty, runningApp.StartupDetail);
        }
    }
    private const string WatchPlugin = "crs.xueqiu-watch";
    private const string WatchRoute = WatchPlugin + ":opinions";
    private bool showingMentions;

    // 宿主按当前路由获取能力。只传递已按批次裁剪的快照，不把另一个插件的类型放入合约。
    private System.Windows.FrameworkElement? OpenMentionView(string snapshot)
    {
        if (forceClose || showingMentions || hotSwitchingPluginId == WatchPlugin ||
            activeHostedPluginId != "crs.equity-research") return null;
        var page = plugins?.Pages.SingleOrDefault(p=>p.Route == WatchRoute);
        if (page == null) return null;
        var provider = page.Contribution.CreateView();
        if (provider.Resources["CRS.StockMentions.Create.v1"] is not
            Func<string, Action, System.Windows.FrameworkElement> build) return null;
        var content = build(snapshot, () =>
        {
            if (!showingMentions || forceClose || hotSwitchingPluginId == WatchPlugin) return;
            var current = plugins?.Pages.SingleOrDefault(p=>p.Route == WatchRoute);
            if (current == null) return;
            var live = current.Contribution.CreateView();
            if (live.Resources["CRS.StockMentions.Live.v1"] is not Action<string> select) return;
            select(snapshot);
            ShowHostedPage(live, WatchPlugin);
            var item = pluginItems.FirstOrDefault(i=>Equals(i.Tag, WatchRoute));
            if (item != null) SetActiveNavigationItem(item);
        });
        showingMentions = true;
        content.Unloaded += (_,_)=>showingMentions=false;
        return content;
    }

    private void RegisterHostedPluginNavigation(CRS.PluginHost.HostedPage page)
    {
        if (!page.Contribution.ShowInNavigation) return;
        var route = page.Route;
        var pluginId = page.PluginId;
        var research = route == MarketResearchRoute;
        var direct = research || pluginId == "crs.xueqiu-watch";
        var group = pluginId == "crs.equity-research" ? InvestmentResearchGroup : ExtensionsGroup;
        var item = research ? CreateMenuItem("市场研究", SymbolRegular.Search24) : CreateMenuItem(page.Contribution.Title, SymbolRegular.Apps24);
        item.Tag = route; item.ToolTip = page.Contribution.Title;
        item.Click += (_, _) =>
        {
            if (hotSwitchingPluginId == pluginId || forceClose) return;
            try
            {
                Dispatcher.VerifyAccess(); PluginUiResources.Validate(System.Windows.Application.Current.Resources);
                // Resolve by route, never retain a delegate or page from the previous session.
                var current = plugins?.Pages.SingleOrDefault(p => p.Route == route);
                if (current is null)
                {
                    Composition.DesktopComposition.Log.LogWarning("插件页面未注册 插件={Plugin:l}", DesktopDiagnostics.PluginId(pluginId));
                    return;
                }
                OpenNavigationGroup(direct ? null : group);
                DesktopDiagnostics.Page(DesktopDiagnostics.PluginId(pluginId));
                var opening = System.Diagnostics.Stopwatch.StartNew();
                var view = current.Contribution.CreateView();
                // 页级可选端口仅用 BCL 委托，旧插件和旧宿主都无需同步升级契约程序集。
                if (DataContext is ShellViewModel { PluginPreferences: { } bind })
                {
                    var preferences = bind(pluginId);
                    view.Resources["CRS.Preferences.Read.v1"] = (Func<string,CancellationToken,Task<string?>>)preferences.ReadAsync;
                    view.Resources["CRS.Preferences.Write.v1"] = (Func<string,string,CancellationToken,Task>)preferences.WriteAsync;
                }
                if (pluginId == "crs.equity-research")
                    view.Resources["CRS.StockMentions.Host.v1"] = (Func<string,System.Windows.FrameworkElement?>)OpenMentionView;
                ShowHostedPage(view, pluginId);
                Composition.DesktopComposition.Log.LogDebug("插件页面已打开 插件={Plugin:l} 耗时毫秒={ElapsedMs}",
                    DesktopDiagnostics.PluginId(pluginId), opening.ElapsedMilliseconds);
            }
            catch (Exception error) when (CRS.PluginHost.PluginRuntime.IsRecoverableUiFailure(error))
            {
                HidePlugin();
                Composition.DesktopComposition.LogRuntimeFailure("PluginOpen", error, pluginId);
                System.Windows.MessageBox.Show(this, "插件页面无法打开，其他页面仍可使用。", "插件状态");
            }
        };
        RegisterNavigationLeaf(item); pluginItems.Add(item);
        if (direct) Navigation.MenuItems.Insert(Navigation.MenuItems.IndexOf(ExtensionsGroup), item);
        else { group.MenuItems.Add(item); group.Visibility = System.Windows.Visibility.Visible; }
    }

    internal string? IsolatePluginFailure(Exception error)
    {
        if (forceClose || plugins is null) return null;
        var id = plugins.IsolateUiFailure(error);
        if (id is null) return null;
        if (activeHostedPluginId == id)
        {
            var source = PluginContent.Content?.GetType().Assembly;
            foreach (var dialog in OwnedWindows.OfType<System.Windows.Window>().Where(w => w.GetType().Assembly == source).ToArray())
                dialog.Close();
            ShowHostedPage(new System.Windows.Controls.TextBlock
            {
                Text = "插件出现异常，已暂停本次会话。其他页面仍可使用。请在插件管理中查看状态。",
                TextWrapping = System.Windows.TextWrapping.Wrap, Margin = new System.Windows.Thickness(24)
            });
        }
        RefreshPluginNavigation(id);
        return id;
    }

    private void RefreshPluginNavigation(string id)
    {
        CloseCompactNavigation();
        foreach (var item in pluginItems.Where(item => item.Tag is string route && route.StartsWith(id + ":", StringComparison.Ordinal)).ToArray())
        {
            if (ReferenceEquals(activeNavigationItem, item))
            {
                activeNavigationItem = null;
                CurrentNavigationPath.Text = string.Empty;
            }
            Navigation.MenuItems.Remove(item); ExtensionsGroup.MenuItems.Remove(item); pluginItems.Remove(item);
            InvestmentResearchGroup.MenuItems.Remove(item);
        }
        foreach (var page in plugins!.Pages.Where(page => page.PluginId == id)) RegisterHostedPluginNavigation(page);
        ExtensionsGroup.Visibility = ExtensionsGroup.MenuItems.Count == 0 ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        InvestmentResearchGroup.Visibility = InvestmentResearchGroup.MenuItems.Count == 0 ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    }

    private void ShowPluginManagement()
    {
        // 展示与操作统一使用宿主状态，不按具体插件编写分支。
        var management = new PluginManagementPage(plugins!.Statuses,plugins.SetEnabledForNextStart,plugins.IsEnabledForNextStart,
            desktopPluginUpdates is null ? null : UpdateDesktopPluginAsync, PluginUpdateAction, ReadPluginUpdateNotice);
        if (desktopPluginUpdates is not null) management.SetCatalog(ReadPluginCatalogAsync,InstallCatalogPluginAsync);
        ShowHostedPage(management);
        DesktopDiagnostics.Page("插件管理");
    }
    /// <summary>左侧菜单和底栏共用任务中心，各入口选择对应页签。</summary>
    private async void OnTaskCenterClick(object sender,System.Windows.RoutedEventArgs e)=>await NavigateScheduledTasksAsync();
    private async void OnFooterIssuesClick(object sender,System.Windows.RoutedEventArgs e)=>await NavigateExecutionHistoryAsync(true);
    private async void OnFooterServiceStatusClick(object sender,System.Windows.RoutedEventArgs e)=>await NavigateWorkerHealthAsync();

    /// <summary>右下角异常入口直达执行记录；异常模式的服务端筛选与分页由页面模型负责。</summary>
    public Task NavigateExecutionHistoryAsync(bool issues) =>
        OpenTaskCenterAsync(page => page.ShowRecentExecutions(), model => model.OpenExecutionHistoryAsync(issues));

    public Task NavigateWorkerHealthAsync() => OpenTaskCenterAsync(page => page.ShowServiceStatus());

    public Task NavigateScheduledTasksAsync() => OpenTaskCenterAsync(page => page.ShowCurrentTasks());

    internal Task CheckWorkerUpdateOnStartupAsync()
    {
        if (forceClose || DataContext is not ShellViewModel shell) return Task.CompletedTask;
        return (backgroundServiceModel ??= new(taskPageLifetime.Token, shell.WorkerClient, shell.Settings?.Cleanup)).OpenServiceStatusAsync();
    }

    private async Task OpenTaskCenterAsync(Action<BackgroundServicePage> selectTab, Func<BackgroundServiceViewModel, Task>? prepare = null)
    {
        if (forceClose) return;
        try
        {
            var shell = (ShellViewModel)DataContext;
            var model = backgroundServiceModel ??= new(taskPageLifetime.Token, shell.WorkerClient, shell.Settings?.Cleanup);
            var page = taskCenterPage ??= new BackgroundServicePage(model);
            OpenNavigationGroup(TasksGroup);
            selectTab(page);
            ShowHostedPage(page);
            DesktopDiagnostics.Page("任务中心");
            SetActiveNavigationItem(TaskCenterItem);
            if (prepare is not null) await prepare(model);
        }
        catch (OperationCanceledException) { /* 锁定或关闭后不回写页面。 */ }
        catch (Exception error)
        {
            if (forceClose) return;
            Composition.DesktopComposition.LogFailure("打开任务中心", error);
            System.Windows.MessageBox.Show(this, "任务中心暂不可用。错误类别为 " + error.GetType().Name, "任务中心");
        }
    }
    /// <summary>候选升级实际载入页面和资源后才确认，不展示探测窗口或税务内容。</summary>
    private async Task ValidatePluginPageAsync(CRS.PluginHost.HostedPage page,CancellationToken token)
    {
        Dispatcher.VerifyAccess();token.ThrowIfCancellationRequested();
        PluginUiResources.Validate(System.Windows.Application.Current.Resources);
        var view=page.Contribution.CreateView();
        var probe=new System.Windows.Window {Content=view,Width=1200,Height=800,ShowActivated=false,ShowInTaskbar=false,Opacity=0,Owner=this};
        try
        {
            probe.Show();await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            token.ThrowIfCancellationRequested();probe.UpdateLayout();
            if(view.ActualWidth<=0 || view.ActualHeight<=0)throw new InvalidOperationException("候选插件页面未完成布局。");
        }
        finally {probe.Content=null;probe.Close();}
    }
    public bool Navigate(string key)
    {
        HidePlugin();
        if (!PageTypes.TryGetValue(key, out var type)) return false;
        foreach(var group in Navigation.MenuItems.OfType<NavigationViewItem>().Where(x=>x.MenuItems.OfType<NavigationViewItem>().Any(child=>child.TargetPageType==type)))
            OpenNavigationGroup(group);
        CloseCompactNavigation();
        var target=NavigationEntries().FirstOrDefault(x=>x.TargetPageType==type);
        if (Navigation.SelectedItem is NavigationViewItem item && item.TargetPageType == type)
        {if(target is not null)SetActiveNavigationItem(target);return true;}
        var navigated=Navigation.Navigate(type);
        if(navigated&&target is not null)SetActiveNavigationItem(target);
        return navigated;
    }
    public bool IsNavigationExpanded
    {
        get => Navigation.IsPaneOpen;
        set
        {
            Navigation.IsPaneOpen = value;
            if (!value) OpenNavigationGroup(null);
        }
    }
    /// <summary>动态入口与静态菜单使用相同图标和悬停标题。</summary>
    private static NavigationViewItem CreateMenuItem(string title,SymbolRegular symbol)=>new()
    {Content=title,Icon=new SymbolIcon {Symbol=symbol},ToolTip=title};
    /// <summary>遍历两级菜单，让页面切换同时覆盖分类中的原有入口。</summary>
    private IEnumerable<NavigationViewItem> NavigationEntries()=>Navigation.MenuItems.OfType<NavigationViewItem>()
        .SelectMany(item=>new[]{item}.Concat(item.MenuItems.OfType<NavigationViewItem>()));
    /// <summary>点击分类只改变展开状态；子项的冒泡点击不再次折叠分类。</summary>
    private void OnNavigationGroupClick(object sender,System.Windows.RoutedEventArgs e)
    {
        if(!ReferenceEquals(e.Source,sender) || sender is not NavigationViewItem group)return;
        if(!Navigation.IsPaneOpen){ToggleCompactNavigation(group);e.Handled=true;return;}
        CloseCompactNavigation();if(group.IsExpanded)OpenNavigationGroup(group);
    }
    /// <summary>展开当前分类并收起其余分类，折叠态不改变内容区宽度。</summary>
    private void OpenNavigationGroup(NavigationViewItem? selected)
    {
        foreach(var group in Navigation.MenuItems.OfType<NavigationViewItem>().Where(x=>x.MenuItems.Count>0))
            group.IsExpanded=Navigation.IsPaneOpen && ReferenceEquals(group,selected);
    }
    /// <summary>统一标题栏折叠入口。继续由NavigationView管理侧栏状态，插件偏移及品牌文字可见性复用同一IsPaneOpen绑定。</summary>
    private void OnNavigationToggleClick(object sender,System.Windows.RoutedEventArgs e)
    {
        CloseCompactNavigation();
        IsNavigationExpanded = !IsNavigationExpanded;
        // 只记录用户主动切换，窗口缩放和锁屏不覆盖偏好。
        saveNavigationPreference(IsNavigationExpanded);
    }

    private static void SaveNavigationPreference(bool expanded)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(NavigationPreferenceKey);
            key.SetValue("PaneOpen", expanded ? 1 : 0);
        }
        catch (Exception ex) when (IsPreferenceAccessError(ex))
        {
            System.Diagnostics.Trace.TraceWarning("无法保存导航偏好：{0}", ex.Message);
        }
    }

    private const string NavigationPreferenceKey = @"Software\CRSTool\Desktop";

    private static bool IsPreferenceAccessError(Exception ex) =>
        ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException;

    private static bool? ReadNavigationPreference()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(NavigationPreferenceKey);
            if (key?.GetValue("PaneOpen") is int value && value is 0 or 1)
                return value == 1;
        }
        catch (Exception ex) when (IsPreferenceAccessError(ex))
        {
            System.Diagnostics.Trace.TraceWarning("无法读取导航偏好：{0}", ex.Message);
        }
        return null;
    }
    private void OnSettings(object sender, System.Windows.RoutedEventArgs e) => OpenSettings(null);
    internal void OpenSettings(string? broker)
    {
        CloseCompactNavigation();
        var shell = (ShellViewModel)DataContext;
        if (!shell.State.IsIdle || shell.Settings is null) return;
        try
        {
            shell.Accounts.BeforeSettings();
            shell.Settings.Reload();
            DesktopDiagnostics.Page("设置");
            var dialog=new SettingsWindow(shell.Settings) { Owner = this };
            if (broker!=null)
            {
                shell.Settings.SectionSearch="";
                shell.Settings.SelectedSection=shell.Settings.Sections.Single(x=>x.Key=="financial-data");
                dialog.SelectAccount(broker);
            }
            if(ShowSettings is null) dialog.ShowDialog(); else ShowSettings(dialog);
            if(forceClose)return;
            shell.AiAssistant.RefreshModel();
            if(dialog.RequiresPhoneEnrollment) LockRequested?.Invoke();
        }
        catch (Exception error) { shell.State.UseCases.LogFailure(error.GetType().Name); shell.State.Interaction.ShowError("无法读取设置，请检查本机设置文件和目录权限。"); }
    }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if(forceClose) return;
        var shell = (ShellViewModel)DataContext;
        if (Environment.GetCommandLineArgs().Contains("--smoke-test")) { shell.Import.Token = ""; return; }
        if (shell.State.IsBusy) { e.Cancel = true; System.Windows.MessageBox.Show(this, "请等待当前前台操作结束，或返回执行该操作的页面进行取消。", "操作正在进行"); }
        else { shell.Import.Token = ""; CloseAiForLock(shell); }
    }
}
