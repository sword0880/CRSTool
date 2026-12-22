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
    private CollectionMonitorPage? current;

    internal LeadCoverageDetails(Window? owner, WorkerWatchClient client, CancellationToken token)
    {
        this.client = client;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        InitializeComponent();
        if (owner is not null) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
        StateFilter.ItemsSource = new[] { new Choice<CollectionState>(null, "全部状态") }.Concat(Enum.GetValues<CollectionState>().Select(s => new Choice<CollectionState>(s, Label(s))));
        StateFilter.SelectedIndex = 0;
        PriorityFilter.ItemsSource = new[] { new Choice<AuthorPriority>(null, "全部优先级"), new(AuthorPriority.High, "重点"), new(AuthorPriority.Normal, "普通"), new(AuthorPriority.Low, "低活跃") };
        PriorityFilter.SelectedIndex = 0;
        PageSizeFilter.ItemsSource = new[] { 50, 100, 200 };
        PageSizeFilter.SelectedIndex = 0;
        Loaded += async (_, _) => { ready = true; refreshTimer.Start(); await LoadAsync(); };
        Closed += (_, _) => { ready = false; refreshTimer.Stop(); searchTimer.Stop(); lifetime.Cancel(); request?.Cancel(); lifetime.Dispose(); };
        refreshTimer.Tick += async (_, _) => { if (request is null && !searchTimer.IsEnabled) await LoadAsync(); };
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
        previousOffsets.Clear(); offset = 0;
        return LoadAsync();
    }
    private async void RefreshClicked(object sender, RoutedEventArgs e) => await LoadAsync();
    private async void PreviousClicked(object sender, RoutedEventArgs e)
    {
        if (previousOffsets.TryPop(out var previous)) { offset = previous; await LoadAsync(); }
    }
    private async void NextClicked(object sender, RoutedEventArgs e)
    {
        if (rowCount <= 0) return;
        previousOffsets.Push(offset); offset += rowCount; await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (!ready || lifetime.IsCancellationRequested) return;
        var sequence = ++version;
        request?.Cancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        request = cancellation;
        var token = cancellation.Token;
        PreviousButton.IsEnabled = NextButton.IsEnabled = false;
        Snapshot.Text = current is null ? "正在读取后台状态…" : $"正在刷新 · 上次更新 {Time(current.SnapshotAt)}";
        try
        {
            CollectionMonitorFilter filter = new(SearchBox.Text.Trim(), (StateFilter.SelectedItem as Choice<CollectionState>)?.Value,
                (PriorityFilter.SelectedItem as Choice<AuthorPriority>)?.Value, offset, (int)PageSizeFilter.SelectedItem);
            var data = (await client.AskAsync(new("collection-monitor") { MonitorFilter = filter }, token)).Monitor
                ?? throw new InvalidDataException("后台未返回采集状态。");
            if (!ready || sequence != version) return;
            if (data.Rows.Length == 0 && offset > 0)
            {
                previousOffsets.Clear(); offset = 0; await LoadAsync(); return;
            }
            current = data;
            rowCount = data.Rows.Length;
            var selectedAccount = (Authors.SelectedItem as MonitorRow)?.Account;
            var rows = data.Rows.Select(row => new MonitorRow(row)).ToArray();
            Authors.ItemsSource = rows;
            Authors.SelectedItem = rows.FirstOrDefault(row => row.Account == selectedAccount);
            if (Authors.SelectedItem is null) Details.Text = "选择作者，查看最近采集结果和重试信息。";
            ShowSummary(data);
            var active = data.Counts.Where(c => c.State != CollectionState.Paused).Sum(c => c.Count);
            var normal = data.Counts.FirstOrDefault(c => c.State == CollectionState.Normal)?.Count ?? 0;
            var coverage = active == 0 ? "—" : $"{(double)normal / active:P1}";
            Snapshot.Text = $"北京时间 · {Time(data.SnapshotAt)} 更新 · 最近成功 {Time(data.LastSucceeded)} · 正常覆盖率 {coverage} · 每 60 秒自动刷新";
            Notice.Text = data.RestrictedUntil is { } until ? $"动态接口暂停至 {Time(until)}（{data.RestrictionReason}）；到期时间不代表实际执行时间。" :
                data.PriorityScheduling ? "按异常、延迟优先排列。预计最早到期受任务状态、请求额度与退避影响。" : "当前名单沿用原任务计划；保存后台采集频率后可显示优先级到期时间。";
            PageText.Text = data.Total == 0 ? "没有符合条件的作者" : $"第 {offset + 1}–{offset + rowCount} 位，共 {data.Total} 位";
            PreviousButton.IsEnabled = previousOffsets.Count > 0;
            NextButton.IsEnabled = offset + rowCount < data.Total && rowCount > 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or BackgroundServiceException)
        {
            if (!ready || sequence != version) return;
            Snapshot.Text = current is null ? "采集状态暂不可用" : $"刷新失败 · 保留 {Time(current.SnapshotAt)} 的数据";
            Notice.Text = error is ArgumentException { Message: "未知的观点追踪操作。" } ? "请升级后台雪球插件以使用采集监控。" : $"读取失败：{error.Message}";
            // Do not navigate based on stale pagination; retry or change filters.
        }
        finally { if (ReferenceEquals(request, cancellation)) request = null; }
    }

    private void ShowSummary(CollectionMonitorPage data)
    {
        SummaryTiles.Children.Clear();
        AddTile("观察人数", data.Counts.Sum(c => c.Count), null);
        foreach (var state in new[] { CollectionState.Normal, CollectionState.Waiting, CollectionState.Running, CollectionState.Backfill, CollectionState.Delayed, CollectionState.Abnormal, CollectionState.Paused })
            AddTile(Label(state), data.Counts.FirstOrDefault(c => c.State == state)?.Count ?? 0, state);
        void AddTile(string label, int count, CollectionState? state)
        {
            var number = new TextBlock { Text = count.ToString(), FontSize = 20, FontWeight = FontWeights.SemiBold };
            if (state is CollectionState.Abnormal or CollectionState.Delayed) number.SetResourceReference(TextBlock.ForegroundProperty, "BrandStatusWarningBrush");
            else if (state == CollectionState.Normal) number.SetResourceReference(TextBlock.ForegroundProperty, "BrandStatusSuccessBrush");
            var caption = new TextBlock { Text = label, FontSize = 12 };
            var button = new Button { MinWidth = 100, Padding = new(12, 4, 12, 4), Margin = new(0, 0, 4, 3),
                Content = new StackPanel { Children = { caption, number } } };
            button.SetResourceReference(StyleProperty, "UiGhostButton");
            button.ToolTip = $"筛选{label}";
            AutomationProperties.SetName(button, $"{label}：{count} 位，点击筛选");
            button.Click += (_, _) => StateFilter.SelectedItem = StateFilter.Items.Cast<Choice<CollectionState>>().First(c => c.Value == state);
            SummaryTiles.Children.Add(button);
        }
    }

    private void AuthorSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Authors.SelectedItem is not MonitorRow item) return;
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
    private sealed record Choice<T>(T? Value, string Label) where T : struct;
    private sealed record MonitorRow(CollectionMonitorRow Row)
    {
        public string Name => Row.Name;
        public string Account => Row.Account;
        public string PriorityLabel => Row.Priority switch { AuthorPriority.High => "重点", AuthorPriority.Low => "低活跃", _ => "普通" };
        public CollectionState State => Row.State;
        public string StateLabel => Label(State);
        public int TodayCount => Row.TodayCount;
        public string SucceededTime => Time(Row.LastSucceeded);
        public string AttemptTime => Time(Row.LastAttempt);
        public string EligibleTime => State == CollectionState.Paused ? "—" : Row.EligibleAt is null ? "按任务计划" : Time(Row.EligibleAt);
    }
}
