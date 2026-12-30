using System.Globalization;
using System.Text.RegularExpressions;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

internal sealed record FilingSource(string Kind, string Title, DateOnly Date, string Url, string Ticket);
internal sealed record FilingDocument(FilingSource Source, string Hash, (int Page, string Text)[] Pages);

/// <summary>按原件、财年、币种与单位对齐。交叉核对只描述字段，不能代替人工审核。</summary>
internal static class FilingVerifier
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private const string Amount = @"(?<amount>-?[0-9][0-9,]*(?:\.[0-9]+)?)";
    private static Match Find(string text,string pattern) => Regex.Match(text,pattern,RegexOptions.Multiline,TimeSpan.FromMilliseconds(300));
    private static string Compact(string s) => string.Concat(s.Where(c=>!char.IsWhiteSpace(c)));
    private static string Years(string s)
    {
        for (int i=0;i<10;i++) s=s.Replace("零一二三四五六七八九"[i],(char)('0'+i));
        return s.Replace('〇','0');
    }
    private static int Year(string s) => int.TryParse(Find(Years(s),@"20[0-9]{2}").Value,out var y) ? y : 0;
    private static bool Value(Match m,out decimal value) =>
        decimal.TryParse(m.Groups["amount"].Value,NumberStyles.Number,Invariant,out value);
    private static string Short(string s,int max=130) => s.Length<=max ? s : s[..max]+"…";
    private sealed record Observation(FilingFact Fact,int Year,decimal? Value=null,string? Unit=null,decimal Precision=0);

    public static FilingFact[] Verify(Evidence evidence,DateOnly cutoff,IEnumerable<FilingDocument> documents)
    {
        var hk=evidence.Code.StartsWith("HK.",StringComparison.Ordinal);
        // 复用排雷模块的证券身份检查，年报代码有时只列在公司简介页。
        var records=new List<Observation>();
        var eligible=documents.Where(d=>d.Source.Date<=cutoff && d.Source.Date>cutoff.AddYears(-1))
            .OrderByDescending(d=>d.Source.Date).DistinctBy(d=>d.Source.Url).ToArray();
        var kinds=eligible.ToDictionary(d=>d.Source.Url,d=>d.Source.Kind);
        foreach(var doc in eligible)
        {
            var source=doc.Source;
            var head=string.Join("\n",doc.Pages.Take(source.Kind=="Annual"?12:4).Select(p=>p.Text));
            var first=Compact(head);
            var year=Year(source.Title);
            void Add(string item,string result,string detail,int page=0,string text="",decimal? value=null,string? unit=null,decimal precision=0)
                => records.Add(new(new(item,result,detail,Short(source.Title,90),source.Date,source.Url,doc.Hash,page,Short(text)),year,value,unit,precision));
            if (first.Length<20 || !FinancialRisk.HasCode(doc,evidence.Code))
            {
                Add("文件身份","待核",first.Length<20?"缺少文字层或原件读取失败":"原文未定位到对应证券代码");
                continue;
            }
            if (source.Kind=="Distribution")
            {
                if (hk)
                {
                    var period=Find(first,@"宣派股息的報告期末(?<year>20\d\d)年(?<month>\d{1,2})月(?<day>\d{1,2})日");
                    var cash=Find(first,@"宣派股息每股"+Amount+@"(?<ccy>HKD|RMB|CNY|USD|港元|人民幣)");
                    var ex=Find(first,@"除淨日20\d\d年\d{1,2}月\d{1,2}日");
                    var final=first.Contains("股息類型末期") && first.Contains("普通股息") && !first.Contains("取消公告");
                    if (period.Success && Value(cash,out var amount) && amount>0 && ex.Success)
                    {
                        year=Year(period.Value);
                        var unit=Currency(cash.Groups["ccy"].Value);
                        Add(final?"末期股息":"股息公告","待核",$"{year} 年 · 每股 {amount} {unit} · {ex.Value}",
                            doc.Pages.FirstOrDefault(p=>Compact(p.Text).Contains(cash.Value)).Page,period.Value+" · "+cash.Value+" · "+ex.Value,
                            final ? amount : null,unit);
                    }
                    else Add("股息公告","待核","未完整识别报告期末、宣派币种、金额和除净日");
                }
                else
                {
                    // 仅采纳含税口径，优先 A 股每股分配比例，排除差异化除息参考价及税后金额。
                    var rates=new List<(int Page,string Text,decimal Cash)>();
                    foreach(var (page,text) in doc.Pages.Take(5))
                    {
                        foreach (Match m in Regex.Matches(Compact(text),
                            @"每(?<ten>10|十|1)?股(?:派发|派送|派|分配)?(?:人民币)?(?:现金红利|现金股利|现金股息|现金|红利)?(?:人民币)?"+Amount+@"元\((?:含税|税前)",
                            RegexOptions.None,TimeSpan.FromMilliseconds(300)))
                            if (Value(m,out var rate) && rate>0) rates.Add((page,m.Value,rate/(m.Groups["ten"].Value is "10" or "十"?10:1)));
                    }
                    var dates=new List<(int Page,DateOnly Date,string Text)>();
                    foreach(var (page,text) in doc.Pages.Take(5))
                    {
                        var body=Compact(text);
                        foreach(Match header in Regex.Matches(body,@"除权\(息\)日|除权除息日|除息日|除权/除息日"))
                        {
                            var tail=body[(header.Index+header.Length)..];
                            tail=tail[..Math.Min(tail.Length,105)];
                            var matches=Regex.Matches(tail,@"20\d\d[年./-]\d{1,2}[月./-]\d{1,2}日?");
                            var table=tail.StartsWith("现金红利") || tail.StartsWith("红利发放");
                            var pos=table?1:0;
                            if(matches.Count<=pos || (!table && matches[0].Index>8)) continue;
                            var date=matches[pos].Value.Replace('年','-').Replace('月','-').TrimEnd('日').Replace('/','-').Replace('.','-');
                            if(DateOnly.TryParseExact(date,"yyyy-M-d",Invariant,DateTimeStyles.None,out var ex) &&
                                ex>=source.Date && ex<=source.Date.AddDays(45))
                                dates.Add((page,ex,header.Value+tail[..(matches[pos].Index+matches[pos].Length)]));
                        }
                    }
                    if (rates.Select(x=>x.Cash).Distinct().Count()!=1 || dates.Select(x=>x.Date).Distinct().Count()!=1)
                        Add("分派实施","待核","含税金额或除息日期缺失、有歧义",rates.FirstOrDefault().Page,rates.FirstOrDefault().Text??"");
                    else
                    {
                        var rate=rates[0];var ex=dates[0];
                        var events=evidence.Events.Where(e=>e.ExDate==ex.Date && e.DividendPerShare>0).ToArray();
                        var result=ex.Date>cutoff || events.Length!=1?"待核":events[0].DividendPerShare==rate.Cash?"一致":"有差异";
                        var compare=ex.Date>cutoff?"未到除息日":events.Length!=1?"无唯一对应事件":$"证据卡 {events[0].DividendPerShare}";
                        Add("分派实施",result,$"{ex.Date:yyyy-MM-dd} · 税前每股 {rate.Cash} 元 · {compare}",rate.Page,
                            rate.Text+$" · 第 {ex.Page} 页 "+ex.Text);
                    }
                }
                continue;
            }

            if (year==0 || (hk
                ? !Find(Years(first),$@"{year}年?(?:年報|報|年度報告|[^。]{{0,24}}止年度(?:全年|末期)?業績)").Success
                : FinancialRisk.ReportYear(doc)!=year))
            {
                Add("报告期间","待核","目录和原文未同时识别报告年度");
                continue;
            }
            var before=records.Count;
            var report=evidence.Reports.FirstOrDefault(r=>r.FiscalYear==year);
            var found=new HashSet<string>();
            string previous="";
            foreach(var (page,text) in doc.Pages.Take(50))
            {
                var compact=Compact(text);
                var context=previous+text;
                previous=text;
                if(hk)
                {
                    // 财务概要可能按五年升序排列，全年业绩通常为两年降序。按表头定位目标列。
                    if (compact.Contains("止年度") && !compact.Contains("止三個月"))
                    {
                        var lines=Years(text).Replace("\r","").Split('\n');
                        var header=Array.FindIndex(lines,l=>Regex.Matches(l,@"20\d\d年").Count>=2);
                        if (header>=0)
                        {
                            var years=Regex.Matches(lines[header],@"20\d\d年").Select(m=>Year(m.Value)).ToArray();
                            var col=Array.IndexOf(years,year);
                            var currency=Find(compact,@"(人民幣|港元|港幣)(百萬元|千元|百萬港元)");
                            if (col>=0 && currency.Success)
                            foreach(var line in lines.Skip(header+1).Take(14))
                            {
                                if (line.Contains("非國際")) break;
                                var label=Find(line,@"^(收入|收益|營業收入|本公司權益持有人應佔盈利|本公司擁有人應佔溢利|本公司股東應佔溢利)\s+");
                                if(!label.Success) continue;
                                var cells=Regex.Matches(line[label.Length..],@"(?<!\S)-?\d[\d,]*(?:\.\d+)?(?=\s|$)");
                                var item=label.Value.Contains("應佔")?"归母盈利":"营业收入";
                                if(cells.Count!=years.Length || !decimal.TryParse(cells[col].Value,NumberStyles.Number,Invariant,out var n) || !found.Add(item)) continue;
                                var scale=currency.Value.Contains("百萬")?1000000:1000;
                                var ccy=Currency(currency.Groups[1].Value);
                                Add(item,"待核",$"{year} 年 · {cells[col].Value} {currency.Value}",page,line,n*scale,ccy,scale);
                            }
                        }
                    }
                    var dividend=Find(Years(compact),$@"{year}年[^。]{{0,24}}止年度派發末期股息每股"+Amount+@"(?<ccy>港元|港幣|人民幣)");
                    if(Value(dividend,out var amount) && found.Add("末期股息"))
                    {
                        var unit=Currency(dividend.Groups["ccy"].Value);
                        Add("末期股息","待核",$"{year} 年 · 建议每股 {amount} {unit}",page,dividend.Value,amount,unit);
                    }
                    continue;
                }

                // 从行向前找所属表头。年报与季度表常在同一页，按整页找年份会把一季度错当全年。
                var preceding=context[..(context.Length-text.Length)];
                var data=Regex.Split(text,@"分季度|第一季度|一季度\s+二季度|第1季度|1[-至—]3月|[)）] *母公司|母公司(?:财务|报表|主要会计)",RegexOptions.None,TimeSpan.FromMilliseconds(300))[0];
                foreach(var (label,item,reference) in new (string,string,decimal?)[]
                {
                    (@"基本每股收益(?:\((?:人民币)?元(?:/股)?\))?","基本 EPS",report?.BasicEps),
                    (@"营业收入","营业收入",report?.OperatingIncome),
                    (@"归属于上市公司股东的净利润","归母净利润",report?.ParentNetProfit),
                    (@"经营活动产生的现金流量净额","经营现金流",report?.OperatingCashFlow)
                })
                {
                    var eps=item=="基本 EPS";
                    var pattern="^"+label+@"(?:\((?:人民币)?(?<unit>百万元|万元|千元|元)\))?[ \t]+"+Amount+@"(?=\s|$)";
                    var m=Find(data,pattern);
                    // 深市窄列可能把名称拆成两行，数值夹在中间。前后两段须组成完整字段。
                    if(!m.Success && item is "归母净利润" or "经营现金流")
                    {
                        var split=item=="归母净利润" ? ("归属于上市公司股东","的?净利润") : ("经营活动产生的现金流","量净额");
                        m=Find(data,"^"+split.Item1+@"的?[ \t]*\r?\n"+Amount+@"[ \t][^\n]{1,130}\n"+split.Item2+@"\((?<unit>百万元|万元|千元|元)\)");
                    }
                    if(!Value(m,out var n)) continue;
                    var prefix=Compact(preceding+data[..m.Index]);
                    var local=prefix.Length>750?prefix[^750..]:prefix;
                    var header=Find(local,$@"{year}年(?:度)?{year-1}年");
                    if(!header.Success || Find(local,@"母公司(?:财务|报表|主要会计)|[)）]母公司").Success || Find(local[header.Index..],@"调整前|调整后|分季度|第一季度|第1季度|一季度二季度|半年度|本年末比上年末").Success) continue;
                    var units=Regex.Matches(local,@"单位[:：]?(?:人民币)?(百万元|万元|千元|元)");
                    var unitName=m.Groups["unit"].Success?m.Groups["unit"].Value:units.Count==0?"":units[^1].Groups[1].Value;
                    var multiplier=unitName switch{"百万元"=>1000000,"万元"=>10000,"千元"=>1000,"元"=>1,_=>0};
                    if((!eps && multiplier==0) || !found.Add(item)) continue;
                    var scale=eps?1:multiplier;
                    var digits=m.Groups["amount"].Value.Split('.').ElementAtOrDefault(1)?.Length??0;
                    var delta=scale/2m/(decimal)Math.Pow(10,Math.Min(10,digits));
                    var status=reference is null?"待核":Math.Abs(reference.Value-n*scale)<=delta?"一致":"有差异";
                    Add(item,status,$"{year} 年 · {n} {(eps?"元/股":unitName)} · 证据卡 {reference?.ToString(Invariant)??"缺失"}",page,m.Value);
                }
            }
            if(before==records.Count) Add("年报或业绩","待核",$"{year} 年 · 表头或单位未能可靠定位");
            else
            {
                string[] expected=hk ? ["营业收入","归母盈利"] : ["基本 EPS","营业收入","归母净利润","经营现金流"];
                var missing=expected.Where(x=>!found.Contains(x)).ToArray();
                if (missing.Length>0) Add("未定位字段","待核",$"{year} 年 · "+string.Join("、",missing));
            }
        }

        var output=new List<FilingFact>();
        foreach(var row in records)
        {
            var fact=row.Fact;
            if (hk && row.Value!=null)
            {
                var peer=records.Where(r=>r.Year==row.Year && r.Fact.Item==fact.Item && r.Value!=null && r.Unit==row.Unit &&
                    kinds[r.Fact.Url]!=kinds[fact.Url] &&
                    r.Fact.Url!=fact.Url && r.Fact.Sha256!=fact.Sha256).ToArray();
                if(peer.Length>0)
                {
                    var same=peer.All(r=>Math.Abs(row.Value.Value-r.Value!.Value)<=Math.Abs(row.Precision-r.Precision)/2);
                    fact=fact with {Result=same?"一致":"有差异",Detail=fact.Detail+$" · 对照 {peer.Length} 份原件"};
                }
            }
            output.Add(fact);
        }
        return output.ToArray();
    }
    private static string Currency(string ccy) => ccy switch { "人民幣" or "RMB"=>"CNY","港元" or "港幣"=>"HKD",_=>ccy };
}
