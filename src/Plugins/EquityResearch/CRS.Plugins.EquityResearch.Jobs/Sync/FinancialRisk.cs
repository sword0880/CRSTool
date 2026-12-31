using System.Globalization;
using System.Text.RegularExpressions;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

/// <summary>根据报告原文定位风险证据。状态描述此次检查结果，不产生自动淘汰或人工结论。</summary>
internal static class FinancialRisk
{
    private static readonly CultureInfo Invariant=CultureInfo.InvariantCulture;
    private static readonly TimeSpan Timeout=TimeSpan.FromMilliseconds(500);
    private const string Number=@"(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)(?:\.[0-9]+)?";
    private static string Compact(string s)=>string.Concat(s.Where(c=>!char.IsWhiteSpace(c)));
    private static Match Match(string s,string pattern)=>Regex.Match(s,pattern,RegexOptions.CultureInvariant,Timeout);
    private static string Clip(string s,int max=156)=>s.Length<=max?s:s[..max]+"…";
    private static decimal? Parse(string s)=>decimal.TryParse(s,NumberStyles.Number,Invariant,out var n) ? n : null;

    private sealed record Page(FilingDocument Doc,int N,string Raw,string Text)
    {
        public FilingFact Fact(string name,string result,string detail,string excerpt)=>
            new(name,result,detail,Clip(Doc.Source.Title,90),Doc.Source.Date,Doc.Source.Url,Doc.Hash,N,Clip(excerpt));
    }
    private sealed record Found(Page Page,Match Hit)
    {
        public FilingFact Fact(string item,string result,string detail)
        {
            var start=Math.Max(0,Hit.Index-30);
            return Page.Fact(item,result,detail,Page.Text[start..]);
        }
    }

    private static Found? Find(IEnumerable<Page> pages,string pattern)
    {
        foreach(var page in pages)
        {
            var m=Match(page.Text,pattern);
            if(m.Success) return new(page,m);
        }
        return null;
    }

    internal static bool HasCode(FilingDocument doc,string code)
    {
        var head=string.Join("\n",doc.Pages.Take(doc.Source.Kind=="Annual"?30:4).Select(p=>p.Text));
        var hk=code.StartsWith("HK.",StringComparison.Ordinal);
        var digits=hk ? "0*"+code[3..].TrimStart('0')+@"(?!\d)" : code[..6]+@"(?!\d)";
        var pattern=hk
            // 披露易原件的写法：冒号或“..”分隔；标签后可先注明交易所或柜台；两地上市先列 6 位 A 股代码再列港股代码。
            // 同一公告可列多个代码，如“00019 及 00087”。英文版面写作 Stock code。
            ? $@"(?:(?:股份代號|股票代號|證券代號|股份編號|股份代碼|股份代号|股票代碼|股票代码)(?:\s*[:：.]+)?\s*(?:[（(][^）)\n]{{1,12}}[）)]\s*)?(?:港幣櫃台為|港元櫃台為)?|(?i:stock\s*code)\s*[:：]?)\s*(?:\d{{4,6}}\s*(?:及|和|、|,|，|and)\s*)*(?:\d{{6}}\s+)?{digits}|(?:港幣|港元)櫃台為\s*{digits}"
            : $@"(?:公司|证券|股票|A股)代码\s*[:：为]?\s*{code[..6]}(?!\d)";
        var text=Compact(head);
        if(Match(head,pattern).Success || Match(text,pattern).Success) return true;
        // 两地上市公司在资料页分列 A 股、H 股，H 股的代码在标注香港交易所的下一行。
        if(hk && Match(head,@"H股\s*[:：]?\s*香港聯合交易所[^\n]{0,12}\n\s*(?:代碼|代码|股票代碼)\s*[:：]?\s*"+digits).Success) return true;
        if(doc.Source.Kind!="Annual") return false;
        // 双重上市年报有时在公司简介写明上市交易所和带市场后缀的代码。排除投资清单、子公司代码和错配交易所。
        var listing=code.StartsWith("HK.",StringComparison.Ordinal)
            ? $@"香港聯合交易所(?:主板)?\(0*{code[3..].TrimStart('0')}\.HK\)"
            : (code.EndsWith(".SH",StringComparison.Ordinal)?"上海":"深圳") + @"证券交易所\("+Regex.Escape(code)+@"\)";
        return Match(text,@"(?:^|[。;])(?:本)?公司(?:在|於|于)[^。;]{0,55}?"+listing+@"[^。;]{0,45}?上市").Success;
    }

    internal static FilingFact[] Scan(Evidence card,DateOnly date,IEnumerable<FilingDocument> docs)
    {
        var valid=docs.Where(d=>d.Source.Date<=date && d.Source.Date>date.AddYears(-1) && d.Pages.Length>0 && HasCode(d,card.Code))
            .OrderByDescending(d=>d.Source.Date).ThenByDescending(d=>d.Source.Url,StringComparer.Ordinal).ToArray();
        var annual=valid.FirstOrDefault(d=>d.Source.Kind=="Annual" && ReportYear(d)>0);
        var year=annual is null?0:ReportYear(annual);
        var report=card.Reports.FirstOrDefault(r=>r.FiscalYear==year);
        Page[] Pages(FilingDocument? doc)=>doc?.Pages.Select(p=>new Page(doc,p.Page,p.Text,Compact(p.Text))).ToArray()??[];
        var pages=Pages(annual);
        var pledge=Pages(valid.FirstOrDefault(d=>d.Source.Kind=="Pledge"));
        var related=Pages(valid.FirstOrDefault(d=>d.Source.Kind=="Related"));
        var result=new List<FilingFact>();
        void Record(string name,FilingFact? fact,string why)
        {
            result.Add(fact ?? new(name,"待核",annual is null?"未取得可核对代码和财年的年报。"+why:why,
                annual?.Source.Title??"未找到有效原文",annual?.Source.Date??date,annual?.Source.Url??"",annual?.Hash??"",0,""));
        }
        Record("股东质押",Pledge(pledge,pages),"未定位可核对的股东质押明细，不能按零质押处理。");
        Record("商誉减值",Goodwill(pages),"未定位当期商誉减值金额或明确结论，另核减值测试。");
        Record("受限资金",Restricted(pages,report),"未定位可归属货币资金的受限金额，不能按零处理。");
        Record("审计意见",Audit(pages),"未定位财务报表审计意见，需核对独立审计报告。");
        Record("关联交易",Related(related,pages),"未定位具体关联交易披露，需核对财务报表附注。");
        return result.ToArray();
    }

    internal static int ReportYear(FilingDocument doc)
    {
        static string Normalize(string s)
        {
            for(int i=0;i<10;i++) s=s.Replace("零一二三四五六七八九"[i],(char)('0'+i));
            return Compact(s).Replace('〇','0');
        }
        var head=Normalize(string.Concat(doc.Pages.Take(12).Select(p=>p.Text)));
        var year=Match(Normalize(doc.Source.Title),@"20[0-9]{2}").Value;
        if(year.Length==0) year=Match(head,@"20[0-9]{2}(?=年報|年?年度报告|年度報告)").Value;
        if(!int.TryParse(year,out var n) || n>doc.Source.Date.Year || n<doc.Source.Date.Year-2) return 0;
        // 封面可能是图片，允许用年报释义里的完整自然年报告期与目录年度交叉确认。
        if(head.Contains("年度报告") && Match(head,$@"报告期(?:指|为|:){year}年0?1月0?1日(?:至|-){year}年12月31日").Success) return n;
        return Match(head,$@"{year}(?:年?年度报告|年報|年度報告|年[^。]{{0,16}}止年度)|(?:年報|年度報告){year}").Success?n:0;
    }

    private static FilingFact? Pledge(Page[] notices,Page[] annual)
    {
        var all=notices.Concat(annual).ToArray();
        var rows=new List<(Page Page,string Name,string Line,decimal Ratio,bool Control)>();
        // 公司股份质押以股东自身持股为分母，前后变动表使用变动后累计股数。只在股份数反算与列示比率相符时采信。
        foreach(var p in notices)
        {
            if(!Match(p.Text,@"累计.{0,12}质押|累計.{0,12}質押").Success || !Match(p.Text,@"占其所持|佔其所持").Success) continue;
            foreach(var line in p.Raw.Split('\n'))
            {
                var m=Match(line,@"^(?<who>[\u4e00-\u9fffA-Za-z]{2,25})\s+(?<held>[\d,]+)\s+\d+(?:\.\d+)?%?\s+(?:[\d,]+\s+)?(?<amount>[\d,]+)\s+(?<percent>\d+(?:\.\d+)?)%?\s+\d+(?:\.\d+)?%?");
                if(!m.Success || Parse(m.Groups["held"].Value) is not decimal held || held<=0 ||
                    Parse(m.Groups["amount"].Value) is not decimal amount || amount>held ||
                    Parse(m.Groups["percent"].Value) is not decimal percent || Math.Abs(amount/held*100-percent)>0.02m) continue;
                var who=m.Groups["who"].Value;
                var controller=who!="合计" && who!="合計" && all.Any(x=>Match(x.Text,@"控股股[东東](?:为|為|:)?"+who+@"|"+who+@"(?:科技|实业|投資|投资|集团|有限|股份|公司){0,6}(?:为|為)(?:本)?公司控股股[东東]").Success);
                rows.Add((p,who,line,amount/held*100,controller));
            }
        }
        var controls=rows.Where(x=>x.Control).ToArray();
        if(controls.Length==1)
        {
            var c=controls[0];
            var group=rows.FirstOrDefault(x=>x.Name is "合计" or "合計");
            var groupInfo=group.Page==null?"":$" · 表内合计 {group.Ratio:F2}%";
            return c.Page.Fact("股东质押",c.Ratio>50?"重点关注":"已披露",
                $"控股股东 {c.Name} · 累计质押占自身持股 {c.Ratio:F2}%{groupInfo}。核对后续变动。",c.Line);
        }
        var ratio=Find(all,@"控股股[东東](?!及|的?一致行[动動]人)[^。;]{0,30}?(?:累计|累計)(?:被)?[质質]押[^。;]{0,38}?(?:占|佔)其所持(?:本公司|公司)?股[份数]*的?比例(?:为|為|:)?(?<pct>[0-9]+(?:\.[0-9]+)?)%");
        if(ratio!=null && !ratio.Hit.Value.Contains("一致行") && Parse(ratio.Hit.Groups["pct"].Value) is decimal pct && pct<=100)
            return ratio.Fact("股东质押",pct>50?"重点关注":"已披露",$"公告列示控股股东累计质押比例 {pct:F2}% · 以其自身持股为分母。");
        var shareholder=rows.Where(x=>x.Name is not ("合计" or "合計")).OrderByDescending(x=>x.Ratio).FirstOrDefault();
        if(shareholder.Page!=null)
            return shareholder.Page.Fact("股东质押","待核",$"表内股东 {shareholder.Name} 累计质押占其持股 {shareholder.Ratio:F2}%，未唯一确认控股股东。",shareholder.Line);
        var note=Find(notices,@"股份.{0,15}(?:质押|質押|抵押|押記)|(?:股东|股東).{0,40}(?:质押|質押|抵押|押記)");
        if(note!=null) return note.Fact("股东质押","待核","已找到股东质押变动公告，需区分解除、本次新增和累计余额。");
        var issue=Find(annual,@"(?:控股股東|主要股東|控股股东)[^。;]{0,36}(?:已將|已将|已把|已抵押|已質押|已质押)[^。;]{0,25}(?:股份|本公司股票)");
        if(issue!=null) return issue.Fact("股东质押","关注","年报提及股东股份担保或质押，核对持股主体、用途与当前余额。");
        foreach(var p in annual.Where(p=>p.Text.Contains("股东名称") && p.Text.Contains("报告期末持股") && p.Text.Contains("质押")))
        {
            // 股东性质列可能换行。用限售与无限售之和复算持股数量，再核对控股股东姓名。
            var m=Regex.Match(p.Raw,@"^(?<name>[\u4e00-\u9fff]{2,5}) +[0-9.]+% +(?<held>[\d,]+) +(?:增加|减少|无|[-+\d,]+) +(?<locked>[\d,]+) +(?<free>[\d,]+) +质押 +(?<amount>[\d,]+)\s*$",RegexOptions.Multiline,Timeout);
            if(!m.Success || Parse(m.Groups["held"].Value) is not decimal held || held<=0 ||
                Parse(m.Groups["amount"].Value) is not decimal amount || amount<=0 || amount>held ||
                Parse(m.Groups["locked"].Value)+Parse(m.Groups["free"].Value)!=held) continue;
            var name=m.Groups["name"].Value;
            if(!annual.Any(x=>Match(x.Text,@"控股股东"+name+@"(?:先生|女士)?为本公司的实际控制人|控股股东姓名.{0,50}"+name+"中国").Success)) continue;
            var share=amount/held*100;
            return p.Fact("股东质押",share>50?"重点关注":"已披露",$"年报期末控股股东 {name} 质押占自身持股 {share:F2}%，非实时余额，核对后续变动。",m.Value);
        }
        var noController=Find(annual,@"(?:公司|本行|本公司|本集团|本集團|本銀行)(?:並無|無|无|不存在|並無任何)控股股[东東](?:[。,、;]|和实际控制人|及實際控制人|$)|股权(?:结构)?(?:比较|较为)?分散[、,]不存在控股股东和实际控制人");
        if(noController!=null)
        {
            var other=Find(annual.Where(p=>p.Text.Contains("股东")),@"质押[1-9][\d,]{3,}");
            return other?.Fact("股东质押","待核","年报披露无控股股东，股东表有质押股数，需核对主体及分母。")
                ??noController.Fact("股东质押","已披露","年报披露无控股股东。仍应核对主要股东质押及后续变更。");
        }
        // 年报表只作为期末快照。必须与控股股东情况中的完整名称一致。
        foreach(var p in annual.Where(p=>p.Text.Contains("质押") && p.Text.Contains("期末持股数量") && p.Text.Contains("股份状态")))
        {
            foreach(var line in p.Raw.Split('\n'))
            {
                var m=Match(line,@"^(?<name>[\u4e00-\u9fff()]{4,36}公司)\s+[-+\d,]+\s+(?<held>[\d,]+)\s+\d+(?:\.\d+)?%?\s+[\d,]+\s+(?<state>无|质押)\s+(?<amount>[\d,]+)(?:\s|$)");
                if(!m.Success || Parse(m.Groups["held"].Value) is not decimal held || held<=0 ||
                    Parse(m.Groups["amount"].Value) is not decimal amount || amount>held || (amount==0)!=(m.Groups["state"].Value=="无")) continue;
                var name=m.Groups["name"].Value;
                if(!annual.Any(x=>Match(x.Text,@"控股股东情况.{0,25}名称"+Regex.Escape(name)+@"(?:单位负责人|法定代表人)").Success)) continue;
                var share=amount/held*100;
                return p.Fact("股东质押",share>50?"重点关注":"已披露",$"年报期末控股股东 {name} 质押占自身持股 {share:F2}%，非实时余额，核对后续变动。",line);
            }
        }
        var row=annual.FirstOrDefault(p=>p.Text.Contains("股东") && Match(p.Raw,@"质押\s*[1-9][\d,]{3,}").Success);
        if(row!=null) return Find([row],@"质押[1-9][\d,]{3,}")?.Fact("股东质押","待核","股东表含质押股数，需辨明持股主体及分母。");
        return null;
    }

    private static FilingFact? Audit(Page[] pages)
    {
        // 排除公司治理问卷、内部控制报告、审计师责任说明及对上年度意见的引用。
        var statements=pages.Where(p=>Match(p.Text,@"审计报告|審計報告|核數師報告|审计意见|意見的基礎|意見之基礎|我們認為,該等綜合").Success).ToArray();
        var modified=Find(statements,@"(?:^|[、。:)(\d])(?:一、)?(?:形成)?(?:无法表示意见|拒絕發表意見|不發表意見|無法表示意見|否定意见|否定意見|保留意见|保留意見)(?:的基础|的基礎|之基礎|我们|我們|本所)|(?:审计意见类型|审计报告意见类型)(?:为|:|：)?(?:保留意见|否定意见|无法表示意见)|(?:独立核數師報告|獨立核數師報告)(?:[^。]{0,60})?(?:保留意見|否定意見|無法表示意見)(?:我們|吾等|之基礎|的基礎)|我們不對.{0,14}綜合財務報表發表意見");
        if(modified!=null && !modified.Hit.Value.Contains("内控"))
            return modified.Fact("审计意见","重点关注","原文出现非无保留意见表述，复核意见类型和形成基础。");
        var emphasis=Find(statements,@"(?:与持续经营相关的重大不确定性|與持續經營[有相]關的重大不確定性|強調事項|强调事项段)(?:我们|我們|[：:、]|本段|的无保留意见)");
        if(emphasis!=null) return emphasis.Fact("审计意见","关注","涉及持续经营重大不确定性或强调事项，复核原文，不能直接等同于非无保留意见。");
        var opinion=Find(statements,@"我们认为[,，].{0,80}财务报表在所有重大方面.{0,55}公允反映|我們認為[,，].{0,35}(?:綜合)?財務報表.{0,65}真實而(?:中肯|公平)|吾等認為[,，].{0,32}財務報表.{0,60}真實而(?:中肯|公平)");
        if(opinion!=null && !opinion.Hit.Value.Contains("除") && !opinion.Hit.Value.Contains("内部控制"))
            return opinion.Fact("审计意见","无保留表述","财务报表意见段含公允反映表述，强调事项及持续经营另核。");
        return Find(pages.Take(12),@"出具了?标准的?无保留意见的?审计报告")?.Fact("审计意见","无保留表述","年报首页明确披露标准无保留意见。");
    }

    private static FilingFact? Goodwill(Page[] pages)
    {
        var charge=Find(pages,@"(?:对|對|就)[^。;]{0,20}(?:相关的|相關的)?商[誉譽](?:的賬面價值|账面价值)?(?:作出|確認|确认|计提|計提)(?:了)?(?:減值撥備|減值虧損|减值准备|减值损失)(?:約|约|为)?(?<sum>(?:人民币|人民幣|港幣)?(?<v>"+Number+@")(?:億元|亿元|万元|萬元|元|港元))");
        if(charge!=null && Parse(charge.Hit.Groups["v"].Value)>0 && !Match(charge.Hit.Value,@"未|无需|無需|毋須|預計|预计|并無|並無").Success)
            return charge.Fact("商誉减值","重点关注",$"披露商誉减值 {charge.Hit.Groups["sum"].Value}，核对计提期间及资产组假设。");
        foreach(var p in pages)
        {
            var m=Regex.Match(p.Raw,@"(?:^|[、 ])商誉减值损失[ \t]+(?<amt>-?"+Number+@")[ \t]+-?"+Number+@"(?=\s|$)",RegexOptions.Multiline,Timeout);
            if(!m.Success || Parse(m.Groups["amt"].Value) is not decimal n || n==0 || !Match(p.Text,@"本期发生额上期发生额|本期金额上期金额").Success) continue;
            return p.Fact("商誉减值","重点关注",$"损失表列示本期 {n:N2}，单位见原表，核对是否为当期计提。",m.Value);
        }
        var none=Find(pages,@"商誉减值准备□适用[√☑]不适用|(?:本期|本年度|报告期内).{0,15}(?:未计提|無需計提|并无|並無|未发生)商[誉譽][减減]值");
        if(none!=null) return none.Fact("商誉减值","已披露","附注列示不适用或本期未计提，仍需核查余额与测试假设。");
        var noTest=Find(pages,@"商誉减值测试报告.{0,12}是否进行减值测试□是[√☑]否");
        if(noTest!=null) return noTest.Fact("商誉减值","已披露","年报勾选未进行商誉减值测试，需核实商誉余额及原因。");
        return Find(pages.Reverse(),@"商誉减值准备|商譽減值(?:撥備|虧損)|商誉减值测试|商譽減值測試")?.Fact("商誉减值","待核","已定位减值披露，未确认当期独立计提金额。");
    }

    private static FilingFact? Restricted(Page[] pages,Report? report)
    {
        var amount=Find(pages,@"(?:受限(?:制)?的?货币资金|受限资金|受限制存款|受限制現金)[^。;()0-9]{0,46}?(?<currency>人民币|人民幣|港幣)(?<n>"+Number+@")(?<u>亿元|萬元|万元|億元|元)");
        if(amount!=null && Parse(amount.Hit.Groups["n"].Value) is decimal value && value>0)
        {
            var unit=amount.Hit.Groups["u"].Value;
            var cash=value*(unit is "億元" or "亿元"?100000000:unit is "万元" or "萬元"?10000:1);
            return amount.Fact("受限资金","关注","披露受限资金 "+amount.Hit.Groups["currency"].Value+amount.Hit.Groups["n"].Value+unit+"。"+Ratio(cash,amount.Hit.Groups["currency"].Value=="港幣"?null:report));
        }
        FilingFact? unscaled=null;
        foreach(var page in pages)
        {
            if(!Match(page.Text,@"受限|使用权受到限制|使用权受限制|限制类型|受抵押").Success) continue;
            var m=Regex.Match(page.Raw,@"^货币资金[ \t]+(?<n>"+Number+@")[^\n]{0,64}(?:质押|保证金|冻结|银行承兑)",RegexOptions.Multiline,Timeout);
            if(!m.Success || Parse(m.Groups["n"].Value) is not decimal n || n<=0) continue;
            // 单位只能来自同一张受限资产表，避免误用上一段的万元或百分比。
            var before=Compact(page.Raw[..m.Index]);
            var unit=Match(before,@"(?:资产权利受限情况|使用权受(?:到)?限制的资产|受限资产|受限情况)[^。]{0,25}?单位[:：](?:人民币)?(百万元|万元|千元|元)(?:(?!单位).){0,110}$").Groups[1].Value;
            if(unit.Length==0)
            {
                unscaled??=page.Fact("受限资金","关注",$"受限表货币资金 {n:N2}，需核对原表单位和用途。",m.Value);
                continue;
            }
            return page.Fact("受限资金","关注",$"受限表货币资金 {n:N2}{unit}。"+(unit=="元"?Ratio(n,report):"请核对原表单位和资金用途。"),m.Value);
        }
        foreach(var p in pages)
        {
            var line=Regex.Match(p.Raw,@"(?:期末)?受限制?的?货币资金(?:明细如下|情况)[:：]\s*项目\s*(?:期末|年末)余额[^\n]{0,35}\n(?:(?!合计|[0-9]+[、.])[^\n]{1,120}\n){1,12}合计[ \t]+(?<n>"+Number+@")(?=\s|$)",RegexOptions.None,Timeout);
            if(line.Success && Parse(line.Groups["n"].Value) is decimal total && total>0)
                return p.Fact("受限资金","关注",$"受限货币资金明细期末合计 {total:N2}，单位与可支配范围需核对原表。",line.Value.Length<=155?line.Value:line.Value[..65]+"…"+line.Value[^85..]);
        }
        return unscaled??Find(pages,@"受限(?:制)?的?货币资金|受限资金|受限制現金|受限制銀行存款|使用受限的現金|受限制存款")?.Fact("受限资金","待核","存在受限资金相关披露，金额与可用现金范围待核。")
            ??Find(pages.Reverse(),@"(?:所有权或使用权受到限制的资产|受限制資產|受到限制的資產).{0,95}(?:质押|抵押|債券|存款|受限类型)")?.Fact("受限资金","待核","已定位受限资产表，未独立确认现金份额，勿把债券、票据等计入资金。");
    }
    private static string Ratio(decimal n,Report? report)=>report?.Cash is >0 && n<=report.Cash
        ? $"占筛选批次同年货币资金 {n/report.Cash.Value:P2}，短债覆盖另核。" : "可用金额和短债覆盖另核。";

    private static FilingFact? Related(Page[] notices,Page[] pages)
    {
        var all=notices.Concat(pages).ToArray();
        var unusual=Find(all,@"(?:关联交易|關連交易)[^。;]{0,30}(?:已超出(?:年度|预计)|违反上市规则|違反上市規則|已超過年度上限)|(?<![不未無无])(?:存在|發生|发生)(?:控股股东|关联方|關連方)[^。;]{0,12}非经营性资金占用");
        if(unusual!=null && !Match(unusual.Hit.Value,@"未|並無|不存在|没有|可能|预期|预计将|如有|若|是否|沒有|并无").Success)
            return unusual.Fact("关联交易","重点关注","披露涉及超限、违规或占款字样，需确认事实和整改进展。");
        var notice=Find(notices,@"日常关联交易|关联交易|持續關連交易|關連交易|關聯交易");
        if(notice!=null) return notice.Fact("关联交易","已披露","已定位相关公告，核对交易对手、定价和限额，区分预计与实际发生。");
        var trading=Find(pages,@"(?:日常关联交易|关联交易情况|關聯方交易|關連交易|关联方交易).{0,55}(?:实际发生|金额|交易金额|購買|銷售|采购|出售|重大交易|本期|关[联連]方|向关联)|(?:关联交易|關聯方交易|關連交易).{0,60}(?:于年内|於年內|股東|人民币|人民幣)");
        if(trading!=null) return trading.Fact("关联交易","已披露","已定位交易附注，核查交易占比、豁免与定价公允性。");
        return Find(pages,@"关联交易情况|關聯方交易|關連交易|日常关联交易")?.Fact("关联交易","待核","已定位相关章节，未确认当期实际交易。");
    }
}
