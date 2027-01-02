using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using CRS.Worker.Ipc;
using Microsoft.Win32;

namespace CRS.Plugins.EquityResearch.Wpf;

internal partial class ScreeningPage : UserControl
{
    private readonly ScreeningClient client;
    private readonly CancellationToken lifetime;
    private CancellationTokenSource? active;
    private RunSummary? run;
    private RowPage? page;
    private readonly Stack<int> previousOffsets = new();

    public ScreeningPage(ScreeningClient client, CancellationToken lifetime)
    {
        InitializeComponent();
        this.client = client;
        this.lifetime = lifetime;
        SetStockColumns();
        Market.SelectionChanged += (_, _) => SwitchMarket();
        SetColumns(Counts, ("规则", "Rule"), ("不通过", "Failed"), ("数据缺失", "Missing"), ("未采集", "NotCollected"));
        SetColumns(Datasets, ("数据集", "Dataset"), ("最近成功（北京时间）", "LastSuccess"),
            ("行数", "Rows"), ("缺失", "Missing"), ("进度", "Progress"));
        SetColumns(Changes, ("代码", "Code"), ("变动", "Action"), ("原因", "Reason"));
        Holdings.SelectionChanged += (_, _) => OpenHolding.IsEnabled = Holdings.SelectedItem is HoldingView;
        Verdict.SelectionChanged += (_, _) => UpdateExitControls();
        Note.TextChanged += (_, _) => UpdateExitControls();
        SetEvidenceColumns();
        SetVoiceColumns();

        SetFailedRules();
        Scope.SelectionChanged += FilterChanged;
        CycleOnly.Click += FilterChanged;
        Loaded += (_, _) => RefreshData();
        Unloaded += (_, _) =>
        {
            StopVoiceCounts();
            CloseVoiceOverlay(false);
            active?.Cancel();
            active = null;
        };
    }

    private void SetColumns(DataGrid grid, params (string Title, string Field)[] columns)
    {
        grid.AutoGenerateColumns = false;
        grid.IsReadOnly = true;
        grid.CanUserAddRows = false;
        grid.CanUserSortColumns = false; // 分页排序由 Jobs 统一决定。
        grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        var text = new Style(typeof(TextBlock));
        text.Setters.Add(new Setter(MarginProperty, new Thickness(8, 0, 8, 0)));
        text.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        text.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        text.Setters.Add(new Setter(ToolTipProperty, new Binding("Text") { RelativeSource = RelativeSource.Self }));
        var number = new Style(typeof(TextBlock), text);
        number.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        number.Setters.Add(new Setter(System.Windows.Documents.Typography.NumeralAlignmentProperty, FontNumeralAlignment.Tabular));
        var key = new Style(typeof(TextBlock), number);
        key.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
        var name = new Style(typeof(TextBlock), text);
        name.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
        var explanation = new Style(typeof(TextBlock), text);
        explanation.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        explanation.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.None));
        explanation.Setters.Add(new Setter(MarginProperty, new Thickness(8, 5, 8, 5)));
        foreach (var (title, field) in columns)
        {
            if (grid == VoiceStocks && field is "Stock.Name" or "People" or "Open")
            {
                var template = field switch { "Stock.Name" => "VoiceNameLink", "People" => "VoiceCountLink", _ => "VoiceDetailLink" };
                grid.Columns.Add(new DataGridTemplateColumn
                {
                    Header = title, CellTemplate = (DataTemplate)Resources[template], MinWidth = field=="People" ? 72 : 104,
                    Width = DataGridLength.Auto, MaxWidth = 240
                });
                continue;
            }
            if (field == "Badge")
            {
                grid.Columns.Add(new DataGridTemplateColumn
                {
                    Header = title, CellTemplate = (DataTemplate)Resources["ResultBadge"],
                    MinWidth = 94, Width = DataGridLength.Auto
                });
                continue;
            }
            var numeric = field is "Discount" or "Yield" or "Pe" or "Pb" or "Payout" or "Trough" or
                "Rows" or "Missing" or "Failed" or "NotCollected" or "Cash" or "Bonus" or "Value" ||
                grid == Reports && field != "FiscalYear";
            var flexible = grid == VoiceStocks && field == "Discussed" || grid == VoicePosts && field == "Text" ||
                field is "Rule" or "Guide.Name" or "Reason" or "Industry" or "Row.Name" or "Dataset";
            var min = field switch
            {
                "Discussed" => 108, "Text" when grid == VoicePosts => 145,
                "Row.Rank" => 48, "Row.Code" => 90, "Row.Name" => 96, "Rule" => 190, "Reason" => 174,
                "Industry" => 90, "Value" => 168, "Trough" => 94, "Guide.Name" => 118,
                _ => numeric ? 80 : 70
            };
            var column = new DataGridTextColumn
            {
                Header = title, Binding = new Binding(field) { TargetNullValue = "—" },
                Width = flexible ? new DataGridLength(field == "Reason" ? 2 : 1, DataGridLengthUnitType.Star) : DataGridLength.Auto,
                MinWidth = min, MaxWidth = 620, ElementStyle = field switch
                {
                    "Discount" or "Yield" => key, "Row.Name" => name,
                    "Reason" when grid == Rules || grid == Changes || grid == Holdings => explanation,
                    _ => numeric ? number : text
                }
            };
            if (numeric)
            {
                var header = new Style(typeof(DataGridColumnHeader), TryFindResource("UiPluginTableHeader") as Style);
                header.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Right));
                header.Setters.Add(new Setter(PaddingProperty, new Thickness(6, 0, 8, 0)));
                column.HeaderStyle = header;
            }
            grid.Columns.Add(column);
        }
    }

    private void Message(string text, bool warning = false)
    {
        Status.SetResourceReference(ForegroundProperty, warning ? "BrandStatusWarningBrush" : "BrandStatusInfoBrush");
        Status.Text = text;
        StatusBar.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ExecuteAsync(string text, Func<CancellationToken, Task> action, bool export = false, bool reading = false)
    {
        if (active is not null || lifetime.IsCancellationRequested) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        active = request;
        Workspace.IsEnabled = false;
        Cancel.Content = reading ? "取消读取" : "取消导出";
        Cancel.Visibility = export || reading ? Visibility.Visible : Visibility.Collapsed;
        Message(text);
        try
        {
            await action(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (active == request && !lifetime.IsCancellationRequested) Message(reading ? "已取消读取。" : "已取消导出。");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (active != request || request.IsCancellationRequested) return;
            Message(error switch
            {
                ScreeningException e => e.Message,
                BackgroundServiceException { OutcomeUnknown: true } => "保存结果未确认，请重新打开证据卡核对。",
                BackgroundServiceException e => e.Message,
                IOException or UnauthorizedAccessException when export && error is not InvalidDataException =>
                    "无法写入 CSV，请检查目标文件是否被占用及目录权限。",
                _ => "无法读取筛选数据，请检查插件版本并刷新。"
            }, true);
        }
        finally
        {
            if (active == request)
            {
                active = null;
                Workspace.IsEnabled = true;
                Cancel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => RefreshData();
    private async void RefreshData() => await ExecuteAsync("正在读取筛选结果…", async token =>
    {
        Overview.Visibility = Visibility.Visible;
        Detail.Visibility = Visibility.Collapsed;
        run = null;
        ClearVoices();
        RiskRows.ItemsSource=null;
        RiskHint.Text="请选择有入选股的批次，刷新排雷清单查看五项检查。";
        portfolio = null;
        Holdings.ItemsSource = null;
        PortfolioTitle.Text = PortfolioName;
        PortfolioHint.Text = $"{PortfolioName}尚未读取，请在筛选结果可用后刷新。";
        ExportChecks.IsEnabled = false;
        AsOf.Text = HongKong ? "港股 · 港元柜台    ·    仅供研究" : "沪深 A 股    ·    仅供研究";
        Total.Text = Eligible.Text = Missing.Text = "—";
        Portfolio.Text = "—";
        ParameterPanel.IsExpanded = false;
        ParameterPanel.Visibility = Visibility.Collapsed;
        ParameterGroups.ItemsSource = null;
        Parameters.Text = MarketNote.Text = ListHint.Text = ChangeHint.Text = CoverageHint.Text = "";
        EligibleRate.Text = "";
        Notice.Visibility = Visibility.Collapsed;
        Counts.ItemsSource = Changes.ItemsSource = Datasets.ItemsSource = null;
        ResetRows();
        if (HongKong)
        {
            await RefreshHongKongAsync(token);
            return;
        }
        var summary = await client.LatestAsync(token);
        if (summary is not null)
        {
            ShowSummary(summary);
            run = summary;
            Filters.IsEnabled = true;
            await LoadAsync(0, token);
        }
        else
        {
            PortfolioHint.Text = "暂无 A 股筛选记录，尚未读取影子组合。";
            Empty.Text = "暂无筛选记录，请先在任务中心完成数据同步和筛选。";
            Message("尚未生成清单，可在“数据覆盖”查看同步进度。");
        }
        CoverageHint.Text = "当前同步进度，与筛选日的冻结数据可能不同。";
        try
        {
            var coverage = await client.CoverageAsync(token);
            Datasets.ItemsSource = coverage.Select(c => new
            {
                c.Dataset, LastSuccess = Display.Time(c.LastSuccess), c.Rows, c.Missing, c.Progress
            }).ToArray();
            if (coverage.Length == 0) CoverageHint.Text = "暂无同步记录。";
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            CoverageHint.Text = "暂时无法读取数据覆盖情况，请稍后刷新。";
        }
        if (summary is not null) await RefreshPortfolioAsync(token);
    });

    // 仅按展示用途分组。未知版本的参数仍按原键和值展示。
    private static string ParameterGroup(string key) => key.ToLowerInvariant() switch
    {
        "minhkdcap" or "minmarketcap" or "minturnover" or "maxpe" or "maxpb" => "估值与流动性",
        "minyield" or "minpayout" or "minpayoutfinancial" or "maxreceivablegap" or "troughyieldflag" or "roecap" => "分红与财务",
        "portfoliosize" or "minportfoliosize" or "maxperindustry" or "keeprank" or "swapgap" => "组合约束",
        _ => "其他参数"
    };

    private void ShowSummary(RunSummary summary)
    {
        if (string.IsNullOrWhiteSpace(summary.RunId) || summary.Total < 0 ||
            summary.Eligible < 0 || summary.Eligible > summary.Total || summary.Missing < 0 ||
            summary.Missing > summary.Total || (summary.PortfolioBuilt && summary.PreviewReason is not null))
            throw new InvalidDataException();
        AsOf.Text = $"数据截至 {summary.AsOf:yyyy-MM-dd}    ·    仅供研究";
        ExportChecks.IsEnabled = summary.Eligible > 0;
        Total.Text = summary.Total.ToString("N0");
        Eligible.Text = summary.Eligible.ToString("N0");
        EligibleRate.Text = summary.Total > 0 ? Display.Percent((decimal)summary.Eligible / summary.Total) : "";
        Missing.Text = summary.Missing.ToString("N0");
        Portfolio.Text = summary.PortfolioBuilt ? "已建立" : summary.PreviewReason is null ? "仅候选清单" : "暂未建立";
        Preview.Text = summary.PreviewReason ?? "";
        Notice.Visibility = summary.PreviewReason is null ? Visibility.Collapsed : Visibility.Visible;
        ParameterPanel.Visibility = Visibility.Visible;
        Parameters.Text = $"筛选参数 · {summary.RuleVersion}";
        ParameterGroups.ItemsSource = summary.Parameters.GroupBy(p => ParameterGroup(p.Key))
            .Select(group => new
            {
                Title = group.Key,
                Values = string.Join(Environment.NewLine, group.Select(p => Display.Parameter(p.Key, p.Value)))
            }).ToArray();
        ListHint.Text = $"{summary.RuleVersion} · 按筛选日数据判定，缺失与未采集项需人工核对。";
        Counts.ItemsSource = summary.Counts.Select(c => new
        {
            Rule = Display.Rule(c.RuleId), c.Failed, c.Missing, c.NotCollected
        }).ToArray();
        ChangeHint.Text = summary.PortfolioBuilt ? $"{PortfolioName} · {summary.AsOf:yyyy-MM-dd} 调整记录" : $"本次未建立{PortfolioName}。";
        Changes.ItemsSource = summary.Changes.Select(c => new
        {
            c.Code, Action = c.Action switch
            {
                "Keep" => "保留", "Remove" => "剔除", "Add" => "新增", "Replace" => "替换", _ => c.Action
            }, c.Reason
        }).ToArray();
    }

    private RowFilter Filter => new((RowScope)Scope.SelectedIndex, CycleOnly.IsChecked == true,
        Scope.SelectedIndex == 0 ? null : (FailedRule.SelectedItem as ComboBoxItem)?.Tag as string, search);

    private void ResetRows()
    {
        StopVoiceCounts();
        page = null;
        previousOffsets.Clear();
        Stocks.ItemsSource = null;
        Pager.Visibility = Visibility.Collapsed;
        Previous.IsEnabled = Next.IsEnabled = Export.IsEnabled = false;
        Range.Text = Empty.Text = "";
        Filters.IsEnabled = run is not null;
    }

    private async void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (run is null || active is not null) return;
        await ExecuteAsync("正在更新清单…", async token =>
        {
            FailedRule.Visibility = Scope.SelectedIndex != 0 ? Visibility.Visible : Visibility.Collapsed;
            if (Scope.SelectedIndex == 0) FailedRule.SelectedIndex = 0;
            ResetRows();
            await LoadAsync(0, token);
        });
    }

    private async Task LoadAsync(int offset, CancellationToken token)
    {
        var data = await client.StockPageAsync(run!.RunId, Filter, offset, token);
        if (page is not null && page.Total != data.Total) throw new InvalidDataException();
        if (page is not null && offset > page.Offset) previousOffsets.Push(page.Offset);
        else if (previousOffsets.Count > 0) previousOffsets.Pop();
        page = data;
        Stocks.Columns.OfType<DataGridTextColumn>().Single(c => c.Binding is Binding { Path.Path: "Reason" }).Visibility =
            !HongKong && Filter.Scope == RowScope.Eligible ? Visibility.Collapsed : Visibility.Visible;
        Stocks.ItemsSource = data.Rows.Select(r => new StockView(r)).ToArray();
        RefreshVoiceCounts();
        Stocks.SelectedIndex = data.Rows.Length == 0 ? -1 : 0;
        if (Stocks.SelectedItem is not null) Stocks.ScrollIntoView(Stocks.SelectedItem);
        var end = offset + data.Rows.Length;
        Empty.Text = data.Total == 0 ? "没有符合当前条件的证券。" : "";
        Range.Text = data.Total == 0 ? "共 0 只" : $"{offset + 1}–{end} / 共 {data.Total:N0} 只";
        Previous.IsEnabled = previousOffsets.Count > 0;
        Next.IsEnabled = end < data.Total;
        Pager.Visibility = previousOffsets.Count > 0 || end < data.Total ? Visibility.Visible : Visibility.Collapsed;
        Export.IsEnabled = data.Total > 0;
        Message(data.Total == 0 ? "请尝试其他筛选条件。" : "");
    }

    private async void NextClick(object sender, RoutedEventArgs e) =>
        await ExecuteAsync("读取下一页…", token => LoadAsync(page!.Offset + page.Rows.Length, token));
    private async void PreviousClick(object sender, RoutedEventArgs e) =>
        await ExecuteAsync("读取上一页…", token => LoadAsync(previousOffsets.Peek(), token));

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (page is null || run is null) return;
        var dialog = new SaveFileDialog
        {
            FileName = $"价值红利选股-{(HongKong ? "港股" : "A股")}-{run.AsOf:yyyyMMdd}.csv", Filter = "CSV 文件|*.csv", DefaultExt = ".csv"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await ExecuteAsync("准备导出…", async token =>
        {
            await ScreeningCsv.ExportAsync(client, run, Filter, page.Total, dialog.FileName,
                count => Message($"正在导出 {count} / {page.Total} 只…"), token);
            Message($"已导出 {page.Total} 只证券至 {dialog.FileName}");
        }, export: true);
    }

    private void CancelClick(object sender, RoutedEventArgs e) => active?.Cancel();

    private void StockLoadingRow(object sender, DataGridRowEventArgs e)
    {
        // 复用虚拟化行时，提示始终跟随当前证券。
        e.Row.SetBinding(ToolTipProperty, new Binding(nameof(StockView.EvidenceHint)));
    }

    private void StockDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement((DataGrid)sender, source) is DataGridRow)
            OpenClick(sender, e);
    }

    private void StockKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.OriginalSource is Button) return;
        e.Handled = true;
        OpenClick(sender, e);
    }
}
