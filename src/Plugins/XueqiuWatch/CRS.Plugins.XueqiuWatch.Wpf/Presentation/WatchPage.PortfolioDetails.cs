using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class WatchPage
{
    private static string Moment(DateTimeOffset? value) => value?.ToString("yyyy-MM-dd HH:mm") ?? "暂无";
    private static string Percent(decimal? value) => value is { } v ? $"{v:0.##}%" : "—";
    private static Button PortfolioButton(string caption, bool primary = false)
    {
        var b = new Button { Content = caption, Margin = new Thickness(0, 3, 6, 3), Padding = new Thickness(10, 4, 10, 4), MinHeight = 30 };
        b.SetResourceReference(StyleProperty, primary ? "UiPrimaryButton" : "UiSecondaryButton");
        return b;
    }

    private static TextBlock Label(string text, bool heading = false)
    {
        var block = new TextBlock { Text = text, FontSize = heading ? 15 : 13, TextWrapping = TextWrapping.Wrap,
            FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 3, 0, 5) };
        block.SetResourceReference(ForegroundProperty, heading ? "BrandTextPrimaryBrush" : "BrandTextMutedBrush");
        return block;
    }

    private static Grid TableRow(bool heading, params string[] fields)
    {
        var grid = new Grid { MinHeight = heading ? 34 : 39 };
        grid.SetResourceReference(BackgroundProperty, heading ? "BrandCanvasBrush" : "BrandSurfaceBrush");
        for (int i = 0; i < fields.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(i == 0 ? 2 : 1, GridUnitType.Star) });
            var cell = Label(fields[i]);
            cell.Margin = new Thickness(6, 5, 6, 5);
            cell.TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right;
            if (!heading)
            {
                cell.SetResourceReference(ForegroundProperty, "BrandTextPrimaryBrush");
                if (fields[i] is "新增" or "增仓" or "清仓" or "减仓")
                {
                    cell.FontWeight = FontWeights.SemiBold;
                    cell.SetResourceReference(ForegroundProperty, fields[i] is "新增" or "增仓" ? "BrandStatusErrorBrush" : "BrandStatusSuccessBrush");
                }
            }
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return grid;
    }

    private void SwitchPortfolioTab(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == PortfolioTabs && selectedPortfolio != null) RenderPortfolio();
    }

    private void RenderPortfolio()
    {
        if (selectedPortfolio is not { } h) return;
        PortfolioScroll.ScrollToTop();
        PortfolioBody.Children.Clear();
        void Add(UIElement element) => PortfolioBody.Children.Add(element);
        if (PortfolioTabs.SelectedIndex == 3)
        {
            Add(Label("同步记录", true));
            Add(TableRow(false, "上次尝试", Moment(h.Attempted)));
            Add(TableRow(false, "最近成功", Moment(h.Synced)));
            Add(TableRow(false, "下次计划", Moment(h.Due)));
            Add(Label($"本地已保存 {h.Events} 条成功调仓。{h.Coverage}"));
            Add(Label(h.Issue ?? "暂无同步异常。"));
            Add(Label("提醒处于核对阶段，仅生成本地模拟记录，不会发送。"));
            Add(Label("跟踪中的组合约每 30 分钟检查一次。历史补采按批次运行，本地暂停或归档不会修改雪球账号。"));
            return;
        }
        if (snapshot == null) { Add(Label("暂时没有可用数据。请检查同步记录。")); return; }
        if (PortfolioTabs.SelectedIndex == 1)
        {
            Add(Label($"当前持仓  ·  {snapshot.Holdings.Length} 只     现金 {Percent(snapshot.Cash)}", true));
            Add(Label($"最近调仓 {Moment(snapshot.AsOf)}    持仓获取 {Moment(h.Synced)}"));
            Add(TableRow(true, "证券", "代码", "权重"));
            foreach (var stock in snapshot.Holdings)
                Add(TableRow(false, stock.Name, stock.Code, Percent(stock.Weight)));
            return;
        }
        if (PortfolioTabs.SelectedIndex == 2)
        {
            if (snapshot.Nav.Length == 0) { Add(Label("暂未核实对应组合的净值序列。")); return; }
            var points = snapshot.Nav;
            var last = points[^1];
            Add(Label($"单位净值   {last.Value:0.0000}     {last.Day:yyyy-MM-dd}", true));
            Add(Label($"最近 {points.Length} 个观测日，按观测日等距排列，间隔超过 3 天用虚线连接。"));
            var min = points.Min(x => x.Value);
            var max = points.Max(x => x.Value);
            var plot = new Canvas { Height = 160, Margin = new Thickness(3, 8, 3, 8) };
            plot.SetResourceReference(BackgroundProperty, "BrandSurfaceAltBrush");
            plot.SizeChanged += (_, _) =>
            {
                plot.Children.Clear();
                for (int i = 0; i < 3; i++)
                {
                    var grid = new System.Windows.Shapes.Line { X2 = plot.ActualWidth, Y1 = 12 + i * 68, Y2 = 12 + i * 68 };
                    grid.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "BrandBorderSubtleBrush");
                    plot.Children.Add(grid);
                }
                for (int i = 1; i < points.Length; i++)
                {
                    bool gap = points[i].Day.DayNumber - points[i - 1].Day.DayNumber > 3;
                    double X(int k) => k * plot.ActualWidth / (points.Length - 1);
                    double Y(int k) => min == max ? 80 : 148 - (double)((points[k].Value - min) / (max - min)) * 136;
                    var line = new System.Windows.Shapes.Line { X1 = X(i - 1), Y1 = Y(i - 1), X2 = X(i), Y2 = Y(i),
                        StrokeThickness = 2, ToolTip = $"{points[i].Day:yyyy-MM-dd}   {points[i].Value:0.0000}" };
                    if (gap) line.StrokeDashArray = new DoubleCollection { 1, 2 };
                    line.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "BrandAccentBrush");
                    plot.Children.Add(line);
                }
            };
            Add(plot);
            Add(Label($"{points[0].Day:MM-dd} — {last.Day:MM-dd}     区间最低 {min:0.0000}     最高 {max:0.0000}"));
            Add(TableRow(true, "日期", "单位净值"));
            foreach (var point in points.Reverse()) Add(TableRow(false, $"{point.Day:yyyy-MM-dd}", $"{point.Value:0.0000}"));
            return;
        }

        Add(Label($"本地成功调仓 {h.Events} 次   ·   {h.Coverage}"));
        Add(Label("差值按百分点计算。列表摘要可能仅含部分证券，目标权重不代表实际成交。"));
        foreach (var row in timeline) Add(EventPanel(row, row == timeline[0]));
        if (nextEvent is { } cursor)
        {
            var more = PortfolioButton("查看更多调仓");
            more.Click += async (_, _) => await RunAsync(async () =>
            {
                var result = await client.PortfoliosAsync(new(h.Symbol, "detail", h.Revision, Cursor: cursor), lifetime);
                PortfolioBody.Children.Remove(more);
                foreach (var ev in result.Events ?? []) { timeline.Add(ev); Add(EventPanel(ev, false)); }
                nextEvent = result.Next;
                if (nextEvent != null) { cursor = nextEvent; Add(more); }
            });
            Add(more);
        }
    }

    private static Expander EventPanel(PortfolioEvent row, bool open)
    {
        var differences = row.Rows.Where(x => x.Before != null && x.Weight != null && x.Before != x.Weight).ToArray();
        var content = new StackPanel { Margin = new Thickness(6, 3, 6, 6) };
        var increases = differences.Count(x => x.Weight > x.Before);
        var summary = differences.Length == 0 ? "查看记录" :
            $"上调 {increases}   下调 {differences.Length - increases}";
        var panel = new Expander { Header = $"{row.Time:yyyy-MM-dd HH:mm:ss}    ·    {summary}", Content = content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 6, 0, 4) };
        panel.Expanded += (_, _) =>
        {
            if (content.Children.Count != 0) return;
            var source = row.HasDetail ? "调仓详情" : "列表摘要";
            content.Children.Add(Label($"{source}  #{row.Id}    ·    {row.Rows.Length} 行"));
            if (row.Revised) content.Children.Add(Label("来源记录有修订，保留原始结果待核实。"));
            else if (row.Draft) content.Children.Add(Label("已记录模拟提醒，未发送。"));
            if (row.Rows.Length == 0) { content.Children.Add(Label("仅取得调仓记录，明细未核实。")); return; }
            content.Children.Add(TableRow(true, "证券", "方向", "调前", "目标", "差值"));
            foreach (var stock in row.Rows.OrderByDescending(x => Math.Abs((x.Weight - x.Before) ?? 0)))
            {
                var delta = stock.Weight - stock.Before;
                var direction = delta switch
                {
                    null => "待核实", 0 => "不变", > 0 => stock.Before == 0 ? "新增" : "增仓",
                    _ => stock.Weight == 0 ? "清仓" : "减仓"
                };
                content.Children.Add(TableRow(false, stock.Name + "\n" + stock.Code, direction,
                    Percent(stock.Before), Percent(stock.Weight), delta?.ToString("+0.00;-0.00;0") ?? "—"));
            }
        };
        panel.IsExpanded = open;
        return panel;
    }
}
