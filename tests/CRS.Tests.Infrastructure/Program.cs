using System.Text.Json;
using CRS.Application;
using CRS.Domain;
using CRS.Infrastructure;
if(args is ["--cross-module-synthetic"]){await CrossModuleChecks.Run(synthetic:true);return;}
if(args is ["--cross-module-real"]){await CrossModuleChecks.Run();return;}
if(args is ["--cross-module-real","--ibkr-2026"]){await CrossModuleChecks.Run(includeIbkr2026:true);return;}
if(args is ["--workspace"] or ["--workspace", "postgres"]) {await WorkspaceChecks.RunAsync(args.Length == 2);return;}
if(args is ["--official-rates"]){await OfficialAnnualExchangeRatesChecks.RunAsync();return;}
if(args is ["--official-rates-live"]){await OfficialAnnualExchangeRatesChecks.CheckPublicSourceAsync();return;}
if(args is ["--performance-market-concurrency"]){await PerformanceMarketConcurrencyChecks.RunAsync();return;}
if(args is ["--excel-documents"]){ExcelDocumentChecks.Run(Path.Combine(Path.GetTempPath(),"CRS.ExcelDocuments",Guid.NewGuid().ToString("N")));return;}
if(args is ["--compare-excel-before",var excelBaseline]){ExcelDocumentChecks.Run(Path.Combine(Path.GetTempPath(),"CRS.ExcelBefore",Guid.NewGuid().ToString("N")),excelBaseline);return;}
if(args is ["--calculation-commit"]){await CalculationCommitChecks.RunAsync(Path.Combine(Path.GetTempPath(),"CRS.CalculationCommit",Guid.NewGuid().ToString("N")));return;}
if(args is ["--futu-tax-provenance"]){await FutuTaxProvenanceChecks.RunAsync(Path.Combine(Path.GetTempPath(),"CRS.FutuTaxProvenance",Guid.NewGuid().ToString("N")));return;}
if(args is ["--compare-futu-tax-before",var futuBaseline]){await FutuTaxProvenanceChecks.RunAsync(Path.Combine(Path.GetTempPath(),"CRS.FutuTaxBefore",Guid.NewGuid().ToString("N")),futuBaseline);return;}
if(args is ["--tax-provenance"]){await TaxProvenanceChecks.RunAsync(Path.Combine(Path.GetTempPath(),"CRS.TaxProvenance",Guid.NewGuid().ToString("N")));return;}
if(args is ["--vault-providers"]){await VaultProviderChecks.RunAsync(Path.Combine(Path.GetTempPath(),"CRS.VaultProviders",Guid.NewGuid().ToString("N")));return;}
if(args is ["--broker-provenance"]){await BrokerProvenanceChecks.RunAsync(Path.Combine(Path.GetTempPath(),"CRS.BrokerProvenance",Guid.NewGuid().ToString("N")));return;}
if(args is ["--broker-source-facts"]){BrokerSourceFactsChecks.Run(Path.Combine(Path.GetTempPath(),"CRS.BrokerFacts",Guid.NewGuid().ToString("N")));return;}
if(args is ["--compare-ibkr-before",var baselineAssembly]){BrokerSourceFactsChecks.CompareBefore(baselineAssembly);return;}
// 日志设置变更可独立复验，不重复运行无关的财务场景。
if(args is ["--settings-only"]) {await SettingsChecks.RunAsync(Path.Combine(Path.GetTempPath(),"CRS-Settings-"+Guid.NewGuid().ToString("N")));return;}
if(args is ["--capture-performance-imports"]) {PerformanceImportRegression.Run(true);return;}
var root=Path.Combine(Path.GetTempPath(),"CRS-Layers-"+Guid.NewGuid().ToString("N"));
if (args is ["--withholding-review"]) { WithholdingReviewChecks.Run(root); return; }
if (args is ["--tax-trust"])
{
    ResultTrustChecks.Run(root);
    await AnnualAggregationChecks.RunAsync(root);
    await ForeignCreditChecks.RunAsync(root);
    return;
}
// 聊天历史只访问本次创建的隔离保险库。
if(args is ["--ai-chat-history"]) {await AiChatHistoryChecks.RunAsync(root);return;}
// 绩效资料和税务相互独立，专项验收使用新的合成加密库。
if(args is ["--performance-only"]) {await PerformanceChecks.RunAsync(root);return;}
if(args is ["--performance-real-only"]) {await PerformanceChecks.RunAsync(root,true);return;}
// Hello 的操作系统交互使用替身，库、备份及本机槽均执行真实实现。
if(args is ["--hello-only"]) {await WindowsHelloChecks.RunAsync(root); return;}
if(args is ["--phone-settings-only"]) {await PhoneSettingsChecks.RunAsync(root); return;}
if(args is ["--ibkr-flex-only"]) {await IbkrFlexCredentialChecks.RunAsync(root); return;}
// 目录清理等局部修正可单独复验加密容器，不重复运行无关的认证与数据库场景。
if(args is ["--encrypted-export-only"]) {await EncryptedExportChecks.RunAsync(root); return;}
if(args is ["--password-documents-only"]) {await PasswordProtectedReportChecks.RunAsync(root); return;}
// 局部结构升级与归档故障演练可独立运行，仍只使用隔离的加密库。
if(args is ["--schema-upgrade-only"]) {await SchemaUpgradeChecks.RunAsync(root); return;}
// 大库和恶意容器边界可独立验证，避免反复执行全部认证用例。
if(args is ["--resource-limits-only"]) {await ResourceProtectionChecks.RunAsync(root); return;}
// 可在真实锁屏演练前独立验证原生备份的中断与旧任务隔离。
if(args is ["--lock-interruption-only"]) {await LockInterruptionChecks.RunAsync(root); return;}
// 期间清单、加密持久化及底稿可单独复验，不重复无关认证场景。
if(args is ["--account-periods-only"]) {AccountPeriodFileChecks.Run(root); return;}
// 敏感导出策略可单独检查，不重复无关认证测试。
if(args is ["--sensitive-exports-only"]) {await SensitiveExportChecks.RunAsync(root); return;}
var store=TestStores.Create(root);
await OfficialAnnualExchangeRatesChecks.RunAsync();
var oldJson="""{"Year":2025,"Broker":"FUTU","Summary":{"DividendCny":100,"InterestCny":25,"GainCny":200,"DividendInterestTax":25,"GainTax":40,"ForeignCredit":5,"SupplementTax":60},"SnapshotId":"SYNTHETIC-OLD"}""";
var old=JsonSerializer.Deserialize<CalculationResult>(oldJson)!; store.Save(old);
if (store.Load(old.SnapshotId).Summary.SupplementTax!=60m || store.History().Single().Broker!="FUTU") throw new Exception("旧结果 JSON / 历史索引不兼容。");
var trade=new Trade(new("SYNTHETIC","DEMO","USD"),"DEMO",DateTimeOffset.UtcNow,true,"BUY",1,1,1,0,-1,"B","synthetic",1,"STK",null);
var session=new CalculationResult { Year=2025,Summary=new(0,0,0,0,0,0,0),SnapshotId="SYNTHETIC-SESSION",SessionTrades=[trade],ImportedTradeCount=1 };
store.Save(session);
var loaded=store.Load(session.SnapshotId);
if (loaded.SessionTrades.Count!=0 || loaded.ImportedTradeCount!=1 || JsonSerializer.Serialize(session).Contains("SessionTrades")) throw new Exception("未选择完整快照却持久化交易明细。");
var rates=new SyntheticExchangeRateProvider();
if (rates.ForYear(2025).Count!=2 || rates.ForYear(2024).Count!=0 ||
    rates.Get(2025,"USD").SourceConfirmed || rates.Get(2025,"CNY").Value!=1)
    throw new Exception("合成汇率 Provider 的年度、来源或本币规则无效。");
Console.WriteLine("Infrastructure 验证通过：数据库汇率 Provider 契约、交易隐私（3 项）。");
ImportConsistencyChecks.Run(root);
WithholdingReviewChecks.Run(root);
ExcelDocumentChecks.Run(Path.Combine(root,"excel-documents"));
AccountPeriodFileChecks.Run(root);
await SettingsChecks.RunAsync(root);
HistoryPagingChecks.Run(root);
ResultTrustChecks.Run(root);
await AnnualAggregationChecks.RunAsync(root);
await ForeignCreditChecks.RunAsync(root);
await VaultChecks.RunAsync(root);
await TaxProvenanceChecks.RunAsync(Path.Combine(root,"tax-provenance"));
await FutuTaxProvenanceChecks.RunAsync(Path.Combine(root,"futu-tax-provenance"));
await MfaChecks.RunAsync(root);
await LocalKeyChecks.RunAsync(root);
await PhoneSettingsChecks.RunAsync(root);
await IbkrFlexCredentialChecks.RunAsync(root);
await WindowsHelloChecks.RunAsync(root);
await PerformanceChecks.RunAsync(root);
await CalculationCommitChecks.RunAsync(Path.Combine(root,"calculation-commit"));
await ExportChecks.RunAsync(root);
await SensitiveExportChecks.RunAsync(root);
await EncryptedExportChecks.RunAsync(root);
await PasswordProtectedReportChecks.RunAsync(root);
await SchemaUpgradeChecks.RunAsync(root);
await ResourceProtectionChecks.RunAsync(root);
await LockInterruptionChecks.RunAsync(root);
