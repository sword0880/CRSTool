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
    private readonly Dictionary<string,VoiceStock> voices = new(StringComparer.Ordinal);
    private VoiceReport? voiceReport;
    private bool selectingVoice;

    private void SetVoiceColumns()
    {
        SetColumns(VoiceStocks, ("代码","Stock.Code"), ("名称","Stock.Name"), ("作者数","People"),
            ("已标看多","Bullish"), ("已标看空","Bearish"), ("已标中性","Neutral"), ("推荐措辞待核","Leads"), ("全部提及","Discussed"));
        SetColumns(VoicePosts, ("作者","Author"), ("记录类型","Kind"), ("发表时间（北京）","Date"), ("分组","Group"), ("依据","Text"));
        VoiceDays.SelectionChanged += async (_,_) =>
        {
            var single = voiceReport?.Rows is [var one] ? one.Stock : null;
            ClearVoices();
            ApplyVoiceSummary();
            if (VoiceTab.IsSelected && active == null) await ReadVoicesAsync(single);
        };
    }

    private void ClearVoices()
    {
        voices.Clear();
        voiceReport = null;
        VoiceStocks.ItemsSource = VoicePosts.ItemsSource = null;
        VoiceNames.Text = "";
        VoiceOpen.IsEnabled = VoiceExport.IsEnabled = VoiceSingle.IsEnabled = false;
        VoiceHint.Text = "读取本批次入选股，或在筛选清单中点击单股的“查看观点”。";
    }

    private void ApplyVoiceSummary()
    {
        if (Stocks.ItemsSource is not StockView[] items) return;
        var selected = Stocks.SelectedIndex;
        Stocks.ItemsSource = items.Select(v => v with { Voices = voices.GetValueOrDefault(v.Row.Code) }).ToArray();
        Stocks.SelectedIndex = selected;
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
        var days = VoiceDays.SelectedIndex switch { 0 => 30, 2 => 365, _ => 90 };
        await ExecuteAsync("读取雪球追踪作者与观点…", async token =>
        {
            ClearVoices();
            ApplyVoiceSummary();
            VoiceHint.Text = "本次读取尚未完成。";
            var result = await client.VoicesAsync(current, single, days,
                (n,total) => Message($"已读取 {n} / {total} 只证券的雪球记录…"), token);
            token.ThrowIfCancellationRequested();
            if (current != run) return;
            voiceReport = result;
            foreach (var row in result.Rows) voices.Add(row.Stock.Code, row);
            ApplyVoiceSummary();
            VoiceStocks.ItemsSource = result.Rows;
            VoiceStocks.SelectedItem = result.Rows.FirstOrDefault(s => s.Lines.Length > 0) ?? result.Rows.FirstOrDefault();
            var annotated = result.Rows.Count(s => s.Lines.Any(l => l.Priority == 0));
            var mentioned = result.Rows.Count(s => s.People > 0);
            VoiceHint.Text = $"{result.From:yyyy-MM-dd} 至 {result.AsOf:yyyy-MM-dd} · 追踪 {result.Authors} 位作者 · 共 {result.Rows.Length} 只股票 · 有提及 {mentioned} 只 · 有立场标注 {annotated} 只";
            VoiceExport.IsEnabled = result.Rows.Length != 0;
            Message("只读取本机已收录的内容。未见记录可能源于采集缺口，不能据此判断作者态度。");
        }, reading:true);
    }

    private void VoiceStockSelected(object sender,SelectionChangedEventArgs e)
    {
        var stock = VoiceStocks.SelectedItem as VoiceStock;
        VoiceSingle.IsEnabled = stock != null;
        VoicePosts.ItemsSource = stock?.Lines;
        VoicePosts.SelectedIndex = stock?.People > 0 ? 0 : -1;
        VoiceNames.Text = stock == null ? "" : stock.People == 0 ? $"{stock.Stock.Name} · 未见记录" :
            $"{stock.Stock.Name} · 已标看多 {Show(stock.Bullish)} · 已标看空 {Show(stock.Bearish)} · 推荐措辞待核 {Show(stock.Leads)}\n提及作者  {stock.Discussed}";
        static string Show(string value) => value.Length > 0 ? value : "—";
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
            await ScreeningCsv.WriteVoicesAsync(report, dialog.FileName, token);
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
