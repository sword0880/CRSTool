using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Application.Abstractions;
using CRS.DesktopClient.Services;
using CRS.Infrastructure;
using CRS.Worker.Ipc;
using System.Globalization;
using System.IO;

namespace CRS.DesktopClient.ViewModels;

public sealed record AccountChoice(string Label, int Index);
public sealed record AccountOverview(string Label,string Source,string Period,string Nav,string Cash,string Counts,string Coverage,string Updated);
public sealed record AccountDetail(string Account,string Symbol,string Kind,string Currency,string Quantity,
    string Price,string Value,string Cost,string Time,string Fee);

public partial class InvestmentAccountsViewModel(WorkspaceState state, IVaultService? vault) : ObservableObject
{
    private readonly WorkerFinancialDataGateway gateway = new();
    private AccountSnapshot[] saved = [], pending = [];
    private FutuAccountChoice[] authorized = [];
    private CancellationTokenSource? active;
    private bool closed, loaded;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private bool hidden;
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
        ? "仅读取所选账户的资金、持仓及近 30 天港美股成交和资金流水。"
        : Describe(pending[Choice.Index]);
    private static string Describe(AccountSnapshot a) =>
        $"{a.From:yyyy-MM-dd} 至 {a.To:yyyy-MM-dd} · 持仓 {Rows(a,"持仓")} 行 · 成交 {Rows(a,"成交")} 笔 · 流水 {Rows(a,"流水")} 笔 · {a.Coverage}";
    public string ConfirmText => authorized.Length>0 ? "读取明细" : "确认更新";
    private static int Rows(AccountSnapshot a,string section) => a.Lines.Count(x=>x.Section==section);
    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(Ready));
    partial void OnHiddenChanged(bool value) => Refresh();
    partial void OnScopeChanged(AccountChoice? value) { OnPropertyChanged(nameof(HasAccount)); Refresh(); }
    partial void OnChoiceChanged(AccountChoice? value) => OnPropertyChanged(nameof(Preview));
    partial void OnChoicesChanged(AccountChoice[] value)
    {
        OnPropertyChanged(nameof(Choosing));
        OnPropertyChanged(nameof(ConfirmText));
    }

    public async Task OpenAsync()
    {
        if (loaded || closed || vault?.IsUnlocked!=true) return;
        await Run(async token =>
        {
            var accounts = await vault.ReadAccountsAsync(token);
            token.ThrowIfCancellationRequested();
            Display(accounts);
            loaded=true;
        });
    }

    internal void Display(AccountSnapshot[] accounts)
    {
        if (closed) return;
        saved = accounts;
        Status = accounts.Length==0 ? "选择富途或 IBKR 读取账户，也可打开本地报表。确认后保存到当前保险库。"
            : "当前展示本机快照。点击读取获取新数据，确认后更新。";
        Scopes = [new("全部账户",-1),.. accounts.Select((a,i)=>new AccountChoice(a.Label+" · "+a.Source,i))];
        Scope = Scopes[0];
        Refresh();
    }

    private string Format(decimal? number,string? currency=null) => number==null ? "—" : Hidden ? "••••" :
        (string.IsNullOrWhiteSpace(currency)?"":currency+" ")+number.Value.ToString("#,##0.00######",CultureInfo.InvariantCulture);
    private void Refresh()
    {
        var accounts = Scope is {Index:>=0} selected && selected.Index < saved.Length ? new[]{saved[selected.Index]} : saved;
        var details = accounts.SelectMany(a=>a.Lines.Select(line=>(a,line))).ToArray();
        var navs = accounts.Where(a=>a.NetAssets!=null && a.Currency.Length==3).ToArray();
        Net = navs.Length==0 ? "—" : string.Join("  /  ",navs.GroupBy(a=>a.Currency)
            .Select(g=>Format(g.Sum(a=>a.NetAssets),g.Key))) + (navs.Length<accounts.Length?"（部分）":"");
        // 年度文件和在线账户可能指向同一实盘，映射前不合计两者。
        var mixed = accounts.Any(x=>x.Source=="年度 XLSX") && accounts.Any(x=>x.Source=="富途 API");
        Cash = mixed ? "请按账户查看" : string.Join("  /  ",details.Where(x=>x.line.Section=="余额" && x.line.Value!=null)
            .GroupBy(x=>(x.line.Currency,x.line.Kind)).Select(g=>Format(g.Sum(x=>x.line.Value),g.Key.Currency)+(g.Key.Kind=="现金折合"?" 折合":"")));
        if (Cash=="") Cash="—";
        else if (!mixed && accounts.Any(a=>!a.Lines.Any(l=>l.Section=="余额" && l.Value!=null))) Cash+="（部分）";
        Count = mixed ? "文件和 API 可能重叠" : $"{accounts.Length} 个账户 · {details.Count(x=>x.line.Section=="成交")} 笔成交";
        Overview = accounts.Select(a=>new AccountOverview(a.Label,a.Source,$"{a.From:yyyy-MM-dd} 至 {a.To:yyyy-MM-dd}",
            Format(a.NetAssets,a.Currency),string.Join(" / ",a.Lines.Where(l=>l.Section=="余额").Select(l=>Format(l.Value,l.Currency)).DefaultIfEmpty("—")),
            $"{Rows(a,"持仓")} / {Rows(a,"成交")} / {Rows(a,"流水")}",a.Coverage,a.Received.ToLocalTime().ToString("MM-dd HH:mm"))).ToArray();
        AccountDetail[] Lines(string section) => details.Where(x=>x.line.Section==section).OrderByDescending(x=>x.line.Time,StringComparer.Ordinal)
            .Select(x=>new AccountDetail(x.a.Label,x.line.Symbol,x.line.Kind,x.line.Currency==""?"—":x.line.Currency,
                Format(x.line.Quantity),Format(x.line.Price),Format(section=="成交" && x.line.Value is {} total ? Math.Abs(total) : x.line.Value),Format(x.line.Cost),x.line.Time??"",
                Format(x.line.Commission,x.line.CommissionCurrency))).ToArray();
        Positions=Lines("持仓"); Trades=Lines("成交"); Movements=Lines("流水");
        OnPropertyChanged(nameof(Empty));
    }

    private void ResetPreview()
    {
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
        Status="请选择账户核对覆盖范围。确认将替换该账户的整份快照，较早的交易区间不会追加。";
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        var path = state.Interaction.PickFiles("账户报表|*.xml;*.xlsx",false).FirstOrDefault();
        if (path!=null) await Run(async token =>
        {
            ResetPreview();
            Status="正在读取报表…";
            var reports=await AccountReports.FileAsync(path,token);
            token.ThrowIfCancellationRequested();
            PreviewReports(reports);
        });
    }

    [RelayCommand]
    private Task IbkrAsync() => Run(async token =>
    {
        ResetPreview();
        var credential=vault!.IbkrFlexCredential ?? throw new CrsException("请在 IBKR 设置中保存查询 ID 和服务令牌。");
        Status="正在请求截至昨天的近 30 天 Activity Flex 报表…";
        var reports=await AccountReports.DownloadAsync(credential,token);
        token.ThrowIfCancellationRequested();
        if (vault.IbkrFlexCredential!=credential) throw new CrsException("IBKR 配置已变化，请重新读取。");
        PreviewReports(reports);
    });

    [RelayCommand]
    private Task FutuAsync() => Run(async token =>
    {
        ResetPreview();
        Status="正在读取富途授权账户…";
        var list=await gateway.AccountsAsync(new("accounts"),token);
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
            var result=await FetchFutu(authorized[Choice.Index],token);
            token.ThrowIfCancellationRequested();
            PreviewReports([result]);
            Choice=Choices[0];
            return;
        }
        var current=pending[Choice.Index];
        await vault!.StoreAccountAsync(current.Key,current,token);
        token.ThrowIfCancellationRequested();
        Display([..saved.Where(x=>x.Key!=current.Key),current]);
        ResetPreview();
        Status="已更新 "+current.Label+"。"+(saved.Any(a=>a.Source=="年度 XLSX") && saved.Any(a=>a.Source=="富途 API")
            ?"富途年度文件和 API 可能重叠，请分别查看。":"金额按券商口径和币种展示。");
    });

    public Task RemoveAsync() => Run(async token =>
    {
        if (Scope is not { Index:>=0 } selected) return;
        var key=saved[selected.Index].Key;
        await vault!.StoreAccountAsync(key,null,token);
        token.ThrowIfCancellationRequested();
        Display(saved.Where(a=>a.Key!=key).ToArray());
        Status="已移除本机快照，原件和连接配置已保留。";
    });

    internal static void RequireSuccess(FutuAccountPage page)
    {
        if (page.Status=="Ok") return;
        throw new CrsException(page.Status switch
        {
            "NotConfigured" => "请先打开富途账户设置，登记独立的只读 AppKey 并启用。",
            "Expired" or "ConfigurationChanged" => "账户引用已过期或授权已变更，请重新读取账户列表。",
            "AuthorizationFailed" or "PermissionDenied" => "请核对富途公钥、账户授权及 trade:read 权限。",
            "RateLimited" => "富途读取达到频率限制，请稍后重试。",
            "InvalidCursor" => "富途翻页未完成，请稍后重新读取。",
            _ => "富途数据不完整或服务不可用，请检查权限后重试。"
        });
    }

    private async Task<AccountSnapshot> FetchFutu(FutuAccountChoice choice,CancellationToken token)
    {
        string? key=null;
        DateTimeOffset? timestamp=null;
        var lines=new List<AccountLine>();
        var seen=new Dictionary<string,FutuAccountRow>();
        decimal? assets=null;
        foreach (var dataset in new[]{"funds","positions"}.Concat(choice.Markets).Append("cash"))
        {
            string? cursor=null;
            var pages=0;
            do
            {
                token.ThrowIfCancellationRequested();
                Status=$"正在读取富途账户 · {dataset} · 第 {++pages} 页";
                if (pages>600) throw new CrsException("账户记录超过单次读取上限。");
                var page=await gateway.AccountsAsync(new(dataset,choice.Reference,cursor),token);
                RequireSuccess(page);
                key??=page.AccountKey;
                timestamp??=page.AsOf;
                if (key==null || page.AccountKey!=key || timestamp==null || timestamp!=page.AsOf || page.Rows==null)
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
                    lines.Add(new(section,row.Symbol,row.Kind,row.Currency,row.Quantity,row.Price,row.Value,row.Cost,time));
                }
            } while (cursor!=null);
        }
        var end=DateOnly.FromDateTime(timestamp!.Value.LocalDateTime);
        var markets=choice.Markets.Length==0?"成交未覆盖":string.Join("/",choice.Markets)+" 成交按更新时间";
        return new(key!,choice.Label,"富途 API",end.AddDays(-30),end,"USD",assets,lines.ToArray(),
            markets+" · 现金折美元 · 流水时区未声明 · 不含订单费用",DateTimeOffset.Now);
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
        Scopes=[];
        Scope=null;
        Refresh();
        Status="";
    }
}
