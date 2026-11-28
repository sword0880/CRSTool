using System.Diagnostics;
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

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class WatchPage : UserControl
{
    private const double MinimumStockWidth = 254;
    private const double MinimumDetailWidth = 440;
    private const double SplitterWidth = 10;
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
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
        Unloaded += (_, _) => CancelPostBodyReads();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (loaded) return;
        loaded = true;
        await RunAsync(RefreshAsync);
    }

    private async void ShowLeads(object sender, RoutedEventArgs e)
    {
        var dialog = new LeadWindow(Window.GetWindow(this), client, lifetime);
        dialog.ShowDialog();
        await RunAsync(async () =>
        {
            var authorsChanged = await RefreshAuthorsAsync();
            if (dialog.SavedOpinion is { } saved)
                await RefreshSavedOpinionAsync(saved);
            else if (authorsChanged)
                await RefreshStocksAsync();
            await RefreshLeadCountAsync();
        });
    }

    private async Task RefreshSavedOpinionAsync(Opinion saved)
    {
        await RefreshStocksAsync(saved);
        var message = saved.Security is null || selected?.Security.Key == saved.Security.Key
            ? "线索已录入为观点。" : "线索已录入为观点。当前股票页未显示对应股票，请核对筛选范围。";
        Status.Text = $"{message} {Status.Text}";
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
        if (StockPane.Visibility == Visibility.Visible) StockSearch.Focus();
    }

    private void UpdateStockPaneLayout(double availableWidth)
    {
        if (availableWidth <= 0) return;
        if (StockColumn.Width.IsAbsolute && StockColumn.Width.Value > 0) stockPaneWidth = StockColumn.Width.Value;

        compactLayout = availableWidth < MinimumStockWidth + MinimumDetailWidth + SplitterWidth;
        var showStockPane = compactLayout ? compactStockPaneOpen : stockPaneOpen;
        var showBoth = showStockPane && !compactLayout;
        StockColumn.MinWidth = showBoth ? MinimumStockWidth : 0;
        StockColumn.MaxWidth = showBoth ? availableWidth - MinimumDetailWidth - SplitterWidth : double.PositiveInfinity;
        StockColumn.Width = new(showBoth ? stockPaneWidth : 0);
        SplitterColumn.Width = new(showBoth ? SplitterWidth : 0);
        Grid.SetColumnSpan(StockPane, compactLayout ? 3 : 1);
        StockPane.Visibility = showStockPane ? Visibility.Visible : Visibility.Collapsed;
        StockSplitter.Visibility = showBoth ? Visibility.Visible : Visibility.Collapsed;
        DetailPane.Visibility = compactLayout && showStockPane ? Visibility.Collapsed : Visibility.Visible;
        ToggleStocksButton.Content = showStockPane ? "收起股票清单" : "展开股票清单";
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (updating || lifetime.IsCancellationRequested) return;
        updating = true;
        IsEnabled = false;
        try { await action(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or IOException or JsonException or InvalidOperationException or BackgroundServiceException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Status.Text = error switch
            {
                WatchAccessException { Code: "Forbidden" } => "此页面保存私人研究资料，请以 Windows 管理员权限打开 CRS。",
                WatchAccessException { Code: "UnknownCommand" or "UnknownQuery" } =>
                    "配套 Worker 尚未加载雪球观点追踪插件。请使用包含该插件的 Worker 版本。",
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
        var current = (await client.AskAsync(new("authors"), lifetime)).Authors ?? [];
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
            var leads = (await client.AskAsync(new("leads"), lifetime)).Leads;
            SetLeadCount(leads?.Total ?? 0);
        }
        catch (ArgumentException error) when (error.Message == "未知的观点追踪操作。")
        {
            // 旧版 Worker 未提供线索查询时，股票观点仍可刷新。
            SetLeadCount(0);
        }
    }

    private void SetLeadCount(int count)
    {
        var label = count > 0 ? $"发言线索（{count}）" : "发言线索";
        LeadsBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LeadsCount.Text = count.ToString();
        LeadsButton.ToolTip = label;
        AutomationProperties.SetName(LeadsButton, label);
    }

    private async Task RefreshStocksAsync(Opinion? recordedFromLead = null, bool resetPosition = false)
    {
        var market = ActiveMarket;
        var filter = StockFilters();
        var overview = await ReadOverviewAsync(filter);
        var preferred = recordedFromLead?.Security?.Key ?? market.SelectedKey;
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
        if (selected?.Security.Key != previous || recordedFromLead is not null) detailOffset = 0;

        market.ShowStocks(rows.DistinctBy(stock => stock.Security.Key), consumed, overview, selected);
        StockCount.Text = $"{overview.StockCount} 只";
        SortFilter.Visibility = overview.StockSortSupported ? Visibility.Visible : Visibility.Collapsed;
        StockVisibilityButton.IsEnabled = overview.StockVisibilitySupported;
        StockVisibilityButton.ToolTip = overview.HiddenStockCount is > 0
            ? $"管理股票显示（已隐藏 {overview.HiddenStockCount} 只）" : "管理股票显示";
        var coverage = overview.StockCount == 0 && overview.HiddenStockCount is > 0
            ? "当前范围内没有可显示的股票。可通过眼睛图标管理股票显示。"
            : overview.Earliest is { } from && overview.Latest is { } to
            ? $"资料覆盖 {from:yyyy-MM-dd} 至 {to:yyyy-MM-dd} · 最近录入 {overview.LastRecorded:MM-dd HH:mm}"
            : overview.StockCount == 0 ? "可在「发言线索」查看已采集的原帖。" : "";
        Status.Text = coverage;
        await RefreshDetailsAsync();
    }

    private async Task<WatchOverview> ReadOverviewAsync(ReviewFilter filter) =>
        (await client.AskAsync(new("overview", filter), lifetime)).Overview
        ?? throw new InvalidDataException("缺少股票汇总。");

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
        CancelPostBodyReads();
        Details.ItemsSource = null;
        MentionAuthorSummary.Visibility = Visibility.Collapsed;
        DetailCode.Text = selected?.Security.DisplayCode ?? "";
        if (selected is not { } activeStock)
        {
            DetailTitle.Text = "请选择股票";
            StockStanceSummary.Visibility = Visibility.Collapsed;
            SetDetailsPage(0, 0, "请选择股票");
            return;
        }

        PriorDetails.Visibility = NextDetails.Visibility = Visibility.Collapsed;
        DetailPageText.Text = "";
        DetailTitle.Text = activeStock.Security.Name;
        MentionCount.Text = activeStock.Mentions.ToString();
        BullishCount.Text = activeStock.Bullish.ToString();
        BearishCount.Text = activeStock.Bearish.ToString();
        StockStanceSummary.Visibility = Visibility.Visible;
        var request = Filters() with { Security = activeStock.Security, Offset = detailOffset,
            MentionPageSize = WatchProtocol.DetailRowsPerPage };
        var reply = await client.AskAsync(new("mentions", request), lifetime);
        var mentions = reply.Mentions ?? throw new InvalidDataException("缺少股票发言提及。");
        if (detailOffset > 0 && detailOffset >= mentions.Total)
        {
            detailOffset = 0;
            mentions = (await client.AskAsync(new("mentions", request with { Offset = 0 }), lifetime)).Mentions
                ?? throw new InvalidDataException("缺少股票发言提及。");
        }

        Details.ItemsSource = mentions.Rows.Select(x => new MentionRow(x, AuthorName(x.Account), activeStock.Security.Key)).ToArray();
        MentionCount.Text = mentions.Total.ToString();
        if (mentions.Total > 0)
        {
            MentionAuthorCounts.Text = mentions.AuthorCounts is { Length: > 0 } counts
                ? "按作者统计  " + string.Join("  ·  ", counts.Select(x => $"{AuthorName(x.Account)} {x.Count} 篇"))
                : "更新 Worker 后可查看按作者统计。";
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

    private abstract class SourceRow(string author, PostBodyRequest post, DateTimeOffset? publishedAt)
    {
        public string Author { get; } = author;
        public PostBodyRequest Post { get; } = post;
        public DateTimeOffset? PublishedAt { get; } = publishedAt;
        public string Time => PublishedAt?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm") ?? "待核对";
        public bool HasLink => Post.Url.Length > 0;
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

    private async void ManageAuthors(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var current = (await client.AskAsync(new("authors"), lifetime)).Authors ?? [];
        var dialog = new AuthorEditor(Window.GetWindow(this), current, client, lifetime);
        dialog.ShowDialog();
        await RefreshAsync();
    });

    private void OpenPostFromMenu(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: SourceRow { HasLink: true } row }) OpenSource(row);
    }

    private async void ShowPostBody(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (sender is MenuItem { DataContext: SourceRow { HasLink: true } row })
            await PostBodyViewer.OpenAsync(Window.GetWindow(this), client, row.Post, row.PublishedAt, lifetime);
    });

    private void ContentMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is TextBlock { DataContext: SourceRow { HasLink: true } row })
        {
            e.Handled = true;
            OpenSource(row);
        }
    }

    private void ContentKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBlock { DataContext: SourceRow { HasLink: true } row })
        {
            e.Handled = true;
            if (!e.IsRepeat) OpenSource(row);
        }
    }

    private void OpenSource(SourceRow row)
    {
        try { Process.Start(new ProcessStartInfo(WatchInput.SourceLink(row.Post.Url)) { UseShellExecute = true }); }
        catch (Exception error) when (error is ArgumentException or System.ComponentModel.Win32Exception)
        { Status.Text = "无法打开雪球原帖，请检查浏览器或链接。"; }
    }
}
