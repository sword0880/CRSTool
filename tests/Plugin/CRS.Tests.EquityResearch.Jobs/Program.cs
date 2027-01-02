using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Common.Net;
using CRS.Plugins.EquityResearch;
using CRS.Plugins.EquityResearch.Jobs;
using CRS.Plugins.EquityResearch.Jobs.Import;
using CRS.Plugins.EquityResearch.Jobs.Sources;
using CRS.Plugins.EquityResearch.Jobs.Storage;
using CRS.Plugins.EquityResearch.Jobs.Sync;
using CRS.Worker.Abstractions;
using Parquet;
using Parquet.Schema;

if (args is ["--runner-fixtures", var directory])
{
    Directory.CreateDirectory(directory);
    var day = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
    await Checks.WriteBarsAsync(Path.Combine(directory, "bar.parquet"), [("600000.SH",day,10,1e8)]);
    await Checks.WriteActionsAsync(Path.Combine(directory, "action.parquet"), [("600000.SH",day,0.5,0.3)]);
    return;
}

var root = Path.Combine(Path.GetTempPath(), "CRS.EquityResearch.Jobs", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    await Checks.ParquetAsync(root);
    Checks.Parser();
    Checks.CheckFilings();
    var transfer=new FakeGateway(root){Document=RandomNumberGenerator.GetBytes(128001)};
    var pdf=await FilingSync.ReadDocumentAsync(new ResearchGateway(transfer),"ticket",default);
    if(!pdf.SequenceEqual(transfer.Document) || transfer.Calls.Count!=3) throw new Exception("PDF 分块重组失败");
    transfer.Corrupt=true;
    try { await FilingSync.ReadDocumentAsync(new ResearchGateway(transfer),"ticket",default); throw new Exception("错误原文未被拒绝"); }
    catch(InvalidDataException) { Console.WriteLine("PASS 原文分块边界、整份摘要与损坏拒绝"); }
    await Checks.StoreAsync(root);
    Checks.HongKongPortfolio(root);
    Checks.HongKongRulesCheck();
    await Checks.SyncAsync(root);
    await Checks.SessionAsync(root);
    Console.WriteLine("价值红利选股后台检查全部通过。");
}
finally { try { Directory.Delete(root, true); } catch (IOException) { } }

internal static class Checks
{
    // 2027-05-06（周四）筛选；年报 F=2026。
    internal static readonly DateOnly AsOf = new(2027, 5, 6);

    internal static void CheckFilings()
    {
        var date=new DateOnly(2026,12,30);
        FilingDocument Doc(string kind,string text,int page=1) => new(new(kind,"2025年年度报告",date.AddMonths(-7),kind,""),kind,[(page,text)]);
        var cn=new Evidence("run","600019.SH",[],[new(new(2026,6,25),0.18m,0)],[new(2025,BasicEps:0.48m)],[]);
        var report=Doc("Annual","公司代码:600019 2025年年度报告\n2025年 2024年\n基本每股收益(元/股) 0.48 0.34",6);
        var dist=Doc("Distribution","证券代码:600019 每10股派发现金红利1.80元(含税) 除权(息)日 现金红利发放日 A股 2026/6/24 - 2026/6/25 2026/6/25");
        var facts=FilingVerifier.Verify(cn,date,[report,dist]);
        Check(facts.Count(f=>f.Result=="一致")==2 && facts[0].Page==6 && facts.Any(f=>f.Item=="未定位字段" && f.Result=="待核"),"年报与每十股现金、除息日匹配");
        Check(FilingVerifier.Verify(cn with {Events=[new(new(2026,6,25),0.19m,0)]},date,[dist]).Single().Result=="有差异","分派金额不符");
        Check(FilingVerifier.Verify(cn,date,[report with {Source=report.Source with {Date=date.AddDays(1)}}]).Length==0,"排除未来公告");
        Check(FilingVerifier.Verify(cn with {Code="600000.SH"},date,[report]).Single().Result=="待核","证券不符不能放行");
        var hk=cn with {Code="HK.00700"};
        var annual=Doc("Annual","股份代號:700 2025年報 2025年十二月三十一日止年度派發末期股息每股5.30港元");
        var notice=Doc("Distribution","股份代號00700 股息類型末期 股息性質普通股息 宣派股息的報告期末2025年12月31日 宣派股息每股5.3HKD 除淨日2026年5月15日");
        Check(FilingVerifier.Verify(hk,date,[annual,notice]).Count(f=>f.Result=="一致")==2,"港股末期股息同币种核实");
        var other=notice with {Pages=[(1,notice.Pages[0].Text.Replace("HKD","RMB"))]};
        Check(FilingVerifier.Verify(hk,date,[annual,other]).All(f=>f.Result=="待核"),"异币种不能直接判定");
        var riskCn=Doc("Annual","公司代码:600019 2025年年度报告\n审计报告 一、保留意见 我们审计了财务报表。\n本期发生额 上期发生额\n商誉减值损失 -20.00 -3.00\n单位:万元\n资产权利受限情况\n货币资金 100 100质押\n不存在控股股东及其关联方非经营性资金占用。",167);
        var pledge=Doc("Pledge","证券代码:600019 控股股东甲集团 累计质押 占其所持\n甲集团 100 20% 40 60 60% 12%\n合计 300 60% 140 120 40% 24%");
        var risks=FinancialRisk.Scan(cn,date,[riskCn,pledge]);
        Check(risks is [{Result:"重点关注"},{Result:"重点关注",Page:167},{Result:"关注"},{Result:"重点关注"},{Result:"待核"}]
            && risks[0].Detail.Contains("60.00%") && !risks[2].Detail.Contains("万元"),"控股分母、受限表单位、否定占款、非标及减值");
        var hkRisk=Doc("Annual","股份代號:700 二零二五年報 獨立核數師報告 我們認為,該等綜合財務報表真實而中肯。控股股東已抵押本公司股份。對商譽作出減值撥備人民幣18億元。受限制存款約人民幣69.77億元。",243);
        var related=Doc("Related","股份代號:700 持續關連交易已超過年度上限");
        var hkFacts=FinancialRisk.Scan(hk,date,[hkRisk,related]);
        Check(hkFacts is [{Result:"关注"},{Result:"重点关注"},{Result:"关注"},{Result:"无保留表述"},{Result:"重点关注"}]
            && hkFacts[1].Detail.Contains("18億元") && hkFacts[2].Detail.Contains("69.77億元"),"港股五项和繁体年报");
        Check(FinancialRisk.Scan(cn,date,[hkRisk,pledge with { Source=pledge.Source with { Date=date.AddDays(1) } }]).All(f=>f.Result=="待核"),"跨股和未来公告不纳入");
        var safe=Doc("Annual","公司代码:600019 2025年年度报告 审计报告 审计意见类型 标准无保留意见。资产质押。本期发生额 上期发生额\n商誉减值损失 -123\n日常关联交易未超出预计。");
        Check(FinancialRisk.Scan(cn,date,[safe]).All(f=>f.Result is "待核" or "无保留表述"),"资产担保、单列历史金额和未超限不得告警");
        var dated=Doc("Annual","证券代码:600019 本公司年度报告 出具标准无保留意见的审计报告 报告期 指 2025年1月1日至2025年12月31日");
        Check(FinancialRisk.Scan(cn,date,[dated])[3].Result=="无保留表述" &&
            FinancialRisk.ReportYear(dated with {Pages=[(1,dated.Pages[0].Text.Replace("12月31日","6月30日"))]})==0,"封面无文字须以完整年度报告期核对目录年份");
        var dual=Doc("Annual","2025年年度报告。公司在香港联合交易所主板(2318.HK)及上海证券交易所(601318.SH)两地上市。");
        Check(FinancialRisk.HasCode(dual,"601318.SH") && !FinancialRisk.HasCode(dual,"601319.SH")
            && !FinancialRisk.HasCode(Doc("Annual","子公司在上海证券交易所(601318.SH)上市。"),"601318.SH")
            && !FinancialRisk.HasCode(Doc("Annual","本公司在深圳证券交易所(601318.SH)上市。"),"601318.SH")
            && FinancialRisk.HasCode(Doc("Annual","本公司於香港聯合交易所主板(2318.HK)上市。"),"HK.02318"),"双重上市公司自述与交易所校验");
        var mixed=Doc("Annual","公司代码:600019 2025年年度报告\n单位:元\n2025年 2024年\n营业收入(元) 100 90\n归属于上市公司股东的\n20 19 1%\n净利润(元)\n分季度主要财务指标\n第一季度 第二季度\n经营活动产生的现金流量净额 5 6\n(二) 母公司\n2025年度 2024年度\n基本每股收益(元/股) 0.15 0.25");
        var summary=FilingVerifier.Verify(cn with {Reports=[new(2025,OperatingIncome:100,ParentNetProfit:20,BasicEps:0.48m)]},date,[mixed]);
        Check(summary.Count(f=>f.Result=="一致")==2 && summary.All(f=>f.Item is not ("基本 EPS" or "经营现金流")),"区分合并年度、分季度和母公司报表");
        var personal=Doc("Annual","证券代码:600019 2025年年度报告 控股股东甲乙先生为本公司的实际控制人 股东名称 报告期末持股\n甲乙 33.00% 300 无 100 200 质押 60\n商誉减值测试报告一、是否进行减值测试 □ 是 √ 否\n受限制的货币资金明细如下:\n项目 年末余额 使用受限制的原因\n保证金 30 保函\n合计 30");
        var breakdown=FinancialRisk.Scan(cn,date,[personal]);
        Check(breakdown[0].Detail.Contains("20.00%") && breakdown[1].Detail.Contains("未进行") && breakdown[2].Detail.Contains("30.00"),"年末持股交叉核对与受限表明细");
        HongKongFilingSamples(date);
        Console.WriteLine("PASS 两地公告核实及五项排雷、原文页码、分母、单位、财年、身份和币种");
    }

    /// <summary>摘自 2026 年披露易真实原件的文字层，覆盖证券代码、财年和损益表的常见版式。</summary>
    private static void HongKongFilingSamples(DateOnly date)
    {
        FilingDocument Doc(string kind,string title,params (int,string)[] pages) => new(new(kind,title,date.AddMonths(-9),"u-"+title,""),"h",pages);
        bool Code(string text,string code,string kind="Results") => FinancialRisk.HasCode(Doc(kind,"t",(1,text)),code);
        Check(Code("恒隆集團有限公司\n(股份代號.. 00010)\n2025 年度全年業績","HK.00010") &&
            Code("股份代號: (香港交易所)\n姚建華先生 港幣櫃台為941\n人民幣櫃台為80941","HK.00941","Annual") &&
            Code("(股份代號: 00019 及 00087)\n二零二五年全年業績","HK.00087") && Code("(股份代號: 00019 及 00087)","HK.00019") &&
            Code("(於香港聯交所股票代碼: 857; 於上海證券交易所股票代碼: 601857)","HK.00857") &&
            Code("股票名稱: 中國中鐵(A股) 中國中鐵(H股)\n股票代碼: 601390 390","HK.00390") &&
            Code("H股: 香港聯合交易所有限公司\n代碼: 00874 H股簡稱: 白雲山","HK.00874","Annual") &&
            Code("Kong StockExchange”, stockcode: 00148) in 1993.","HK.00148","Annual"),
            "披露易代码写法：省略号、柜台、多代码、两地上市和英文");
        Check(!Code("(股份代號: 00019 及 00087)","HK.00008") && !Code("股票代碼: 601390 390","HK.01390") &&
            !Code("人民幣櫃台為80941","HK.00941"), "代码前后须有边界，不能把其他代码的片段当作本股");
        Check(FilingVerifier.HongKongPeriod("截至二○二五年十二月三十一日止年度",2025) &&
            FilingVerifier.HongKongPeriod("截至二零二五年十二月三十一日止年度之全年業績公佈",2025) &&
            FilingVerifier.HongKongPeriod("請參考建滔集團2025年財政年度年報",2025) &&
            !FilingVerifier.HongKongPeriod("截至2026年6月30日止半年度業績",2025), "中文数字、○ 和财政年度写法");

        (string Item,decimal Value,string Ccy)[] Facts(string page) =>
            FilingVerifier.HongKongTable(page,2025).Select(c=>(c.Item,c.Value,c.Currency)).OrderBy(c=>c.Item,StringComparer.Ordinal).ToArray();
        // 周生生：营业额分两项，合计行带下划线；归母利润在“應佔年內溢利”下。
        Check(Facts("綜合損益表\n截至 2025年12月 31 日止年度\n2025年 2024年\n附註 千港元 千港元\n持續經營業務\n營業額 3\n零售 21,661,669 20,697,125\n其他業務 784,512 478,902\n__________ __________\n22,446,181 21,176,027\n銷售成本 (15,124,792) (15,187,855)\n應佔年內溢利/(虧損) :\n本公司擁有人 1,717,461 805,581\n非控股權益 (3,077) (12,023)")
            .SequenceEqual([("归母盈利",1_717_461_000m,"HKD"),("营业收入",22_446_181_000m,"HKD")]), "分项合计与应占子行");
        // 恒隆：港币、人民币两组并列，附注号带字母。
        Check(Facts("綜合損益表\n截至 2025 年 12 月 31 日止年度(經審核)\n2025 2024 2025 2024\n附註 港幣百萬元 港幣百萬元 人民幣百萬元 人民幣百萬元\n收入 2(a) 10,414 11,760 9,566 10,788\n應佔本年溢利:\n股東 1,370 1,613 1,265 1,467")
            .SequenceEqual([("归母盈利",1_370_000_000m,"HKD"),("营业收入",10_414_000_000m,"HKD")]), "两币种并列只取首组");
        // 中国中铁：五年摘要，收入合计行与跨行的归母利润。
        Check(Facts("2.1.1合併損益表摘要\n2025年 2024年 2023年 2022年 2021年 之變動\n人民幣百萬元 (%)\n收入\n基礎設施建設 950,091 1,020,533 1,133,077 1,019,730 953,038 -6.9\n合計 1,093,494 1,160,311 1,263,412 1,154,349 1,073,272 -5.8\n本公司擁有人應佔\n年內利潤 22,892 27,887 33,483 31,273 27,618 -17.9")
            .SequenceEqual([("归母盈利",22_892_000_000m,"CNY"),("营业收入",1_093_494_000_000m,"CNY")]), "五年摘要的合计行和跨行标签");
        // 宝成：单位写在“以百萬美元列示”，带变动列。
        Check(Facts("截至二零二五年十二月三十一日止年度之財務及營運狀況摘要\n(除另有註明外, 以百萬美元列示) 二零二五年 二零二四年 變動百分比\n營業收入 8,031.4 8,182.2 (1.8)\n本公司擁有人應佔溢利 381.1 392.4 (2.9)")
            .SequenceEqual([("归母盈利",381_100_000m,"USD"),("营业收入",8_031_400_000m,"USD")]), "美元列示与变动百分比列");
        // 白云山：A+H 主要会计数据，单位在标签括号内，含增减列。
        Check(Facts("主要會計數據 2025年 2024年 上年增減(%) 2023年\n營業收入(人民幣元) 77,656,109,939.23 74,992,820,473.56 3.55 75,515,403,994.78\n歸屬於本公司股東的淨利潤(人民幣元) 2,983,113,594.80 2,835,496,163.51 5.21 4,055,678,691.49")
            .SequenceEqual([("归母盈利",2_983_113_594.80m,"CNY"),("营业收入",77_656_109_939.23m,"CNY")]), "目标年份在首列时允许中间夹一列增减");
        Check(Facts("主要會計數據 2024年 2025年 上年增減(%) 2023年\n營業收入(人民幣元) 1,000 1,100 10.00 900").Length==0, "目标年份不在首列且列数对不上时不取值");
        // 太古：表现摘要中“財務報表所示”属于“公司股東應佔溢利”。
        Check(Facts("二零二五年表現摘要\n附註 2025 2024 變幅\n港幣百萬元 港幣百萬元\n公司股東應佔溢利\n基本溢利 (i) 11,373 10,471 +9%\n財務報表所示 2,938 4,321 -32%\n收益 90,467 81,969 +10%")
            .SequenceEqual([("归母盈利",2_938_000_000m,"HKD"),("营业收入",90_467_000_000m,"HKD")]), "表现摘要按财务报表口径取归母利润");
        // 分部表和附注小表不取。
        Check(Facts("二零二五年飲料部門業績表現\n飲料部門 ─財務撮要\n2025 2024\n港幣百萬元 港幣百萬元\n收益 41,976 36,609").Length==0 &&
            Facts("財務摘要\n業績\n2025(港幣百萬元) 2024(港幣百萬元)\n物業 物業 物業 物業\n租賃 酒店 銷售 總額\n收入 9,853 297 264 10,414 10,033 189 1,538 11,760").Length==0 &&
            Facts("12 合營企業權益\n港幣百萬元 2025 2024\n收入 395 385").Length==0, "分部、附注和合营企业表不取");
        Check(Facts("綜合損益表\n截至2026年6月30日止六個月\n2026 2025\n千港元 千港元\n收入 100 90").Length==0, "半年度表不取");
        // 端到端：标题年份与正文年度一致时生成待核记录。
        var cyclic=Doc("Results","二○二五年年度業績公告",(1,"(股份代號: 1052)\n截至二○二五年十二月三十一日止之年度"),
            (5,"合併損益表\n截至二○二五年十二月三十一日止年度\n附註 二○二五年 二○二四年\n人民幣千元 人民幣千元\n收入 2 4,331,357 3,867,119\n以下人士應佔:\n本公司股東 532,947 656,781"));
        var facts=FilingVerifier.Verify(new("run","HK.01052",[],[],[],[]),date,[cyclic]);
        Check(facts.Length==2 && facts.All(f=>f.Page==5) && facts.Any(f=>f.Detail.Contains("4,331,357 人民幣千元")), "业绩公告定位到两个字段和页码");
    }
    private static long Ms(DateOnly d) => new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();

    public static async Task ParquetAsync(string root)
    {
        var file = Path.Combine(root, "bars.parquet");
        await WriteBarsAsync(file, [
            ("600001.SH", AsOf, double.NaN, 5e6), ("600000.SH", AsOf, 10.5, 1e8), ("600000.SH", AsOf.AddDays(-100), 9.0, 1e8), ("830001.BJ", AsOf, 3.0, 1e6),
            ("000001.SZ", AsOf, 0.0, 1e6)]);
        await using (var stream = File.OpenRead(file))
        {
            var bars = new List<DumpBar>();
            await foreach (var bar in DumpReader.ReadBarsAsync(stream, AsOf.AddDays(-60), default)) bars.Add(bar);
            Check(bars is [{ Code: "600000.SH", Close: 10.5m, Turnover: 100000000m }] && bars[0].Date == AsOf,
                "日线：北京时间日期、只保留窗口内沪深股、丢弃非正和缺失价格且后续各列行号不偏移");
        }
        await using (var stream = File.OpenRead(file))
        {
            var schema = await DumpReader.DescribeAsync(stream, default);
            Check(schema.Any(x => x.Name == "date_ms") && schema.Any(x => x.Name == "close_price"), "可列出文件结构");
        }

        var adjusted = Path.Combine(root, "adjusted.parquet");
        await WriteBarsAsync(adjusted, [("600000.SH", AsOf, 10.5, 1e8)], adjust: "forward");
        await using (var stream = File.OpenRead(adjusted))
            await Throws<DumpFormatException>(async () => { await foreach (var _ in DumpReader.ReadBarsAsync(stream, AsOf, default)) { } }, "拒绝复权日线");

        var actions = Path.Combine(root, "actions.parquet");
        await WriteActionsAsync(actions, [("600000.SH", AsOf.AddDays(-30), 0.5, 0.0), ("600000.SH", AsOf.AddDays(-20), 0.0, 0.0),
            ("600000.SH", AsOf.AddDays(-10), 0.0, 0.3)]);
        await using (var stream = File.OpenRead(actions))
        {
            var list = new List<DumpAction>();
            await foreach (var a in DumpReader.ReadActionsAsync(stream, default)) list.Add(a);
            Check(list.Count == 2 && list[0].DividendPerShare == 0.5m && list[1].BonusPerShare == 0.3m, "公司行动：丢弃全零事件");
        }

        var missing = Path.Combine(root, "missing.parquet");
        var schemaOnly = new ParquetSchema(new DataField<string>("thscode"));
        await using (var output = File.Create(missing))
        await using (var writer = await ParquetWriter.CreateAsync(schemaOnly, output))
        using (var group = writer.CreateRowGroup())
            await group.WriteAsync(schemaOnly.DataFields[0], new[] { "600000.SH" });
        await using (var stream = File.OpenRead(missing))
            await Throws<DumpFormatException>(async () => { await foreach (var _ in DumpReader.ReadActionsAsync(stream, default)) { } }, "缺必需列时报错");
        Console.WriteLine("PASS Parquet 导入");
    }

    public static void Parser()
    {
        var tickers = Json(new { item = new object[] {
            new { thscode = "600000.SH", name = "浦发银行", asset_type = "a-share", list_date = "1999-11-10" },
            new { thscode = "830001.BJ", name = "北交所", asset_type = "a-share", list_date = "2020-01-01" },
            new { thscode = "000001.SZ", name = "平安银行", asset_type = "a-share", list_date = (string?)null } } });
        var (rows, raw) = DatasetParser.Securities(tickers);
        Check(raw == 3 && rows.Count == 2 && rows[0].ListDate == new DateOnly(1999, 11, 10) && rows[1].ListDate is null, "证券表：过滤北交所、空上市日为 null");

        var statements = Json(new { item = new object[] { new { thscode = "600000.SH", item = new object[] {
            new { period = "annual", fiscal_period = "FY", fiscal_year = 2025, currency = "CNY", report_date_ms = Ms(new(2026, 4, 28)),
                parent_holder_net_profit = 2.9e10, basic_eps = 5.2, operating_income = 1.7e11 },
            new { period = "quarterly", fiscal_period = "Q3", fiscal_year = 2025, currency = "CNY", report_date_ms = 0L,
                parent_holder_net_profit = 1.0, basic_eps = 1.0, operating_income = 1.0 } } } } });
        var income = DatasetParser.Statements(statements, StatementPart.Income);
        Check(income is [{ Year: 2025 }] && income[0].Values["basic_eps"] == 5.2m && income[0].Disclosed == new DateOnly(2026, 4, 28),
            "年报：只取年度、映射字段、披露日期");

        var indicators = Json(new { thscode = "600000.SH", report = "2025-4", abilities = new object[] {
            new { ability = "growth", indicators = new object[] { new { index_id = "x", value = "1" } } },
            new { ability = "profitability", indicators = new object[] { new { index_id = "index_deduct_weighted_avg_roe", value = "15.20000000" } } } } });
        Check(DatasetParser.DeductedRoe(indicators) == 15.2m, "扣非 ROE：百分数字符串");
        Check(DatasetParser.DeductedRoe(Json(new { abilities = Array.Empty<object>() })) is null, "扣非 ROE 缺失为 null");
        Check(DatasetParser.Financial("银行") && DatasetParser.Financial("证券Ⅱ") && !DatasetParser.Financial("白酒"), "金融行业识别");
        Console.WriteLine("PASS 数据集解析");
    }

    public static async Task StoreAsync(string root)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var directory = Path.Combine(root, "store");
        using (var store = new ResearchStore(directory, key))
        {
            store.UpsertSecurities([("600000.SH", "测试", new DateOnly(2010, 1, 1))], DateTimeOffset.UtcNow);
            store.InsertBars([new("600000.SH", AsOf, 10.1234567m, 1e8m)]);
            Check(store.ReadInputs(AsOf).Single().Bars.Single().Close == 10.1234567m, "金额按 decimal 原样存取");
        }
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "research.db"))).Contains("600000.SH"), "库文件加密");
        try { using var wrong = new ResearchStore(directory, RandomNumberGenerator.GetBytes(32)); throw new Exception("错误密钥未拒绝"); }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        using (var again = new ResearchStore(directory, key)) Check(again.SecurityCodes().SequenceEqual(["600000.SH"]), "重开保留数据");
        CryptographicOperations.ZeroMemory(key);
        Console.WriteLine("PASS 私有库");
    }

    public static void HongKongPortfolio(string root)
    {
        var path = Path.Combine(root, "hk-portfolio");
        var key = RandomNumberGenerator.GetBytes(32);
        var now = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
        static RunSummary Screen(ResearchStore db, DateTimeOffset time, int start, int count)
        {
            var stocks = Enumerable.Range(start, count).ToDictionary(n => $"HK.{n:D5}", n => $"港股{n}");
            var quotes = stocks.Keys.ToDictionary(c => c, c =>
                new HongKongQuote(c, "NORMAL", 10, time, time.AddYears(-5), 9, 1, .06m, 6e9m, 1e7m));
            return db.SaveHongKong(stocks, quotes, HongKongScreen.LocalDate(time), time, false);
        }
        string initial;
        using (var db = new ResearchStore(path, key))
        {
            db.SetHongKongState(new("Succeeded", 33, 33, now));
            var first = Screen(db, now, 1, 33);
            initial = first.RunId;
            Check(first.PortfolioBuilt && first.Changes.Length == 30 && first.Changes.All(c => c.Action == "Add"),
                "港股首次取初筛前 30 名");
            // 模拟升级前只存清单的库，保留原建仓证据与人工检查。
            db.Execute("UPDATE screening_run SET portfolio_built=0,summary=$s", null,
                ("$s", JsonSerializer.Serialize(first with { PortfolioBuilt = false, Changes = [] }, ScreeningProtocol.Json)));
            db.Execute("UPDATE screening_row SET in_portfolio=0");
            db.SaveCheck(initial, "HK.00001", new(CheckItem.Dividend, Decision.Fail, "港股分红公告"), now);
        }
        using (var db = new ResearchStore(path, key))
        {
            var hk = db.ReadPortfolio(hongKong: true)!;
            Check(hk.RunId == initial && hk.Holdings.Length == 30 && hk.Holdings.Last().Stock.Code == "HK.00030" &&
                db.ReadPortfolio() is null && db.CurrentHoldings().Count == 0, "旧港股清单独立补建，不生成 A 股持仓");
            var request = new RemovalRequest(ExitReason.DividendCut, CheckItem.Dividend, now);
            Check(db.RemoveHolding(initial, "HK.00001", request, now)?.Evidence == "港股分红公告", "港股剔除使用原批次依据");
            Check(!Screen(db, now.AddDays(1), 2, 35).PortfolioBuilt &&
                db.ReadPortfolio(hongKong: true)!.Holdings.Count(h => h.Exit is null) == 29, "港股持有期不补仓");
            Check(!Screen(db, now.AddMonths(6), 10, 19).PortfolioBuilt &&
                db.ReadPortfolio(hongKong: true)!.RunId == initial, "港股新年度不足 20 只保留原组合");
            var next = Screen(db, now.AddMonths(6).AddDays(1), 12, 20);
            Check(next.PortfolioBuilt && next.Changes.Count(c => c.Action == "Add") == 1 &&
                next.Changes.Count(c => c.Action == "Keep") == 19 && next.Changes.Count(c => c.Action == "Remove") == 10 &&
                db.ReadPortfolio(hongKong: true)!.Holdings.Length == 20, "按上期实际持有的港股记录年度变化");
        }
        using (var db = new ResearchStore(path, key))
            Check(db.ReadPortfolio(hongKong: true)!.Holdings.Length == 20 &&
                db.ReadPortfolio(initial, true)!.Holdings.First().Exit is not null, "重启保留港股调仓和原批次剔除记录");
        CryptographicOperations.ZeroMemory(key);
        Console.WriteLine("PASS 港股补建、独立持仓、复筛、剔除、跨年和重启");
    }

    internal static FutuReport Futu(int year, string currency, string structure, params (string Name, decimal Value)[] items) =>
        new(year, new DateTimeOffset(year, 12, 31, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), currency, "HKFRS",
            "Unqualified Opinion", structure, items.Select((x, i) => new FutuItem(i + 1, x.Name, x.Name == "ROE", x.Value)).ToArray());

    /// <summary>合成港股：2021–2026 财年，港币报表，每年 6 月除息。eps、dps 可按年覆盖。</summary>
    internal static (Dictionary<string, FutuReport[]> Reports, FutuDividend[] Dividends) HongKongRaw(decimal eps = 1m, decimal dps = 0.6m,
        string currency = "HKD", string structure = "NORMAL_HK", decimal receivableGap = 0m, decimal goodwill = 10m, decimal? low = null)
    {
        FutuReport[] Set(Func<int, (string, decimal)[]> items) => Enumerable.Range(2021, 6).Select(y => Futu(y, currency, structure, items(y))).ToArray();
        decimal Eps(int y) => y == 2023 && low is { } l ? l : eps;
        // 营收每年增长 10%；应收增速 = 营收增速 + receivableGap。
        decimal Revenue(int y) => 1000m * (decimal)Math.Pow(1.1, y - 2021);
        decimal Receivable(int y) => 100m * (decimal)Math.Pow((double)(1.1m + receivableGap), y - 2021);
        var reports = new Dictionary<string, FutuReport[]>
        {
            ["income"] = Set(y => [("Total Revenue", Revenue(y)), ("Net Income Attributable to Shareholders", 100m), ("Basic EPS", Eps(y))]),
            ["balance"] = Set(y => [("Cash and Cash Equivalents", 300m), ("Total Borrowings", 100m), ("Accounts Receivable", Receivable(y)),
                ("Inventories", 50m * (decimal)Math.Pow(1.1, y - 2021)), ("Goodwill", goodwill), ("Equity Attributable to Shareholders", 500m)]),
            ["cashflow"] = Set(y => [("Net Cash from Operating Activities", 150m), ("Purchase of Property Plant and Equipment", -40m), ("Dividends Paid", -60m)]),
            ["indicators"] = Set(y => [("ROE", 20m)])
        };
        var dividends = Enumerable.Range(2021, 6).Select(y => new FutuDividend((y - 1).ToString(), "Implementation",
            "Cash Dividend", dps, "HKD", $"{y}/06/10", $"{y}/06/30", $"{y}/03/20")).ToArray();
        return (reports, dividends);
    }

    /// <summary>合成港股：2021–2026 财年年报，每年 6 月除息。</summary>
    internal static HongKongFacts HongKongSample(decimal eps = 1m, decimal dps = 0.6m, string currency = "HKD",
        string structure = "NORMAL_HK", decimal receivableGap = 0m, decimal goodwill = 10m, decimal? low = null)
    {
        var (r, dividends) = HongKongRaw(eps, dps, currency, structure, receivableGap, goodwill, low);
        return new(HongKongFundamentals.Merge(r["income"], r["balance"], r["cashflow"], r["indicators"]), dividends, DateTimeOffset.UnixEpoch);
    }

    public static void HongKongRulesCheck()
    {
        var asOf = new DateOnly(2027, 5, 6);
        RuleFact Rule(HongKongRules.Result r, string id) => r.Rules.Single(x => x.RuleId == id);
        var good = HongKongRules.Evaluate(HongKongSample(), asOf, 0.06m);
        Check(good.Collected && good.Rules.Length == 8 && good.Rules.All(r => r.Outcome is Outcome.Pass or Outcome.NotApplicable) &&
            Rule(good, "H14").Value == 0.6m && Rule(good, "H11").Value == 200m && Rule(good, "H10").Value == 150m,
            "港股样本全部财报规则通过：派息率 60%、净现金 200、三年自由现金流减股息 150");
        Check(good.Automated.Contains(CheckItem.Payout) && good.Automated.Contains(CheckItem.CashFlow) &&
            good.Automated.Contains(CheckItem.Goodwill) && !good.Automated.Contains(CheckItem.Pledge), "自动判定的项目从人工检查中移除，质押保留");
        Check(Rule(HongKongRules.Evaluate(HongKongSample(dps: 0.4m), asOf, 0.06m), "H14").Outcome == Outcome.Fail, "派息率 40% 不通过");
        Check(Rule(HongKongRules.Evaluate(HongKongSample(dps: 0.4m, structure: "BANK_HK"), asOf, 0.06m), "H14").Outcome == Outcome.Pass &&
            Rule(HongKongRules.Evaluate(HongKongSample(structure: "BANK_HK"), asOf, 0.06m), "H12").Outcome == Outcome.NotApplicable,
            "银行门槛 30%，应收规则不适用");
        var rmb = HongKongRules.Evaluate(HongKongSample(currency: "CNY"), asOf, 0.06m);
        Check(Rule(rmb, "H14").Outcome == Outcome.Missing && Rule(rmb, "H14").Reason!.Contains("币种"), "人民币报表、港币派息不换算，记为缺失");
        Check(Rule(HongKongRules.Evaluate(HongKongSample(receivableGap: 0.30m), asOf, 0.06m), "H12").Outcome == Outcome.Fail &&
            Rule(HongKongRules.Evaluate(HongKongSample(receivableGap: 0.15m), asOf, 0.06m), "H12").Outcome == Outcome.Pass, "应收增速差超过 20 个百分点才不通过");
        Check(Rule(HongKongRules.Evaluate(HongKongSample(goodwill: 200m), asOf, 0.06m), "H13").Outcome == Outcome.Fail, "商誉占权益 40% 不通过");
        var sample = HongKongSample();
        HongKongRules.Result EvaluateYears(Func<HongKongYear, HongKongYear> change) =>
            HongKongRules.Evaluate(sample with { Years = sample.Years.Select(change).ToArray() }, asOf, 0.06m);
        var unknownGoodwill = EvaluateYears(y => y with { Goodwill = null });
        var unknownInventory = EvaluateYears(y => y with { Inventory = null });
        Check(Rule(unknownGoodwill, "H13") is { Outcome: Outcome.Missing, Value: null } &&
            !unknownGoodwill.Automated.Contains(CheckItem.Goodwill) && unknownGoodwill.Automated.Contains(CheckItem.Inventory),
            "商誉缺失不能按零通过，保留商誉人工核对");
        Check(Rule(unknownInventory, "H13").Outcome == Outcome.Missing &&
            !unknownInventory.Automated.Contains(CheckItem.Inventory) && unknownInventory.Automated.Contains(CheckItem.Goodwill),
            "存货缺失不能通过，保留存货人工核对");
        Check(Rule(EvaluateYears(y => y with { Goodwill = 0 }), "H13").Outcome == Outcome.Pass &&
            Rule(EvaluateYears(y => y with { Goodwill = 200m, Inventory = null }), "H13").Outcome == Outcome.Fail &&
            Rule(EvaluateYears(y => y with { Goodwill = null, Inventory = y.Year == 2026 ? 1000 : 10 }), "H13").Outcome == Outcome.Fail,
            "明确零商誉有效，已知任一超限不能被另一项缺失掩盖");
        var noCurrency = EvaluateYears(y => y with { Currency = null });
        Check(new[] { "H10", "H12", "H13", "H14", "H15" }.All(id => Rule(noCurrency, id).Outcome == Outcome.Missing),
            "币种全部缺失不能当作同币种比较");
        var discontinuous = sample with { Years = sample.Years.Where(y => y.Year != 2023).ToArray() };
        Check(Rule(HongKongRules.Evaluate(discontinuous, asOf, 0.06m), "H15").Outcome == Outcome.Missing,
            "五年 EPS 中间缺年不能向前拼接");
        var partialDividend = sample with { Dividends = sample.Dividends.Select(d =>
            d.ExDate == "2025/06/10" ? d with { PerShare = null } : d).ToArray() };
        var partial = HongKongRules.Evaluate(partialDividend, asOf, 0.06m);
        Check(Rule(partial, "H8").Outcome == Outcome.Missing && Rule(partial, "H14").Outcome == Outcome.Missing &&
            !partial.Automated.Contains(CheckItem.Payout), "分红金额缺失不等于未分红，不能用残缺分子推算派息率");
        var cyclic = HongKongRules.Evaluate(HongKongSample(low: 0.4m), asOf, 0.06m);
        Check(Rule(cyclic, "H15").Outcome == Outcome.Flag && cyclic.Cycle && Rule(cyclic, "H15").Value == 0.024m, "最低 EPS 0.4 ÷ 1 × 6% = 2.4%，标记周期复核");
        var gap = HongKongSample() with { Dividends = HongKongSample().Dividends.Where(d => d.ExDate != "2025/06/10").ToArray() };
        Check(Rule(HongKongRules.Evaluate(gap, asOf, 0.06m), "H8").Outcome == Outcome.Fail, "中间一年未除息不通过连续分红");
        var plan = HongKongSample() with { Dividends = [.. HongKongSample().Dividends, new("2026", "Plan", "", 9m, "HKD", "2027/06/10", "", "2027/03/20")] };
        Check(Rule(HongKongRules.Evaluate(plan, asOf, 0.06m), "H14").Value == 0.6m, "预案和未来除息不计入派息");
        var empty = HongKongRules.Evaluate(new([], [], DateTimeOffset.UnixEpoch), asOf, 0.06m);
        Check(empty.Rules.Where(r => r.RuleId != "H11").All(r => r.Outcome is Outcome.Missing) && empty.Automated.Length == 0, "无年报时全部缺失，不自动判定");
        var mixed = HongKongFundamentals.Merge([Futu(2026, "HKD", "NORMAL_HK", ("Total Revenue", 1))], [Futu(2026, "CNY", "NORMAL_HK", ("Goodwill", 1))], [], []);
        Check(mixed.Single().Currency is null && mixed.Single().Revenue is null, "同一财年报表币种不一致时整年缺失");
        Console.WriteLine("PASS 港股财报规则 H8–H15");
    }

    public static async Task SyncAsync(string root)
    {
        var data = Path.Combine(root, "sync");
        var gateway = new FakeGateway(data);
        var key = RandomNumberGenerator.GetBytes(32);
        using var store = new ResearchStore(data, key);
        var clock = new FixedClock(new DateTimeOffset(AsOf.ToDateTime(new TimeOnly(21, 0)), TimeSpan.FromHours(8)));
        var sync = new ResearchSync(store, gateway, data, clock);

        gateway.Tickers = 3500;
        var universe = await sync.SyncUniverseAsync(true, default);
        Check(store.SecurityCodes().Count == 3500 && universe.Contains("9 个，覆盖 3500，金融股 10"), "证券表分页、估值、二级行业与金融股：" + universe);
        var industries = store.ReadInputs(AsOf).Select(s => s.Security).ToArray();
        Check(industries.Count(s => s.IsFinancial) == 10 && industries.All(s => s.Industry is not null && s.Industry != "国有大型银行"),
            "只采用 881 二级行业，三级行业不覆盖");
        Check(gateway.Calls.Count(c => c.Dataset == "tickers") == 12 && gateway.Calls.Where(c => c.Dataset == "tickers").All(c => c.Limit == ResearchSync.TickerPage),
            "证券表按 300 行分页");

        gateway.IndustryCatalog = false;
        Check((await sync.SyncUniverseAsync(true, default)).Contains("不足，保留原分类") &&
              store.ReadInputs(AsOf).Count(s => s.Security.IsFinancial) == 10, "行业成分取不到时保留原分类");
        gateway.IndustryCatalog = true;

        gateway.Tickers = 200;
        await Throws<GatewayStopException>(() => sync.SyncUniverseAsync(false, default), "证券表偏少时不覆盖");
        Check(store.SecurityCodes().Count == 3500, "失败后保留原证券表");
        gateway.Tickers = 3500;

        await sync.SyncDumpsAsync(true, default);
        Check(store.LatestBarDate() == AsOf && store.TradingDays().Count >= 20, "全量日线导入");
        Check(!Directory.EnumerateFiles(Path.Combine(data, "datasets")).Any(), "导入后删除暂存文件");
        Check(gateway.Calls.Last(c => c.Dump is not null).Dump == "adjustment-factors", "公司行动随日线一起同步");

        var (summary, remaining) = await sync.SyncFinancialsAsync(default);
        Check(remaining == 0 && gateway.Calls.Any(c => c.Dataset == "income"), "候选股年报与 ROE 取完：" + summary);
        var statementCalls = gateway.Calls.Count(c => c.Dataset is "income" or "balance" or "cashflow");
        var indicatorCalls = gateway.Calls.Count(c => c.Dataset == "indicators");
        await sync.SyncFinancialsAsync(default);
        Check(gateway.Calls.Count(c => c.Dataset is "income" or "balance" or "cashflow") == statementCalls &&
              gateway.Calls.Count(c => c.Dataset == "indicators") == indicatorCalls, "续跑不重复请求");

        gateway.TooLargeOver = 5;
        store.Execute("DELETE FROM fetch_attempt");
        await sync.SyncFinancialsAsync(default);
        Check(gateway.Calls.Any(c => c.Dataset == "income" && c.Codes.Count <= 5), "回复超限时批次减半");
        gateway.TooLargeOver = int.MaxValue;

        var (runId, screened) = Screening.Run(store, AsOf, clock.GetUtcNow());
        var run = store.ReadRun(runId)!;
        Check(run.PreviewReason is null && run.PortfolioBuilt && run.Total == 3500, "全部数据齐备时建立影子组合：" + screened);
        Check(store.CurrentHoldings().Count == 30, "影子组合 30 只");
        var reran = Screening.Run(store, AsOf, clock.GetUtcNow().AddMinutes(1));
        Check(store.ReadRun(reran.RunId) is { PortfolioBuilt: false, Changes.Length: 0, PreviewReason: not null }
            && store.ReadPortfolio()?.RunId == runId, "复筛保留建仓批次，不能再调仓");
        Check(!Screening.CanRebalance(AsOf, new(2028,4,30)) && Screening.CanRebalance(AsOf, new(2028,5,2))
            && !Screening.CanRebalance(AsOf, AsOf.AddYears(-1)), "跨五月才允许再次调仓");

        gateway.Valuations = false;
        await sync.SyncUniverseAsync(false, default);
        store.Execute("DELETE FROM valuation");
        var preview = Screening.Run(store, AsOf, clock.GetUtcNow().AddMinutes(2));
        Check(store.ReadRun(preview.RunId)!.PreviewReason?.StartsWith("估值覆盖") == true && !store.ReadRun(preview.RunId)!.PortfolioBuilt,
            "估值覆盖不足时只出预览");
        Check(store.CurrentHoldings().Count == 30, "预览不改变影子组合");

        var now = clock.GetUtcNow();
        var held = store.CurrentHoldings();
        for (var i = 0; i < 2; i++)
            store.UpsertSecurities([(held[0], "*ST示例", null)], now.AddHours(i));
        Check(store.CurrentHoldings().Count == 29 && store.ReadPortfolio()!.Holdings.Single(h => h.Exit != null)
            .Exit is { Reason: ExitReason.RiskWarning } risk && risk.RecordedAt == now, "风险警示只剔除一次，不补仓");
        var removal = new RemovalRequest(ExitReason.DividendCut, CheckItem.Dividend, now);
        store.SaveCheck(runId, held[1], new(CheckItem.Dividend, Decision.Uncertain, "待核"), now);
        Check(store.RemoveHolding(runId, held[1], removal, now) is null, "存疑不剔除");
        store.SaveCheck(runId, held[1], new(CheckItem.Dividend, Decision.Fail, "公告依据"), now.AddSeconds(1));
        Check(store.RemoveHolding(runId, held[1], removal, now) is null, "拒绝旧依据");
        removal = removal with { CheckedAt = now.AddSeconds(1) };
        Check(store.RemoveHolding(runId, held[1], removal, now.AddMinutes(1))?.Evidence == "公告依据" &&
            store.RemoveHolding(runId, held[1], removal, now.AddMinutes(2)) is null, "凭已保存依据确认且不可重复剔除");
        store.SaveCheck(runId, held[1], new(CheckItem.Dividend, Decision.Pass, "恢复"), now.AddMinutes(3));
        Check(store.CurrentHoldings().Count == 28 && store.ReadPortfolio()!.Holdings.Single(h => h.Stock.Code == held[1])
            .Exit?.Evidence == "公告依据", "后续编辑不覆盖剔除快照");
        gateway.Stop = "RateLimited";
        await Throws<GatewayStopException>(() => sync.SyncUniverseAsync(false, default), "限流时中止");
        CryptographicOperations.ZeroMemory(key);
        Console.WriteLine("PASS 同步、续跑、筛选与预览");
    }

    private static async Task FilingRecoveryAsync(FakeGateway context,TimeProvider clock,string run,string[] codes)
    {
        var key=context.OpenDataKey();
        var previous=clock.GetUtcNow();
        using (var db=new ResearchStore(context.DataDirectory,key))
        {
            db.FilingState(run,codes[0],"核实中",true,new(run,codes[0],"已完成",previous,[]));
            foreach(var code in codes[1..5]) db.QueueFilings(run,code);
            db.FilingState(run,codes[1],"上次任务中断，等待续跑",true);
            db.FilingState(run,codes[2],"已暂停，重新运行可继续",true);
            db.FilingState(run,codes[3],"来源限流，等待重试",true);
        }
        using (var db=new ResearchStore(context.DataDirectory,key))
        {
            Check(db.FilingResults(run,codes[0]) is { State:"上次核实异常中断，需手动重新提交" } prior &&
                prior.CheckedAt==previous,"中断保留上次依据");
            foreach(var code in codes[2..5])
            {
                Check(db.NextFiling()==(run,code),"暂停、限流和未领取项顺序不变");
                db.FilingState(run,code,"已完成",false);
            }
            Check(db.NextFiling() is null,"新旧中断状态都不自动重放");
        }
        using (var db=new ResearchStore(context.DataDirectory,key))
        {
            Task Save(Action<ResearchStore> action) { action(db); return Task.CompletedTask; }
            var progress = new List<BackgroundProgress>();
            Task<BackgroundJobResult> Run(bool disconnect=false) => FilingSync.RunAsync(new ResearchGateway(context),clock,Save,default,
                item => {
                    progress.Add(item);
                    if (disconnect && item.Work?.Phase==WorkPhase.Download) throw new IOException("模拟进度管道断开");
                    return Task.CompletedTask;
                });
            context.Calls.Clear();
            Check((await Run()).Status=="Succeeded" && context.Calls.Count==0,"再次重开不请求中断原件");
            Check(db.QueueFilings(run,codes[0])?.Count==1,"允许显式重新提交");
            context.Stop="RateLimited";
            Check((await Run()).Status=="RetryDeferred" && db.NextFiling()==(run,codes[0]),"限流后可自动继续");
            context.Stop=null;
            progress.Clear();
            context.Document="%PDF-invalid"u8.ToArray();
            using var events=new FilingEvents();
            Check((await Run()).Status=="Failed" && db.NextFiling() is null &&
                db.FilingResults(run,codes[0])?.CheckedAt==previous,"坏原件不覆盖旧依据或循环重试");
            Check(progress.Select(x=>x.Work!.Phase).SequenceEqual([WorkPhase.Claim,WorkPhase.Index,
                WorkPhase.Download,WorkPhase.Parse,WorkPhase.Save,WorkPhase.Saved]) &&
                progress.Last().Work is { Processed:1, Total:1, Failed:1 } &&
                !JsonSerializer.Serialize(progress).Contains(codes[0]),"核验阶段与落库计数不携带证券身份");
            Check(events.Phases.SequenceEqual(["Claim","Index","Download","Parse","Save","Saved"]),
                "诊断仅报告实际阶段："+string.Join(",",events.Phases));
            events.Phases.Clear();
            Check(db.QueueFilings(run,codes[0])?.Count==1 && (await Run(true)).Status=="Failed" &&
                events.Phases.SequenceEqual(["Claim","Index","ProgressUnavailable","Download","Parse","Save","Saved"]) &&
                db.FilingResults(run,codes[0])?.CheckedAt==previous,"进度断线仍下载、解析并按原件结果保存");
        }
        CryptographicOperations.ZeroMemory(key);
        Console.WriteLine("PASS 年报异常中断隔离、手动重提、限流续跑和解析诊断");
    }

    private sealed class FilingEvents : System.Diagnostics.Tracing.EventListener
    {
        public List<string> Phases { get; } = [];
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if(source.Name=="CRS-EquityResearch-Filings")
                EnableEvents(source,System.Diagnostics.Tracing.EventLevel.Informational);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs data)
        {
            Phases.Add(data.Payload is [string phase] ? phase : "异常事件");
        }
    }

    public static async Task SessionAsync(string root)
    {
        var data = Path.Combine(root, "session");
        var context = new FakeGateway(data) { Tickers = 3500 };
        var clock = new FixedClock(new DateTimeOffset(AsOf.ToDateTime(new TimeOnly(21, 0)), TimeSpan.FromHours(8)));
        await using var session = EquityResearchBackgroundEntry.CreateSession(context, clock);
        await session.StartAsync(default);
        Check(session.DescribeJobs().Count == 8 && session.DescribeJobs().Where(j => !j.ManualOnly).All(j => j.RequiresPlanCreation && !j.EnabledByDefault),
            "任务默认关闭，等待管理员创建计划");
        var query = (IBackgroundQuerySession)session;
        var write = (IBackgroundPrivateDataSession)session;

        Check(Reply<RunSummary?>(await query.QueryAsync(Request(new(Operation.GetRun)), default)) is { Data: null, Error: null }, "无运行时 GetRun 为空");
        foreach (var job in new[] { "sync-universe", "sync-dumps-full", "sync-financials", "run-screening" })
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var result = await session.ExecuteAsync(job, default);
            Console.WriteLine($"  {job} {result.Status} {started.Elapsed.TotalSeconds:0.0}s {result.Checkpoint}");
            Check(result.Status == "Succeeded", "任务成功 " + job);
        }

        var run = Reply<RunSummary>(await query.QueryAsync(Request(new(Operation.GetRun)), default)).Data!;
        Check(run.PortfolioBuilt && run.Counts.Length == 13, "GetRun 返回摘要");
        var page = Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, run.RunId, Filter: new(RowScope.Eligible), Limit: 50)), default)).Data!;
        Check(page.Rows.Length == 50 && page.Rows[0].Rank == 1 && page.Total > 50, "GetRows 按名次分页");
        var excluded = Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, run.RunId, Filter: new(RowScope.Excluded, FailedRule: "R5"))), default)).Data!;
        Check(excluded.Total > 0 && excluded.Rows.All(r => !r.Eligible), "按淘汰规则过滤：" + string.Join(" | ", excluded.Rows.Take(3).Select(r => r.Code + " " + r.Reason)));
        var r5 = Reply<Evidence>(await query.QueryAsync(Request(new(Operation.GetSecurity, run.RunId, excluded.Rows[0].Code)), default)).Data!;
        Check(r5.Rules.Single(r => r.RuleId == "R5").Outcome == Outcome.Fail, "过滤结果确实 R5 不通过");
        var code = page.Rows[0].Code;
        var queue=Request(new(Operation.QueueFilings,run.RunId,code));
        Check(Reply<FilingQueue>(await query.QueryAsync(queue,default)).Error=="InvalidRequest","公开查询不可提交下载");
        for(int i=0;i<2;i++) Check(Reply<FilingQueue>(await write.AccessPrivateDataAsync(queue,default)).Data?.Count==1,"队列去重");
        Check(Reply<FilingReview>(await query.QueryAsync(Request(new(Operation.GetFilings,run.RunId,code)),default)).Data?.State=="等待核实","读取队列");
        var evidence = Reply<Evidence>(await query.QueryAsync(Request(new(Operation.GetSecurity, run.RunId, code)), default)).Data!;
        Check(evidence.RunId == run.RunId && evidence.Rules.Length == 15 && evidence.Reports.Length == 5, "证据卡");
        var unrequested = Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, run.RunId, Filter: new(RowScope.Excluded, FailedRule: "R7"))), default)).Data!.Rows[0];
        var card = Reply<Evidence>(await query.QueryAsync(Request(new(Operation.GetSecurity, run.RunId, unrequested.Code)), default)).Data!;
        Check(card.Rules.Single(r => r.RuleId == "R9").Outcome == Outcome.NotCollected, "预筛淘汰股的年报规则标为未请求");

        var check = new ScreeningRequest(Operation.SaveManualCheck, run.RunId, code, Check: new(CheckItem.Goodwill, Decision.Pass, "商誉为零"));
        Check(Reply<object>(await query.QueryAsync(Request(check), default)).Error == "InvalidRequest", "普通查询不能写入");
        var saved = Reply<SavedCheck>(await write.AccessPrivateDataAsync(Request(check), default)).Data!;
        Check(saved.Check.Note == "商誉为零", "私有通道保存人工检查");
        evidence = Reply<Evidence>(await query.QueryAsync(Request(new(Operation.GetSecurity, run.RunId, code)), default)).Data!;
        Check(evidence.Checks.Single().Item == CheckItem.Goodwill, "证据卡带回人工检查");

        Check(Reply<object>(await query.QueryAsync(Request(new(Operation.GetRows, "missing", Filter: new(RowScope.All))), default)).Error == "RunNotFound", "未知运行");
        Check(Reply<object>(await query.QueryAsync("""{"version":2,"operation":"GetRun"}""", default)).Error == "UnsupportedVersion", "未知版本");
        Check(Reply<object>(await query.QueryAsync("""{"version":1,"operation":"GetRows","runId":"x","filter":{"scope":"All","failedRule":"R1;"}}""", default)).Error is "RunNotFound" or "InvalidRequest", "拒绝非法规则名");

        var portfolio = Reply<ShadowPortfolio>(await query.QueryAsync(Request(new(Operation.GetPortfolio)), default)).Data!;
        var held = portfolio.Holdings[0].Stock.Code;
        var fail = new ScreeningRequest(Operation.SaveManualCheck, run.RunId, held, Check: new(CheckItem.OneOff, Decision.Fail, "重大问题证据"));
        var receipt = Reply<SavedCheck>(await write.AccessPrivateDataAsync(Request(fail), default)).Data!;
        var removal = new ScreeningRequest(Operation.RemoveHolding, run.RunId, held,
            Removal: new(ExitReason.MajorFinding, CheckItem.OneOff, receipt.Check.CheckedAt));
        Check(Reply<object>(await query.QueryAsync(Request(removal), default)).Error == "InvalidRequest", "普通查询不能剔除");
        Check(Reply<object>(await write.AccessPrivateDataAsync(Request(removal with {
            Removal = removal.Removal! with { Reason = ExitReason.DividendCancelled } }), default)).Error == "ExitConflict", "非分红依据不能确认取消分红");
        Check(Reply<HoldingExit>(await write.AccessPrivateDataAsync(Request(removal), default)).Data?.Evidence == "重大问题证据", "私有通道剔除");
        Check(Reply<object>(await write.AccessPrivateDataAsync(Request(removal), default)).Error == "ExitConflict", "重复剔除被拒绝");
        async Task<HongKongStatus> Hk() =>
            Reply<HongKongStatus>(await query.QueryAsync(Request(new(Operation.GetHongKong)), default)).Data!;
        context.HongKongError = "AuthorizationFailed";
        Check((await session.ExecuteAsync("screen-hk", default)).Status == "AccessBlocked" &&
            (await Hk()).Run is { RuleVersion: "hk-directory", Total: 1501, Eligible: 0 }, "富途不可用只保留目录");
        context.HongKongError = null;
        Check((await session.ExecuteAsync("screen-hk", default)).Status == "Succeeded", "港股批量任务");
        var hk = (await Hk()).Run!;
        Check(hk.Total == 1501 && hk.Eligible == 1497 && hk.Missing == 2 && hk.PortfolioBuilt &&
            context.Calls.Where(c => c.Dataset == "hk-snapshots").All(c => c.Codes.Count <= 80), "港股不混入缺报、停牌、异日报价或低股息");
        var first = Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, hk.RunId)), default)).Data!.Rows[0];
        Check(first.Code == "HK.00005" && first.DividendYield == .05m && first.MarketCap == 6e9m, "港股代码、金额和收益率");
        var hkPortfolio = Reply<ShadowPortfolio>(await query.QueryAsync(Request(new(Operation.GetHongKongPortfolio)), default)).Data!;
        Check(hkPortfolio.RunId == hk.RunId && hkPortfolio.Holdings.Length == 30 &&
            hkPortfolio.Holdings.All(h => h.Stock.Code.StartsWith("HK.", StringComparison.Ordinal)) &&
            Reply<object>(await query.QueryAsync(Request(new(Operation.GetPortfolio, hk.RunId)), default)).Error == "RunNotFound" &&
            Reply<object>(await query.QueryAsync(Request(new(Operation.GetHongKongPortfolio, portfolio.RunId)), default)).Error == "RunNotFound",
            "两地组合查询隔离，拒绝跨市场批次");
        var manual = new ScreeningRequest(Operation.SaveManualCheck, hk.RunId, first.Code, Check: new(CheckItem.Liquidity, Decision.Uncertain, "待核对"));
        Check(Reply<SavedCheck>(await write.AccessPrivateDataAsync(Request(manual), default)).Data?.Check.Item == CheckItem.Liquidity,
            "港股独立人工检查");
        Check(Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, hk.RunId)), default)).Data!.Rows[0]
            is { Reviewed: 1, Concerns: 1 }, "检查进度随清单返回");
        Check(Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, hk.RunId,
            Filter: new(RowScope.All, Search: "样本1501"))), default)).Data is { Total: 1 }, "按港股名称跨页查询");
        Check(hk.RuleVersion == "hk-value-v3" && first.Automated is null &&
            Reply<Evidence>(await query.QueryAsync(Request(new(Operation.GetSecurity, hk.RunId, first.Code)), default)).Data!
                .Rules.Where(r => r.RuleId.Length == 3 || r.RuleId[1] > '7').All(r => r.Outcome == Outcome.NotCollected),
            "未同步财报时 H8–H15 标为未采集，不影响行情初筛");

        // 财报同步：只对行情通过的 1497 只取数，每只 5 个请求；HK.00006 派息率不足被淘汰。
        var before = context.Calls.Count;
        var sync = await session.ExecuteAsync("sync-hk-fundamentals", default);
        var fundamental = context.Calls.Skip(before).Where(c => c.Dataset == "hk-fundamentals").ToArray();
        Check(sync.Status == "Succeeded" && fundamental.Length == 1497 * 5 && fundamental.All(c => c.Codes.Count == 1) &&
            !fundamental.Any(c => c.Codes[0] is "HK.00001" or "HK.00002" or "HK.00003" or "HK.00004"), "财报只取行情通过的证券：" + sync.Checkpoint);
        var screened = (await Hk()).Run!;
        Check(screened.RunId != hk.RunId && screened.AsOf == hk.AsOf && screened.Eligible == 1496 &&
            screened.Counts.Single(c => c.RuleId == "H14").Failed == 1, "按同一报价复筛，派息率不足被淘汰");
        var hkExcluded = Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, screened.RunId,
            Filter: new(RowScope.Excluded, FailedRule: "H14"))), default)).Data!;
        Check(hkExcluded.Total == 1 && hkExcluded.Rows[0].Code == "HK.00006" && hkExcluded.Rows[0].Reason!.Contains("H14"), "按 H 规则过滤淘汰股");
        var missing = Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, screened.RunId,
            Filter: new(RowScope.Eligible, Search: "HK.00007"))), default)).Data!.Rows.Single();
        var missingCard = Reply<Evidence>(await query.QueryAsync(Request(new(Operation.GetSecurity, screened.RunId, missing.Code)), default)).Data!;
        Check(missing.Reason!.Contains("财报缺 1 项") && missing.Automated is { } done &&
            !done.Contains(CheckItem.Goodwill) && done.Contains(CheckItem.Inventory) &&
            missingCard.Rules.Single(r => r.RuleId == "H13") is { Outcome: Outcome.Missing, Value: null },
            "财报缺商誉时保留入选和人工复核，清单及证据卡均不得宣称通过");
        var passed = Reply<RowPage>(await query.QueryAsync(Request(new(Operation.GetRows, screened.RunId)), default)).Data!.Rows[0];
        Check(passed.Automated is { Length: > 0 } auto && auto.Contains(CheckItem.Payout) && passed.Payout == 0.6m, "入选股带回自动判定项和派息率");
        before = context.Calls.Count;
        Check((await session.ExecuteAsync("sync-hk-fundamentals", default)).Status == "Succeeded" &&
            !context.Calls.Skip(before).Any(c => c.Dataset == "hk-fundamentals"), "30 天内不重复请求财报");
        Check((await session.ExecuteAsync("screen-hk", default)).Status == "Succeeded" && (await Hk()).Run!.Eligible == 1496,
            "行情重新同步时沿用已缓存的财报");
        hk = (await Hk()).Run!;

        context.HongKongError = "RateLimited";
        Check((await session.ExecuteAsync("screen-hk", default)).Status == "RetryDeferred" &&
            (await Hk()).Run!.RunId == hk.RunId, "限流不覆盖成功结果");
        Check(Reply<RunSummary>(await query.QueryAsync(Request(new(Operation.GetRun)), default)).Data!.RunId == run.RunId &&
            Reply<ShadowPortfolio>(await query.QueryAsync(Request(new(Operation.GetPortfolio)), default)).Data!.RunId == portfolio.RunId,
            "港股任务不改变 A 股清单、持仓和证据卡");
        context.Stop = "RateLimited";
        Check((await session.ExecuteAsync("sync-universe", default)).Status == "RetryDeferred", "限流映射为延后重试");
        context.Stop = "AuthorizationFailed";
        Check((await session.ExecuteAsync("sync-universe", default)).Status == "AccessBlocked", "授权失败映射为拒绝");
        await session.StopAsync(default);
        await FilingRecoveryAsync(context,clock,run.RunId,page.Rows.Select(x=>x.Code).ToArray());
        Console.WriteLine("PASS 插件会话、任务与查询协议");
    }

    // ---- 合成数据 ----

    internal static async Task WriteBarsAsync(string path, (string Code, DateOnly Date, double Close, double Turnover)[] rows, string adjust = "none")
    {
        var schema = new ParquetSchema(new DataField<string>("thscode"), new DataField<string>("currency"), new DataField<string>("adjusted"),
            new DataField<long>("date_ms"), new DataField<double?>("close_price"), new DataField<double?>("turnover"));
        await using var output = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, output);
        using var group = writer.CreateRowGroup();
        var f = schema.DataFields;
        await group.WriteAsync(f[0], rows.Select(r => r.Code).ToArray());
        await group.WriteAsync(f[1], rows.Select(_ => "CNY").ToArray());
        await group.WriteAsync(f[2], rows.Select(_ => adjust).ToArray());
        await group.WriteAsync(f[3], new ReadOnlyMemory<long>(rows.Select(r => Ms(r.Date)).ToArray()));
        await group.WriteAsync(f[4], new ReadOnlyMemory<double?>(rows.Select(r => double.IsNaN(r.Close) ? null : (double?)r.Close).ToArray()));
        await group.WriteAsync(f[5], new ReadOnlyMemory<double?>(rows.Select(r => (double?)r.Turnover).ToArray()));
    }

    internal static async Task WriteActionsAsync(string path, (string Code, DateOnly Date, double Cash, double Bonus)[] rows)
    {
        var schema = new ParquetSchema(new DataField<string>("thscode"), new DataField<long>("ex_date_ms"),
            new DataField<double?>("dividend_per_share"), new DataField<double?>("per_share_bonus"));
        await using var output = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, output);
        using var group = writer.CreateRowGroup();
        var f = schema.DataFields;
        await group.WriteAsync(f[0], rows.Select(r => r.Code).ToArray());
        await group.WriteAsync(f[1], new ReadOnlyMemory<long>(rows.Select(r => Ms(r.Date)).ToArray()));
        await group.WriteAsync(f[2], new ReadOnlyMemory<double?>(rows.Select(r => (double?)r.Cash).ToArray()));
        await group.WriteAsync(f[3], new ReadOnlyMemory<double?>(rows.Select(r => (double?)r.Bonus).ToArray()));
    }

    internal static byte[] Json(object data) => JsonSerializer.SerializeToUtf8Bytes(new { code = 0, data });

    private static string Request(ScreeningRequest request) => JsonSerializer.Serialize(request, ScreeningProtocol.Json);
    private static Reply<T> Reply<T>(string json) => JsonSerializer.Deserialize<Reply<T>>(json, ScreeningProtocol.Json)!;

    internal static void Check(bool ok, string name) { if (!ok) throw new Exception("价值红利后台断言失败：" + name); }

    private static async Task Throws<T>(Func<Task> action, string name) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("未抛出预期异常：" + name);
    }
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
}

/// <summary>
/// 模拟 Worker 网关和宿主上下文。合成市场：代码 600001.SH 起，每 10 只中第 1 只是金融股；
/// 每 5 只中有 1 只满足全部规则（PE 8、PB 1、股息率 6%、扣非 ROE 15%）。
/// </summary>
internal sealed class FakeGateway(string directory) : IBackgroundHostContext, IBackgroundFinancialDatasetContext
{
    public int Tickers = 3500;
    public bool Valuations = true;
    public int TooLargeOver = int.MaxValue;
    public string? Stop;
    public string? HongKongError;
    public byte[]? Document;
    public bool Corrupt;
    public readonly List<(string? Dataset, IReadOnlyList<string> Codes, int? Limit, string? Dump)> Calls = [];
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public string PluginId => "crs.equity-research";
    public string DataDirectory => directory;
    public byte[] OpenDataKey() => key.ToArray();

    private static string Code(int i) => (600001 + i).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".SH";
    private static bool Good(string code) => int.Parse(code[..6], System.Globalization.CultureInfo.InvariantCulture) % 5 == 1;

    public Task<FinancialDataReply> FetchDatasetAsync(FinancialDatasetRequest request, CancellationToken token)
    {
        Calls.Add((request.Dataset, request.Codes, request.Limit, null));
        if (Stop is { } stop) return Task.FromResult(new FinancialDataReply(stop));
        if (request.Codes.Count > TooLargeOver) return Task.FromResult(new FinancialDataReply("PayloadTooLarge"));
        if (request.Dataset=="filings" && Document is not null)
            return Task.FromResult(new FinancialDataReply("Ok",JsonSerializer.SerializeToUtf8Bytes(
                new[]{new FilingSource("Annual","测试年报",Checks.AsOf,"test","ticket")})));
        if (request.Dataset=="filing-pages" && Document is { } pdf && request.Offset is int offset)
        {
            var block=new byte[36+Math.Min(64000,pdf.Length-offset)];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(block,pdf.Length);
            SHA256.HashData(pdf).CopyTo(block,4);
            Buffer.BlockCopy(pdf,offset,block,36,block.Length-36);
            if(Corrupt && offset==64000) block[36]^=1;
            return Task.FromResult(new FinancialDataReply("Ok",block));
        }
        if (request.Dataset == "hk-tickers")
        {
            using var stream = new MemoryStream();
            using (var zip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest, true))
                JsonSerializer.Serialize(zip, Enumerable.Range(1,1501).ToDictionary(n => $"HK.{n:D5}", n => "样本" + n));
            return Task.FromResult(new FinancialDataReply("Ok", stream.ToArray()));
        }
        if (request.Dataset == "hk-fundamentals")
        {
            // HK.00006 每股派息 0.4，派息率 40%，其余 0.6。
            var (reports, dividends) = Checks.HongKongRaw(dps: request.Codes[0] == "HK.00006" ? 0.4m : 0.6m);
            if (request.Codes[0] == "HK.00007" && request.Tag == "balance")
                reports["balance"] = reports["balance"].Select(r => r with
                {
                    Items = r.Items.Where(item => item.Name != "Goodwill").ToArray()
                }).ToArray();
            object body = request.Tag == "dividends" ? dividends : reports[request.Tag!];
            return Task.FromResult(new FinancialDataReply("Ok", JsonSerializer.SerializeToUtf8Bytes(body)));
        }
        if (request.Dataset == "hk-snapshots")
        {
            if (HongKongError != null) return Task.FromResult(new FinancialDataReply(HongKongError));
            var time = new DateTimeOffset(2027, 5, 6, 8, 0, 0, TimeSpan.Zero);
            var rows = request.Codes.Where(c => c != "HK.00001").Reverse().Select(c =>
                new HongKongQuote(c, c == "HK.00002" ? "SUSPENDED" : "NORMAL", 10, c == "HK.00003" ? time.AddDays(-1) : time,
                    time.AddYears(-4), 8, 1, c == "HK.00004" ? .02m : .05m, 6e9m, 1e8m));
            return Task.FromResult(new FinancialDataReply("Ok", JsonSerializer.SerializeToUtf8Bytes(rows)));
        }
        object data = request.Dataset switch
        {
            "tickers" => new { item = Enumerable.Range(request.Offset ?? 0, Math.Max(0, Math.Min(request.Limit ?? 0, Tickers - (request.Offset ?? 0))))
                .Select(i => new { thscode = Code(i), name = "合成" + i, asset_type = "a-share", list_date = "2010-01-01" }).ToArray() },
            "valuations" => new { item = Valuations ? request.Codes.Select(c => new { thscode = c, pe_ttm = Good(c) ? 8.0 : 30.0, pb_mrq = 1.0 }).ToArray() : [] },
            // 合成行业：881155 银行（10 只），881100–881107 各 400 余只按代码轮流分配；884xxx 三级行业不应被采用。
            "index-catalog" => new { item = new[] { new { thscode = "881155.TI", name = "银行" }, new { thscode = "884155.TI", name = "国有大型银行" } }
                .Concat(Enumerable.Range(0, 8).Select(i => new { thscode = $"8811{i:00}.TI", name = "行业" + i })).ToArray() },
            "index-members" => new { item = Members(request.Codes[0]) },
            "income" or "balance" or "cashflow" => new { item = request.Codes.Select(c => new { thscode = c, item = Enumerable.Range(2022, 5).Select(y => Report(request.Dataset, y)).ToArray() }).ToArray() },
            "indicators" => new { abilities = new[] { new { ability = "profitability", indicators = new[] { new { index_id = "index_deduct_weighted_avg_roe", value = "15" } } } } },
            _ => throw new InvalidOperationException(request.Dataset)
        };
        return Task.FromResult(new FinancialDataReply("Ok", Checks.Json(data)));
    }

    public bool IndustryCatalog = true;

    private object[] Members(string index)
    {
        if (!IndustryCatalog) return [];
        var codes = index switch
        {
            "881155.TI" => Enumerable.Range(0, 10).Select(i => i * 10),
            "884155.TI" => Enumerable.Range(0, Tickers),
            _ when index.StartsWith("8811", StringComparison.Ordinal) =>
                Enumerable.Range(0, Tickers).Where(i => i % 10 != 0 || i >= 100).Where(i => i % 8 == int.Parse(index[4..6], System.Globalization.CultureInfo.InvariantCulture)),
            _ => []
        };
        return codes.Select(i => (object)new { thscode = Code(i) }).ToArray();
    }

    private static Dictionary<string, object> Report(string dataset, int year)
    {
        var row = new Dictionary<string, object> { ["period"] = "annual", ["fiscal_period"] = "FY", ["fiscal_year"] = year, ["currency"] = "CNY" };
        if (dataset == "income") { row["parent_holder_net_profit"] = 1e9; row["basic_eps"] = 1.0; row["operating_income"] = year == 2026 ? 1.05e10 : 1e10; }
        if (dataset == "balance") { row["accounts_receivable"] = year == 2026 ? 1.05e9 : 1e9; row["cash"] = 3e9; row["total_debt"] = 1e9; }
        if (dataset == "cashflow") { row["act_cash_flow_net"] = 1.5e9; row["pay_fixed_assets_etc_cash"] = 3e8; row["pay_dividends_profits_interest_cash"] = 6e8; }
        return row;
    }

    public async Task<FinancialDumpReply> StageDumpAsync(FinancialDumpRequest request, CancellationToken token)
    {
        Calls.Add((null, [], null, request.Dump));
        if (Stop is { } stop) return new(stop);
        var folder = Path.Combine(directory, "datasets");
        Directory.CreateDirectory(folder);
        var name = Guid.NewGuid().ToString("N") + ".parquet";
        var path = Path.Combine(folder, name);
        if (request.Dump == "adjustment-factors")
            await Checks.WriteActionsAsync(path, Enumerable.Range(0, Tickers).Where(i => Good(Code(i)))
                .SelectMany(i => new[] { 2024, 2025, 2026 }.Select(y => (Code(i), new DateOnly(y, 7, 1), 0.6, 0.0))).ToArray());
        else
        {
            var days = Enumerable.Range(0, 40).Select(d => Checks.AsOf.AddDays(-d)).Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToArray();
            await Checks.WriteBarsAsync(path, Enumerable.Range(0, Tickers).SelectMany(i => days.Select(d => (Code(i), d, 10.0, 1e8))).ToArray());
        }
        var bytes = await File.ReadAllBytesAsync(path, token);
        return new("Ok", name, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, DateTimeOffset.UtcNow);
    }
}
