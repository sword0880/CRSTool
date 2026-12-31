using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace CRS.Plugins.EquityResearch.Wpf;

internal partial class ScreeningPage
{
    private readonly Dictionary<string,int> voiceCounts = new(StringComparer.Ordinal);
    private CancellationTokenSource? countRequest;
    private int SelectedVoiceDays => VoiceDays.SelectedIndex switch { 0 => 30, 2 => 365, _ => 90 };
    private VoiceReport? voiceReport;
    private bool selectingVoice;
    private bool singleVoice;
    private CancellationTokenSource? detailRequest;
    private readonly Dictionary<string,VoiceStock> voiceDetails = new();

    private void SetVoiceColumns()
    {
        SetColumns(VoiceStocks, ("代码","Stock.Code"), ("名称","Stock.Name"), ("作者数","People"),
            ("提及作者","Discussed"), ("最近提及（北京）","LatestTime"));
        SetColumns(VoicePosts, ("作者","Author"), ("发表时间（北京）","Date"), ("原文摘录","Text"),
            ("记录类型","Kind"), ("分组","Group"));
        VoiceDays.SelectionChanged += async (_,_) =>
        {
            var single = singleVoice && voiceReport?.Rows is [var one] ? one.Stock : null;
            ClearVoices();
            if (VoiceTab.IsSelected && active == null) await ReadVoicesAsync(single);
            else RefreshVoiceCounts();
        };
    }

    private void ClearVoices(bool resetCounts = true)
    {
        StopVoiceCounts();
        if (resetCounts) voiceCounts.Clear();
        detailRequest?.Cancel();
        voiceDetails.Clear();
        voiceReport = null;
        VoiceStocks.ItemsSource = VoicePosts.ItemsSource = null;
        VoiceNames.Text = "";
        VoiceOpen.IsEnabled = VoiceExport.IsEnabled = VoiceSingle.IsEnabled = false;
        VoiceHint.Text = "读取本批次入选股，或在筛选清单中点击提及人数查看单股观点。";
    }

    private void StopVoiceCounts()
    {
        countRequest?.Cancel();
        countRequest = null;
    }

    // 仅补齐当前页，不占用前台操作锁，不重置表格的选中行和滚动位置。
    private async void RefreshVoiceCounts()
    {
        StopVoiceCounts();
        if (run is not { } current || Stocks.ItemsSource is not StockView[] items || !IsLoaded) return;
        var days = SelectedVoiceDays;
        var pending = new Dictionary<string,StockView>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (voiceCounts.TryGetValue(item.Row.Code, out var count)) item.SetVoice(count, days);
            else
            {
                item.SetVoice(null, days);
                pending[item.Row.Code] = item;
            }
        }
        if (pending.Count == 0) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        countRequest = request;
        var token = request.Token;
        try
        {
            // 连续翻页或切换市场时，跳过短暂停留的页面。
            await Task.Delay(200, token);
            var rows = await client.ReadVoiceIndexAsync(current, pending.Values.Select(v => v.Row).ToArray(),
                days, (_,_) => {}, token);
            token.ThrowIfCancellationRequested();
            foreach (var stock in rows)
            {
                var code = stock.Stock.Code;
                if (countRequest == request && pending.Remove(code, out var item))
                    item.SetVoice(voiceCounts[code] = stock.People, days);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (countRequest == request)
                foreach (var item in pending.Values) item.SetVoice(null, days, failed: true);
        }
        finally
        {
            if (countRequest == request) countRequest = null;
        }
    }

    private async void VoiceSelected(object sender,RoutedEventArgs e)
    {
        if (e.OriginalSource != sender || selectingVoice || !IsLoaded || VoiceTab?.IsSelected != true || voiceReport != null) return;
        if (run?.Eligible > 0) await ReadVoicesAsync(null);
    }

    private async void StockVoiceClick(object sender,RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StockView selected }) return;
        e.Handled = true;
        selectingVoice = true;
        try { VoiceTab.IsSelected = true; }
        finally { selectingVoice = false; }
        if (voiceReport?.Rows.FirstOrDefault(v => v.Stock.Code == selected.Row.Code) is { } existing)
        {
            VoiceStocks.SelectedItem = existing;
            VoiceStocks.ScrollIntoView(existing);
            return;
        }
        await ReadVoicesAsync(selected.Row);
    }

    private async void VoiceReadClick(object sender,RoutedEventArgs e)
    {
        if (sender == VoiceBatch) await ReadVoicesAsync(null);
        else if (VoiceStocks.SelectedItem is VoiceStock stock) await ReadVoicesAsync(stock.Stock);
    }

    private async Task ReadVoicesAsync(StockRow? single)
    {
        if (run is not { } current || single == null && current.Eligible == 0) return;
        var days = SelectedVoiceDays;
        await ExecuteAsync("读取雪球追踪作者与观点…", async token =>
        {
            ClearVoices(resetCounts: false);
            VoiceHint.Text = "本次读取尚未完成。";
            var result = await client.VoicesAsync(current, single, days,
                (n,total) => Message($"已读取 {n} / {total} 只证券的雪球记录…"), token, indexOnly: true);
            token.ThrowIfCancellationRequested();
            if (current != run) return;
            singleVoice = single != null;
            foreach (var row in result.Rows) voiceCounts[row.Stock.Code] = row.People;
            var visible = result.Rows.Where(x => singleVoice || x.People > 0).OrderByDescending(x => x.Latest).ToArray();
            voiceReport = result with { Rows = visible };
            VoiceStocks.ItemsSource = visible;
            VoiceStocks.SelectedItem = visible.FirstOrDefault();
            VoiceHint.Text = $"{result.From:yyyy-MM-dd} 至 {result.AsOf:yyyy-MM-dd} · 查询 {result.Rows.Length} 只 · 有提及 {visible.Count(x => x.People > 0)} 只";
            if (visible.Length == 0) VoiceNames.Text = "所选时段内未见追踪作者提及。";
            VoiceExport.IsEnabled = visible.Length != 0;
            Message("只读取本机已收录的内容。未见记录可能源于采集缺口，不能据此判断作者态度。");
        }, reading:true);
        RefreshVoiceCounts();
    }

    private async void VoiceStockSelected(object sender,SelectionChangedEventArgs e)
    {
        var stock = VoiceStocks.SelectedItem as VoiceStock;
        VoiceSingle.IsEnabled = stock != null;
        detailRequest?.Cancel();
        VoicePosts.ItemsSource = null;
        VoiceNames.Text = "";
        if (stock is null || run is not { } current) return;
        if (stock.Index != null)
        {
            var code = stock.Stock.Code;
            if (!voiceDetails.TryGetValue(code, out var detail))
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                detailRequest = request;
                VoiceNames.Text = $"{stock.Stock.Name} · 正在读取原文…";
                try
                {
                    await Task.Delay(100, request.Token);
                    var full = await client.VoicesAsync(current, stock.Stock, SelectedVoiceDays, (_,_) => {}, request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    detail = full.Rows.Single();
                    voiceDetails[code] = detail;
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!request.IsCancellationRequested) VoiceNames.Text = "原文暂不可用，请刷新所选股。";
                    return;
                }
                finally { if (detailRequest == request) detailRequest = null; }
            }
            stock = detail;
        }
        VoicePosts.ItemsSource = stock.Lines;
        VoicePosts.SelectedIndex = stock.People > 0 ? 0 : -1;
        VoiceNames.Text = stock.DetailHeading;
    }

    internal static bool IsVoiceSource(VoiceLine line) =>
        Regex.IsMatch(line.Url, @"\Ahttps://xueqiu\.com/[0-9]{1,20}/[0-9]{1,20}\z") &&
        line.Url.StartsWith("https://xueqiu.com/" + line.Account + "/", StringComparison.Ordinal);

    private void VoicePostSelected(object sender,SelectionChangedEventArgs e) =>
        VoiceOpen.IsEnabled = VoicePosts.SelectedItem is VoiceLine line && IsVoiceSource(line);

    private void VoiceOriginalClick(object sender,RoutedEventArgs e)
    {
        if (VoicePosts.SelectedItem is not VoiceLine line || !IsVoiceSource(line)) return;
        try { Process.Start(new ProcessStartInfo(line.Url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Message("无法打开雪球原帖，请复制链接到浏览器。",true); }
    }

    private async void VoiceExportClick(object sender,RoutedEventArgs e)
    {
        if (voiceReport is not { } report || report.RunId != run?.RunId) return;
        var dialog = new SaveFileDialog { Filter = "CSV 文件|*.csv",
            FileName = $"雪球观点-{(HongKong ? "港股" : "A股")}-{report.AsOf:yyyyMMdd}.csv" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await ExecuteAsync("正在导出雪球观点…", async token =>
        {
            var missing = report.Rows.Where(x => x.Index != null && !voiceDetails.ContainsKey(x.Stock.Code))
                .Select(x => x.Stock).ToArray();
            if (missing.Length > 0)
                await client.ReadVoiceStocksAsync(run!, missing, SelectedVoiceDays, (row,n) =>
                {
                    voiceDetails[row.Stock.Code] = row;
                    Message($"正在读取导出明细 {n} / {missing.Length}…");
                }, token);
            var full = report with { Rows = report.Rows.Select(x => x.Index == null ? x : voiceDetails[x.Stock.Code]).ToArray() };
            await ScreeningCsv.WriteVoicesAsync(full, dialog.FileName, token);
            Message($"已导出 {report.Rows.Length} 只证券的雪球记录。");
        },export:true);
    }
}

internal static partial class ScreeningCsv
{
    public static async Task WriteVoicesAsync(VoiceReport report,string path,CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new StreamWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None),
                new UTF8Encoding(true)))
            {
                await output.WriteLineAsync("筛选批次,起始日,截至日,代码,名称,已标看多,已标看空,已标中性,提及人数,作者,分组,发表时间（北京）,记录类型,核对摘录,雪球原帖");
                foreach (var row in report.Rows)
                foreach (var line in row.Lines.DefaultIfEmpty())
                {
                    token.ThrowIfCancellationRequested();
                    string?[] cells = [report.RunId, report.From.ToString("yyyy-MM-dd"), report.AsOf.ToString("yyyy-MM-dd"),
                        row.Stock.Code, row.Stock.Name, row.Bullish, row.Bearish, row.Neutral, row.People.ToString(),
                        line?.Author, line?.Group, line?.Date, line?.Kind ?? "未见记录", line?.Text,
                        line != null && ScreeningPage.IsVoiceSource(line) ? line.Url : ""];
                    await output.WriteLineAsync(string.Join(",", cells.Select(Cell)));
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite:true);
        }
        finally { File.Delete(temp); }
    }
}
