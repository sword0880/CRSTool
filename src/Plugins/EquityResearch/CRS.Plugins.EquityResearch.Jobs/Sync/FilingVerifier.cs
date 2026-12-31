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
        // 披露易原件常用“〇”或几何符号“○”表示零。
        return s.Replace('〇','0').Replace('○','0');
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

            if (year==0 || (hk ? !HongKongPeriod(first,year) : FinancialRisk.ReportYear(doc)!=year))
            {
                Add("报告期间","待核","目录和原文未同时识别报告年度");
                continue;
            }
            var before=records.Count;
            var report=evidence.Reports.FirstOrDefault(r=>r.FiscalYear==year);
            var found=new HashSet<string>();
            string previous="";
            // 港股年报的综合损益表常在第 100 页之后；业绩公告本身最多读 50 页。
            foreach(var (page,text) in doc.Pages.Take(hk ? 200 : 50))
            {
                var compact=Compact(text);
                var context=previous+text;
                previous=text;
                if(hk)
                {
                    foreach(var fact in HongKongTable(text,year).Where(f=>found.Add(f.Item)))
                        Add(fact.Item,"待核",$"{year} 年 · {fact.Cell} {fact.Unit}",page,fact.Line,fact.Value,fact.Currency,fact.Scale);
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
    private static string Currency(string ccy) => ccy switch { "人民幣" or "RMB"=>"CNY","港元" or "港幣"=>"HKD","美元"=>"USD",_=>ccy };

    // 年份写法：2025、2025年、二零二五年、二○二五年。目录标题与正文须指向同一财年。
    // 月日可写作“十二月三十一日”，转换后成为“十2月3十1日”，所以只要求年份与“止年度”相距不超过 10 个字。
    internal static bool HongKongPeriod(string compact,int year)
    {
        var text=Years(compact);
        return Find(text,$@"{year}年?(?:年報|報|年度報告|年度業績|全年業績|度全年業績|度業績)").Success ||
            Find(text,$@"截至{year}年[^止。]{{0,10}}止(?:之|的)?(?:年度|財政年度)").Success ||
            Find(text,$@"{year}年?財政年度").Success;
    }

    internal sealed record HongKongCell(string Item,string Cell,string Unit,string Line,decimal Value,string Currency,decimal Scale);

    /// <summary>
    /// 在一页内找年度损益表或财务摘要：表头是两个以上年份，金额单位来自表头附近的“千港元”“人民幣百萬元”
    /// 或“(以港幣顯示) 百萬元”。行标签匹配收入和归属股东的利润，数值按表头年份取列，忽略附注号和变动百分比。
    /// 季度、半年度和母公司口径的表不取。
    /// </summary>
    internal static HongKongCell[] HongKongTable(string page,int year)
    {
        var text=Years(page).Replace("\r","");
        var lines=text.Split('\n');
        var result=new List<HongKongCell>();
        const string UnitPattern=@"(?<ccy>人民幣|港幣|港元|美元)?(?<scale>百萬|千)?(?<ccy2>港元|美元|元)";
        // 只取集团口径：页面须是财务摘要或综合损益表，附注里的附属公司、合营企业和分部小表不取。
        var compactPage=Compact(text);
        if (!Find(compactPage,@"財務摘要|財務撮要|財務概要|主要會計數據|主要財務數據|綜合損益表|合併損益表|綜合收益表|合併利潤表|綜合財務表現|財務資料摘要|財務及營運狀況摘要|業績摘要|表現摘要").Success ||
            Find(compactPage,@"附屬公司之財務資料|合營企業之財務資料|聯營公司之財務資料|財務資料概要如下|部門─財務撮要|部門-財務撮要|部門財務撮要|部門業績表現").Success) return [];
        for(var h=0;h<lines.Length;h++)
        {
            // 表头常写作“截至2025年 截至2024年”，也可能是年份紧跟“年”或单独成列。
            // 同时列港币与人民币两套数字时（如“2025 2024 2025 2024”），只取第一组。
            var years=Regex.Matches(lines[h],@"(?<!\d)20\d\d(?!\d)").Select(m=>int.Parse(m.Value,Invariant)).ToArray();
            if (years.Length==4 && years[0]==years[2] && years[1]==years[3]) years=years[..2];
            if (years.Length<2 || years.Distinct().Count()!=years.Length || !years.Contains(year)) continue;
            // 表头下一行若是分部名称（如“物業 物業 物業”），说明是分部表，跳过。
            if (h+1<lines.Length && Find(lines[h+1],@"^(?:\S+\s+){2,}\S+$").Success && !Find(lines[h+1],@"\d").Success &&
                !Find(lines[h+1],@"附註|千|百萬|元|止年度|月|截至|變動|增減").Success) continue;
            var window=Compact(string.Join("\n",lines.Skip(Math.Max(0,h-4)).Take(9)));
            // 只排除表头附近声明的季度、半年度口径，正文其他位置提到半年度不影响年度表。
            // 中文数字已转成阿拉伯数字，“六個月”会变成“6個月”。
            if (Find(window,@"止[36三六]個月|止半年|中期|半年度|季度").Success) continue;
            // 表头上下几行给出单位；或表头上方有“(以港幣顯示)”，单位行只写百萬元。单位也可写在行标签的括号里。
            // “以百萬美元列示”同时给出量级和币种。
            var shared=Find(window,@"(?<ccy>人民幣|港幣|港元|美元)?(?<scale>百萬|千)(?<ccy2>港元|美元|元)");
            var shown=Find(window,@"以(?:百萬|千)?(?<ccy>港幣|港元|人民幣|美元)(?:顯示|列示|呈列)");
            var col=Array.IndexOf(years,year);
            // 变动或增减列可能夹在年份之间，只在目标年份是第一列时允许多出一列。
            var change=Find(lines[h],@"變動|變幅|增減|變化|%|比上年").Success;
            // 合计行在明细之下：“營業額”“收入”单独成行后接分项，取分项后的第一条纯数字行或“合計”行。
            // 归母利润也可能先写“本公司擁有人應佔”标题，下一行“年內利潤”才给数字。
            string? pendingTotal=null, pendingProfit=null;
            const string Numbers=@"^\(?-?\d[\d,]*(?:\.\d+)?\)?(?:\s+\(?-?\d[\d,]*(?:\.\d+)?\)?)+(?:\s+[+-]?\(?\d+(?:\.\d+)?\)?%?)?$";
            for(var i=h+1;i<Math.Min(lines.Length,h+45);i++)
            {
                var line=lines[i].Trim().Replace("_","");
                if (Regex.Matches(line,@"(?<!\d)20\d\d(?!\d)").Count>=2) break; // 下一张表
                if (pendingTotal is not null && (Find(line,Numbers).Success || Find(line,@"^合計\s").Success))
                {
                    line=pendingTotal+" "+Regex.Replace(line,@"^合計\s+","");
                    pendingTotal=null;
                }
                else if (pendingProfit is not null && Find(line,@"^(?:年內|本年度?)(?:溢利|利潤|盈利)\s").Success)
                {
                    line=pendingProfit+" "+Regex.Replace(line,@"^\S+\s+","");
                    pendingProfit=null;
                }
                else if (Find(line,@"^(收入|收益|營業額|營業收入|營運收入|總收入)(?:\s+\d{1,2}(?:\([a-z]\))?)?$").Success && result.All(r=>r.Item!="营业收入"))
                {
                    pendingTotal=Find(line,@"^\S+").Value;
                    continue;
                }
                else if (Find(line,@"^本公司(?:擁有人|權益持有人|股東)應佔$").Success)
                {
                    pendingProfit=line+"溢利";
                    continue;
                }
                var label=Find(line,@"^(?<label>收入|收益|營業額|營業收入|營運收入|總收入|收入總額|本公司(?:權益持有人|擁有人|股東)應佔(?:年內|本年度)?(?:溢利|盈利|純利|利潤)|股東應佔(?:年內)?(?:溢利|盈利|純利|利潤)|歸屬於(?:母公司|本公司)?股東的淨利潤|本公司(?:權益持有人|擁有人|股東)|股東|財務報表所示)(?:\s*[(（](?<inline>[^)）]{0,10})[)）])?(?=\s|$)");
                if (!label.Success) continue;
                var name=label.Groups["label"].Value;
                // “本公司擁有人”“股東”单独成行时是“以下人士應佔”“應佔本年溢利”下的子行，须由上一行确认，且排除全面收益的分配。
                if (Find(name,@"^(?:本公司(?:權益持有人|擁有人|股東)|股東)$").Success &&
                    !(i>0 && Find(lines[i-1],@"應佔").Success && !Find(lines[i-1],@"全面").Success)) continue;
                // “財務報表所示”是“公司股東應佔溢利”下按财务报表列示的子行，前三行内须有该标题。
                if (name=="財務報表所示" && !lines.Skip(Math.Max(0,i-3)).Take(3).Any(l=>Find(l,@"^(?:本?公司)?股東應佔溢利$").Success)) continue;
                var inline=label.Groups["inline"].Success ? Find(label.Groups["inline"].Value,"^"+UnitPattern+"$") : Match.Empty;
                var unit=inline.Success ? inline : shared;
                if (!unit.Success) continue;
                var ccyName=unit.Groups["ccy"].Success ? unit.Groups["ccy"].Value : unit.Groups["ccy2"].Value is "港元" or "美元" ? unit.Groups["ccy2"].Value
                    : shown.Success ? shown.Groups["ccy"].Value : "";
                if (ccyName.Length==0) continue;
                var scale=unit.Groups["scale"].Value switch { "百萬"=>1000000m, "千"=>1000m, _=>1m };
                // 去掉附注号：紧跟标签的 1–2 位整数，可带“(a)”。数值允许括号负数，百分比不计。
                var rest=Regex.Replace(line[label.Length..],@"^\s+\d{1,2}(?:\([a-z]\))?(?=\s)","");
                var cells=Regex.Matches(rest,@"(?<![\w.])\(?-?\d[\d,]*(?:\.\d+)?\)?(?![\w%])").Select(m=>m.Value).ToArray();
                string cell;
                // 港币、人民币两组并列时，单元格数为年份数的两倍，第一组为表头首个币种。
                if (cells.Length==years.Length || cells.Length==years.Length*2) cell=cells[col];
                else if (col==0 && change && cells.Length==years.Length+1) cell=cells[0];
                else continue;
                if (!decimal.TryParse(cell.Trim('(',')'),NumberStyles.Number,Invariant,out var n)) continue;
                if (cell.StartsWith('(')) n=-n;
                var item=name.Contains("收") || name.Contains("營業額") ? "营业收入" : "归母盈利";
                if (result.Any(r=>r.Item==item)) continue;
                var unitText=(unit.Groups["ccy"].Success?unit.Groups["ccy"].Value:"")+unit.Groups["scale"].Value+unit.Groups["ccy2"].Value;
                result.Add(new(item,cell,unitText,line,n*scale,Currency(ccyName),scale));
            }
            if (result.Count==2) break;
        }
        return result.ToArray();
    }
}
