using CRS.Application;
using CRS.Application.Abstractions;
using CRS.Domain;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
if (args is ["--tax-trust"]) { await TaxAmountViewChecks.RunAsync(); return; }
if (DesktopStartupConfirmation.ParseAttempt(args) is { } attempt)
{
    Environment.ExitCode = DesktopStartupConfirmationChecks.ExitBeforeRender(attempt)
        ? 3 : RunHotSwapOnSta(() => DesktopStartupConfirmationChecks.RenderAsync(attempt));
    return;
}
if (args is [DesktopStartupConfirmation.RecoveryArgument]) return;
if(args is ["--document-trust-probe",var trustedDocumentPath,var trustedDocumentMode]){Environment.ExitCode=DocumentAssemblyTrustChecks.Probe(trustedDocumentPath,trustedDocumentMode=="preload");return;}
if(args is ["--document-trust-checks"]){await DocumentAssemblyTrustChecks.RunAsync();return;}
// 独立窗口验收只查询公开后台任务，不创建或解锁个人保险库。
// 专用副本由交互桌面启动，仅展示合成菜单；普通测试入口仍运行原有默认回归。
if(args.Length==0&&System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath)=="CRS.MenuFocusProbe")
{PluginHeaderNativeChecks.Run(System.IO.Path.Combine(AppContext.BaseDirectory,"FocusProbe"),true);return;}
if(args is ["--plugin-ui-fault",var packageRoot]){Environment.ExitCode=RunHotSwapOnSta(()=>WorkspaceWindowChecks.PluginFaultAsync(packageRoot));return;}
if(args is ["--plugin-log-live",var traceBundle,var traceVersion])
{Environment.ExitCode=RunHotSwapOnSta(()=>PluginTraceChecks.RunAsync(traceBundle,Version.Parse(traceVersion)));return;}
if(args is ["--author-picker-checks"]){Environment.ExitCode=RunHotSwapOnSta(XueqiuAuthorListChecks.PickerAsync);return;}
if(args is ["--xueqiu-author-list-checks"]){XueqiuAuthorListChecks.Run();return;}
if(args is ["--xueqiu-read-pacer"]){await XueqiuReadPacerChecks.RunAsync();return;}
if(args is ["--automatic-lock-checks"]){AutomaticLockChecks.Run();return;}
if(args is ["--investment-accounts",var capturePath]) {Environment.ExitCode=RunHotSwapOnSta(()=>WorkspaceWindowChecks.AccountsAsync(capturePath));return;}
if(args is ["--settlement-mask",var maskDirectory]) {Environment.ExitCode=RunHotSwapOnSta(()=>WorkspaceWindowChecks.SettlementMaskAsync(maskDirectory));return;}
if(args is ["--ibkr-flex-checks"]){await ImportInteractionChecks.FlexTokenAsync();return;}
if(args is ["--desktop-lifecycle-checks"]){DesktopLifecycleChecks.Run();return;}
if(args is ["--beijing-time"]){BeijingTimeChecks.Run();return;}
if(args is ["--market-log"]){MarketExecutionLogChecks.Run();return;}
if(args is ["--history-date"]){await HistoryDateChecks.RunAsync();return;}
if(args is ["--cron"]){CronEditorChecks.Run();return;}
if(args is ["--schedule-editor-checks"]){await ScheduleEditChecks.RunAsync();return;}
if(args is ["--schedule-editor-ui",var scheduleDirectory]){ScheduleEditViewChecks.Run(scheduleDirectory);return;}
if(args is ["--settings-ui",var settingsDirectory]){SettingsViewChecks.Run(settingsDirectory);return;}
if(args is ["--source-window",var sourceDirectory]){Environment.ExitCode=RunHotSwapOnSta(()=>FinancialSourceChecks.RunAsync(sourceDirectory));return;}
if(args is ["--vpn-settings-ui",var vpnScreenshot]){VpnSettingsViewChecks.Run(vpnScreenshot);return;}
if(args is ["--settings-cleanup-ui",var cleanupDirectory,var cleanupAudit]){SettingsViewChecks.Run(cleanupDirectory,cleanupAudit);return;}
if(args is ["--data-cleanup-model"]){await DataCleanupViewChecks.RunAsync();return;}
if(args is ["--data-cleanup-gateway"]){await DataCleanupGatewayChecks.RunAsync();return;}
if(args is ["--database-backup-model"]){await DatabaseBackupChecks.RunAsync();await VaultInteractionChecks.RunAsync();return;}
if(args is ["--database-backup-ui",var databaseBackupDirectory]){DatabaseBackupViewChecks.Run(databaseBackupDirectory);return;}
if(args is ["--database-sandbox-ui",var sandboxDirectory]){DatabaseBackupViewChecks.Run(sandboxDirectory,true);return;}
if(args is ["--data-cleanup-progress-ui",var progressDirectory]){CleanupTaskViewChecks.Run(progressDirectory);return;}
if(args is ["--storage-inventory-local"]){await StorageInventoryChecks.InspectLocalAsync();return;}
if(args is ["--setup-retention"]){await SetupRetentionChecks.RunAsync();return;}
if(args is ["--storage-inventory"]){await StorageInventoryChecks.RunAsync();return;}
if(args is ["--cleanup-task-model"]){await CleanupTaskModelChecks.RunAsync();return;}
if(args is ["--cleanup-task-status-probe"]){await CleanupTaskModelChecks.ProbeAsync();return;}
if(args is ["--cleanup-task-ui",var taskDirectory]){CleanupTaskViewChecks.Run(taskDirectory);return;}
if(args is ["--workspace-display",var displayDir])
{
    Environment.ExitCode=RunHotSwapOnSta(()=>WorkspaceWindowChecks.RunAsync(displayDir,checkDisplay:true));
    return;
}
if(args is ["--workspace-ui",var workspaceDir]){Environment.ExitCode=RunHotSwapOnSta(()=>WorkspaceWindowChecks.RunAsync(workspaceDir));return;}
if(args is ["--finance-pages" or "--fintrack-concept",var financeDir]){Environment.ExitCode=RunHotSwapOnSta(()=>WorkspaceWindowChecks.RunAsync(financeDir,financePages:true));return;}
if(args is ["--shell-brand-preview",var brandDirectory]){ShellBrandPreview.Run(brandDirectory);return;}
if(args is ["--compact-navigation",var navigationDirectory]){CompactNavigationChecks.Run(navigationDirectory);return;}
if(args is ["--plugin-header-native",var headerDirectory]){PluginHeaderNativeChecks.Run(headerDirectory);return;}
if(args is ["--plugin-menu-focus",var strictFocusDirectory]){try{PluginHeaderNativeChecks.Run(strictFocusDirectory,requireFocus:true);}catch(KeyboardFocusUnavailableException){Console.Error.WriteLine("Unavailable：当前执行桌面没有交互前台，焦点验收未完成。");Environment.ExitCode=2;}return;}
if(args is ["--plugin-header-focus-preview",var focusDirectory]){PluginHeaderNativeChecks.Run(focusDirectory,true);return;}
if(args is ["--shell-status-checks"]){ShellStatusBarChecks.Run();return;}
if(args is ["--desktop-log-checks"]){await DesktopLogChecks.RunAsync();return;}
if(args is ["--worker-release-checks"]){await WorkerGitHubUpdateChecks.RunAsync();return;}
if(args is ["--desktop-release-checks"]){await DesktopUpdateChecks.RunAsync();return;}
if(args is ["--desktop-plugin-update-checks",var pluginUpdateBaseline])
{await DesktopPluginUpdateChecks.RunAcceptanceSuiteAsync(pluginUpdateBaseline);return;}
if(args is ["--desktop-plugin-pair-checks",var pairRoot,var pairX,var pairXVersion,var pairN,var pairNVersion])
{await DesktopPluginUpdateChecks.RunInChildAsync("--desktop-plugin-pair-probe",pairRoot,pairX,pairXVersion,pairN,pairNVersion);return;}
if(args is ["--desktop-plugin-pair-probe",var pairStorage,var hostRoot,var xArchive,var xVersion,var nArchive,var nVersion])
{await DesktopPluginUpdateChecks.VerifyPairAsync(pairStorage,hostRoot,xArchive,Version.Parse(xVersion),nArchive,Version.Parse(nVersion));return;}
if(args is ["--desktop-plugin-package-checks",var pluginPackageBaseline,var pluginArchive,var pluginPackageVersion])
{await DesktopPluginUpdateChecks.RunInChildAsync("--desktop-plugin-package-probe",pluginPackageBaseline,pluginArchive,pluginPackageVersion);return;}
if(args is ["--desktop-plugin-update-probe",var pluginUpdateStorage,var pluginUpdateSource])
{await DesktopPluginUpdateChecks.RunAsync(pluginUpdateStorage,pluginUpdateSource);return;}
if(args is ["--desktop-plugin-revocation-probe",var revocationStorage,var revocationSource])
{await DesktopPluginUpdateChecks.RunRevocationAsync(revocationStorage,revocationSource);return;}
if(args is ["--desktop-plugin-journal-sta-probe",var journalStorage,var journalBundled])
{Environment.ExitCode=RunHotSwapOnSta(()=>DesktopPluginUpdateChecks.RunStaJournalAsync(journalStorage,journalBundled));return;}
if(args is ["--desktop-plugin-crash-probe",var recoveryStorage,var recoveryBundled])
{await DesktopPluginUpdateChecks.RunCrashRecoveryChecksAsync(recoveryBundled,recoveryStorage);return;}
if(args is ["--desktop-plugin-crash-checkpoint",var crashStorage,var crashBundled,var crashArchive,var crashMarker,var crashPhase])
{await DesktopPluginUpdateChecks.RunCrashCheckpointAsync(crashStorage,crashBundled,crashArchive,crashMarker,crashPhase);return;}
if(args is ["--desktop-plugin-hot-swap-failure-probe",var hotSwapStorage,var hotSwapSource,var hotSwapArchive,var stopFault])
{Environment.ExitCode=RunHotSwapOnSta(()=>DesktopPluginUpdateChecks.RunHotSwapFailureAsync(hotSwapStorage,hotSwapSource,hotSwapArchive,stopFault));return;}
if(args is ["--research-swap-checks",var researchRoot,var watchZip,var equityZip])
{await DesktopPluginUpdateChecks.RunInChildAsync("--research-swap-probe",researchRoot,watchZip,equityZip);return;}
if(args is ["--research-swap-reopen",var reopenStorage,var reopenRoot,var watchVersion,var equityVersion])
{Environment.ExitCode=RunHotSwapOnSta(()=>DesktopPluginUpdateChecks.CheckResearchRestartAsync(reopenStorage,reopenRoot,watchVersion,equityVersion));return;}
if(args is ["--research-swap-probe",var swapStorage,var swapRoot,var watchCandidate,var equityCandidate])
{Environment.ExitCode=RunHotSwapOnSta(()=>DesktopPluginUpdateChecks.ResearchSwapAsync(swapStorage,swapRoot,watchCandidate,equityCandidate));return;}
if(args is ["--desktop-plugin-hot-swap-integration-checks",var bundledPlugins,var xueqiuFirst,var xueqiuSecond,var nationalFirst,var nationalSecond])
{
 await DesktopPluginUpdateChecks.RunRealHotSwapSuiteAsync(bundledPlugins,xueqiuFirst,xueqiuSecond,nationalFirst,nationalSecond);return;
}
if(args is ["--desktop-plugin-hot-swap-integration-probe",var integrationStorage,var integrationBundled,var xFirst,var xSecond,var nFirst,var nSecond])
{
 Environment.ExitCode=RunHotSwapOnSta(()=>DesktopPluginUpdateChecks.RunHotSwapSequenceAsync(integrationBundled,integrationStorage,xFirst,xSecond,nFirst,nSecond));return;
}
static int RunHotSwapOnSta(Func<Task> run)
{
 var result=1;
 var thread=new System.Threading.Thread(()=>{
  try
  {
   var app=new System.Windows.Application {ShutdownMode=System.Windows.ShutdownMode.OnExplicitShutdown};
   app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary {Theme=Wpf.Ui.Appearance.ApplicationTheme.Light});
   app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
   // Match production App.xaml; business views rely on the shared CRS resource keys.
   app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary {Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/BrandPalette.xaml")});
   app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary {Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/SharedStyles.xaml")});
   app.Startup+=async (_,_) =>
   {
    try {await run();app.Shutdown(0);}
    catch(Exception error){Console.Error.WriteLine(error);app.Shutdown(1);}
   };
   result=app.Run();
  }
  catch(Exception error){Console.Error.WriteLine(error);}
 });
 thread.SetApartmentState(System.Threading.ApartmentState.STA);
 thread.Start();thread.Join();
 return result;
}
if(args is ["--desktop-plugin-package-probe",var pluginPackageStorage,var pluginPackageSource,var pluginPackageZip,var pluginVersion])
{await DesktopPluginUpdateChecks.VerifyPublishedPackageAsync(pluginPackageStorage,pluginPackageSource,pluginPackageZip,Version.Parse(pluginVersion));return;}
if(args is ["--worker-release-live-check",var previewVersion]){await WorkerGitHubUpdateChecks.RunLiveAsync(previewVersion);return;}
if(args is ["--task-window",var taskWindow]){TaskCenterDeepLinkChecks.Run(taskWindow);return;}
if(args is ["--task-center-deeplink-checks"]){TaskCenterDeepLinkChecks.Run();return;}
if(args is ["--task-center-refresh-checks"]){await TaskCenterRefreshChecks.RunAsync();return;}
if(args is ["--task-activity-checks"]){await TaskActivityChecks.RunAsync();return;}
if(args is ["--task-activity-window",var activityOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>TaskActivityChecks.WindowAsync(activityOutput));return;}
if(args is ["--task-button-checks"]){await TaskCenterButtonChecks.RunAsync();return;}
if(args is ["--worker-status-preview",var workerDirectory]){WorkerStatusPreview.Run(workerDirectory);return;}
if(args is ["--performance-component-preview",var componentDirectory]){PerformanceComponentPreview.Run(componentDirectory);return;}
if(args is ["--date-picker-style"]){DatePickerStyleChecks.Run();return;}
if(args is ["--screening-window",var screeningAssembly,var screeningOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>ScreeningWindowChecks.RunAsync(screeningAssembly,screeningOutput));return;}
if(args is ["--dashboard-snapshots",var snapshotOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>DashboardInteractionChecks.SnapshotsAsync(snapshotOutput));return;}
if(args is ["--assistant-windows",var assistantOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>AssistantWindowChecks.RunAsync(assistantOutput));return;}
if(args is ["--performance-tabs",var tabsOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>PerformanceTabChecks.RunAsync(tabsOutput));return;}
if(args is ["--utility-dialogs",var utilityDialogOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>UtilityDialogChecks.RunAsync(utilityDialogOutput));return;}
if(args is ["--import-dialogs",var importDialogOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>ImportDialogChecks.RunAsync(importDialogOutput));return;}
if(args is ["--watch-surfaces",var surfaceAssembly,var surfaceOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>WatchSurfaceChecks.RunAsync(surfaceAssembly,surfaceOutput));return;}
if(args is ["--research-pages",var researchAssembly,var researchOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>ResearchPageChecks.RunAsync(researchAssembly,researchOutput));return;}
if(args is ["--button-roles",var marketAssembly,var buttonOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>ButtonRoleChecks.RunAsync(marketAssembly,buttonOutput));return;}
if(args is ["--watch-settings",var settingsAssembly,var settingsOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>WatchSettingsChecks.RunAsync(settingsAssembly,settingsOutput));return;}
if(args is ["--watch-editors",var editorAssembly,var editorOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>WatchEditorChecks.RunAsync(editorAssembly,editorOutput));return;}
if(args is ["--watch-nickname",var nicknameAssembly]){Environment.ExitCode=RunHotSwapOnSta(()=>WatchEditorChecks.NicknameAsync(nicknameAssembly));return;}
if(args is ["--portfolio-import-recovery",var portfolioAssembly]){Environment.ExitCode=RunHotSwapOnSta(()=>PortfolioImportRecoveryChecks.RunAsync(portfolioAssembly));return;}
if(args is ["--watch-coverage",var coverageAssembly,var coverageOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>WatchCoverageChecks.RunAsync(coverageAssembly,coverageOutput));return;}
if(args is ["--watch-panes",var watchAssembly,var paneOutput]){Environment.ExitCode=RunHotSwapOnSta(()=>WatchPaneChecks.RunAsync(watchAssembly,paneOutput));return;}
if(args is ["--performance-interactions"]){await PerformanceInteractionChecks.RunAsync();return;}
if(args is ["--dashboard-checks"] or ["--dashboard-checks",_])
{await DashboardInteractionChecks.RunAsync();DashboardInteractionChecks.CheckPage(args.ElementAtOrDefault(1));return;}
if(args is ["--plugin-management-preview",var pluginManagementDirectory]){PluginManagementPreview.Run(pluginManagementDirectory);return;}
if(args is ["--execution-log-ui",var logScreenshot]){ExecutionLogViewChecks.Run(logScreenshot);return;}
if(args.Contains("--background-ui")){var index=Array.IndexOf(args,"--background-ui");BackgroundServiceViewChecks.Run(args[index+1],args.ElementAtOrDefault(index+2));return;}
// 未识别的新专项参数必须失败，不能由旧产物静默执行默认套件而制造假通过。
if(args.Length>0)throw new ArgumentException("未知WPF验证参数，请先构建支持该专项的当前产物。");
var cases=new FakeUseCases();
var shell=new ShellViewModel(cases,new SilentInteraction());
await shell.State.DisplayAsync(cases.Result);
if (!shell.Reports.ExportCommand.CanExecute(null) || shell.Reports.ExportCarryCommand.CanExecute(null)) throw new Exception("结果未同步至导出。");
var frozenStatus=shell.State.ResultStatus;shell.State.Status="汇率读取完成";
if (shell.State.ResultStatus!=frozenStatus) throw new Exception("操作提示覆盖了冻结核算状态。");
shell.State.IsBusy=true;
if (shell.Import.CalculateCommand.CanExecute(null) || shell.Review.SaveCommand.CanExecute(null) || shell.Reports.ExportCommand.CanExecute(null)) throw new Exception("跨页面仍可并发操作。");
shell.State.IsBusy=false;
shell.Review.Evidence="上一份资料";shell.Review.Confirmed=true;shell.Import.Year=2024;
if (shell.State.HasResult || shell.Review.Confirmed || shell.Review.Evidence!="" || shell.Results.IncomeChart.Series.Length!=0 || shell.Reports.ExportCommand.CanExecute(null)) throw new Exception("跨年度沿用了旧结果。");
await shell.History.RefreshCommand.ExecuteAsync(null);
shell.History.Selected=shell.History.Rows.Single();await shell.History.OpenCommand.ExecuteAsync(null);
if (shell.State.Fingerprint!="" || shell.State.DisplayYear!=2025) throw new Exception("历史恢复没有使用冻结上下文。");
Console.WriteLine("WPF 模型验证通过：结果联动、并发门槛、输入失效和历史。");
await DashboardInteractionChecks.RunAsync();
await ImportInteractionChecks.RunAsync();
await ImportInteractionChecks.FlexTokenAsync();
await HistoryInteractionChecks.RunAsync();
await AnnualAggregationInteractionChecks.RunAsync();
await ForeignCreditInteractionChecks.RunAsync();
await VaultInteractionChecks.RunAsync();
AutomaticLockChecks.Run();
XueqiuAuthorListChecks.Run();
await ReportsInteractionChecks.RunAsync();
await EncryptedReportsInteractionChecks.RunAsync();
await PasswordReportsInteractionChecks.RunAsync();
await DocumentAssemblyTrustChecks.RunAsync();
await CanonicalViewChecks.RunAsync();
await TaxAmountViewChecks.RunAsync();
await PerformanceInteractionChecks.RunAsync();
DatePickerStyleChecks.Run();
// 本检查结束时释放进程级日志，放在其他桌面回归之后。
await DesktopLogChecks.RunAsync();

sealed class SilentInteraction : IUserInteraction
{
    public string[] PickFiles(string filter,bool multiple)=>[];
    public string? SaveFile(string filter,string fileName)=>null;
    public void ShowError(string message)=>throw new Exception(message);
    public void OpenFolder(string path)=>throw new NotSupportedException();
}
class FakeUseCases : IDesktopUseCases
{
    public virtual Task<CalculationResult> ReviewForeignCreditAsync(string id,string path,CancellationToken cancellation)=>Task.FromResult(Result);
    public DesktopCalculationRequest? LastRequest { get; private set; }
    public CalculationResult Result {get;}=new() {Year=2025,Summary=new(1,2,3,1,1,0,2),SnapshotId="SYNTHETIC",Issues=[new("SYNTHETIC","合成问题")],ImportedTradeCount=2};
    public string ConfigPath=>"unused";public string ReadQueryId()=>"";public void LogFailure(string exceptionType){}
    public Task<DesktopCalculationOutcome> CalculateAsync(DesktopCalculationRequest request,CancellationToken cancellation)
    { LastRequest = request; return Task.FromResult(new DesktopCalculationOutcome(Result,"synthetic")); }
    public virtual async Task<DesktopCalculationOutcome?> ImportAsync(DesktopCalculationRequest request,
        Func<ImportReview,CancellationToken,Task<ImportDecision>> review,CancellationToken cancellation)
        => await CalculateAsync(request,cancellation);
    public Task<List<HistoryItem>> HistoryAsync()=>Task.FromResult(new List<HistoryItem>{new("SYNTHETIC",2025,"synthetic",false,1,"IBKR")});
    public virtual async Task<HistoryPageResult> QueryHistoryAsync(int pageNumber,int pageSize) => new(await HistoryAsync(),1,1,pageSize);
    public virtual Task<HistoryPageResult> QueryArchivedHistoryAsync(int pageNumber,int pageSize)
        => Task.FromResult(new HistoryPageResult([],0,1,pageSize));
    public virtual Task SetHistoryArchivedAsync(string id,bool archived) => throw new NotSupportedException();
    public Task<OriginalFileRequirements> OriginalFileRequirementsAsync(string id)=>Task.FromResult(new OriginalFileRequirements(["synthetic.xml"],null));
    public Task VerifyOriginalFilesAsync(string id,string[] files,string? opening,CancellationToken cancellation)=>Task.CompletedTask;
    public virtual Task<CalculationResult> ReplayAsync(string id,CancellationToken cancellation)=>Task.FromResult(Result);
    public virtual Task<CalculationResult> AggregateAnnualAsync(string[] sourceIds,bool ownershipConfirmed,CancellationToken cancellation)=>Task.FromResult(Result);
    public virtual Task<CalculationResult> LoadAsync(string id)=>Task.FromResult(Result);
    public virtual Task<List<ReviewNote>> ReviewsAsync(string id)=>Task.FromResult(new List<ReviewNote>());
    public Task SaveReviewAsync(string id,string category,string evidence)=>Task.CompletedTask;
    public virtual Task ExportAsync(string path,CalculationResult result,string fingerprint,CancellationToken cancellation=default,SensitiveExportConsent? consent=null)=>Task.CompletedTask;
    public virtual Task ExportCarryAsync(string path,CalculationResult result,CancellationToken cancellation=default,SensitiveExportConsent? consent=null)=>Task.CompletedTask;
    // 加密交互测试可覆盖独立用例，不在替身中执行密码学或文件操作。
    public virtual Task ExportEncryptedAsync(string path,CalculationResult result,string fingerprint,string password,CancellationToken cancellation=default)=>Task.CompletedTask;
    public virtual Task ExportPasswordProtectedAsync(string path,CalculationResult result,string fingerprint,CRS.Application.Abstractions.TaxDocumentFormat format,string password,CancellationToken cancellation=default)=>Task.CompletedTask;
    public virtual Task<string> RestoreEncryptedAsync(string path,string parentDirectory,string password,CancellationToken cancellation=default,SensitiveExportConsent? consent=null)=>Task.FromResult("synthetic-restored");
    public virtual Task DownloadAsync(string queryId,string token,DateOnly from,DateOnly to,string path,CancellationToken cancellation)=>Task.CompletedTask;
    public virtual Task<List<AppliedRate>> RatesAsync(int year,bool refresh)=>RatesAsync(year);
    public Task<List<AppliedRate>> RatesAsync(int year)=>Task.FromResult(new List<AppliedRate>());
    public virtual IReadOnlyList<Trade> Trades(CalculationResult result)=>[];
    public IReadOnlyList<ReportSection> Sections(CalculationResult result,IReadOnlyList<ReviewNote> reviews)=>[new("税务汇总",TaxSummaryPresentation.Rows(result)),new("待复核",result.Issues)];
}
