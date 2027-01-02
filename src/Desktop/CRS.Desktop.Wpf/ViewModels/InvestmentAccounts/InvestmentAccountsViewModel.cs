using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Application.Abstractions;
using CRS.DesktopClient.Services;
using CRS.Worker.Ipc;
using System.Globalization;
using System.IO;

namespace CRS.DesktopClient.ViewModels;

public sealed record AccountChoice(string Label, int Index);
public sealed record AccountOverview(string Label,string Source,string Period,string Nav,string Cash,string Counts,string Coverage,string Updated,string ReportNav,string ReportCash,string History,string Synced);
public sealed record AccountDetail(string Account,string Symbol,string Kind,string Currency,string Quantity,
    string Price,string Value,string Cost,string Time,string Fee,string Converted,string Source,int TradeIndex=-1,
    string Settlement="",string NetCash="");

public partial class InvestmentAccountsViewModel(WorkspaceState state, IVaultService? vault) : ObservableObject
{
    internal Func<FutuAccountRead,CancellationToken,Task<FutuAccountPage>> ReadFutuPage {get;set;} = new WorkerFinancialDataGateway().AccountsAsync;
    internal Func<IbkrFlexCredential,TransactionWindow,CancellationToken,Task<AccountSnapshot[]>> ReadFlex {get;set;} = InvestmentReportGateway.DownloadAsync;
    private AccountSnapshot[] saved = [], pending = [];
    private FutuAccountChoice[] authorized = [];
    private CancellationTokenSource? active;
    private bool closed, loaded;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private bool hidden = true;
    [ObservableProperty] private string status = "选择富途或 IBKR 读取账户，也可打开本地报表。确认后保存到当前保险库。";
    [ObservableProperty] private AccountChoice[] scopes = [new("全部账户",-1)];
    [ObservableProperty] private AccountChoice? scope;
    [ObservableProperty] private AccountChoice[] choices = [];
    [ObservableProperty] private AccountChoice? choice;
    [ObservableProperty] private string net = "—", cash = "—", count = "—";
    [ObservableProperty] private AccountOverview[] overview = [];
    [ObservableProperty] private AccountDetail[] positions = [], trades = [], movements = [];
    public bool Ready => !Busy;
    public bool Choosing => Choices.Length > 0;
    public bool HasAccount => Scope is {Index:>=0};
    public bool Empty => Overview.Length==0;
    public string Preview => Choice==null ? "请选择要读取的账户" : authorized.Length>0
        ? "先预览资金、持仓和近期交易，确认后自动分段补齐历史。"
        : Describe(pending[Choice.Index]);
    private static string Describe(AccountSnapshot a) =>
        $"{a.From:yyyy-MM-dd} 至 {a.To:yyyy-MM-dd} · 持仓 {Rows(a,"持仓")} 行 · 成交 {Rows(a,"成交")} 笔 · 流水 {Rows(a,"流水")} 笔 · {a.Coverage}";
    public string ConfirmText => authorized.Length>0 ? "读取明细" : "确认更新";
    private static int Rows(AccountSnapshot a,string section) => a.Lines.Count(x=>x.Section==section);
    partial void OnBusyChanged(bool value) { OnPropertyChanged(nameof(Ready)); QueryFeeCommand.NotifyCanExecuteChanged(); }
    partial void OnHiddenChanged(bool value)
    {
        // 仅切换遮罩时数据源和筛选不变。按源集合的位置找新行，不能把旧明文对象放回明细区。
        var selected = SelectedSettlement;
        var index = selected is null ? -1 : Array.FindIndex(SettlementRows, row => ReferenceEquals(row, selected));
        Refresh();
        if (index >= 0 && index < SettlementRows.Length && !closed)
            SelectedSettlement = SettlementRows[index];
    }
    partial void OnScopeChanged(AccountChoice? value) { focusedOrder=null; OnPropertyChanged(nameof(HasAccount)); Refresh(); }
    partial void OnChoiceChanged(AccountChoice? value) => OnPropertyChanged(nameof(Preview));
    partial void OnChoicesChanged(AccountChoice[] value)
    {
        QueryFeeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(Choosing));
        OnPropertyChanged(nameof(ConfirmText));
    }

    public async Task OpenAsync()
    {
        if (closed || vault?.IsUnlocked!=true) return;
        await Run(async token =>
        {
            if (loaded)
            {
                await LoadRatesAsync(saved,token);
                Refresh();
                await AutoSyncAsync(token);
                return;
            }
            var accounts = await vault.ReadAccountsAsync(token);
            token.ThrowIfCancellationRequested();
            preferences=await vault.ReadAccountPreferencesAsync(token);
            token.ThrowIfCancellationRequested();
            Currency=preferences.Currency;
            SyncStart=(preferences.SyncFrom??Today.AddYears(-1)).ToDateTime(TimeOnly.MinValue);
            SyncOnOpen=preferences.SyncOnOpen;
            await LoadRatesAsync(accounts,token);
            Display(accounts);
            loaded=true;
            await AutoSyncAsync(token);
        });
    }

    internal void Display(AccountSnapshot[] accounts)
    {
        if (closed) return;
        saved = accounts;
        UpdateOptions();
        Status = accounts.Length==0 ? "选择富途或 IBKR 读取账户，也可打开本地报表。确认后保存到当前保险库。"
            : "当前展示本机快照。点击读取获取新数据，确认后更新。";
        Scopes = [new("全部账户",-1),.. accounts.Select((a,i)=>new AccountChoice(a.Label+" · "+a.Source,i))];
        Scope = Scopes[0];
        Refresh();
    }

    private string Format(decimal? number,string? currency=null) => number==null ? "—" : Hidden ? "••••" :
        (string.IsNullOrWhiteSpace(currency)?"":currency+" ")+number.Value.ToString("#,##0.00######",CultureInfo.InvariantCulture);
    private void ResetPreview()
    {
        previewWindow=null;
        previewPartition=null;
        previewFutu=null;
        Choice=null;
        pending=[];
        authorized=[];
        Choices=[];
    }
    private void PreviewReports(AccountSnapshot[] reports)
    {
        ResetPreview();
        if (reports.Length==0) throw new CrsException("未找到可用报表。");
        pending=reports;
        Choices=reports.Select((a,i)=>new AccountChoice($"{a.Label} · {a.To:yyyy-MM-dd}",i)).ToArray();
        Status="核对账户后确认。按编号合并历史成交和流水，较早报表仅补历史，资产保留最新截点。";
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        var path = state.Interaction.PickFiles("账户报表|*.xml;*.xlsx",false).FirstOrDefault();
        if (path!=null) await Run(async token =>
        {
            ResetPreview();
            Status="正在读取报表…";
            var reports=await InvestmentReportGateway.FileAsync(path,token);
            token.ThrowIfCancellationRequested();
            PreviewReports(reports);
        });
    }

    [RelayCommand]
    private Task IbkrAsync() => Run(async token =>
    {
        ResetPreview();
        var credential=Credential();
        var window=TransactionCoverage.Recent(StartDate,Yesterday);
        Status=$"正在请求 IBKR 预览 · {window}…";
        var reports=await DownloadFlexAsync(credential,window,token);
        PreviewReports(reports);
        previewWindow=window;
        previewPartition=FlexPartition(credential);
        Status=PreviewHint;
    });

    [RelayCommand]
    private Task FutuAsync() => Run(async token =>
    {
        ResetPreview();
        Status="正在读取富途授权账户…";
        var list=await ReadFutuPage(new("accounts"),token);
        token.ThrowIfCancellationRequested();
        RequireSuccess(list);
        if (list.Accounts is not {Length:>0}) throw new CrsException("没有可读取的富途账户，请检查授权范围。");
        authorized=list.Accounts;
        Choices=authorized.Select((a,i)=>new AccountChoice(a.Label,i)).ToArray();
        Status="请选择一个富途账户，授权列表 5 分钟内有效。";
    });

    [RelayCommand]
    private Task AcceptAsync() => Run(async token =>
    {
        if (Choice==null) { Status="请先选择账户。"; return; }
        if (authorized.Length>0)
        {
            var selected=authorized[Choice.Index];
            var window=TransactionCoverage.Recent(StartDate,Today);
            var result=await FetchFutu(selected,window,true,token);
            token.ThrowIfCancellationRequested();
            PreviewReports([result]);
            previewFutu=selected;
            previewWindow=window;
            previewPartition=FutuPartition(selected);
            Status=PreviewHint;
            Choice=Choices[0];
            return;
        }
        var current=pending[Choice.Index];
        if (previewWindow is {} range)
        {
            var choice=previewFutu;
            var partition=previewPartition;
            if (choice==null && partition!=FlexPartition(Credential())) throw new CrsException("IBKR 查询已变化，请重新读取。");
            if (choice==null && !current.ExecutionSection)
            {
                await vault!.StoreAccountAsync(current.Key,current,token);
                ResetPreview();
                Display(await vault.ReadAccountsAsync(token));
                Status="已保存 IBKR 快照。缺少 Trades / EXECUTION，未标记成交覆盖，请检查模板。";
                return;
            }
            if (choice==null) TransactionCoverage.CheckFlex(pending,current.Key,range);
            ResetPreview();
            await SynchronizeAsync([current],token,current,choice,range);
            return;
        }
        await vault!.StoreAccountAsync(current.Key,current,token);
        token.ThrowIfCancellationRequested();
        var previous=saved.FirstOrDefault(x=>x.Key==current.Key);
        var accounts=await vault.ReadAccountsAsync(token);
        await LoadRatesAsync(accounts,token);
        token.ThrowIfCancellationRequested();
        Display(accounts);
        var updated=accounts.Single(a=>a.Key==current.Key);
        var added=Rows(updated,"成交")-(previous==null?0:Rows(previous,"成交"));
        ResetPreview();
        Status=$"{current.Label} · 新增 {added} 笔成交，累计 {Rows(updated,"成交")} 笔 · 资产截至 {updated.To:yyyy-MM-dd}";
    });

    public Task RemoveAsync() => Run(async token =>
    {
        if (Scope is not { Index:>=0 } selected) return;
        var key=saved[selected.Index].Key;
        await vault!.StoreAccountAsync(key,null,token);
        token.ThrowIfCancellationRequested();
        preferences=preferences.WithoutAccount(key);
        Display(saved.Where(a=>a.Key!=key).ToArray());
        Status="已移除本机快照和历史，原件和连接配置已保留。";
    });

    internal static void RequireSuccess(FutuAccountPage page)
    {
        if (page.Status=="Ok") return;
        throw new CrsException(page.Status switch
        {
            "NotConfigured" => "请在「富途 Futu」中登记共用 AppKey，勾选本用户账户只读并保存。",
            "Expired" or "ConfigurationChanged" => "账户引用已过期或授权已变更，请重新读取账户列表。",
            "AuthorizationFailed" or "PermissionDenied" => "请核对富途公钥、账户授权及 trade:read 权限。",
            "RateLimited" => "富途读取达到频率限制，请稍后重试。",
            "InvalidCursor" => "富途翻页未完成，请稍后重新读取。",
            _ => "富途数据不完整或服务不可用，请检查权限后重试。"
        });
    }

    private async Task<AccountSnapshot> FetchFutu(FutuAccountChoice choice,TransactionWindow window,bool assetsRequired,CancellationToken token)
    {
        if (choice.AccountKey==null) throw new CrsException("请升级本机 Worker 后再同步历史成交。");
        if (choice.Markets.Length==0) throw new CrsException("富途账户未授权港美股成交查询。");
        string? key=null;
        DateTimeOffset? timestamp=null;
        var lines=new List<AccountLine>();
        var seen=new Dictionary<string,FutuAccountRow>();
        decimal? assets=null;
        foreach (var dataset in (assetsRequired?new[]{"funds","positions"}:[]).Concat(choice.Markets).Append("cash"))
        {
            string? cursor=null;
            var pages=0;
            do
            {
                token.ThrowIfCancellationRequested();
                Status=$"{choice.Label} · {window} · {dataset} · 第 {++pages} 页";
                if (pages>600) throw new CrsException("账户记录超过单次读取上限。");
                var history=dataset is not ("funds" or "positions");
                var request=new FutuAccountRead(dataset,choice.Reference,cursor,history?window.From:null,history?window.To:null);
                var page=await ReadFutuPage(request,token);
                token.ThrowIfCancellationRequested();
                if (page.Status=="Expired") throw new ReferenceExpiredException();
                RequireSuccess(page);
                key??=page.AccountKey;
                timestamp??=page.AsOf;
                if (key!=choice.AccountKey || page.AccountKey!=key || timestamp==null || timestamp!=page.AsOf || page.Rows==null ||
                    page.From!=request.From || page.To!=request.To)
                    throw new InvalidDataException();
                cursor=page.Cursor;
                foreach (var row in page.Rows)
                {
                    if (row.EventKey is {} id && !seen.TryAdd(dataset+id,row))
                    {
                        if (seen[dataset+id]!=row) throw new CrsException("富途成交存在更正，请核对后重试。");
                        continue;
                    }
                    if (row.Kind=="净资产" && dataset=="funds") { assets=row.Value; continue; }
                    var section=dataset switch { "funds"=>"余额","positions"=>"持仓","cash"=>"流水",_=>"成交" };
                    var time=row.Time;
                    if (dataset=="cash" && DateTime.TryParseExact(time,"MM/dd/yyyy HH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed))
                        time=parsed.ToString("yyyy-MM-dd HH:mm:ss");
                    lines.Add(section=="成交" ? FutuFill(row,dataset,window) :
                        new(section,row.Symbol,row.Kind,row.Currency,row.Quantity,row.Price,row.Value,row.Cost,time,
                            EventKey:row.EventKey==null?null:dataset+"/"+row.EventKey));
                }
            } while (cursor!=null);
        }
        if (assetsRequired && assets==null) throw new InvalidDataException();
        var markets=choice.Markets.Length==0?"成交未覆盖":string.Join("/",choice.Markets)+" 成交按更新时间";
        return new(key!,choice.Label,"富途 API",window.From,window.To,"USD",assets,lines.ToArray(),
            markets+" · 现金折美元 · 流水时区未声明 · 订单费用按需查询",timestamp!.Value,HistoryOnly:!assetsRequired);
    }

    private async Task Run(Func<CancellationToken,Task> work)
    {
        if (closed || Busy) return;
        if (vault?.IsUnlocked!=true) { Status="请先解锁个人保险库。"; return; }
        using var running=active=new();
        Busy=true;
        try { await work(running.Token); }
        catch (Exception ex)
        {
            if (!closed) Status=ex switch
            {
                OperationCanceledException => "已取消读取。",
                CrsException => ex.Message,
                InvalidDataException { Message:"Forbidden" } => "读取富途账户需要管理员权限。",
                _ => "读取失败，请核对报表格式、保险库和本机 Worker 版本。"
            };
        }
        finally { active=null; Busy=false; }
    }

    [RelayCommand]
    private void Cancel()
    {
        active?.Cancel();
        if (!Busy) { ResetPreview(); Status="已放弃预览，保留原有快照。"; }
    }

    internal void BeforeSettings()
    {
        if (Busy || Choosing) Cancel();
    }

    internal void ClearForLock()
    {
        closed=true;
        active?.Cancel();
        ResetPreview();
        saved=[];
        scopedAccounts=[];
        quantityChecks=[];
        QuantitySearch="";
        QuantityType="全部类型";
        QuantityReviewOnly=false;
        focusedOrder=null;
        ReviewOnly=false;
        SettlementSearch="";
        preferences=new();
        SyncStart=null;
        SyncOnOpen=false;
        lastAutomatic=null;
        cached=[];
        quoteDates.Clear();
        HistoryFrom=HistoryTo=null;
        Search="";
        UpdateOptions();
        Scopes=[];
        Scope=null;
        Refresh();
        Status="";
    }
}
