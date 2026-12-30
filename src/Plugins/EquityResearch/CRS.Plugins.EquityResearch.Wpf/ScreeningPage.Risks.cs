using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace CRS.Plugins.EquityResearch.Wpf;

internal sealed record RiskRow(string Code,string Name,string State,string Checked,FilingFact Fact)
{
    public string Page=>Fact.Page>0 ? Fact.Page.ToString() : "";
    public string Published=>Fact.Url.Length==0?"":Fact.Date.ToString("yyyy-MM-dd");
    public string Source=>$"{Code}  {Name} · {Fact.Detail}\n{Fact.Title}  {Published}  {Fact.Excerpt}\n{Fact.Url}\n{Fact.Sha256}  {Checked}";
}

internal static partial class ScreeningCsv
{
    private static readonly string[] RiskNames=["股东质押","商誉减值","受限资金","审计意见","关联交易"];

    public static async Task<RiskRow[]> RisksAsync(ScreeningClient client,RunSummary run,Action<int> progress,CancellationToken token)
    {
        var rows=new List<RiskRow>();
        var codes=new HashSet<string>(StringComparer.Ordinal);
        while(codes.Count<run.Eligible)
        {
            var page=await client.RowsAsync(run.RunId,new(RowScope.Eligible),codes.Count,token);
            if(page.Total!=run.Eligible || page.Rows.Length==0) throw new InvalidDataException();
            foreach(var stock in page.Rows)
            {
                if(!stock.Eligible || !codes.Add(stock.Code)) throw new InvalidDataException();
                var review=await client.FilingsAsync(run.RunId,stock.Code,token);
                // 上一轮的缓存仍可在证据卡中查阅，批量统计不带入重跑中的旧记录。
                var fresh=review.CheckedAt!=null && review.State.StartsWith("已读 ",StringComparison.Ordinal);
                foreach(var item in RiskNames)
                {
                    var hit=fresh ? review.Facts.SingleOrDefault(f=>f.Item==item) : null;
                    var fact=hit??new(item,"待核","本轮暂无该项结果，请核对任务状态或重新核实。","",run.AsOf,"","",0,"");
                    rows.Add(new(stock.Code,stock.Name,review.State,hit==null?"":review.CheckedAt!.Value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"),fact));
                }
                progress(codes.Count);
                if(codes.Count<run.Eligible) await Task.Delay(180,token);
            }
        }
        return rows.OrderBy(r=>r.Fact.Result switch {"重点关注"=>0,"关注"=>1,"待核"=>2,_=>3}).ThenBy(r=>r.Code,StringComparer.Ordinal).ToArray();
    }

    public static async Task WriteRisksAsync(RunSummary run,RiskRow[] rows,string path,CancellationToken token)
    {
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            await using(var output=new StreamWriter(new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None),new UTF8Encoding(true)))
            {
                await output.WriteLineAsync("批次,截至日,代码,名称,项目,提示,识别依据,披露日,文件,页码,摘录,原文,SHA256,核实时间（北京）,任务状态");
                foreach(var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var f=row.Fact;
                    string[] cells=[run.RunId,run.AsOf.ToString("yyyy-MM-dd"),row.Code,row.Name,f.Item,f.Result,f.Detail,row.Published,
                        f.Title,row.Page,f.Excerpt,f.Url,f.Sha256,row.Checked,row.State];
                    await output.WriteLineAsync(string.Join(",",cells.Select(Cell)));
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp,path,overwrite:true);
        }
        finally { File.Delete(temp); }
    }
}

internal partial class ScreeningPage
{
    private async void RiskClick(object sender,RoutedEventArgs args)
    {
        if(run is not {Eligible:>0} current) return;
        string? path=null;
        if(sender==ExportRisks)
        {
            var dialog=new SaveFileDialog { Filter="CSV 文件|*.csv",FileName=$"财务排雷-{(HongKong?"港股":"A股")}-{current.AsOf:yyyyMMdd}.csv" };
            if(dialog.ShowDialog(Window.GetWindow(this))!=true) return;
            path=dialog.FileName;
        }
        await ExecuteAsync("正在读取排雷清单…",async token=>
        {
            var rows=await ScreeningCsv.RisksAsync(client,current,n=>Message($"已读取 {n} / {current.Eligible} 只证券…"),token);
            if(current!=run) return;
            RiskRows.ItemsSource=rows;
            RiskRows.SelectedIndex=0;
            var count=rows.Where(r=>r.Checked!="").Select(r=>r.Code).Distinct().Count();
            RiskHint.Text=$"已返回排雷记录 {count} / {current.Eligible} 只  ·  重点关注 {rows.Count(r=>r.Fact.Result=="重点关注")} 项  ·  关注 {rows.Count(r=>r.Fact.Result=="关注")} 项  ·  待核 {rows.Count(r=>r.Fact.Result=="待核")} 项";
            if(path!=null) await ScreeningCsv.WriteRisksAsync(current,rows,path,token);
            Message(path==null?"选择一行查看原文依据。":$"已导出 {rows.Length} 项排雷记录。");
        },export:path!=null);
    }
}
