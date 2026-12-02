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

internal sealed class LeadWindow : WatchEditor
{
    private static readonly Author AllAuthors = new("", "全部作者");
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
    private readonly TextBlock page = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) };
    private readonly ComboBox filter = new() { DisplayMemberPath = nameof(Author.Name) };
    private readonly LeadCoverageDetails coverage = new() { Visibility = Visibility.Collapsed };
    private readonly Ellipse coverageSignal = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock coverageSummary = new() { Text = "暂无检查", VerticalAlignment = VerticalAlignment.Center };
    private readonly SymbolIcon coverageChevron = new() { Symbol = SymbolRegular.ChevronDown20, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button coverageToggle = new() { MinHeight = 32, Padding = new(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
    private readonly PostList links = new();
    private readonly Button prior;
    private readonly Button next;
    private Author[] authors = [];
    private int offset;
    internal Opinion? SavedOpinion { get; private set; }

    internal LeadWindow(Window? owner, WorkerWatchClient client, CancellationToken lifetime)
        : base(owner, "最近抓取消息", 890)
    {
        this.client = client;
        this.lifetime = lifetime;
        SizeToContent = SizeToContent.Manual;
        Height = SystemParameters.WorkArea.Height * .82;
        MinHeight = Math.Min(420, Height);
        MinWidth = 580;
        filter.Width = 168;
        filter.ItemsSource = new[] { AllAuthors };
        filter.SelectedIndex = 0;
        AutomationProperties.SetName(filter, "筛选作者");
        filter.SelectionChanged += async (_, _) => await BrowseAsync(0);

        links.Configure(client, lifetime, action => WithFeedbackAsync(action, lifetime));
        AutomationProperties.SetName(links, "最近抓取消息列表");
        links.PostMenu.Items.Add(new Separator());
        links.PostMenu.Items.Add(PostAction("查看解析线索", SymbolRegular.Search20, ShowLeadDetailsAsync));
        links.PostMenu.Items.Add(PostAction("录入观点", SymbolRegular.Edit20, RecordOpinionAsync));
        links.PostMenu.Items.Add(new Separator());
        var close = new MenuItem { Header = "关闭窗口", Icon = new SymbolIcon { Symbol = SymbolRegular.Dismiss20, FontSize = 16 } };
        close.Click += (_, _) => Close();
        links.PostMenu.Items.Add(close);

        var pagination = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 6, 0, 0) };
        page.SetResourceReference(StyleProperty, "UiHintText");
        pagination.Children.Add(page);
        prior = AsyncAction("上一页", () => BrowseAsync(Math.Max(0, offset - WatchProtocol.DetailRowsPerPage)));
        next = AsyncAction("下一页", () => BrowseAsync(offset + WatchProtocol.DetailRowsPerPage));
        next.IsEnabled = prior.IsEnabled = false;
        pagination.Children.Add(prior);
        pagination.Children.Add(next);

        coverage.ConfigureRequested += async () => await ConfigureAsync();
        var layout = new Grid { Margin = new(18, 14, 18, 14) };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(CreateToolbar());
        Grid.SetRow(coverage, 1);
        Grid.SetRow(links, 2);
        Grid.SetRow(pagination, 3);
        Grid.SetRow(ErrorText, 4);
        layout.Children.Add(coverage);
        layout.Children.Add(links);
        layout.Children.Add(pagination);
        var errorStyle = new Style(typeof(TextBlock));
        var noError = new Trigger { Property = TextBlock.TextProperty, Value = "" };
        noError.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        errorStyle.Triggers.Add(noError);
        ErrorText.Style = errorStyle;
        layout.Children.Add(ErrorText);
        Content = layout;
        Loaded += async (_, _) => await BrowseAsync(0);
    }

    private DockPanel CreateToolbar()
    {
        var toolbar = new DockPanel { LastChildFill = false, Margin = new(0, 0, 0, 9) };
        var refresh = AsyncAction("刷新消息", () => BrowseAsync(offset));
        refresh.Content = new SymbolIcon { Symbol = SymbolRegular.ArrowClockwise20, FontSize = 17 };
        refresh.Width = 34;
        refresh.Height = 34;
        refresh.MinWidth = refresh.MinHeight = 0;
        refresh.Padding = new(0);
        refresh.Margin = new(7, 0, 0, 0);
        refresh.ToolTip = "刷新消息";
        AutomationProperties.SetName(refresh, "刷新消息");
        refresh.SetResourceReference(StyleProperty, "UiGhostButton");
        var authorPicker = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children = { new Label { Content = "作者", Target = filter, VerticalAlignment = VerticalAlignment.Center }, filter, refresh }
        };
        toolbar.Children.Add(authorPicker);

        var title = new TextBlock { Text = "采集状态", FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new(6, 0, 8, 0) };
        title.VerticalAlignment = VerticalAlignment.Center;
        coverageSummary.SetResourceReference(StyleProperty, "UiHintText");
        coverageChevron.Margin = new(7, 0, 0, 0);
        coverageToggle.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Children = { coverageSignal, title, coverageSummary, coverageChevron }
        };
        coverageToggle.SetResourceReference(StyleProperty, "UiGhostButton");
        coverageSignal.SetResourceReference(Shape.FillProperty, "BrandStatusInfoBrush");
        SetCoverageButtonHint();
        coverageToggle.Click += (_, _) =>
        {
            var expanded = coverage.Visibility == Visibility.Visible;
            coverage.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
            coverageChevron.Symbol = expanded ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronUp20;
            SetCoverageButtonHint();
        };
        DockPanel.SetDock(coverageToggle, Dock.Right);
        toolbar.Children.Add(coverageToggle);
        return toolbar;
    }

    private void SetCoverageButtonHint()
    {
        var action = coverage.Visibility == Visibility.Visible ? "收起" : "展开";
        coverageToggle.ToolTip = $"{action}作者采集状态（北京时间）";
        AutomationProperties.SetName(coverageToggle, $"{action}作者采集状态，{coverageSummary.Text}");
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

    private Task ConfigureAsync() => WithFeedbackAsync(async () =>
    {
        var data = await client.AskAsync(new("authors"), lifetime);
        new AuthorEditor(this, data.Authors ?? [], client, lifetime).ShowDialog();
        await BrowseCoreAsync(0);
    }, lifetime);

    private Task BrowseAsync(int requestedOffset) =>
        WithFeedbackAsync(() => BrowseCoreAsync(requestedOffset), lifetime);

    private async Task BrowseCoreAsync(int requestedOffset)
    {
        var account = (filter.SelectedItem as Author)?.Account;
        var current = await client.AskAsync(new("leads", new(Account: account, Offset: requestedOffset)), lifetime);
        var result = current.Leads ?? throw new InvalidDataException("缺少发言线索。");
        offset = requestedOffset;
        if (result.Rows.Length == 0 && offset != 0)
        {
            offset = 0;
            result = (await client.AskAsync(new("leads", new(Account: account)), lifetime)).Leads
                ?? throw new InvalidDataException("缺少发言线索。");
        }

        authors = result.Authors;
        var byAccount = authors.ToDictionary(item => item.Account);
        var options = new[] { AllAuthors }.Concat(result.Authors).ToArray();
        filter.ItemsSource = options;
        filter.SelectedItem = options.FirstOrDefault(item => item.Account == account) ?? options[0];
        ShowCoverage(result.Coverage);
        var rows = result.Rows.Take(WatchProtocol.DetailRowsPerPage)
            .Select(item => new LeadRow(byAccount.GetValueOrDefault(item.Account)?.Name ?? item.Account, item)).ToArray();
        links.ShowRows(rows);
        if (rows.Length > 0) links.ScrollIntoView(rows[0]);
        page.Text = result.Total == 0 ? "暂无抓取消息" : $"第 {offset + 1}–{offset + rows.Length} 条，共 {result.Total} 条";
        prior.IsEnabled = offset > 0;
        next.IsEnabled = offset + rows.Length < result.Total;
    }

    private void ShowCoverage(AuthorCoverage[] result)
    {
        var byAccount = result.ToDictionary(item => item.Account);
        var rows = authors.Select(author => CoverageRow(author, byAccount.GetValueOrDefault(author.Account))).ToArray();
        coverage.ShowAuthors(rows);
        var active = rows.Where((_, index) => authors[index] is { Active: true, Archived: false }).ToArray();
        var latest = active.Select(row => row.CheckedAt).Max();
        var warnings = active.Count(row => row.Tone == "Warning");
        var pending = active.Count(row => row.CheckedAt is null);
        var summary = latest is { } checkedAt ? $"最近 {checkedAt.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}" : "暂无检查";
        var detail = warnings > 0 ? $" · {warnings} 位待关注" : latest is not null && pending > 0 ? $" · {pending} 位待检查" : "";
        coverageSummary.Text = summary + detail;
        var indicator = warnings > 0 ? "BrandStatusWarningBrush" : active.Length > 0 && active.All(row => row.Tone == "Success")
            ? "BrandStatusSuccessBrush" : "BrandStatusInfoBrush";
        coverageSignal.SetResourceReference(Shape.FillProperty, indicator);
        SetCoverageButtonHint();
    }

    private static AuthorCoverageRow CoverageRow(Author author, AuthorCoverage? item)
    {
        var timeline = item?.Timeline;
        if (author.Archived) return new(author.Name, timeline?.CheckedAt, "已移除", "Info");
        if (!author.Active) return new(author.Name, timeline?.CheckedAt, "已暂停", "Info");
        var (status, tone) = timeline switch
        {
            { State: "Read", Matches: > 0 } => ($"返回 {timeline.Matches} 条", "Success"),
            { State: "Read" } => ("无新增动态", "Success"),
            { State: "Backfilling" } => ("正在回补近 30 天", "Info"),
            { State: "Partial" } => ("动态未读全", "Warning"),
            { State: "RateLimited" } => ("雪球限流", "Warning"),
            { State: "AccessRestricted" } => ("访问受限", "Warning"),
            not null => ("读取失败", "Warning"),
            _ => ("尚未检查", "Info")
        };
        if (item?.BackfillPending == true && timeline?.State != "Backfilling") status += " · 近 30 天回补待续";
        return new(author.Name, timeline?.CheckedAt, status, tone);
    }

    private Task ShowLeadDetailsAsync(LeadRow row) => WithFeedbackAsync(async () =>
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
        MessageBox.Show(this, string.Join("\n\n", details), "解析线索（规则候选）", MessageBoxButton.OK);
    }, lifetime);

    private Task RecordOpinionAsync(LeadRow row) => WithFeedbackAsync(async () =>
    {
        var directory = (await client.AskAsync(new("catalog"), lifetime)).Securities ?? [];
        var document = await client.ReadPostBodyAsync(row.Post, lifetime);
        var editor = new OpinionEditor(this, authors, directory, null, client, lifetime, row.Lead, document);
        if (editor.ShowDialog() != true) return;
        SavedOpinion = editor.SavedOpinion;
        CloseAfterSave();
    }, lifetime);

    private sealed class LeadRow(string author, PostLead lead)
        : PostRow(author, new(lead.Account, lead.Url), WatchInput.PostTime(lead.PublishedAt, WatchProtocol.BeijingNow),
            Excerpt(lead), collectedAt: lead.FirstSeen, canReadOriginal: lead.PostBodyRevision > 0)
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
