using System.Diagnostics;
using System.Windows;

namespace CRS.Plugins.EquityResearch.Wpf;

internal partial class ScreeningPage
{
    private sealed record FilingView(FilingFact Fact)
    {
        public string Date=>Fact.Date.ToString("yyyy-MM-dd");
        public string Page=>Fact.Page>0 ? Fact.Page.ToString() : "—";
        public string Source=>$"{Fact.Title} · 第 {Page} 页  {Fact.Excerpt}\n{Fact.Url}\nSHA-256  {Fact.Sha256}";
    }

    private async void VerifyClick(object sender,RoutedEventArgs args)
    {
        var batch=sender==VerifyBatch || sender==QueueRisks;
        var id=batch?run?.RunId:evidenceCard?.RunId;
        if (id is null || (!batch && evidenceCard is null)) return;
        await ExecuteAsync("提交原文核实请求…",async token=>
        {
            var message=await client.QueueFilingsAsync(id,batch?null:evidenceCard!.Code,token);
            if (!batch) FilingHint.Text=message+" 下方保留上次读取的结果。";
            else
            {
                RiskRows.ItemsSource=null;
                RiskHint.Text=message+" 请刷新排雷清单查看进度。";
            }
            Message(message);
        });
    }

    private void FilingSelected(object sender,RoutedEventArgs e)
    {
        if (e.OriginalSource==sender && FilingTab?.IsSelected==true) ReadFilingsClick(sender,e);
    }

    private async void ReadFilingsClick(object sender,RoutedEventArgs e)
    {
        if(evidenceCard is not { } card) return;
        await ExecuteAsync("读取年报与公告核实记录…",async token=>
        {
            var review=await client.FilingsAsync(card,token);
            if(evidenceCard!=card) return;
            FilingRows.ItemsSource=review.Facts.Select(f=>new FilingView(f)).ToArray();
            if(review.Facts.Length>0) FilingRows.SelectedIndex=0;
            FilingHint.Text=review.State+(review.CheckedAt is { } t ? $" · 下方结果生成于 {t.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm}（北京）" : "");
            Message("选中记录可查看原文摘录、页码及文件摘要。");
        });
    }

    private void OriginalClick(object sender,RoutedEventArgs e)
    {
        if(FilingRows.SelectedItem is not FilingView row) { Message("请先选择一条核实记录。");return; }
        if(!Uri.TryCreate(row.Fact.Url,UriKind.Absolute,out var uri) || uri.Scheme!="https" || !uri.IsDefaultPort ||
            uri.Host is not ("www1.hkexnews.hk" or "static.cninfo.com.cn") || uri.Query!="" || uri.Fragment!="" ||
            uri.UserInfo!="" || !uri.AbsolutePath.EndsWith(".pdf",StringComparison.OrdinalIgnoreCase))
        { Message("原文地址无效。",true); return; }
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri+(row.Fact.Page>0?$"#page={row.Fact.Page}":"")){UseShellExecute=true}); }
        catch (Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Message("无法打开原文，请复制地址到浏览器。",true); }
    }
}
