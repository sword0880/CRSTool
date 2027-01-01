using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

// 历史明细仅消费来源页面的快照。禁止自动补读当前正文，避免混入截止日之后的内容。
internal static class HistoricalMentions
{
    internal sealed record Snapshot(string Market,string Code,string RunId,DateOnly From,DateOnly AsOf,int Days,Line[] Rows);
    internal sealed record Line(string Account,string Author,DateTimeOffset Time,string Kind,string Text,string Url);

    internal static Snapshot Parse(string json)
    {
        var item=JsonSerializer.Deserialize<Snapshot>(json) ?? throw new InvalidDataException();
        if(item.Market is not ("HK" or "CN") || string.IsNullOrWhiteSpace(item.RunId) ||
           string.IsNullOrEmpty(item.Code) || item.Days is not (30 or 90 or 365) ||
           item.AsOf.DayNumber-item.From.DayNumber+1!=item.Days || item.Rows is null ||
           !item.Code.Split('.').Any(s=>s.Length==(item.Market=="HK"?5:6) && s.All(char.IsAsciiDigit)))
            throw new InvalidDataException();
        return item;
    }

    internal static FrameworkElement Create(string json, WorkerWatchClient client, CancellationToken lifetime, Action live)
    {
        lifetime.ThrowIfCancellationRequested();
        var item=Parse(json);
        var rows=item.Rows.Where(row=>
        {
            var day=DateOnly.FromDateTime(row.Time.ToOffset(TimeSpan.FromHours(8)).Date);
            return day>=item.From && day<=item.AsOf;
        }).OrderByDescending(row=>row.Time).ToArray();
        var panel=new DockPanel();
        var bar=new DockPanel {Margin=new Thickness(0,4,0,8)};
        DockPanel.SetDock(bar,Dock.Top);
        panel.Children.Add(bar);
        var more=new Button {Content="切换到实时观点追踪",Padding=new Thickness(8,4,8,4)};
        more.Click+=(_,_)=> { if(!lifetime.IsCancellationRequested) live(); };
        DockPanel.SetDock(more,Dock.Right);
        bar.Children.Add(more);
        var authors=new ComboBox {MinWidth=160,HorizontalAlignment=HorizontalAlignment.Left};
        authors.Items.Add(new ComboBoxItem {Content=$"全部作者 · {rows.Length} 条"});
        foreach(var author in rows.GroupBy(r=>r.Account))
            authors.Items.Add(new ComboBoxItem {Tag=author.Key,Content=$"{author.First().Author} · {author.Count()} 条"});
        bar.Children.Add(authors);
        var list=new PostList();
        var status=new TextBlock {TextWrapping=TextWrapping.Wrap};
        DockPanel.SetDock(status,Dock.Bottom);
        panel.Children.Add(status);
        panel.Children.Add(list);
        list.Configure(client,lifetime,async action=>
        {
            try { await action(); }
            catch(Exception error) when(error is not OutOfMemoryException){status.Text="原帖暂时不可用，请检查登录和连接。";}
        });
        authors.SelectionChanged+=(_,_) =>
        {
            var account=(authors.SelectedItem as ComboBoxItem)?.Tag as string;
            list.ShowRows(rows.Where(r=>account==null || r.Account==account).Select(r=>
                new PostRow(r.Author,new(r.Account,SafeLink(r)),r.Time,r.Text,direction:r.Kind,
                    canReadOriginal:false,showBodyInline:true)).ToArray());
        };
        authors.SelectedIndex=0;
        if(rows.Length==0) status.Text="当前时间范围未见提及。";
        return panel;
    }

    private static string SafeLink(Line row)
    {
        if(!row.Url.StartsWith($"https://xueqiu.com/{row.Account}/",StringComparison.Ordinal))return "";
        try { return WatchInput.SourceLink(row.Url); }
        catch(ArgumentException){return "";}
    }
}
