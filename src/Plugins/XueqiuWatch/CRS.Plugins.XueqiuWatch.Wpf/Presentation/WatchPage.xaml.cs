using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;
using CRS.Xueqiu.Settings;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class WatchPage : UserControl
{
    private const double MinimumStockWidth = 254;
    private const double MinimumDetailWidth = 440;
    private const double CollapsedPaneWidth = 54;
    private const double SplitterWidth = 10;
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
    private LeadPanel? messages;
    private Author[] authors = [];
    private StockSummary? selected;
    private bool loaded;
    private bool updating;
    private bool stockPaneOpen = true;
    private bool compactStockPaneOpen;
    private bool compactLayout;
    private double stockPaneWidth = 280;
    private string appliedStockSearch = "";
    private int detailOffset;
    private int detailPageSize = WatchProtocol.DetailRowsPerPage;

    private sealed record ReviewPeriod(int Days, string Label);

    internal WatchPage(WorkerWatchClient client, CancellationToken lifetime)
    {
        this.client = client;
        this.lifetime = lifetime;
        IsEnabled = false;
        InitializeComponent();
        Details.Configure(client, lifetime, RunAsync);
        Resources["CRS.StockMentions.Create.v1"] = (Func<string,Action,FrameworkElement>)((json, open) =>
            HistoricalMentions.Create(json,client,lifetime,open));
        Resources["CRS.StockMentions.Live.v1"] = (Action<string>)(json =>
        {
            var item=HistoricalMentions.Parse(json);
            MarketTabs.SelectedIndex=item.Market=="HK" ? 1 : 0;
            StockSearch.Text=appliedStockSearch=item.Code.Split('.').First(s=>s.Length>0 && char.IsDigit(s[0]));
            PeriodFilter.SelectedIndex=item.Days switch {7=>1,90=>2,365=>3,_=>0};
        });
        PortfolioTabs.SelectedIndex = 0;
        ViewTabs.SelectedIndex = 0;
        PeriodFilter.DisplayMemberPath = nameof(ReviewPeriod.Label);
        PeriodFilter.ItemsSource = new ReviewPeriod[]
        {
            new(30, "近 30 天"), new(7, "近 7 天"), new(90, "近 90 天"), new(365, "近 1 年")
        };
        PeriodFilter.SelectedIndex = 0;
        SortFilter.ItemsSource = new[] { "最近提及", "提及篇数最多" };
        SortFilter.SelectedIndex = 0;
        foreach (var name in WatchProtocol.MarketGroups)
            MarketTabs.Items.Add(new TabItem { Header = name });
        PortfolioMarkets.ItemsSource = new[] { "全部" }.Concat(WatchProtocol.MarketGroups).ToArray();
        PortfolioMarkets.SelectedIndex = 0;
        MarketTabs.SelectedIndex = 0;
        StockListHost.Content = ActiveMarket;
        StockAndDetails.SizeChanged += (_, args) => UpdateStockPaneLayout(args.NewSize.Width);
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 1.0.28 的候选页在透明、不激活的独立窗口里验证布局。
        // 预检不访问用户数据，避免查询跨过版本提交后被误记为运行中的用户操作。
        if (loaded || lifetime.IsCancellationRequested ||
            Window.GetWindow(this) is { Opacity: 0, ShowActivated: false, ShowInTaskbar: false }) return;
        loaded = true;
        client.Trace.Open("标的跟踪");
        Status.Text = "正在读取股票清单和作者…";
        await RunAsync(RefreshAsync);
    }

    private async void ViewChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loaded || e.Source != ViewTabs) return;
        var showMessages = ViewTabs.SelectedItem == MessagesTab;
        var showPortfolio = ViewTabs.SelectedItem == PortfolioTab;
        client.Trace.Open(showMessages ? "最近消息" : showPortfolio ? "组合追踪" : "标的跟踪");
        // 保留每页的筛选、页码和阅读位置。
        PortfolioView.Visibility = showPortfolio ? Visibility.Visible : Visibility.Collapsed;
        StockView.Visibility = showMessages || showPortfolio ? Visibility.Collapsed : Visibility.Visible;
        MessagesHost.Visibility = showMessages ? Visibility.Visible : Visibility.Collapsed;
        if (showMessages)
        {
            if (messages is null)
            {
                messages = new(client, lifetime, RunAsync, () => RefreshStocksAsync());
                messages.CountChanged += SetLeadCount;
                messages.LoginStatusChanged += ShowLoginStatus;
                MessagesHost.Content = messages;
            }
            await RunAsync(messages.OpenAsync);
        }
        if (showPortfolio) await RunAsync(RefreshPortfolioWorkspaceAsync);
    }

    // 非当前市场不创建视觉树。切回已打开的市场时沿用其选择和滚动状态。
    private MarketStockSection ActiveMarket
    {
        get
        {
            var tab = (TabItem)MarketTabs.SelectedItem;
            if (tab.Tag is MarketStockSection existing) return existing;
            var market = new MarketStockSection { Market = (string)tab.Header };
            market.MoreRequested += async () => await RunAsync(LoadMoreStocksAsync);
            market.StockSelected += async stock => await SelectStockAsync(stock);
            market.StockHidden += async stock => await HideStockAsync(stock);
            tab.Tag = market;
            return market;
        }
    }

    private ReviewFilter Filters() => new((PeriodFilter.SelectedItem as ReviewPeriod)?.Days ?? 30,
        (AuthorFilter.SelectedItem as Author)?.Account is { Length: > 0 } account ? account : null,
        ActiveMarket.Market, Search: appliedStockSearch) { WatchlistOnly = true };

    private ReviewFilter StockFilters() => Filters() with
    {
        SortByActivity = true,
        StockSort = SortFilter.SelectedIndex == 1 ? StockListSort.MostMentions : StockListSort.RecentMention
    };

    private void ToggleStocks(object sender, RoutedEventArgs e)
    {
        if (compactLayout) compactStockPaneOpen = !compactStockPaneOpen;
        else stockPaneOpen = !stockPaneOpen;
        UpdateStockPaneLayout(StockAndDetails.ActualWidth);
        if (StockPaneContent.Visibility == Visibility.Visible) StockSearch.Focus();
    }

    private void UpdateStockPaneLayout(double availableWidth)
    {
        if (availableWidth <= 0) return;
        if (StockSplitter.Visibility == Visibility.Visible && StockColumn.Width.IsAbsolute) stockPaneWidth = StockColumn.Width.Value;

        compactLayout = availableWidth < MinimumStockWidth + MinimumDetailWidth + SplitterWidth;
        var showStockPane = compactLayout ? compactStockPaneOpen : stockPaneOpen;
        var showBoth = showStockPane && !compactLayout;
        var stockOnly = showStockPane && compactLayout;
        StockColumn.MinWidth = showBoth ? MinimumStockWidth : 0;
        StockColumn.MaxWidth = showBoth ? availableWidth - MinimumDetailWidth - SplitterWidth : double.PositiveInfinity;
        StockColumn.Width = new(showBoth ? stockPaneWidth : stockOnly ? 0 : CollapsedPaneWidth);
        SplitterColumn.Width = new(showBoth ? SplitterWidth : 0);
        Grid.SetColumnSpan(StockPane, stockOnly ? 3 : 1);
        StockHeaderActions.Visibility = StockPaneContent.Visibility =
            showStockPane ? Visibility.Visible : Visibility.Collapsed;
        StockSplitter.Visibility = showBoth ? Visibility.Visible : Visibility.Collapsed;
        DetailPane.Visibility = stockOnly ? Visibility.Collapsed : Visibility.Visible;
        UpdatePaneToggle(ToggleStocksButton, showStockPane, "股票清单");
    }

    private static void UpdatePaneToggle(Button button, bool expanded, string name)
    {
        ((SymbolIcon)button.Content).Symbol = expanded ? SymbolRegular.PanelLeftContract20 : SymbolRegular.PanelLeftExpand20;
        var label = (expanded ? "收起" : "展开") + name;
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (updating || lifetime.IsCancellationRequested) return;
        updating = true;
        IsEnabled = false;
        var inMessages = MessagesHost.Visibility == Visibility.Visible;
        var feedback = PortfolioView.Visibility == Visibility.Visible ?
            ListFeedback :
            inMessages ? messages!.Feedback : Status;
        if (inMessages) feedback.Text = "";
        using var sample = client.Trace.Begin("操作", inMessages ? "最近消息" :
            PortfolioView.Visibility == Visibility.Visible ? "组合追踪" : "标的跟踪");
        try { await action(); sample.Complete(); }
        catch (OperationCanceledException error) when (lifetime.IsCancellationRequested) { sample.Fail(error); }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or JsonException or
            InvalidOperationException or BackgroundServiceException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            sample.Fail(error, error is WatchAccessException access ? access.Code : (error as BackgroundServiceException)?.Code);
            if (inMessages) feedback.SetResourceReference(TextBlock.ForegroundProperty, "BrandStatusErrorBrush");
            feedback.Text = error switch
            {
                WatchAccessException { Code: "Forbidden" } => "此页面保存私人研究资料，请以 Windows 管理员权限打开 CRS。",
                WatchAccessException { Code: "UnknownCommand" or "UnknownQuery" } =>
                    "配套 Worker 尚未加载观点追踪插件。请使用包含该插件的 Worker 版本。",
                WatchAccessException { Code: "PluginBusy" } => "后台正在处理观点资料，请稍后刷新。",
                WatchAccessException service => $"后台未能读取或保存观点资料（{service.Code}）。",
                BackgroundServiceException transport => transport.Message,
                ArgumentException invalid => invalid.Message,
                _ => "观点资料操作失败，请检查文件、链接或后台状态。"
            };
        }
        finally { IsEnabled = true; updating = false; }
    }

    private async Task RefreshAsync()
    {
        await RefreshAuthorsAsync();
        await RefreshStocksAsync();
        await RefreshLeadCountAsync();
    }

    // 首次打开可复用 30 秒内的共享名单。刷新按钮和设置窗口改动后强制重读。
    private async Task<bool> RefreshAuthorsAsync(bool refresh = false) =>
        ApplyAuthors(await client.ReadAuthorsAsync(lifetime, refresh));

    private bool ApplyAuthors(Author[] current)
    {
        var account = (AuthorFilter.SelectedItem as Author)?.Account;
        var changed = !authors.SequenceEqual(current);
        authors = current;
        var options = new[] { new Author("", "全部作者") }.Concat(authors.Where(author => !author.Archived)).ToArray();
        AuthorFilter.ItemsSource = options;
        AuthorFilter.SelectedItem = options.FirstOrDefault(x => x.Account == account) ?? options[0];
        if (changed) detailOffset = 0;
        return changed;
    }

    private async Task RefreshLeadCountAsync()
    {
        try
        {
            var range = messages?.ActiveRange ?? LeadPanel.DefaultRange;
            var leads = (await client.AskAsync(new("leads", new()
            {
                PublishedFrom = range.From, PublishedBefore = range.Before, PagedAuthors = true, LeadCountOnly = true
            }), lifetime)).Leads;
            if (messages?.HasLoadedMessages != true)
                SetLeadCount(leads?.AppliedPublishedFrom == range.From &&
                    leads?.AppliedPublishedBefore == range.Before ? leads?.Total ?? 0 : 0);
            if (leads is not null)
            {
                var login = leads.Login ?? (await client.AskAsync(new("login-status"), lifetime)).Login;
                ShowLoginStatus(login);
            }
        }
        catch (ArgumentException error) when (error.Message == "未知的观点追踪操作。")
        {
            // 旧版 Worker 未提供线索查询时，股票观点仍可刷新。
            SetLeadCount(0);
        }
    }

    private void SetLeadCount(int count)
    {
        // 页签显示全部已抓取消息的数量，筛选后的数量在列表底部显示。
        var label = count > 0 ? $"最近消息（{count} 条）" : "最近消息";
        LeadsCount.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LeadsCount.Text = count.ToString();
        MessagesTab.ToolTip = label;
        AutomationProperties.SetName(MessagesTab, label);
    }

    private async Task RefreshStocksAsync(bool resetPosition = false)
    {
        using var sample = client.Trace.Begin("加载", "加载标的");
        try { sample.Complete(await LoadStocksAsync(resetPosition)); }
        catch (Exception error)
        {
            sample.Fail(error, error is WatchAccessException access ? access.Code : (error as BackgroundServiceException)?.Code);
            throw;
        }
    }

    private async Task<int> LoadStocksAsync(bool resetPosition)
    {
        var market = ActiveMarket;
        var filter = StockFilters();
        var overview = await ReadOverviewAsync(filter);
        var preferred = market.SelectedKey;
        var rows = overview.Stocks.ToList();
        var consumed = rows.Count;
        var preferredStock = rows.Find(stock => stock.Security.Key == preferred);
        // Refresh the earlier batches only when needed to keep the current selection visible.
        while (!resetPosition && preferredStock is null && consumed <= market.SelectedIndex && consumed < overview.StockCount)
        {
            var next = await ReadOverviewAsync(filter with { Offset = consumed });
            if (next.Stocks.Length == 0) break;
            rows.AddRange(next.Stocks);
            consumed += next.Stocks.Length;
            preferredStock = Array.Find(next.Stocks, stock => stock.Security.Key == preferred);
        }

        var previous = selected?.Security.Key;
        selected = preferredStock ?? rows.FirstOrDefault();
        if (selected?.Security.Key != previous) detailOffset = 0;

        market.ShowStocks(rows.DistinctBy(stock => stock.Security.Key), consumed, overview, selected);
        StockCount.Text = $"{overview.StockCount} 只";
        SortFilter.Visibility = overview.StockSortSupported ? Visibility.Visible : Visibility.Collapsed;
        var allStocksHidden = overview.StockCount == 0 && overview.HiddenStockCount is > 0;
        StockCoverage.Text = !allStocksHidden && overview.Earliest is { } from && overview.Latest is { } to
            ? $"资料覆盖 {from:yyyy-MM-dd} 至 {to:yyyy-MM-dd} · 最近录入 {overview.LastRecorded:MM-dd HH:mm}"
            : "";
        Status.Text = allStocksHidden
            ? "当前范围内没有可显示的股票。请打开右上角「雪球设置 → 股票显示」。"
            : overview.StockCount == 0 && StockCoverage.Text.Length == 0 ? "可切换到「最近消息」查看已抓取的原帖。" : "";
        await RefreshDetailsAsync();
        return rows.Count;
    }

    private async Task<WatchOverview> ReadOverviewAsync(ReviewFilter filter)
    {
        async Task<WatchOverview> ReadAsync(int offset) =>
            (await client.AskAsync(new("overview", filter with { Offset = offset }), lifetime)).Overview
            ?? throw new InvalidDataException("缺少股票汇总。");

        var first = await ReadAsync(filter.Offset);
        var rows = first.Stocks.ToList();
        var pageCount = Math.Min(WatchProtocol.StocksPerPage, first.StockCount - filter.Offset);
        while (rows.Count < pageCount)
        {
            var next = await ReadAsync(filter.Offset + rows.Count);
            if (next.Stocks.Length == 0) break;
            rows.AddRange(next.Stocks.Take(pageCount - rows.Count));
        }
        return first with { Stocks = rows.ToArray() };
    }

    private async Task LoadMoreStocksAsync()
    {
        var market = ActiveMarket;
        var overview = await ReadOverviewAsync(StockFilters() with { Offset = market.LoadedCount });
        market.AppendStocks(overview);
        StockCount.Text = $"{overview.StockCount} 只";
    }

    private Task SelectStockAsync(StockSummary stock) => RunAsync(async () =>
    {
        client.Trace.Open("选择标的");
        selected = stock;
        detailOffset = 0;
        await RefreshDetailsAsync();
    });

    private Task HideStockAsync(Security stock) => RunAsync(async () =>
    {
        await client.SetStockHiddenAsync(stock, true, lifetime);
        await RefreshStocksAsync();
        Status.Text = $"已隐藏「{stock.Name}」。{Status.Text}";
    });

    private async Task RefreshDetailsAsync()
    {
        Details.ShowRows(null);
        MentionAuthorCounts.Children.Clear();
        MentionAuthorSummary.Visibility = Visibility.Collapsed;
        DetailCode.Text = selected?.Security.DisplayCode ?? "";
        if (selected is not { } activeStock)
        {
            DetailTitle.Text = "请选择股票";
            StockMentionSummary.Visibility = Visibility.Collapsed;
            SetDetailsPage(0, 0, "请选择股票");
            return;
        }

        PriorDetails.Visibility = NextDetails.Visibility = Visibility.Collapsed;
        DetailPageText.Text = "";
        DetailTitle.Text = activeStock.Security.Name;
        MentionCount.Text = activeStock.Mentions.ToString();
        StockMentionSummary.Visibility = Visibility.Visible;
        var request = Filters() with { Security = activeStock.Security, Offset = detailOffset,
            MentionPageSize = WatchProtocol.DetailRowsPerPage, PagedAuthors = true };
        var reply = await client.AskAsync(new("mentions", request), lifetime);
        var mentions = reply.Mentions ?? throw new InvalidDataException("缺少股票发言提及。");
        if (detailOffset > 0 && detailOffset >= mentions.Total)
        {
            detailOffset = 0;
            mentions = (await client.AskAsync(new("mentions", request with { Offset = 0 }), lifetime)).Mentions
                ?? throw new InvalidDataException("缺少股票发言提及。");
        }

        Details.ShowRows(mentions.Rows.Select(x => new MentionRow(x, AuthorName(x.Account), activeStock.Security.Key)).ToArray());
        MentionCount.Text = mentions.Total.ToString();
        if (mentions.AuthorCounts is { Length: > 0 } counts)
        {
            foreach (var count in counts.Take(5))
            {
                var name = AuthorName(count.Account);
                var author = AuthorFilter.Items.OfType<Author>().FirstOrDefault(item => item.Account == count.Account);
                var isCurrent = Equals(AuthorFilter.SelectedItem, author);
                var button = new Button
                {
                    Content = $"{name}   {count.Count} 篇", MinHeight = 26, Padding = new(9, 2, 9, 2),
                    FontSize = 12, Margin = new(0, 0, 6, 4), IsEnabled = author is not null,
                    ToolTip = isCurrent ? "显示全部作者" : $"筛选 {name} 的原帖"
                };
                button.SetResourceReference(StyleProperty, "BrandButton");
                if (isCurrent)
                {
                    button.SetResourceReference(ForegroundProperty, "BrandWorkspaceLabelBrush");
                    button.SetResourceReference(BackgroundProperty, "BrandWorkspaceTagBrush");
                }
                button.Click += (_, _) =>
                    AuthorFilter.SelectedItem = isCurrent ? AuthorFilter.Items[0] : author;
                MentionAuthorCounts.Children.Add(button);
            }
            var authorTotal = Math.Max(counts.Length, mentions.AuthorCountTotal);
            if (authorTotal > 5)
            {
                var more = new Button { Content = $"全部 {authorTotal} 位作者…", MinHeight = 26, FontSize = 12, Padding = new(9, 2, 9, 2) };
                more.Click += async (_, _) =>
                {
                    Author? choice = null;
                    await RunAsync(async () =>
                    {
                        var all = counts.Length == authorTotal ? counts : await client.ReadMentionAuthorsAsync(request, lifetime);
                        var byAccount = all.ToDictionary(item => item.Account, item => item.Count);
                        var known = AuthorFilter.Items.ToDictionary(a => a.Account);
                        var options = all.Where(item => known.ContainsKey(item.Account)).Select(item => known[item.Account]).ToArray();
                        choice = AuthorPicker.Choose(Window.GetWindow(this), options, AuthorFilter.SelectedItem,
                            a => $"{byAccount[a.Account]} 篇");
                    });
                    if (choice is not null) AuthorFilter.SelectedItem = choice;
                };
                MentionAuthorCounts.Children.Add(more);
            }
            MentionAuthorSummary.ScrollToTop();
            MentionAuthorSummary.Visibility = Visibility.Visible;
        }
        SetDetailsPage(mentions.Rows.Length, mentions.Total, "暂无发言提及");
    }

    private string AuthorName(string account) => authors.FirstOrDefault(a => a.Account == account)?.Name ?? account;

    private void SetDetailsPage(int count, int total, string emptyLabel)
    {
        if (detailOffset == 0 || detailOffset + count < total)
            detailPageSize = count > 0 ? count : WatchProtocol.DetailRowsPerPage;
        DetailPageText.Text = total == 0 ? emptyLabel : $"{detailOffset + 1}–{detailOffset + count} / {total}";
        var paged = total > count || detailOffset > 0;
        PriorDetails.Visibility = NextDetails.Visibility = paged ? Visibility.Visible : Visibility.Collapsed;
        PriorDetails.IsEnabled = detailOffset > 0;
        NextDetails.IsEnabled = detailOffset + count < total;
    }

    private sealed class MentionRow(StockMention mention, string author, string selectedKey)
        : PostRow(author, new(mention.Account, mention.Url), mention.PublishedAt, mention.Excerpt, selectedKey);

    private async void AuthorFilterChanged(object? sender, EventArgs e)
    {
        if (loaded && !updating) await ReloadFiltersAsync();
    }

    private async void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loaded && !updating) await ReloadFiltersAsync();
    }

    private async void MarketChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loaded || e.Source != MarketTabs) return;
        client.Trace.Open("切换市场");
        await RunAsync(async () =>
        {
            selected = null;
            detailOffset = 0;
            StockListHost.Content = ActiveMarket;
            await RefreshDetailsAsync();
            await RefreshStocksAsync();
        });
    }

    private Task ReloadFiltersAsync() => RunAsync(async () =>
    {
        client.Trace.Open("筛选标的");
        detailOffset = 0;
        await RefreshStocksAsync(resetPosition: true);
    });

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await RefreshAuthorsAsync(refresh: true);
        await RefreshStocksAsync();
        await RefreshLeadCountAsync();
    });
    private async void Search(object sender, RoutedEventArgs e) => await ApplySearchAsync();
    private async void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await ApplySearchAsync(); }
    }

    private Task ApplySearchAsync()
    {
        appliedStockSearch = StockSearch.Text;
        return ReloadFiltersAsync();
    }

    private async void PriorDetailPage(object sender, RoutedEventArgs e) => await MoveDetailsAsync(-detailPageSize);
    private async void NextDetailPage(object sender, RoutedEventArgs e) => await MoveDetailsAsync(detailPageSize);

    private Task MoveDetailsAsync(int delta) => RunAsync(async () =>
    {
        detailOffset = Math.Max(0, detailOffset + delta);
        await RefreshDetailsAsync();
    });

    private async void OpenWatchSettings(object sender, RoutedEventArgs e)
    {
        // 设置窗口是模态的，用户停留多久都不算页面加载时间。读取偏好和关闭后的刷新各自计时，打开窗口本身在计时范围外。
        const string key = "settings.navigation.collapsed";
        Func<string,string,CancellationToken,Task>? write = null;
        var collapsed = false;
        var prepared = false;
        await RunAsync(async () =>
        {
            client.Trace.Open("雪球设置");
            var read = TryFindResource("CRS.Preferences.Read.v1") as Func<string,CancellationToken,Task<string?>>;
            write = TryFindResource("CRS.Preferences.Write.v1") as Func<string,string,CancellationToken,Task>;
            try { if (read != null) collapsed = await read(key, lifetime) == "1"; }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // 偏好库故障不能阻止打开设置，也不能把缺省值覆盖回原库。
                write = null;
            }
            prepared = true;
        });
        if (!prepared || lifetime.IsCancellationRequested || !IsLoaded) return;
        var dialog = new WatchSettingsWindow(Window.GetWindow(this), client, lifetime, ActiveMarket.Market, PortfolioView.IsVisible);
        dialog.SetNavigationExpanded(!collapsed);
        dialog.ShowDialog();
        await RunAsync(() => ApplySettingsChangesAsync(dialog, key, collapsed, write));
    }

    private async Task ApplySettingsChangesAsync(WatchSettingsWindow dialog, string key, bool collapsed,
        Func<string,string,CancellationToken,Task>? write)
    {
        if (dialog.LoginStatus is { } login) ShowLoginStatus(login);
        if (dialog.AuthorsChanged && await RefreshAuthorsAsync(refresh: true))
        {
            if (messages is not null) await messages.RefreshIfLoadedAsync();
            await RefreshLeadCountAsync();
        }
        if (dialog.AuthorsChanged || dialog.StocksChanged) await RefreshStocksAsync();
        if (dialog.PortfoliosChanged || dialog.SessionChanged)
        {
            if (dialog.SessionChanged || dialog.LocateSymbol != null)
            {
                rebuilding = true;
                portfolioMarkets.Clear();
                PortfolioMarkets.SelectedIndex = 0;
                PortfolioGroup.SelectedIndex = 0;
                rebuilding = false;
                PortfolioSearch.Text = filterText = dialog.LocateSymbol ?? "";
                portfolioOffset = 0;
                preferred = dialog.LocateSymbol;
            }
            if (PortfolioView.IsVisible) await RefreshPortfolioWorkspaceAsync();
        }
        if (write != null && dialog.NavigationCollapsed != collapsed)
        {
            try { await write(key, dialog.NavigationCollapsed ? "1" : "0", lifetime); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // 旧宿主没有此能力，外部数据库临时离线也不能让已完成的业务保存报错退出。
                var feedback = PortfolioView.Visibility == Visibility.Visible ? ListFeedback :
                    MessagesHost.Visibility == Visibility.Visible ? messages!.Feedback : Status;
                feedback.Text = "未能保存设置目录的展开状态，请检查工作区数据库连接。";
            }
        }
    }

    private void ShowLoginStatus(WatchLoginStatus? status)
    {
        if (status == null) return;
        WatchSettings.ToolTip = status.RestrictedUntil is { } until
            ? $"雪球设置 · 读取暂停至 {until:MM-dd HH:mm}（北京时间）"
            : status.UpdatedAt == null ? "雪球设置 · 尚未登录" : "雪球设置";
        WatchSettings.SetResourceReference(ForegroundProperty,
            status.RestrictedUntil != null || status.HttpStatus is >= 400 ? "BrandStatusWarningBrush" : "BrandTextPrimaryBrush");
    }
}
