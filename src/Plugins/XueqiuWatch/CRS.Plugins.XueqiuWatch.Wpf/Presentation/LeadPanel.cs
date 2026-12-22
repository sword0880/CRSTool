using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Shapes;
using CRS.Plugins.XueqiuWatch.Core;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class LeadPanel : UserControl
{
    private static readonly Author AllAuthors = new("", "全部作者");
    private static readonly GroupChoice AllGroups = new(null, "全部分组");
    private static readonly GroupChoice Ungrouped = new("", "未分组");
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
    private readonly Func<Func<Task>, Task> run;
    private readonly Func<Task> opinionRecorded;
    private readonly TextBlock page = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) };
    private readonly ComboBox groupFilter = new()
    {
        DisplayMemberPath = nameof(GroupChoice.Label), Width = 120, Height = 30, FontSize = 13,
        Margin = new(0, 0, 8, 0), Padding = new(10, 3, 8, 3)
    };
    private readonly AuthorSelector filter = new()
    {
        Width = 145, Height = 30, FontSize = 13,
        Margin = new(0, 0, 8, 0), Padding = new(10, 3, 8, 3)
    };
    private readonly DatePicker dateFilter = new()
    {
        SelectedDateFormat = DatePickerFormat.Short, Width = 135, Height = 30, FontSize = 13,
        Margin = new(0, 0, 8, 0)
    };
    private readonly Ellipse coverageSignal = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button coverageToggle = new() { MinHeight = 28, Padding = new(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
    private readonly PostList links = new();
    private readonly Button prior;
    private readonly Button next;
    private Author[] authors = [];
    private AuthorDirectoryPage? cachedDirectory;
    private DateTimeOffset directoryReadAt;
    private int offset;
    private bool loadedMessages;
    private bool followToday = true;
    private bool settingDate;
    private string coverageSummary = "暂无检查";

    internal TextBlock Feedback { get; } = new() { TextWrapping = TextWrapping.Wrap };
    internal event Action<int>? CountChanged;
    internal event Action<WatchLoginStatus?>? LoginStatusChanged;
    internal bool HasLoadedMessages => loadedMessages;
    internal DateOnly? ActiveDate => followToday ? WatchProtocol.BeijingToday
        : dateFilter.SelectedDate is { } date ? DateOnly.FromDateTime(date) : null;

    internal LeadPanel(WorkerWatchClient client, CancellationToken lifetime, Func<Func<Task>, Task> run,
        Func<Task> editAuthors, Func<Task> opinionRecorded)
    {
        this.client = client;
        this.lifetime = lifetime;
        this.run = run;
        this.opinionRecorded = opinionRecorded;
        groupFilter.ItemsSource = new[] { AllGroups, Ungrouped };
        groupFilter.SelectedItem = AllGroups;
        AutomationProperties.SetName(groupFilter, "筛选分组");
        groupFilter.SelectionChanged += async (_, _) => await BrowseAsync(0, resetAuthor: true);
        filter.ItemsSource = new[] { AllAuthors };
        filter.SelectedIndex = 0;
        AutomationProperties.SetName(filter, "筛选作者");
        filter.SelectionChanged += async (_, _) => await BrowseAsync(0);
        SetDatePicker(WatchProtocol.BeijingToday);
        AutomationProperties.SetName(dateFilter, "消息发布日期（北京时间）");
        dateFilter.SelectedDateChanged += async (_, _) =>
        {
            if (settingDate) return;
            followToday = false;
            await BrowseAsync(0);
        };

        links.Configure(client, lifetime, run);
        AutomationProperties.SetName(links, "最近抓取消息列表");
        links.PostMenu.Items.Add(new Separator());
        links.PostMenu.Items.Add(PostAction("查看解析线索", SymbolRegular.Search20, ShowLeadDetailsAsync));
        links.PostMenu.Items.Add(PostAction("录入观点", SymbolRegular.Edit20, RecordOpinionAsync));

        var pagination = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 6, 0, 0) };
        page.SetResourceReference(StyleProperty, "UiHintText");
        pagination.Children.Add(page);
        prior = AsyncAction("上一页", () => BrowseAsync(Math.Max(0, offset - WatchProtocol.DetailRowsPerPage)));
        next = AsyncAction("下一页", () => BrowseAsync(offset + WatchProtocol.DetailRowsPerPage));
        next.IsEnabled = prior.IsEnabled = false;
        pagination.Children.Add(prior);
        pagination.Children.Add(next);

        var layout = new Grid();
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(links, 1);
        Grid.SetRow(pagination, 2);
        Grid.SetRow(Feedback, 3);
        layout.Children.Add(links);
        layout.Children.Add(pagination);
        var feedbackStyle = new Style(typeof(TextBlock));
        feedbackStyle.Setters.Add(new Setter(MarginProperty, new Thickness(0, 6, 0, 0)));
        var noError = new Trigger { Property = TextBlock.TextProperty, Value = "" };
        noError.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        feedbackStyle.Triggers.Add(noError);
        Feedback.Style = feedbackStyle;
        AutomationProperties.SetLiveSetting(Feedback, AutomationLiveSetting.Polite);
        layout.Children.Add(Feedback);
        var surface = new Border { Child = layout, Padding = new(12) };
        surface.SetResourceReference(StyleProperty, "UiSurfaceCard");
        var panel = new DockPanel();
        var toolbar = CreateToolbar();
        DockPanel.SetDock(toolbar, Dock.Top);
        panel.Children.Add(toolbar);
        var dates = CreateDateFilter();
        DockPanel.SetDock(dates, Dock.Top);
        panel.Children.Add(dates);
        panel.Children.Add(surface);
        Content = panel;
    }

    internal Task OpenAsync() => loadedMessages && (!followToday || dateFilter.SelectedDate == WatchProtocol.BeijingToday.ToDateTime(TimeOnly.MinValue))
        ? Task.CompletedTask : BrowseCoreAsync(0);

    internal Task RefreshAsync() { cachedDirectory = null; return BrowseCoreAsync(offset); }

    internal Task RefreshIfLoadedAsync() => loadedMessages ? RefreshAsync() : Task.CompletedTask;

    private static Button AsyncAction(string caption, Func<Task> action)
    {
        var button = new Button
        {
            Content = caption, FontSize = 13, MinHeight = 28, Margin = new(0, 0, 6, 0), Padding = new(8, 3, 8, 3)
        };
        button.Click += async (_, _) => await action();
        return button;
    }

    private WrapPanel CreateDateFilter()
    {
        var label = new TextBlock { Text = "发布日期（北京时间）", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) };
        label.SetResourceReference(StyleProperty, "UiHintText");
        var today = AsyncAction("今天", () => SelectDateAsync(today: true));
        var all = AsyncAction("全部日期", () => SelectDateAsync(today: false));
        return new() { Margin = new(0, 0, 0, 7), Children = { label, dateFilter, today, all } };
    }

    private Task SelectDateAsync(bool today) => run(async () =>
    {
        followToday = today;
        SetDatePicker(today ? WatchProtocol.BeijingToday : null);
        await BrowseCoreAsync(0);
    });

    private void SetDatePicker(DateOnly? date)
    {
        settingDate = true;
        dateFilter.SelectedDate = date?.ToDateTime(TimeOnly.MinValue);
        settingDate = false;
    }

    private DockPanel CreateToolbar()
    {
        var toolbar = new DockPanel { Margin = new(0, 0, 0, 7) };
        var refresh = AsyncAction("刷新消息", () => run(RefreshAsync));
        refresh.Content = new SymbolIcon { Symbol = SymbolRegular.ArrowClockwise20, FontSize = 17 };
        refresh.Width = 30;
        refresh.Height = 30;
        refresh.MinWidth = refresh.MinHeight = 0;
        refresh.Padding = new(0);
        refresh.Margin = new(0);
        refresh.ToolTip = "刷新消息";
        AutomationProperties.SetName(refresh, "刷新消息");
        refresh.SetResourceReference(StyleProperty, "UiGhostButton");
        var title = new TextBlock { Text = "采集状态", FontSize = 12, Margin = new(5, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "BrandTextHintBrush");
        coverageToggle.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Children = { coverageSignal, title }
        };
        coverageToggle.SetResourceReference(StyleProperty, "UiGhostButton");
        coverageSignal.SetResourceReference(Shape.FillProperty, "BrandStatusInfoBrush");
        SetCoverageButtonHint();
        coverageToggle.Click += (_, _) => new LeadCoverageDetails(Window.GetWindow(this), client, lifetime).ShowDialog();
        DockPanel.SetDock(coverageToggle, Dock.Right);
        toolbar.Children.Add(coverageToggle);
        toolbar.Children.Add(new WrapPanel { Children = { groupFilter, filter, refresh } });
        return toolbar;
    }

    private void SetCoverageButtonHint()
    {
        coverageToggle.ToolTip = $"打开采集监控（北京时间）\n{coverageSummary}";
        AutomationProperties.SetName(coverageToggle, $"打开采集监控，{coverageSummary}");
    }

    private static MenuItem PostAction(string label, SymbolRegular icon, Func<LeadRow, Task> action)
    {
        var item = new MenuItem { Header = label, Icon = new SymbolIcon { Symbol = icon, FontSize = 16 } };
        item.SetBinding(IsEnabledProperty, new Binding(nameof(PostRow.HasLink)) { FallbackValue = false });
        item.Click += async (_, _) =>
        {
            if (item.DataContext is LeadRow row) await action(row);
        };
        return item;
    }

    private Task BrowseAsync(int requestedOffset, bool resetAuthor = false) =>
        run(() => BrowseCoreAsync(requestedOffset, resetAuthor));

    private async Task BrowseCoreAsync(int requestedOffset, bool resetAuthor = false)
    {
        var date = ActiveDate;
        if (followToday && dateFilter.SelectedDate != date?.ToDateTime(TimeOnly.MinValue))
        {
            SetDatePicker(date);
            requestedOffset = 0;
        }
        var group = (groupFilter.SelectedItem as GroupChoice)?.Group;
        var account = resetAuthor ? null : (filter.SelectedItem as Author)?.Account;
        var result = await ReadAsync(requestedOffset);
        if (cachedDirectory is null || DateTimeOffset.UtcNow - directoryReadAt > TimeSpan.FromMinutes(1))
        {
            cachedDirectory = await client.ReadDirectoryAsync(false, lifetime);
            await RefreshCoverageSummaryAsync();
            directoryReadAt = DateTimeOffset.UtcNow;
        }
        var directory = cachedDirectory;
        authors = directory.Authors;
        var activeAuthors = authors.Where(author => !author.Archived).ToArray();
        var groups = new[] { AllGroups, Ungrouped }.Concat(activeAuthors.Select(author => author.Group).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCulture).Select(name => new GroupChoice(name, name))).ToArray();
        if (!groups.Any(choice => choice.Group == group))
        {
            group = null;
            account = null;
            requestedOffset = 0;
            result = await ReadAsync(0);
        }
        var scopedAuthors = activeAuthors.Where(author => group is null || (author.Group ?? "") == group).ToArray();
        if (!string.IsNullOrEmpty(account) && !scopedAuthors.Any(author => author.Account == account))
        {
            account = null;
            requestedOffset = 0;
            result = await ReadAsync(0);
        }
        if (result.Rows.Length == 0 && requestedOffset != 0)
        {
            requestedOffset = 0;
            result = await ReadAsync(0);
        }

        offset = requestedOffset;
        var byAccount = authors.ToDictionary(item => item.Account);
        groupFilter.ItemsSource = groups;
        groupFilter.SelectedItem = groups.First(choice => choice.Group == group);
        var options = new[] { AllAuthors }.Concat(scopedAuthors).ToArray();
        filter.ItemsSource = options;
        filter.SelectedItem = options.FirstOrDefault(item => item.Account == account) ?? options[0];
        var rows = result.Rows.Take(WatchProtocol.DetailRowsPerPage)
            .Select(item => new LeadRow(byAccount.GetValueOrDefault(item.Account)?.Name ?? item.Account, item)).ToArray();
        links.ShowRows(rows);
        if (rows.Length > 0) links.ScrollIntoView(rows[0]);
        page.Text = result.Total == 0 ? "暂无抓取消息" : rows.Length == 1
            ? $"第 {offset + 1} 条，共 {result.Total} 条" : $"第 {offset + 1}–{offset + rows.Length} 条，共 {result.Total} 条";
        prior.IsEnabled = offset > 0;
        next.IsEnabled = offset + rows.Length < result.Total;
        loadedMessages = true;
        CountChanged?.Invoke(result.Total);
        LoginStatusChanged?.Invoke(result.Login);

        async Task<LeadPage> ReadAsync(int pageOffset)
        {
            var current = (await client.AskAsync(new("leads", new(Account: account, Offset: pageOffset)
                { AuthorGroup = group, PublishedOn = date, PagedAuthors = true }), lifetime)).Leads ?? throw new InvalidDataException("缺少发言线索。");
            return current.AppliedPublishedOn == date ? current : throw new ArgumentException("请升级后台服务以使用消息日期筛选。");
        }
    }

    private async Task RefreshCoverageSummaryAsync()
    {
        try
        {
            var data = (await client.AskAsync(new("collection-monitor") { MonitorFilter = new(PageSize: 0) }, lifetime)).Monitor;
            if (data is null) return;
            var warnings = data.Counts.Where(c => c.State is CollectionState.Abnormal or CollectionState.Delayed).Sum(c => c.Count);
            var succeeded = data.LastSucceeded is { } time ? $"最近成功 {time:yyyy-MM-dd HH:mm}" : "暂无成功记录";
            coverageSummary = warnings > 0 ? $"{succeeded} · {warnings} 位待关注" : succeeded;
            var active = data.Counts.Where(c => c.State != CollectionState.Paused).Sum(c => c.Count);
            var normal = data.Counts.FirstOrDefault(c => c.State == CollectionState.Normal)?.Count ?? 0;
            coverageSignal.SetResourceReference(Shape.FillProperty, warnings > 0 ? "BrandStatusWarningBrush" : active > 0 && normal == active ? "BrandStatusSuccessBrush" : "BrandStatusInfoBrush");
        }
        catch (Exception error) when (error is ArgumentException or IOException or CRS.Worker.Ipc.BackgroundServiceException)
        {
            coverageSummary = "状态暂不可用，请打开采集监控查看";
            coverageSignal.SetResourceReference(Shape.FillProperty, "BrandStatusInfoBrush");
        }
        SetCoverageButtonHint();
    }

    private sealed record GroupChoice(string? Group, string Label);

    private Task ShowLeadDetailsAsync(LeadRow row) => run(async () =>
    {
        var directory = (await client.AskAsync(new("catalog"), lifetime)).Securities ?? [];
        var articleText = $"{row.Lead.Title}\n{row.Lead.Summary}\n{row.Lead.Content}";
        var stocks = WatchInput.Candidates(articleText, directory);
        var directions = WatchInput.DirectionPhrases(articleText);
        var details = new List<string>();
        if (stocks.Count > 0)
            details.Add("候选股票\n" + string.Join("、", stocks.Select(stock => $"{stock.Name}（{stock.Market} {stock.Code}）")));
        if (directions.Length > 0)
            details.Add("多空措辞\n" + string.Join("、", directions));
        if (details.Count == 0) details.Add("暂未识别到候选股票或多空措辞。");
        details.Add(row.ContentStatus);
        details.Add(row.Url);
        MessageBox.Show(Window.GetWindow(this), string.Join("\n\n", details), "解析线索（规则候选）", MessageBoxButton.OK);
    });

    private Task RecordOpinionAsync(LeadRow row) => run(async () =>
    {
        var directory = (await client.AskAsync(new("catalog"), lifetime)).Securities ?? [];
        var document = await client.ReadPostBodyAsync(row.Post, lifetime);
        var editor = new OpinionEditor(Window.GetWindow(this), authors, directory, null, client, lifetime, row.Lead, document);
        if (editor.ShowDialog() != true) return;
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, "BrandStatusSuccessBrush");
        Feedback.Text = "已录入观点。";
        await opinionRecorded();
    });

    private sealed class LeadRow(string author, PostLead lead)
        : PostRow(author, new(lead.Account, lead.Url), WatchInput.PostTime(lead.PublishedAt, WatchProtocol.BeijingNow),
            Excerpt(lead), collectedAt: lead.FirstSeen, canReadOriginal: lead.PostBodyRevision > 0, showBodyInline: true)
    {
        public PostLead Lead { get; } = lead;

        private static string Excerpt(PostLead lead)
        {
            var title = lead.Title.Trim();
            var summary = (string.IsNullOrWhiteSpace(lead.Summary) ? lead.Content : lead.Summary).Trim();
            if (title.Length == 0) return summary;
            return summary.Length == 0 || summary == title ? title : $"{title}\n{summary}";
        }
        public string ContentStatus => Lead.PostBodyRevision > 0 ? $"全文 · {PostBody.SourceLabel(Lead.BodySource)}" :
            OriginalPageStatus + (Lead.Summary.Length > 0 || Lead.Content.Length > 0 ? "已抓取片段" : "仅有原帖链接");
        private string OriginalPageStatus
        {
            get
            {
                var status = Lead.OriginalPageState switch
                {
                    "BodyUnavailable" => "原帖正文不完整",
                    "AccessRestricted" => "原帖访问受限",
                    "RateLimited" => "雪球限流",
                    "Unavailable" => "原帖读取失败",
                    _ => ""
                };
                if (status.Length == 0) return "";
                return Lead.OriginalPageHttpStatus is { } code ? $"{status}（HTTP {code}） · " : $"{status} · ";
            }
        }
        public string Url => Lead.Url;
    }
}
