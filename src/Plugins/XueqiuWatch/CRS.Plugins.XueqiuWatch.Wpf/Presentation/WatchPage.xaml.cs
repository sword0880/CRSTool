using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;
using EyePath = System.Windows.Shapes.Path;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class WatchPage : UserControl
{
    private const double MinimumStockWidth = 254;
    private const double MinimumDetailWidth = 440;
    private const double CollapsedStockWidth = 54;
    private const double SplitterWidth = 10;
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
    private readonly LeadPanel messages;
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
        InitializeComponent();
        Details.Configure(client, lifetime, RunAsync);
        messages = new(client, lifetime, RunAsync, EditAuthorsAsync, () => RefreshStocksAsync());
        messages.CountChanged += SetLeadCount;
        messages.LoginStatusChanged += ShowLoginStatus;
        MessagesHost.Content = messages;
        PortfolioFilter.ItemsSource = new[] { "全部", "未读", "异常", "暂停", "归档" };
        PortfolioFilter.SelectedIndex = 0;
        PortfolioTabs.SelectedIndex = 0;
        ViewTabs.SelectedIndex = 0;
        var eye = new EyePath { Data = StockVisibilityIcons.Visible, Width = 16, Height = 16,
            StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round, Stretch = Stretch.Uniform };
        eye.SetResourceReference(EyePath.StrokeProperty, "BrandTextPrimaryBrush");
        StockVisibilityButton.Content = eye;
        PeriodFilter.DisplayMemberPath = nameof(ReviewPeriod.Label);
        PeriodFilter.ItemsSource = new ReviewPeriod[]
        {
            new(30, "近 30 天"), new(7, "近 7 天"), new(90, "近 90 天"), new(365, "近 1 年")
        };
        PeriodFilter.SelectedIndex = 0;
        SortFilter.ItemsSource = new[] { "最近提及", "提及篇数最多" };
        SortFilter.SelectedIndex = 0;
        foreach (var name in WatchProtocol.MarketGroups)
        {
            var market = new MarketStockSection { Market = name };
            MarketTabs.Items.Add(new TabItem { Header = market.Market, Tag = market });
            market.MoreRequested += async () => await RunAsync(LoadMoreStocksAsync);
            market.StockSelected += async stock => await SelectStockAsync(stock);
            market.StockHidden += async stock => await HideStockAsync(stock);
        }
        MarketTabs.SelectedIndex = 0;
        StockListHost.Content = ActiveMarket;
        StockAndDetails.SizeChanged += (_, args) => UpdateStockPaneLayout(args.NewSize.Width);
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (loaded) return;
        loaded = true;
        await RunAsync(RefreshAsync);
    }

    private async void ViewChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loaded || e.Source != ViewTabs) return;
        var showMessages = ViewTabs.SelectedItem == MessagesTab;
        var showPortfolio = ViewTabs.SelectedItem == PortfolioTab;
        // 保留每页的筛选、页码和阅读位置。
        PortfolioView.Visibility = showPortfolio ? Visibility.Visible : Visibility.Collapsed;
        StockView.Visibility = showMessages || showPortfolio ? Visibility.Collapsed : Visibility.Visible;
        MessagesHost.Visibility = showMessages ? Visibility.Visible : Visibility.Collapsed;
        if (showMessages) await RunAsync(messages.OpenAsync);
        if (showPortfolio) await RunAsync(RefreshPortfolioWorkspaceAsync);
    }

    private MarketStockSection ActiveMarket => (MarketStockSection)((TabItem)MarketTabs.SelectedItem).Tag;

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
        StockColumn.Width = new(showBoth ? stockPaneWidth : stockOnly ? 0 : CollapsedStockWidth);
        SplitterColumn.Width = new(stockOnly ? 0 : SplitterWidth);
        Grid.SetColumnSpan(StockPane, stockOnly ? 3 : 1);
        StockHeaderActions.Visibility = StockPaneContent.Visibility =
            showStockPane ? Visibility.Visible : Visibility.Collapsed;
        StockSplitter.Visibility = showBoth ? Visibility.Visible : Visibility.Collapsed;
        DetailPane.Visibility = stockOnly ? Visibility.Collapsed : Visibility.Visible;
        ((SymbolIcon)ToggleStocksButton.Content).Symbol = showStockPane ? SymbolRegular.PanelLeftContract20 : SymbolRegular.PanelLeftExpand20;
        var label = showStockPane ? "收起股票清单" : "展开股票清单";
        ToggleStocksButton.ToolTip = label;
        AutomationProperties.SetName(ToggleStocksButton, label);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (updating || lifetime.IsCancellationRequested) return;
        updating = true;
        IsEnabled = false;
        var inMessages = MessagesHost.Visibility == Visibility.Visible;
        var feedback = PortfolioView.Visibility == Visibility.Visible ?
            (PortfolioDiagnostic.Visibility == Visibility.Visible ? PortfolioFeedback : ListFeedback) :
            inMessages ? messages.Feedback : Status;
        if (inMessages) feedback.Text = "";
        try { await action(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or JsonException or
            InvalidOperationException or BackgroundServiceException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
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

    private async Task<bool> RefreshAuthorsAsync()
    {
        var account = (AuthorFilter.SelectedItem as Author)?.Account;
        var current = (await client.ReadDirectoryAsync(false, lifetime)).Authors;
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
            var range = messages.ActiveRange;
            var leads = (await client.AskAsync(new("leads", new()
            {
                PublishedFrom = range.From, PublishedBefore = range.Before, PagedAuthors = true
            }), lifetime)).Leads;
            if (!messages.HasLoadedMessages)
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
        StockVisibilityButton.IsEnabled = overview.StockVisibilitySupported;
        StockVisibilityButton.ToolTip = overview.HiddenStockCount is > 0
            ? $"管理股票显示（已隐藏 {overview.HiddenStockCount} 只）" : "管理股票显示";
        var allStocksHidden = overview.StockCount == 0 && overview.HiddenStockCount is > 0;
        StockCoverage.Text = !allStocksHidden && overview.Earliest is { } from && overview.Latest is { } to
            ? $"资料覆盖 {from:yyyy-MM-dd} 至 {to:yyyy-MM-dd} · 最近录入 {overview.LastRecorded:MM-dd HH:mm}"
            : "";
        Status.Text = allStocksHidden
            ? "当前范围内没有可显示的股票。可通过眼睛图标管理股票显示。"
            : overview.StockCount == 0 && StockCoverage.Text.Length == 0 ? "可切换到「最近消息」查看已抓取的原帖。" : "";
        await RefreshDetailsAsync();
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

    private async void ShowStockVisibility(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialog = new StockVisibilityEditor(Window.GetWindow(this), client, lifetime, ActiveMarket.Market);
        dialog.ShowDialog();
        if (dialog.HasChanges) await RefreshStocksAsync();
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
                if (isCurrent) button.SetResourceReference(ForegroundProperty, "BrandAccentDarkBrush");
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
                            a => $"{a.Name}  ·  {byAccount[a.Account]} 篇  ·  {a.Account}");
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
        detailOffset = 0;
        await RefreshStocksAsync(resetPosition: true);
    });

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RunAsync(RefreshAsync);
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

    private async void ManageAuthors(object sender, RoutedEventArgs e) => await RunAsync(EditAuthorsAsync);

    private void ConfigureBrowser(object sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var collection = new MenuItem { Header = "后台采集设置" };
        collection.Click += async (_, _) => await RunAsync(async () =>
        {
            var reply = await client.AskAsync(new("collection-frequency"), lifetime);
            var frequency = reply.Frequency ?? throw new InvalidOperationException("请先升级 Worker 的雪球观点追踪插件。");
            new CollectionFrequencyEditor(Window.GetWindow(this), client, frequency, lifetime).ShowDialog();
        });
        var browser = new MenuItem { Header = "原帖浏览器设置" };
        browser.Click += async (_, _) => await RunAsync(() =>
        {
            new BrowserSettingsEditor(Window.GetWindow(this), lifetime).ShowDialog();
            return Task.CompletedTask;
        });
        var login = new MenuItem { Header = "雪球登录设置" };
        login.Click += ManageLogin;
        menu.Items.Add(login);
        menu.Items.Add(collection);
        menu.Items.Add(browser);
        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async void ManageLogin(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var status = (await client.AskAsync(new("login-status"), lifetime)).Login
            ?? throw new InvalidOperationException("当前 Worker 未提供雪球登录设置。");
        var dialog = new LoginSessionEditor(Window.GetWindow(this), client, status, lifetime);
        dialog.ShowDialog();
        ShowLoginStatus(dialog.CurrentStatus);
        if (PortfolioView.Visibility == Visibility.Visible) await RefreshPortfolioWorkspaceAsync();
    });

    private void ShowLoginStatus(WatchLoginStatus? status)
    {
        if (status is null) return;
        var http = status.HttpStatus ?? (status.RestrictedUntil is null ? (int?)null : 405);
        LoginButton.Visibility = status.UpdatedAt is null || http is not null ? Visibility.Visible : Visibility.Collapsed;
        LoginButton.Content = http is { } code ? $"HTTP {code} · 雪球登录" : "雪球登录";
        LoginButton.ToolTip = status.RestrictedUntil is { } resume
            ? $"雪球暂停读取至 {resume:MM-dd HH:mm}（北京时间）" : "雪球登录设置";
    }

    private async Task EditAuthorsAsync()
    {
        var current = (await client.ReadDirectoryAsync(false, lifetime)).Authors;
        var dialog = new AuthorEditor(Window.GetWindow(this), current, client, lifetime);
        dialog.ShowDialog();
        if (await RefreshAuthorsAsync())
        {
            await messages.RefreshIfLoadedAsync();
            await RefreshStocksAsync();
        }
        await RefreshLeadCountAsync();
    }

}
