using System.IO;
using System.Windows;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;
using CRS.Plugins.XueqiuWatch.Wpf;

namespace CRS.Xueqiu.Settings;

internal partial class WatchSettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    private sealed record Section(string Group, string Title, string Description, string Keywords);
    private static readonly Section[] Sections =
    [
        new("账号与采集", "雪球登录", "管理本机 Worker 的登录会话，查看作者动态与原帖接口状态。", "会话 Cookie 凭据"),
        new("账号与采集", "后台采集", "设置不同优先级作者的采集间隔和首次回补范围。", "频率 历史 回补 续采 天数 分钟"),
        new("追踪与阅读", "组合管理", "用代码、链接或 Excel 添加组合。确认跟踪后定期同步，已归档组合可在清单中恢复。", "Excel 导入 添加 组合 分组 代码 链接 归档 恢复 删除"),
        new("追踪与阅读", "作者管理", "维护观察名单、作者分组和采集优先级。", "作者 添加 导入 暂停 归档 分组"),
        new("追踪与阅读", "股票显示", "管理各市场在标的追踪清单中显示的证券。", "显示 隐藏 股票 市场 标的"),
        new("追踪与阅读", "原帖浏览器", "调整雪球原帖的阅读区域和隐藏规则。", "CSS 导航 侧栏 AI 助手"),
        new("诊断", "采集日志", "导出最近 24 小时的作者动态和原帖采集记录，帮助排查刷新慢、消息延迟或正文缺失。", "日志 导出 耗时 性能 限流 TXT"),
        new("诊断", "组合接口诊断", "查看本机验证记录，或使用当前登录会话手动验证公开组合。", "组合 ZH162137 接口 验证 限流 HTTP")
    ];
    private readonly WorkerWatchClient client;
    private readonly CancellationTokenSource session;
    private readonly CancellationToken lifetime;
    private readonly string market;
    private readonly Dictionary<Section, TreeViewItem> entries = [];
    private readonly Dictionary<string, WatchSettingsForm> forms = [];
    private AuthorEditor? authorEditor;
    private StockVisibilityEditor? stockEditor;
    private bool busy;
    private string current = "";
    internal bool AuthorsChanged { get; private set; }
    internal bool StocksChanged { get; private set; }
    internal bool SessionChanged { get; private set; }
    internal WatchLoginStatus? LoginStatus { get; private set; }

    internal WatchSettingsWindow(Window? owner, WorkerWatchClient client, CancellationToken token, string market, bool openPortfolios)
    {
        this.client = client;
        this.market = market;
        session = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime = session.Token;
        InitializeComponent();
        // 仅监听当前表单，避免目录搜索或列表操作覆盖反馈。
        void DraftChanged(object sender, RoutedEventArgs e)
        {
            if (!busy && FormHost.Content is WatchSettingsForm)
                Feedback.Text = "已编辑，保存后生效。";
        }
        FormHost.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(DraftChanged));
        FormHost.AddHandler(PasswordBox.PasswordChangedEvent, new RoutedEventHandler(DraftChanged));
        FormHost.AddHandler(CheckBox.CheckedEvent, new RoutedEventHandler(DraftChanged));
        FormHost.AddHandler(CheckBox.UncheckedEvent, new RoutedEventHandler(DraftChanged));
        if (owner != null) { Owner = owner; Icon = owner.Icon; }
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        foreach (var group in Sections.GroupBy(x => x.Group))
        {
            var branch = new TreeViewItem { Header = group.Key, FontWeight = FontWeights.SemiBold };
            branch.SetResourceReference(StyleProperty, "UiSettingsNode");
            SectionNavigation.Items.Add(branch);
            foreach (var section in group)
            {
                var entry = new TreeViewItem { Header = section.Title, Tag = section, FontWeight = FontWeights.Normal };
                entry.SetResourceReference(StyleProperty, "UiSettingsNode");
                entries.Add(section, entry);
                branch.Items.Add(entry);
            }
        }
        Loaded += (_, _) => entries[openPortfolios ? Sections.Single(x => x.Title == "组合管理") : Sections[0]].IsSelected = true;
        Closing += (_, e) => e.Cancel = busy;
        Closed += (_, _) =>
        {
            session.Cancel();
            foreach (var form in forms.Values.OfType<LoginSessionEditor>()) form.ClearInput();
            session.Dispose();
        };
    }

    internal bool NavigationCollapsed => NavigationPane.Visibility == Visibility.Collapsed;
    private void ToggleNavigation(object sender, RoutedEventArgs e) => SetNavigationExpanded(NavigationCollapsed);
    internal void SetNavigationExpanded(bool expand)
    {
        NavigationPane.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ((Wpf.Ui.Controls.SymbolIcon)ToggleSettingsNavigation.Content).Symbol = expand
            ? Wpf.Ui.Controls.SymbolRegular.PanelLeftContract20 : Wpf.Ui.Controls.SymbolRegular.PanelLeftExpand20;
        var label = expand ? "收起设置目录" : "展开设置目录";
        ToggleSettingsNavigation.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(ToggleSettingsNavigation, label);
    }

    private void FilterSections(object sender, TextChangedEventArgs e)
    {
        if (entries.Count == 0 || busy) return;
        var text = SectionSearchBox.Text.Trim();
        foreach (var (item, entry) in entries)
            entry.Visibility = Visible($"{item.Title} {item.Group} {item.Keywords} {item.Description}".Contains(text, StringComparison.OrdinalIgnoreCase));
        foreach (TreeViewItem branch in SectionNavigation.Items)
        {
            branch.Visibility = Visible(branch.Items.OfType<TreeViewItem>().Any(x => x.Visibility == Visibility.Visible));
            if (text.Length > 0) branch.IsExpanded = true;
        }
        var first = entries.Values.FirstOrDefault(x => x.Visibility == Visibility.Visible);
        NoMatches.Visibility = Visible(first == null);
        SectionContent.Visibility = Visible(first != null);
        if (first == null)
        {
            Feedback.Text = "可搜索 Cookie、作者、浏览器或组合。";
            SaveSettingsButton.Visibility = SecondaryAction.Visibility = Visibility.Collapsed;
            return;
        }
        if (SectionNavigation.SelectedItem is not TreeViewItem { Visibility: Visibility.Visible, Tag: Section })
            first.IsSelected = true;
        else UpdateActions();
    }

    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private async void SectionSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem entry) return;
        if (entry.Tag is not Section item)
        {
            if (entry.Items.OfType<TreeViewItem>().FirstOrDefault(x => x.Visibility == Visibility.Visible) is { } first)
            {
                entry.IsExpanded = true;
                first.IsSelected = true;
            }
            return;
        }
        current = item.Title;
        Heading.Text = current;
        Breadcrumb.Text = $"雪球设置   /   {item.Group}";
        Description.Text = item.Description;
        SectionScroll.ScrollToTop();
        bool diagnostic = current == "组合接口诊断";
        bool directory = current is "作者管理" or "股票显示";
        var logs = current == "采集日志";
        Card.Visibility = Visible(!diagnostic && !logs);
        CollectionLogs.Visibility = Visible(logs);
        PortfolioDiagnostic.Visibility = Visible(diagnostic);
        SectionScroll.Visibility = Visible(current != "组合管理");
        PortfolioManager.Visibility = Visible(current == "组合管理");
        FormHost.Content = null;
        UpdateActions();
        if (logs) return;
        if (current == "组合管理")
        {
            await RunSettingsAsync(LoadManagedPortfoliosAsync);
            return;
        }
        if (directory)
        {
            await RunSettingsAsync(async () =>
            {
                if (current == "作者管理")
                {
                    authorEditor ??= new AuthorEditor(this, await client.ReadAuthorsAsync(lifetime),
                        client, lifetime, RunSettingsAsync, () => AuthorsChanged = true);
                    FormHost.Content = authorEditor;
                }
                else
                {
                    var first = stockEditor == null;
                    var stocks = stockEditor ?? new StockVisibilityEditor(client, lifetime, market, RunSettingsAsync, () => StocksChanged = true);
                    FormHost.Content = stocks;
                    if (first) await stocks.LoadFirstPageAsync();
                    stockEditor = stocks;
                }
            });
            return;
        }
        if (diagnostic) { await RunSettingsAsync(RefreshPortfolioAsync); return; }
        await RunSettingsAsync(async () =>
        {
            if (!forms.TryGetValue(current, out var form))
            {
                form = current switch
                {
                    "雪球登录" => new LoginSessionEditor(client, (await client.AskAsync(new("login-status"), lifetime)).Login
                        ?? throw new InvalidOperationException(), lifetime),
                    "后台采集" => new CollectionFrequencyEditor(client,
                        (await client.AskAsync(new("collection-frequency"), lifetime)).Frequency
                        ?? throw new InvalidOperationException(), lifetime),
                    _ => new BrowserSettingsEditor()
                };
                forms.Add(current, form);
            }
            if (form is LoginSessionEditor login) LoginStatus = login.CurrentStatus;
            FormHost.Content = form;
            UpdateActions();
        });
    }

    private void UpdateActions()
    {
        var form = FormHost.Content as WatchSettingsForm;
        SaveSettingsButton.Visibility = Visible(form != null);
        SecondaryAction.Visibility = Visible(form?.Restore != null || form is LoginSessionEditor { CurrentStatus.UpdatedAt: not null });
        SecondaryAction.Content = form is LoginSessionEditor ? "清除凭据" : "恢复默认";
        Feedback.Text = form == null ? "" : "保存设置仅应用于当前分类。";
    }

    private async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (FormHost.Content is WatchSettingsForm form) await RunSettingsAsync(async () =>
        {
            await form.SaveAsync();
            if (form is LoginSessionEditor login) LoginChanged(login);
            else Feedback.Text = $"已保存{current}设置。";
        });
    }

    private void LoginChanged(LoginSessionEditor login)
    {
        LoginStatus = login.CurrentStatus;
        SessionChanged = true;
        ResetPortfolioImport();
        managed = [];
        LocateSymbol = null;
        ManageList.ItemsSource = null;
        locateOnce = null;
        ManageSearch.Clear();
        FilterManaged();
        UpdateActions();
        Feedback.Text = "登录状态已更新。";
    }

    private async void OnSecondary(object sender, RoutedEventArgs e)
    {
        if (FormHost.Content is LoginSessionEditor login)
        {
            if (MessageBox.Show(this, "清除后，后台将无法使用当前登录会话读取雪球。确定清除？",
                "清除雪球凭据", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await RunSettingsAsync(async () => { await login.ChangeAsync(true); LoginChanged(login); });
        }
        else if (FormHost.Content is WatchSettingsForm form)
        {
            form.Restore?.Invoke();
            Feedback.Text = "已填入默认值，保存后生效。";
        }
    }

    private async Task RunSettingsAsync(Func<Task> action)
    {
        if (busy || lifetime.IsCancellationRequested) return;
        busy = true;
        SettingsBody.IsEnabled = FooterActions.IsEnabled = false;
        Feedback.Text = "";
        try { await action(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException
            or UnauthorizedAccessException or BackgroundServiceException or System.Text.Json.JsonException)
        {
            if (current == "组合管理" && error is WatchAccessException { Code: "Forbidden" })
            {
                managed = [];
                ManageList.ItemsSource = null;
                ManageCount.Text = "无权读取";
                ResetPortfolioImport();
            }
            Feedback.Text = error switch
            {
                ArgumentException invalid => invalid.Message,
                WatchAccessException { Code: "Forbidden" } => "请以 Windows 管理员权限打开小财牛。",
                WatchAccessException access => $"后台未能完成操作（{access.Code}）。",
                _ => "无法完成操作，请检查本机后台状态后重试。"
            };
        }
        finally { busy = false; SettingsBody.IsEnabled = FooterActions.IsEnabled = true; }
    }

    private void CloseSettings(object sender, RoutedEventArgs e) => Close();
}
