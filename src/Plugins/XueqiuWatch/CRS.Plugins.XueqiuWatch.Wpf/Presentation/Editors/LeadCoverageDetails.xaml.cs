using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal partial class LeadCoverageDetails : Window
{
    private readonly WorkerWatchClient client;
    private readonly CancellationTokenSource lifetime;
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly Stack<int> previousOffsets = new();
    private CancellationTokenSource? request;
    private bool ready;
    private int offset;
    private int rowCount;
    private int version;
    private DateTimeOffset? lastUpdate;
    private readonly bool portfolios;
    internal PortfolioMonitor? PortfolioSnapshot { get; private set; }
    private string SelectionHint => portfolios ? "选择组合，查看同步结果和历史回补进度。" : "选择作者，查看最近采集结果和重试信息。";

    internal LeadCoverageDetails(Window? owner, WorkerWatchClient client, CancellationToken token, bool portfolios = false)
    {
        this.client = client;
        this.portfolios = portfolios;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        InitializeComponent();
        if (owner is not null) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
        if (portfolios)
        {
            Title = "雪球组合采集状态";
            Heading.Text = "组合采集状态";
            SearchLabel.Text = "组合名称、代码、主理人或分组";
            AutomationProperties.SetName(SearchBox, "搜索" + SearchLabel.Text);
            PriorityPanel.Visibility = Visibility.Collapsed;
            PriorityWidth.Width = new(0);
            PageSizeLabel.Text = "每页组合数";
            AutomationProperties.SetName(PageSizeFilter, PageSizeLabel.Text);
            AutomationProperties.SetName(Entries, "组合采集状态明细");
            NameColumn.Header = "组合";
            CategoryColumn.Header = "分组";
            CategoryColumn.Width = new(120);
            CountColumn.Header = "成功调仓";
            DueColumn.Header = "下次计划";
            Details.Text = SelectionHint;
            StateFilter.ItemsSource = Choices<PortfolioState>(PortfolioMonitorRow.Label);
        }
        else StateFilter.ItemsSource = Choices<CollectionState>(Label);
        StateFilter.SelectedIndex = 0;
        PriorityFilter.ItemsSource = new[] { new Choice<AuthorPriority>(null, "全部优先级"), new(AuthorPriority.High, "重点"), new(AuthorPriority.Normal, "普通"), new(AuthorPriority.Low, "低活跃") };
        PriorityFilter.SelectedIndex = 0;
        PageSizeFilter.ItemsSource = new[] { 50, 100, 200 };
        PageSizeFilter.SelectedIndex = 0;
        Loaded += async (_, _) => { ready = true; refreshTimer.Start(); await LoadAsync(refresh: true); };
        Closed += (_, _) => { ready = false; refreshTimer.Stop(); searchTimer.Stop(); lifetime.Cancel(); request?.Cancel(); lifetime.Dispose(); };
        refreshTimer.Tick += async (_, _) => { if (request is null && !searchTimer.IsEnabled) await LoadAsync(refresh: true); };
        searchTimer.Tick += async (_, _) => { searchTimer.Stop(); await ResetAsync(); };
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready) return;
        searchTimer.Stop(); searchTimer.Start();
    }
    private async void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) await ResetAsync();
    }
    private Task ResetAsync()
    {
        searchTimer.Stop();
        NoticeScroll.ScrollToTop();
        previousOffsets.Clear(); offset = 0;
        return LoadAsync();
    }
    private async void RefreshClicked(object sender, RoutedEventArgs e) => await LoadAsync(refresh: true);
    private async void PreviousClicked(object sender, RoutedEventArgs e)
    {
        if (previousOffsets.TryPop(out var previous)) { offset = previous; await LoadAsync(); }
    }
    private async void NextClicked(object sender, RoutedEventArgs e)
    {
        if (rowCount <= 0) return;
        previousOffsets.Push(offset); offset += rowCount; await LoadAsync();
    }

    private async Task LoadAsync(bool refresh = false)
    {
        if (!ready || lifetime.IsCancellationRequested) return;
        var sequence = ++version;
        request?.Cancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        request = cancellation;
        var token = cancellation.Token;
        PreviousButton.IsEnabled = NextButton.IsEnabled = false;
        Snapshot.Text = lastUpdate is null ? "正在读取后台状态…" : $"正在刷新 · 上次更新 {Time(lastUpdate)}";
        try
        {
            if (portfolios)
            {
                var monitor = refresh || PortfolioSnapshot is null
                    ? await PortfolioMonitor.ReadAsync(client.PortfoliosAsync, token) : PortfolioSnapshot;
                if (!ready || sequence != version) return;
                PortfolioSnapshot = monitor;
                ShowPortfolios(monitor);
                return;
            }
            CollectionMonitorFilter filter = new(SearchBox.Text.Trim(), (StateFilter.SelectedItem as Choice<CollectionState>)?.Value,
                (PriorityFilter.SelectedItem as Choice<AuthorPriority>)?.Value, offset, (int)PageSizeFilter.SelectedItem);
            var data = (await client.AskAsync(new("collection-monitor") { MonitorFilter = filter }, token)).Monitor
                ?? throw new InvalidDataException("后台未返回采集状态。");
            if (!ready || sequence != version) return;
            if (data.Rows.Length == 0 && offset > 0)
            {
                previousOffsets.Clear(); offset = 0; await LoadAsync(); return;
            }
            ShowAuthors(data);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException or BackgroundServiceException)
        {
            if (!ready || sequence != version) return;
            NoticeScroll.ScrollToTop();
            PortfolioSnapshot = null;
            Snapshot.Text = lastUpdate is null ? "采集状态暂不可用" : $"刷新失败 · 保留 {Time(lastUpdate)} 的数据";
            Notice.Text = error is ArgumentException { Message: "未知的观点追踪操作。" } ? "请升级后台雪球插件以使用采集监控。" : $"读取失败：{error.Message}";
            // Do not navigate based on stale pagination; retry or change filters.
        }
        finally { if (ReferenceEquals(request, cancellation)) request = null; }
    }

    private void ShowAuthors(CollectionMonitorPage data)
    {
        ShowPage(data.Rows.Select(row => new MonitorRow(row)).ToArray(), data.Total, data.SnapshotAt);
        ShowSummary(data);
        var active = data.Counts.Where(c => c.State != CollectionState.Paused).Sum(c => c.Count);
        var normal = data.Counts.FirstOrDefault(c => c.State == CollectionState.Normal)?.Count ?? 0;
        var coverage = active == 0 ? "—" : $"{(double)normal / active:P1}";
        Snapshot.Text = $"北京时间 · {Time(data.SnapshotAt)} 更新 · 最近成功 {Time(data.LastSucceeded)} · 正常覆盖率 {coverage} · 每 60 秒自动刷新";
        Notice.Text = (data.RestrictedUntil is { } until ? $"动态接口暂停至 {Time(until)}（{data.RestrictionReason}）；到期时间不代表实际执行时间。" :
            data.PriorityScheduling ? "按异常、延迟优先排列。预计最早到期受任务状态、请求额度与退避影响。" : "当前名单沿用原任务计划；保存后台采集频率后可显示优先级到期时间。")
            + Capacity(data);
    }

    private void ShowPage(Array rows, int total, DateTimeOffset snapshotAt)
    {
        lastUpdate = snapshotAt;
        rowCount = rows.Length;
        var selected = Entries.SelectedValue;
        Entries.ItemsSource = rows;
        if (selected != null) Entries.SelectedValue = selected;
        if (Entries.SelectedItem is null) Details.Text = SelectionHint;
        var unit = portfolios ? "个" : "位";
        PageText.Text = total == 0 ? (portfolios ? "没有符合条件的组合" : "没有符合条件的作者")
            : $"第 {offset + 1}–{offset + rowCount} {unit}，共 {total} {unit}";
        PreviousButton.IsEnabled = previousOffsets.Count > 0;
        NextButton.IsEnabled = offset + rowCount < total && rowCount > 0;
    }

    private void ShowPortfolios(PortfolioMonitor data)
    {
        var matches = data.Filter(SearchBox.Text.Trim(), (StateFilter.SelectedItem as Choice<PortfolioState>)?.Value);
        if (offset >= matches.Length) { previousOffsets.Clear(); offset = 0; }
        ShowPage(matches.Skip(offset).Take((int)PageSizeFilter.SelectedItem).ToArray(), matches.Length, data.SnapshotAt);
        SummaryTiles.Children.Clear();
        AddTile<PortfolioState>("组合总数", data.Rows.Length, null);
        foreach (var state in new[] { PortfolioState.Normal, PortfolioState.Waiting, PortfolioState.Backfill,
                     PortfolioState.Abnormal, PortfolioState.Preview, PortfolioState.Paused })
            AddTile<PortfolioState>(PortfolioMonitorRow.Label(state), data.Rows.Count(row => row.State == state), state);
        var coverage = data.Active == 0 ? "—" : $"{(double)data.Normal / data.Active:P1}";
        Snapshot.Text = $"北京时间 · {Time(data.SnapshotAt)} 更新 · 最近成功 {Time(data.LastSucceeded)} · 正常覆盖率 {coverage} · 每 60 秒自动刷新";
        Notice.Text = data.RestrictedUntil is { } until ? $"组合接口暂停至 {Time(until)}，恢复后按任务计划同步。"
            : "统计全部未归档组合，异常优先显示。下次计划可能受任务调度和接口限制影响。";
    }

    private void ShowSummary(CollectionMonitorPage data)
    {
        SummaryTiles.Children.Clear();
        AddTile<CollectionState>("观察人数", data.Counts.Sum(c => c.Count), null);
        foreach (var state in new[] { CollectionState.Normal, CollectionState.Waiting, CollectionState.Running, CollectionState.Backfill, CollectionState.Delayed, CollectionState.Abnormal, CollectionState.Paused })
            AddTile<CollectionState>(Label(state), data.Counts.FirstOrDefault(c => c.State == state)?.Count ?? 0, state);
    }

    private void AddTile<T>(string label, int count, T? state) where T : struct
    {
        var number = new TextBlock { Text = count.ToString(), FontSize = 20, FontWeight = FontWeights.SemiBold };
        if (state is CollectionState.Abnormal or CollectionState.Delayed or PortfolioState.Abnormal)
            number.SetResourceReference(TextBlock.ForegroundProperty, "BrandStatusWarningBrush");
        else if (state is CollectionState.Normal or PortfolioState.Normal)
            number.SetResourceReference(TextBlock.ForegroundProperty, "BrandStatusSuccessBrush");
        var caption = new TextBlock { Text = label, FontSize = 12 };
        var button = new Button { MinWidth = 0, Padding = new(2), HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Children = { caption, number } } };
        button.SetResourceReference(StyleProperty, "UiGhostButton");
        button.ToolTip = $"筛选{label}";
        AutomationProperties.SetName(button, $"{label}：{count} {(portfolios ? "个" : "位")}，点击筛选");
        button.Click += (_, _) => StateFilter.SelectedItem = StateFilter.Items.Cast<Choice<T>>().First(c => Nullable.Equals(c.Value, state));
        SummaryTiles.Children.Add(button);
    }

    private void EntrySelected(object sender, SelectionChangedEventArgs e)
    {
        DetailsScroll.ScrollToTop();
        if (Entries.SelectedItem is PortfolioMonitorRow portfolio) { Details.Text = portfolio.Details; return; }
        if (Entries.SelectedItem is not MonitorRow item) return;
        var row = item.Row;
        var status = row.TimelineState switch
        {
            "Read" => "已读完动态", "Backfilling" => "历史动态回补待续", "Partial" => "动态未读全",
            "AccessRestricted" => "访问受限", "RateLimited" => "雪球限流", "Unavailable" => "读取失败", null => "尚无采集记录", _ => row.TimelineState
        };
        Details.Text = $"{row.Name} · {status}{(row.HttpStatus is { } code ? $"（HTTP {code}）" : "")} · 最近读取 {row.Pages} 页 · {(row.BackfillPending ? "历史回补尚未完成" : "无待回补记录")}" +
            (row.RetryAt is { } retry ? $" · 最近记录的重试时间 {Time(retry)}" : "");
    }

    private static string Label(CollectionState state) => state switch
    {
        CollectionState.Abnormal => "采集异常", CollectionState.Delayed => "采集延迟", CollectionState.Running => "采集中",
        CollectionState.Backfill => "回补/续采", CollectionState.Waiting => "等待采集", CollectionState.Normal => "采集正常", _ => "已暂停"
    };
    private static string Time(DateTimeOffset? time) => time?.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm") ?? "—";

    /// <summary>需求大于额度时说明是过载而不是卡住；旧 Worker 不返回这两项时不显示。</summary>
    internal static string Capacity(CollectionMonitorPage data)
    {
        if (data.DemandPagesPerHour is not { } demand || data.SupplyPagesPerHour is not { } supply || supply <= 0) return "";
        var need = (int)Math.Ceiling(demand);
        return demand <= supply
            ? $" 按当前间隔每小时约需 {need} 页，额度 {supply} 页。"
            : $" 按当前间隔每小时约需 {need} 页，额度只有 {supply} 页，约为需求的 {supply / demand:P0}，部分作者会持续延迟。可调高「动态请求额度」、放宽采集间隔或把不活跃作者设为低活跃。";
    }
    private sealed record Choice<T>(T? Value, string Label) where T : struct;
    private static IEnumerable<Choice<T>> Choices<T>(Func<T, string> label) where T : struct, Enum =>
        new[] { new Choice<T>(null, "全部状态") }.Concat(Enum.GetValues<T>().Select(s => new Choice<T>(s, label(s))));
    private sealed record MonitorRow(CollectionMonitorRow Row)
    {
        public string Name => Row.Name;
        public string Id => Row.Account;
        public string Category => Row.Priority switch { AuthorPriority.High => "重点", AuthorPriority.Low => "低活跃", _ => "普通" };
        public CollectionState State => Row.State;
        public string StateLabel => Label(State);
        public int Count => Row.TodayCount;
        public string SucceededTime => Time(Row.LastSucceeded);
        public string AttemptTime => Time(Row.LastAttempt);
        public string EligibleTime => State == CollectionState.Paused ? "—" : Row.EligibleAt is null ? "按任务计划" : Time(Row.EligibleAt);
    }
}
