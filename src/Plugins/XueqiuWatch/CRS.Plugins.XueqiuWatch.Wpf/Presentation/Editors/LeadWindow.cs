using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class LeadWindow : WatchEditor
{
    private static readonly Author AllAuthors = new("", "全部作者");
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
    private readonly TextBlock source = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 8) };
    private readonly TextBlock page = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) };
    private readonly ComboBox filter = new() { DisplayMemberPath = nameof(Author.Name) };
    private readonly DataGrid coverage = Grid(195);
    private readonly PostList links = new() { Height = Math.Clamp(SystemParameters.WorkArea.Height * .52, 180, 460) };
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
        filter.Width = 168;
        filter.ItemsSource = new[] { AllAuthors };
        filter.SelectedIndex = 0;
        AutomationProperties.SetName(filter, "筛选作者");
        Fields.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new(0, 0, 0, 8),
            Children = { new Label { Content = "作者", Target = filter, VerticalAlignment = VerticalAlignment.Center }, filter }
        });
        filter.SelectionChanged += async (_, _) => await BrowseAsync(0);

        links.Configure(client, lifetime, action => WithFeedbackAsync(action, lifetime));
        AutomationProperties.SetName(links, "最近抓取消息列表");
        Fields.Children.Add(links);
        var pagination = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 6, 0, 0) };
        pagination.Children.Add(page);
        prior = AsyncAction("上一页", () => BrowseAsync(Math.Max(0, offset - WatchProtocol.DetailRowsPerPage)));
        next = AsyncAction("下一页", () => BrowseAsync(offset + WatchProtocol.DetailRowsPerPage));
        next.IsEnabled = prior.IsEnabled = false;
        pagination.Children.Add(prior);
        pagination.Children.Add(next);
        Fields.Children.Add(pagination);

        SetColumns(coverage, ("作者", nameof(AuthorCoverageRow.Author)),
            ("最近检查（北京时间）", nameof(AuthorCoverageRow.Checked)), ("采集状态", nameof(AuthorCoverageRow.Status)));
        AutomationProperties.SetName(coverage, "作者采集状态");
        Fields.Children.Add(new Expander
        {
            Header = "采集状态", Content = new StackPanel
            {
                Children = { source, coverage, AsyncAction("设置作者", ConfigureAsync) }
            }
        });

        Finish(AsyncAction("刷新", () => BrowseAsync(offset)), AsyncAction("打开原帖", OpenLeadAsync),
            AsyncAction("查看正文", OpenPostBodyAsync), AsyncAction("查看解析线索", ShowLeadDetailsAsync),
            AsyncAction("录入观点", RecordOpinionAsync), Action("关闭", Close));
        Loaded += async (_, _) => await BrowseAsync(0);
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

        source.Text = "动态通过雪球作者 API 采集。在任务中心设置「发现雪球发言线索」的执行时间。";
        authors = result.Authors;
        var byAccount = authors.ToDictionary(item => item.Account);
        var options = new[] { AllAuthors }.Concat(result.Authors).ToArray();
        filter.ItemsSource = options;
        filter.SelectedItem = options.FirstOrDefault(item => item.Account == account) ?? options[0];
        coverage.ItemsSource = result.Coverage.Select(item =>
        {
            var author = byAccount[item.Account];
            var checkedAt = item.Timeline?.CheckedAt;
            return new AuthorCoverageRow(author.Name, checkedAt?.ToString("yyyy-MM-dd HH:mm") ?? "—",
                CoverageText(author, item));
        }).ToArray();
        var rows = result.Rows.Take(WatchProtocol.DetailRowsPerPage)
            .Select(item => new LeadRow(byAccount.GetValueOrDefault(item.Account)?.Name ?? item.Account, item)).ToArray();
        links.ShowRows(rows);
        if (rows.Length > 0) links.ScrollIntoView(rows[0]);
        page.Text = result.Total == 0 ? "暂无抓取消息" : $"第 {offset + 1}–{offset + rows.Length} 条，共 {result.Total} 条";
        prior.IsEnabled = offset > 0;
        next.IsEnabled = offset + rows.Length < result.Total;
    }

    private static string CoverageText(Author author, AuthorCoverage item)
    {
        if (!author.Active || author.Archived) return "已暂停";
        var discovery = item.Timeline switch
        {
            { State: "Read", Matches: > 0 } timeline => $"API 返回 {timeline.Matches} 条",
            { State: "Read" } => "API 无新增动态",
            { State: "Backfilling" } => "正在回补近 30 天",
            { State: "Partial" } => "API 动态未读全",
            { State: "RateLimited" } => "API 限流",
            { State: "AccessRestricted" } => "API 访问受限",
            not null => "API 读取失败",
            _ => "尚未检查"
        };
        if (item.BackfillPending && item.Timeline?.State != "Backfilling")
            discovery += " · 近 30 天回补待续";
        return discovery;
    }

    private Task OpenLeadAsync() => WithFeedbackAsync(() =>
    {
        if (links.SelectedItem is not LeadRow row) throw new ArgumentException("请先选择一条消息。");
        PostList.OpenOriginal(row);
        return Task.CompletedTask;
    }, lifetime);

    private Task ShowLeadDetailsAsync() => WithFeedbackAsync(async () =>
    {
        if (links.SelectedItem is not LeadRow row) throw new ArgumentException("请先选择一条消息。");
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

    private Task RecordOpinionAsync() => WithFeedbackAsync(async () =>
    {
        if (links.SelectedItem is not LeadRow row) throw new ArgumentException("请先选择一条消息。");
        var directory = (await client.AskAsync(new("catalog"), lifetime)).Securities ?? [];
        var document = await client.ReadPostBodyAsync(row.Post, lifetime);
        var editor = new OpinionEditor(this, authors, directory, null, client, lifetime, row.Lead, document);
        if (editor.ShowDialog() != true) return;
        SavedOpinion = editor.SavedOpinion;
        CloseAfterSave();
    }, lifetime);

    private Task OpenPostBodyAsync() => WithFeedbackAsync(async () =>
    {
        if (links.SelectedItem is not LeadRow row) throw new ArgumentException("请先选择一条消息。");
        await PostBodyViewer.OpenAsync(this, client, row.Post, row.PublishedAt, lifetime);
    }, lifetime);

    private static DataGrid Grid(double height)
    {
        var table = new DataGrid
        {
            Height = height, IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false,
            SelectionMode = DataGridSelectionMode.Single
        };
        table.SetResourceReference(FrameworkElement.StyleProperty, "UiDenseDataGrid");
        return table;
    }

    private static void SetColumns(DataGrid grid, params (string Header, string Property)[] columns)
    {
        foreach (var (header, property) in columns)
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(property), Width = new(1, DataGridLengthUnitType.Star) });
    }

    private sealed record AuthorCoverageRow(string Author, string Checked, string Status);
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
