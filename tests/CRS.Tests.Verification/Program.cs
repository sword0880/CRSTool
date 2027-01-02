using System.Text.Json;
using System.Xml.Linq;
using CRS.Domain;
using CRS.Infrastructure;
using CRS.Worker.Ipc;

if (args is ["--verify-year-end-rates"])
{
    WorkerExchangeRateLoader.CheckYearEndEvidence();
    return;
}

if (args is ["--joint-vault-fixture", var fixtureId, var phase])
{
    JointVaultFixture.RunAsync(Guid.ParseExact(fixtureId, "N"), phase).GetAwaiter().GetResult();
    return;
}

// 使用独立控制台验证金额与状态，不需要启动桌面窗口。
var workspace = Path.Combine(Path.GetTempPath(), "CRS-Verification-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workspace);
var rates = new SyntheticExchangeRateProvider();
// 性能入口与普通回归分开，避免把合成大样本耗时混入测试正确性结论。
if (args.Length == 2 && args[0] == "--benchmark") { ReleaseBenchmark.Run(args[1],workspace,rates); return; }
// 真实样本只能来自用户提供的脱敏原件和独立人工基准，不能从合成 fixture 自动升级。
if (args is ["--private-real-pipe"]) { RealAmountDetails.ReadPrivateSamples(); return; }
if (args.Length == 3 && args[0] == "--accept-real") { RealSampleAcceptance.Run(args[1],args[2]); return; }
// 真实私有样本的技术验收不代替独立人工金额签认，且不输出原件身份信息。
if (args.Length == 3 && args[0] == "--verify-local-real") { LocalRealSampleChecks.Run(args[1],args[2],workspace); return; }
// IBKR 使用正文期间及真实历史组合验证，不凭文件名认定年度覆盖完整。
if (args.Length == 3 && args[0] == "--verify-ibkr-real") { IbkrRealSampleChecks.Run(args[1],args[2],workspace); return; }
if (args is ["--verify-local-real" or "--verify-ibkr-real" or "--accept-real" or "--private-real-pipe", ..])
{
    Console.Error.WriteLine("真实样本验收参数不匹配，未执行验收。");
    Environment.ExitCode = 2;
    return;
}
if (args.Length >= 2 && args[0] == "--analyze")
{
    if (args.Length > 2)
        throw new ArgumentException("不再接受旧 JSON 汇率目录；实际汇率请通过 CRSTool 正式客户端从 Worker SQLCipher 数据库读取。");
    var analyzed = CalculationServices.Create(WorkerExchangeRateLoader.Load(2025)).Calculate([args[1]], 2025, true, true);
    Console.WriteLine(JsonSerializer.Serialize(new { matches = analyzed.Matches.Count, pnl = analyzed.PnlChecks.Count,
        pnlConsistent = analyzed.PnlChecks.Count(p => p.Status == "一致"), cashConsistent = analyzed.CashChecks.Count(c => c.Status == "一致"),
        gain = analyzed.Matches.Sum(m => m.Gain), cost = analyzed.Matches.Sum(m => m.Cost), revenue = analyzed.Matches.Sum(m => m.Revenue),
        buyFee = analyzed.Matches.Sum(m => m.BuyFee), sellFee = analyzed.Matches.Sum(m => m.SellFee), summary = analyzed.Summary,
        lots = analyzed.EndingLots.Select(l => new { l.Key.Instrument, l.Key.Currency, l.Quantity, l.Cost, l.Fee }) }));
    return;
}
int passed = 0;
// 执行独立场景并汇总失败，单个断言失败不妨碍其他场景检查。
void Check(string name, Action test) { try { test(); passed++; Console.WriteLine("通过：" + name); } catch (Exception e) { Console.Error.WriteLine("失败：" + name + "；" + e.Message); if (args.Contains("--debug")) Console.Error.WriteLine(e.StackTrace); Environment.ExitCode = 1; } }
// 要求金额或状态满足预期，不满足时标记当前验证失败。
void Assert(bool condition) { if (!condition) throw new Exception("断言不满足"); }
// 检查无效资料明确产生业务异常，而非被静默接受。
void Reject(Action action) { try { action(); } catch (CrsException) { return; } throw new Exception("预期拒绝但被接受"); }
Check("REAL-RATES-001 缺少年度汇率时只查询既存记录，不刷新或导入", () =>
{
    var queries = new List<string>();
    try
    {
        WorkerExchangeRateLoader.Load(2025, (request, token) =>
        {
            queries.Add(request.Command);
            return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "NotAvailable"));
        });
        throw new Exception("缺汇率仍返回可用资料");
    }
    catch (CrsException)
    {
        Assert(queries.SequenceEqual(new[] { WorkerProtocol.GetLegacyAnnualExchangeRateSnapshot,
            WorkerProtocol.GetAnnualExchangeRates, WorkerProtocol.GetLegacyAnnualExchangeRates }));
    }
});
Check("REAL-REVIEW-001 原件、底稿、汇率、账户及现金损益签认", () =>
{
    var cash = new CashReconciliation("A","USD",new(2025,1,1),new(2025,12,31),0,10,10,10,0,"Matched","","");
    var pnl = new PnlReconciliation("A","ABC","USD","T",1,1,0,"Matched");
    var review = new IndependentReview("DEMO",true,true,"fixture","abc",["def"],["A"],[cash],[pnl]);
    review.VerifySources(["DEF"],"ABC");
    review.VerifyRows(["A"],[cash],[pnl]);
    Action[] invalid = [
        () => review.VerifySources(["xyz"],"abc"),
        () => review.VerifySources(["def"],"xyz"),
        () => (review with { SignedOff=false }).VerifySources(["def"],"abc"),
        () => (review with { IndependentRates=false }).VerifySources(["def"],"abc"),
        () => review.VerifyRows(["B"],[cash],[pnl]),
        () => review.VerifyRows(["A"],[cash with { Movement=11 }],[pnl]),
        () => review.VerifyRows(["A"],[cash],[pnl with { Reported=2 }])
    ];
    foreach (var check in invalid)
    {
        try { check(); } catch (InvalidDataException) { continue; }
        throw new Exception("错误的独立复核依据被接受");
    }
});
Check("REAL-REVIEW-002 签认拒绝摘要匹配的空底稿、空原件及重复证据", () =>
{
    // 在独立证据检查处结束，既不启动计算，也不访问本机账单或汇率库。
    string Digest(string name, string content)
    {
        var path = Path.Combine(workspace, name);
        File.WriteAllText(path, content);
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }
    var source = Digest("synthetic-source.txt", "synthetic source");
    var paper = Digest("synthetic-review.txt", "synthetic independent review");
    var empty = Digest("synthetic-empty.txt", "");
    void Verify(string[] sources, string digest)
    {
        var review = new IndependentReview("DEMO", true, true, "fixture", digest.ToLowerInvariant(),
            sources, ["A"], [], []);
        review.VerifySources(sources, digest);
    }
    Verify([source], paper);
    void Reject(string[] sources, string digest, string reason)
    {
        try { Verify(sources, digest); }
        catch (InvalidDataException) { return; }
        throw new Exception($"证据检查误收{reason}");
    }
    Reject([source], empty, "零字节底稿");
    Reject([source,empty], paper, "包含空文件的原件组");
    Reject([], paper, "空原件组");
    Reject([source], source, "使用原件充当底稿");
    Reject([source,source], paper, "重复原件");
});
Check("REAL-DETAIL-001 独立核对忽略行序但拒绝重复、费用、预扣税、库存与预计金额差异", () =>
{
    var buyDate = new DateOnly(2024, 12, 31);
    var sellDate = new DateOnly(2025, 1, 2);
    var a = new RealTrade("A","DEMO","USD","ABC","US","BUY",1,10,1,-11,buyDate);
    var b = new RealTrade("B","DEMO","USD","ABC","US","SELL",1,15,1,14,sellDate);
    var row = new RealMatch("A","B","DEMO","USD","ABC","US",1,11,1,15,1,3,21,buyDate,sellDate);
    var lot = new RealLot("C","DEMO","USD","XYZ","US",1,10,1,buyDate);
    var expected = new RealAmountDetails([a,b], [row], [lot], [new("DEMO",2025,"USD",1)],
        [new("DEMO",2025,"USD",10,0)], [new("USD",7,true,false)], 14,4.2m,7,null,false);
    expected.Verify(expected with { Trades = [b, a] });
    foreach (var changed in new[]
    {
        expected with { Trades = [a, a] },
        expected with { Matches = [row with { BuyFee = 0 }] },
        expected with { Matches = [row with { Cost = 10 }] },
        expected with { Lots = [] },
        expected with { Trades = [a with { TradeDate = buyDate.AddDays(1) },b] },
        expected with { Matches = [row with { BuyDate = buyDate.AddDays(1) }] },
        expected with { Matches = [row with { SellDate = sellDate.AddDays(-1) }] },
        expected with { Lots = [lot with { BuyDate = default }] },
        expected with { Trades = [a with { Instrument = "XYZ" },b] },
        expected with { Trades = [a,b with { Market = "HK" }] },
        expected with { Matches = [row with { Instrument = "XYZ" }] },
        expected with { Matches = [row with { Market = "HK" }] },
        expected with { Lots = [lot with { Instrument = "ABC" }] },
        expected with { Lots = [lot with { Market = "HK" }] },
        expected with { Withholding = [] },
        expected with { Rates = [new("USD",7,true,true)] },
        expected with { Estimated = 0 },
        expected with { CanCarry = true }
    })
    {
        try { expected.Verify(changed); }
        catch (InvalidDataException) { continue; }
        throw new Exception("独立底稿错误通过");
    }
});
var key = new SecurityKey("TEST", "111", "USD");
// 合成报告每次创建成交都具有独立原始行号，明确表达原有测试已知的成交先后。
var syntheticRow = 0;
// 创建合成成交，保留指定总金额，以验证分配而非重新计算价格金额。
Trade Trade(string id, string side, decimal qty, decimal gross, decimal fee = 0, int year = 2025, int day = 2) => new(key, "DEMO", new(year, 1, day, 10, 0, 0, TimeSpan.Zero), false,
    side, qty, gross / qty, gross, fee, side == "BUY" ? -gross - fee : gross - fee, id, "synthetic.xml", ++syntheticRow, "STK", null);
// 使用固定测试汇率运行 FIFO，独立于用户汇率文件。
List<Match> Run(Trade[] trades, FifoEngine? engine = null) => (engine ?? new()).Calculate(trades, [], [], [], 2025, (_, _) => 1);
// 创建覆盖全年、可控制盈亏及余额的脱敏合成 XML。
string Xml(decimal pnl = 496, decimal ending = 496, bool cashReport = true, string asset = "STK")
{
    var root = XElement.Parse("""<FlexQueryResponse type="AF"><FlexStatements><FlexStatement accountId="TEST" fromDate="20250101" toDate="20251231"><Trades/><CashTransactions/><OpenPositions/></FlexStatement></FlexStatements></FlexQueryResponse>""");
    var s = root.Descendants("FlexStatement").Single();
    foreach (var t in new[] { Trade("B", "BUY", 10, 1000, 2), Trade("S", "SELL", 10, 1500, 2, day: 3) })
        s.Element("Trades")!.Add(new XElement("Trade", new XAttribute("accountId", "TEST"), new XAttribute("assetCategory", asset), new XAttribute("conid", "111"), new XAttribute("symbol", "DEMO"), new XAttribute("currency", "USD"),
            new XAttribute("tradeID", t.Id), new XAttribute("levelOfDetail", "EXECUTION"), new XAttribute("dateTime", t.Time.ToString("yyyyMMdd;HHmmss")), new XAttribute("tradeDate", t.Time.ToString("yyyyMMdd")),
            new XAttribute("buySell", t.Side), new XAttribute("quantity", t.Side == "BUY" ? t.Quantity : -t.Quantity), new XAttribute("tradePrice", t.Price), new XAttribute("ibCommission", -t.Fee),
            new XAttribute("ibCommissionCurrency", "USD"), new XAttribute("taxes", 0), new XAttribute("multiplier", 1), new XAttribute("proceeds", t.Side == "BUY" ? -t.Gross : t.Gross), new XAttribute("netCash", t.Net),
            new XAttribute("openCloseIndicator", t.Side == "BUY" ? "O" : "C"), new XAttribute("transactionType", "ExchTrade"), new XAttribute("fifoPnlRealized", t.Side == "SELL" ? pnl : 0)));
    if (cashReport) s.Add(new XElement("CashReport", new XElement("CashReportCurrency", new XAttribute("currency", "USD"), new XAttribute("levelOfDetail", "Currency"), new XAttribute("fromDate", "20250101"), new XAttribute("toDate", "20251231"), new XAttribute("startingCash", 0), new XAttribute("endingCash", ending))));
    var path = Path.Combine(workspace, Guid.NewGuid() + ".xml"); root.Save(path); return path;
}
var service = CalculationServices.Create(rates);
/// <summary>构造独立账户事实及可信运行，用于验证聚合算法而非相加已算税额。</summary>
CalculationResult AccountRun(string account, decimal gain, decimal dividend = 0, decimal paid = 0,
    string ruleVersion = TaxEngine.PolicyVersion)
{
    var matches = Run([Trade("B", "BUY", 1, 1000), Trade("S", "SELL", 1, 1000 + gain, day: 3)])
        .Select(m => m with { Key = m.Key with { Account = account } }).ToList();
    var income = new List<Income> { new(account, 2025, "USD", dividend, 0) };
    var summary = TaxEngine.Calculate(income, matches, new Dictionary<string, decimal> { ["USD"] = paid }, 2025, (_, _) => 1);
    return new CalculationResult { Year = 2025, Summary = summary with { EstimatedTopUpCny = summary.SupplementTax },
        Matches = matches, TaxInputs = new(1, ruleVersion, income, [new(account, 2025, "USD", paid)]),
        Rates = [rates.Get(2025, "USD")], CoveredAccounts = [account], SnapshotId = Guid.NewGuid().ToString("N"),
        CalculationStatus = CalculationStatus.Completed, DataCompleteness = DataCompleteness.Confirmed,
        ReconciliationStatus = ReconciliationStatus.Matched, UsageLabel = UsageLabel.ReviewReady, Reconciled = true,
        ScopeConfirmed = true, EstimatedTopUpCny = summary.SupplementTax };
}
Check("AR-01-01 年度盈利亏损先汇总再计算税额", () => {
    var r = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [AccountRun("A", 100), AccountRun("B", -100)]);
    Assert(r.Summary.GainCny == 0 && r.Summary.GainTax == 0 && r.EstimatedTopUpCny == 0 && r.Complete);
});
Check("冻结规则版本随历史底稿导出，旧事实不能混合汇总", () => {
    var old = AccountRun("OLD", 10, ruleVersion: "V2-2026-10");
    Reject(() => new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [old, AccountRun("NEW", 10)]));
    var file = Path.Combine(workspace, "old-policy.xlsx");
    ExcelReports.Export(file, old);
    var rows = CRS.Documents.Excel.ExcelReader.ReadSheet(file, "计算说明");
    Assert(rows.Single(row => row[0] == "规则版本")[1] == "V2-2026-10");
});
Check("年度汇总从原币事实重新识别退税，不依赖来源提示", () => {
    var annual = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025,
        [AccountRun("A", 0, 100, 10), AccountRun("B", 0, 100, -10)]);
    Assert(annual.EstimatedTopUpCny is null && annual.Summary.SupplementTax == 40 &&
        annual.Issues.Any(i => i.Code == "NET_TAX_REFUND" && i.Account == "B"));
});
Check("AR-01-02 保留未限额税款统一计算抵免", () => {
    var r = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [AccountRun("A", 0, 100, 100), AccountRun("B", 0, 100)]);
    Assert(r.Summary.DividendInterestTax == 40 && r.Summary.ForeignCredit == 40 && r.Summary.SupplementTax == 0);
});
Check("AR-01-03 年度税额统一舍入", () => {
    var r = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [AccountRun("A", 0, .025m), AccountRun("B", 0, .025m)]);
    Assert(r.Summary.DividendCny == .06m && r.Summary.DividendInterestTax == .01m);
});
Check("AR-01-04 拒绝重复账户与空范围", () => {
    Reject(() => new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [AccountRun("A", 1), AccountRun("A", 2)]));
    Reject(() => new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [new CalculationResult { Year = 2025, Summary = new(0,0,0,0,0,0,0) }]));
});
Check("AR-01-05 拒绝冲突汇率及错年度事实", () => {
    var a = AccountRun("A", 1); var b = AccountRun("B", 1); b.Rates[0] = b.Rates[0] with { Value = 2 };
    Reject(() => new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [a,b]));
    var wrong = AccountRun("C", 0); wrong.TaxInputs!.Income[0] = wrong.TaxInputs.Income[0] with { Year = 2024 };
    Reject(() => new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [wrong]));
});
Check("AR-01-06 原币事实保存加载后仍可聚合", () => {
    var db = TestStores.Create(Path.Combine(workspace, "aggregation-db")); var a = AccountRun("A", 100); var b = AccountRun("B", -100);
    db.Save(a); db.Save(b);
    var r = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [db.Load(a.SnapshotId), db.Load(b.SnapshotId)]);
    Assert(r.EstimatedTopUpCny == 0 && r.TaxInputs is not null);
});
Check("AR-01-07 旧运行缺少事实不得反推完整税额", () => {
    var legacy = new CalculationResult { Year = 2025, Summary = new(100,0,0,20,0,20,0), CoveredAccounts = ["OLD"],
        CalculationStatus = CalculationStatus.Completed, DataCompleteness = DataCompleteness.Confirmed,
        ReconciliationStatus = ReconciliationStatus.Matched, Reconciled = true, EstimatedTopUpCny = 0 };
    var r = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [legacy]);
    Assert(r.EstimatedTopUpCny is null && r.DataCompleteness == DataCompleteness.Incomplete && r.Issues.Any(i => i.Code == "TAX_FACTS_MISSING"));
});
Check("AR-01-08 税款退回按年度净事实抵免", () => {
    var r = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025,
        [AccountRun("A", 0, 100, 10), AccountRun("B", 0, 100, -4)]);
    Assert(r.Summary.ForeignCredit == 6 && r.Summary.SupplementTax == 34);
});
Check("AR-01-09 缺冻结汇率或混用纳税人范围拒绝", () => {
    var missing = AccountRun("A", 0, 100); missing.Rates.Clear();
    Reject(() => new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [missing]));
    Reject(() => new AnnualTaxAggregationService().Aggregate("ANOTHER_USER", 2025, [AccountRun("B", 0)]));
});
Check("单笔卖出匹配多个小额批次守恒", () => { var m = Run([Trade("B1", "BUY", 1, .01m), Trade("B2", "BUY", 1, .01m), Trade("B3", "BUY", 1, .01m), Trade("S", "SELL", 3, .10m, .01m, day: 3)]); Assert(m.Count == 3 && m.Sum(v => v.Revenue) == .10m && m.Sum(v => v.SellFee) == .01m && m.Sum(v => v.Gain) == .06m); });
Check("COST-001 含费总成本只扣一次", () => { var lot = new CostLot { Key = key, Symbol = "DEMO", BuyTime = new DateTimeOffset(2024, 1, 1, 10, 0, 0, TimeSpan.Zero), Quantity = 1, Cost = 1002, Fee = 2, CostBasisMode = CostBasisMode.TotalCostIncludesFees, RecordId = "OPEN", SourceFile = "opening.xml" }; var m = new FifoEngine().Calculate([Trade("S", "SELL", 1, 1200, 3)], [lot], [], [], 2025, (_, _) => 1); Assert(m.Single().Cost == 1002 && m.Single().BuyFee == 2 && m.Single().Gain == 195); });
Check("一次买入跨多次卖出成本守恒", () => { var m = Run([Trade("B", "BUY", 3, 3.01m, .01m), Trade("S1", "SELL", 1, 2, day: 3), Trade("S2", "SELL", 1, 2, day: 4), Trade("S3", "SELL", 1, 2, day: 5)]); Assert(m.Sum(v => v.Cost) == 3.02m && m.Sum(v => v.BuyFee) == .01m); });
Check("账户库存隔离", () => { var e = new FifoEngine(); Assert(Run([Trade("B", "BUY", 1, 1), Trade("S", "SELL", 1, 2, day: 3) with { Key = key with { Account = "OTHER" } }], e).Count == 0 && e.Issues.Count == 1); });
Check("缺失成本不能被后来买入恢复", () => { var e = new FifoEngine(); Assert(Run([Trade("S1", "SELL", 1, 2), Trade("B", "BUY", 1, 1, day: 3), Trade("S2", "SELL", 1, 2, day: 4)], e).Count == 0 && e.Issues.Count == 2); });
Check("完整合成报告对账", () => { var r = service.Calculate([Xml()], 2025, true, true); Assert(r.Complete && r.Summary.GainCny == 496 && r.Summary.SupplementTax == 99.2m && r.EstimatedTopUpCny == 99.2m && r.CalculationStatus == CalculationStatus.Completed && r.DataCompleteness == DataCompleteness.Confirmed && r.ReconciliationStatus == ReconciliationStatus.Matched && !r.IsReplayable && r.InputRecoveryMode == InputRecoveryMode.ReimportOriginalFiles && r.CanonicalInputDigest != "" && r.CarryEligible); });
Check("REPLAY-001 原始文件摘要校验", () => { var p = Xml(); var r = service.Calculate([p], 2025, true, true); service.VerifyOriginalFiles(r, [p]); File.AppendAllText(p, " "); Reject(() => service.VerifyOriginalFiles(r, [p])); });
Check("REPLAY-002 规范化快照可重放", () => { var p = Xml(); var r = service.Calculate([p], 2025, true, true, saveCanonicalSnapshot: true); var replay = service.Replay(r); Assert(r.IsReplayable && replay.IsReplayable && replay.InputRecoveryMode == InputRecoveryMode.CanonicalLocalSnapshot && replay.Summary == r.Summary && replay.Matches.Count == r.Matches.Count && replay.CanonicalInputDigest == r.CanonicalInputDigest); });
Check("AGG-001 账户不完整状态向年度聚合继承", () => { var complete = service.Calculate([Xml()], 2025, true, true); var partial = new CalculationResult { Year = 2025, Summary = new(0, 0, 0, 0, 0, 0, 0), CalculationStatus = CalculationStatus.Partial, DataCompleteness = DataCompleteness.Incomplete, ReconciliationStatus = ReconciliationStatus.Differences, UsageLabel = UsageLabel.ReviewOnly, CoveredAccounts = ["SECOND"], Issues = [new("MISSING_COST", "账户成本缺失")] }; var aggregate = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025, [complete, partial]); Assert(aggregate.CalculationStatus == CalculationStatus.Partial && aggregate.DataCompleteness == DataCompleteness.Incomplete && aggregate.ReconciliationStatus == ReconciliationStatus.Differences && aggregate.EstimatedTopUpCny is null && aggregate.Issues.Any(i => i.Code == "AGGREGATION_INCOMPLETE")); });
Check("重复报告不会重复收益", () => { var p = Xml(); var r = service.Calculate([p, p], 2025, true, true); Assert(r.Summary.GainCny == 496 && r.Matches.Count == 1); });
Check("同 ID 内容冲突拒绝", () => { Reject(() => service.Calculate([Xml(), Xml(pnl: 500)], 2025, true, true)); });
Check("现金差异必须待复核", () => { var r = service.Calculate([Xml(ending: 500)], 2025, true, true); Assert(!r.Complete && r.EstimatedTopUpCny is null && r.CalculationStatus == CalculationStatus.Partial && r.CashChecks[0].Status == "存在差异"); });
Check("缺少余额不是零余额", () => { var r = service.Calculate([Xml(cashReport: false)], 2025, true, true); Assert(!r.Complete && r.CashChecks[0].Starting is null); });
Check("券商收益差异必须待复核", () => { Assert(!service.Calculate([Xml(pnl: 500)], 2025, true, true).Complete); });
Check("IBKR 原始成交金额异常需待复核", () => { var p = Xml(); var document = XDocument.Load(p); document.Descendants("Trade").Single(e => e.Attribute("tradeID")?.Value == "S").SetAttributeValue("proceeds", "1499"); document.Save(p); var r = service.Calculate([p], 2025, true, true); Assert(r.Issues.Any(i => i.Code == "BROKER_AMOUNT_MISMATCH") && !r.Complete); });
Check("导出范围必须确认", () => { Assert(!service.Calculate([Xml()], 2025, true, false).Complete); });
Check("期初必须确认", () => { Assert(!service.Calculate([Xml()], 2025, false, true).Complete); });
Check("未支持资产不能计入股票收益", () => { var r = service.Calculate([Xml(asset: "OPT")], 2025, true, true); Assert(!r.Complete && r.Matches.Count == 0); });
Check("DTD 被拒绝", () => { var p = Path.Combine(workspace, "dtd.xml"); File.WriteAllText(p, "<!DOCTYPE x [<!ENTITY a SYSTEM 'file:///no-file'>]><x>&a;</x>"); Reject(() => new IbkrXmlParser().Parse([p])); });
Check("无时分秒成交被拒绝", () => { var p = Xml(); var d = XDocument.Load(p); d.Descendants("Trade").First().SetAttributeValue("dateTime", "20250102"); d.Save(p); Reject(() => service.Calculate([p], 2025, true, true)); });
Check("SQLite 计算及复核记录持久化", () => { var db = TestStores.Create(Path.Combine(workspace, "db")); var r = service.Calculate([Xml()], 2025, true, true); db.Save(r); db.AddReview(r.SnapshotId, "普通换汇", "已查原始成交记录"); Assert(db.Load(r.SnapshotId).Summary == r.Summary && db.History().Count == 1 && db.Reviews(r.SnapshotId).Count == 1); });
Check("NPOI 报告写入与读取", () => { var r = service.Calculate([Xml()], 2025, true, true); var p = Path.Combine(workspace, "report.xlsx"); ExcelReports.Export(p, r); var rows = CRS.Documents.Excel.ExcelReader.ReadSheet(p, "税务汇总"); Assert(rows.Count == 9 && rows[3][1] == "496.00"); });
Check("结转摘要及年度验证", () => { var r = service.Calculate([Xml()], 2025, true, true); var p = Path.Combine(workspace, "carry.json"); File.WriteAllBytes(p, CarryFiles.Encode(CarryFiles.Create(r))); var d = CarryFiles.Read(p); CarryFiles.Validate(d, 2026, ["TEST"]); Reject(() => CarryFiles.Validate(d, 2025, ["TEST"])); });
Check("结转不接受篡改", () => { var r = service.Calculate([Xml()], 2025, true, true); var p = Path.Combine(workspace, "tampered.json"); File.WriteAllText(p, System.Text.Encoding.UTF8.GetString(CarryFiles.Encode(CarryFiles.Create(r))).Replace("2025", "2024")); Reject(() => CarryFiles.Read(p)); });
Check("全年亏损不计资本收益税", () => { var m = Run([Trade("B", "BUY", 1, 10), Trade("S", "SELL", 1, 5, day: 3)]); Assert(TaxEngine.Calculate([], m, new Dictionary<string, decimal>(), 2025, (_, _) => 1).GainTax == 0); });
Check("扣税退回按净额抵免", () => { var s = TaxEngine.Calculate([new("TEST", 2025, "USD", 100, 20)], [], new Dictionary<string, decimal> { ["USD"] = 6 }, 2025, (_, _) => 1); Assert(s.ForeignCredit == 6 && s.SupplementTax == 18); });
Check("跨年结转保留小数成本余差", () => {
    var engine = new FifoEngine(); engine.Calculate([Trade("B", "BUY", 3, 3.01m, .01m), Trade("S1", "SELL", 1, 2, day: 3)], [], [], [], 2025, (_, _) => 1);
    var before = engine.EndingLots.Select(l => l.Copy()).ToList(); var remainder = engine.EndingRounding.ToList();
    var firstCost = 1.01m; var firstFee = 0m;
    var next = new FifoEngine().Calculate([Trade("S2", "SELL", 2, 4, year: 2026)], before, remainder, [], 2026, (_, _) => 1);
    Assert(firstCost + next.Sum(m => m.Cost) == 3.02m && firstFee + next.Sum(m => m.BuyFee) == .01m);
});
Check("部分卖出结转文件往返后继续累计，拒绝错误依据及版本", () => {
    var first = new FifoEngine();
    Run([Trade("B", "BUY", 12, 120, .01m), Trade("S1", "SELL", 2, 22, day: 3)], first);
    var result = new CalculationResult
    {
        Year = 2025, SnapshotId = "partial", Summary = new(0, 0, 0, 0, 0, 0, 0), CarryEligible = true,
        Sources = [new("synthetic.xml", new string('a', 64), "TEST", new(2025, 1, 1), new(2025, 12, 31), true, true, true)],
        EndingLots = first.EndingLots, EndingRounding = first.EndingRounding
    };
    var path = Path.Combine(workspace, "partial-carry.json");
    File.WriteAllBytes(path, CarryFiles.Encode(CarryFiles.Create(result)));
    var carry = CarryFiles.Read(path);
    Assert(carry.Version == 2 && carry.Rounding.Single().PartialLot?.Quantity == 12);
    Reject(() => CarryFiles.Validate(carry with { Version = 1 }, 2026, ["TEST"]));
    var sale = Trade("S2", "SELL", 4, 44, year: 2026);
    var next = new FifoEngine().Calculate([sale], carry.Lots, carry.Rounding, [], 2026, (_, _) => 1);
    Assert(next.Single().Cost == 40.01m && next.Single().BuyFee == .01m);
    carry.Lots.Single().Cost += 1;
    Reject(() => new FifoEngine().Calculate([sale], carry.Lots, carry.Rounding, [], 2026, (_, _) => 1));
});
Check("旧版结转没有分摊依据时保留余额与原序列化结构", () => {
    var legacy = new CarryDocument(1, 2025, "prior", ["TEST"], [], [new(key, .003m, .001m)]);
    var bytes = CarryFiles.Encode(legacy);
    Assert(!System.Text.Encoding.UTF8.GetString(bytes).Contains("PartialLot"));
    var path = Path.Combine(workspace, "legacy-carry.json");
    File.WriteAllBytes(path, bytes);
    var saved = CarryFiles.Read(path);
    var next = new FifoEngine();
    next.Calculate([], saved.Lots, saved.Rounding, [], 2026, (_, _) => 1);
    Assert(next.EndingRounding.Single() == legacy.Rounding.Single());
});
Check("公司行动阻断成本", () => { var e = new FifoEngine(); var m = e.Calculate([Trade("B", "BUY", 1, 1), Trade("S", "SELL", 1, 2, day: 3)], [], [], [new("ACTION", "未支持公司行动", "TEST", Instrument: "111", AffectsCost: true)], 2025, (_, _) => 1); Assert(m.Count == 0 && e.Uncertain.Contains(key)); });
Check("时区混用被拒绝", () => { Reject(() => Run([Trade("B", "BUY", 1, 1), Trade("S", "SELL", 1, 2, day: 3) with { HasOffset = true }])); });
Check("年度筛选不混入未来卖出", () => { Assert(Run([Trade("B", "BUY", 1, 1), Trade("S", "SELL", 1, 2, year: 2026)]).Count == 0); });
Check("币种库存隔离", () => { Assert(Run([Trade("B", "BUY", 1, 1), Trade("S", "SELL", 1, 2, day: 3) with { Key = key with { Currency = "HKD" } }]).Count == 0); });
Check("测试汇率 Provider 明确提供固定年度和来源", () => Assert(rates.ForYear(2025).Count == 3 &&
    rates.Get(2025, "USD").Value == 1m && rates.Get(2025, "CNY").Value == 1m &&
    rates.Get(2025, "USD").SourceConfirmed));
Check("换汇现金双币种核对", () => { var p = Xml(); var root = XDocument.Load(p); var s = root.Descendants("FlexStatement").Single(); var fx = new XElement(s.Element("Trades")!.Elements().First());
    foreach (var pair in new Dictionary<string, string> { ["tradeID"] = "FX", ["assetCategory"] = "CASH", ["symbol"] = "USD.HKD", ["currency"] = "HKD", ["quantity"] = "100", ["tradePrice"] = "7.8", ["ibCommission"] = "-2", ["proceeds"] = "-780", ["netCash"] = "-780" }) fx.SetAttributeValue(pair.Key, pair.Value);
    s.Element("Trades")!.Add(fx); var cash = s.Element("CashReport")!.Elements().Single(); cash.SetAttributeValue("endingCash", 594); var hkd = new XElement(cash); hkd.SetAttributeValue("currency", "HKD"); hkd.SetAttributeValue("startingCash", 1000); hkd.SetAttributeValue("endingCash", 220); s.Element("CashReport")!.Add(hkd); root.Save(p);
    var r = service.Calculate([p], 2025, true, true); Assert(r.CashChecks.Count == 2 && r.CashChecks.All(c => c.Status == "一致") && !r.Complete);
});
Check("Flex 协议及闰年查询", () => { using var handler = new FakeFlexHandler(File.ReadAllText(Xml())); using var http = new HttpClient(handler);
    var bytes = new FlexClient(http).DownloadAsync("123", "test-only-token", new(2024, 1, 1), new(2024, 12, 31), CancellationToken.None).GetAwaiter().GetResult(); Assert(bytes.Length > 0 && handler.Calls == 2); });
Check("Flex 取消请求", () => { using var handler = new FakeFlexHandler("<ignored/>"); using var http = new HttpClient(handler); using var cts = new CancellationTokenSource(); cts.Cancel();
    try { new FlexClient(http).DownloadAsync("123", "test-only-token", new(2025, 1, 1), new(2025, 12, 31), cts.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { return; } throw new Exception("取消未生效"); });
FutuVerification.Run(Check, workspace, rates);
if (args.Length >= 2 && args[0] == "--futu-samples") FutuVerification.VerifySamples(Check, args[1], args.Length >= 3 && args[2] != "--debug" ? args[2] : null);
Console.WriteLine($"验证完成：{passed} 项通过。临时文件：{workspace}");

sealed class FakeFlexHandler(string report) : HttpMessageHandler
{
    public int Calls { get; private set; }
    /// <summary>模拟 Flex 回执与下载，测试不访问实际 IBKR 或真实服务令牌。</summary>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); Calls++;
        if (request.RequestUri?.Host != "ndcdyn.interactivebrokers.com") throw new Exception("非固定官方域名");
        var text = Calls == 1 ? "<FlexStatementResponse><Status>Success</Status><ReferenceCode>REF1</ReferenceCode><Url>https://invalid.example/</Url></FlexStatementResponse>" : report;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(text) });
    }
}
