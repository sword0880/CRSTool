using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Application.Abstractions;
using CRS.DesktopClient.Services;
using CRS.Worker.Ipc;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CRS.DesktopClient.ViewModels;

public partial class InvestmentAccountsViewModel
{
    private sealed class ReferenceExpiredException() : CrsException("富途授权引用已过期，请重新读取。");
    private TransactionWindow? previewWindow;
    private FutuAccountChoice? previewFutu;
    private string? previewPartition;
    private DateTimeOffset? lastAutomatic;
    private static DateOnly Today => DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).DateTime);
    private static DateOnly Yesterday => DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
    [ObservableProperty] private DateTime? syncStart=Today.AddYears(-1).ToDateTime(TimeOnly.MinValue);
    [ObservableProperty] private bool syncOnOpen;
    private DateOnly StartDate => SyncStart is {} date && date.Year>=2000 && DateOnly.FromDateTime(date)<=Today
        ? DateOnly.FromDateTime(date) : throw new CrsException("请在「对账与同步」选择有效的历史起点。");
    private string PreviewHint => $"当前为近期预览。确认后自动补齐自 {StartDate:yyyy-MM-dd} 起的成交。可在「对账与同步」调整起点。";
    partial void OnSyncStartChanged(DateTime? value)
    {
        if (!closed && previewWindow!=null && value is {} date && date.Year>=2000 && DateOnly.FromDateTime(date)<=Today)
            Status=PreviewHint;
    }

    private IbkrFlexCredential Credential()
    {
        var credential=vault!.IbkrFlexCredential ?? throw new CrsException("请在 IBKR 设置中保存查询 ID 和服务令牌。");
        if (credential.Status(DateOnly.FromDateTime(DateTime.Today)).Expired) throw new CrsException("IBKR 令牌已到期，请在设置中更新。");
        return credential;
    }

    private static string FlexPartition(IbkrFlexCredential c) =>
        "Flex/"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(c.QueryId.Trim())));
    private static string FutuPartition(FutuAccountChoice c) =>
        $"Futu/{c.Revision}/"+string.Join("/",c.Markets.Order(StringComparer.Ordinal));

    private async Task<AccountSnapshot[]> DownloadFlexAsync(IbkrFlexCredential credential,TransactionWindow window,CancellationToken token)
    {
        for (var attempt=0;;attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (Credential()!=credential) throw new CrsException("IBKR 配置已变更，请重新同步。");
            try
            {
                var result=await ReadFlex(credential,window,token);
                token.ThrowIfCancellationRequested();
                if (Credential()!=credential) throw new CrsException("IBKR 配置已变更，请重新同步。");
                return result;
            }
            catch (Exception e) when (attempt == 0 && InvestmentReportGateway.IsRateLimited(e))
            {
                Status=$"IBKR 请求限频，等待一分钟后重试 · {window}";
                await Task.Delay(TimeSpan.FromSeconds(61),token);
            }
        }
    }

    private async Task<FutuAccountChoice> FindFutuAsync(string key,CancellationToken token)
    {
        var page=await ReadFutuPage(new("accounts"),token);
        token.ThrowIfCancellationRequested();
        RequireSuccess(page);
        var matches=page.Accounts?.Where(x=>x.AccountKey==key).ToArray();
        if (matches is not {Length:1}) throw new CrsException("未找到唯一匹配的富途授权账户，请核对授权和 Worker 版本。");
        return matches[0];
    }

    [RelayCommand]
    private Task SaveSyncAsync()=>Run(async token=>
    {
        await SaveOptionsAsync(preferences with {SyncFrom=StartDate,SyncOnOpen=SyncOnOpen},token);
        Status="已保存同步起点和自动更新设置。";
    });

    [RelayCommand]
    private Task SyncHistoryAsync()=>Run(async token=>
    {
        if (Choosing) throw new CrsException("请先确认或放弃当前预览。");
        AccountSnapshot[] selected=Scope is {Index:>=0} s ? [saved[s.Index]] : saved;
        var targets=selected.Where(x=>x.Source is "富途 API" or "Activity Flex").ToArray();
        if (targets.Length==0) throw new CrsException("请先读取富途或 IBKR，年度文件请通过「打开报表」更新。");
        await SynchronizeAsync(targets,token);
    });

    private async Task AutoSyncAsync(CancellationToken token)
    {
        if (!preferences.SyncOnOpen || Choosing || lastAutomatic>DateTimeOffset.UtcNow.AddMinutes(-15)) return;
        // 只对曾经在线确认的账户操作，手工导入的文件不触发网络读取。
        var targets=saved.Where(a=>a.Sync is {} sync && (a.Source switch
        {
            "富途 API"=>sync.Checked<=DateTimeOffset.UtcNow.AddMinutes(-15),
            "Activity Flex" when vault?.IbkrFlexCredential is {} c=>sync.Partition!=FlexPartition(c) ||
                !sync.Windows.Any(w=>w.From<=(preferences.SyncFrom??Today.AddYears(-1)) && w.To>=Yesterday),
            _=>false
        })).ToArray();
        if (targets.Length==0) return;
        lastAutomatic=DateTimeOffset.UtcNow;
        await SynchronizeAsync(targets,token,automatic:true);
    }

    private async Task SynchronizeAsync(AccountSnapshot[] targets,CancellationToken token,
        AccountSnapshot? preview=null,FutuAccountChoice? selected=null,TransactionWindow? previewRange=null,bool automatic=false)
    {
        var from=automatic?preferences.SyncFrom??Today.AddYears(-1):StartDate;
        var scopeKey=Scope is {Index:>=0} s?saved[s.Index].Key:null;
        var count=0;
        var before=saved.Sum(a=>Rows(a,"成交"));
        var errors=new List<string>();
        var canceled=false;
        foreach (var account in targets)
        {
            TransactionWindow? current=null;
            try
            {
                token.ThrowIfCancellationRequested();
                var futu=account.Source=="富途 API";
                var choice=futu?selected??await FindFutuAsync(account.Key,token):null;
                var credential=futu?null:Credential();
                var partition=futu?FutuPartition(choice!):FlexPartition(credential!);
                var previous=saved.FirstOrDefault(x=>x.Key==account.Key);
                var plan=TransactionCoverage.Plan(previous?.Sync,partition,from,futu?Today:Yesterday,futu?30:90);
                var choiceTime=DateTimeOffset.UtcNow;
                for (var i=0;i<plan.Length;i++)
                {
                    token.ThrowIfCancellationRequested();
                    current=plan[i];
                    Status=$"{account.Label} · 第 {i+1}/{plan.Length} 段 · {current}";
                    AccountSnapshot report;
                    if (i==0 && preview!=null && current==previewRange) report=preview;
                    else if (choice!=null)
                    {
                        try { report=await FetchFutu(choice,current,i==0,token); }
                        catch (ReferenceExpiredException)
                        {
                            // 只允许同账户、同修订、同市场重取整段。旧页不与新授权拼接。
                            choice=await FindFutuAsync(account.Key,token);
                            if (FutuPartition(choice)!=partition) throw new CrsException("富途授权已变化，请重新同步。");
                            report=await FetchFutu(choice,current,i==0,token);
                        }
                    }
                    else
                    {
                        var reports=await DownloadFlexAsync(credential!,current,token);
                        report=TransactionCoverage.CheckFlex(reports,account.Key,current);
                    }
                    token.ThrowIfCancellationRequested();
                    if (report.Key!=account.Key || report.Source!=account.Source) throw new InvalidDataException();
                    // 富途今天只读到授权时刻。即使下次打开相隔数月，也必须重取今天剩下的时段。
                    var complete=futu && i==0 ? current with {To=current.To.AddDays(-1)} : current;
                    var checkedAt=futu ? (i==0?report.Received:choiceTime) : DateTimeOffset.UtcNow;
                    choiceTime=checkedAt;
                    var delta=report with {Sync=new(partition,complete.From<=complete.To?[complete]:[],checkedAt)};
                    await vault!.StoreAccountAsync(account.Key,delta,token);
                    count++;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { canceled=true; break; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var cause=ex switch
                {
                    CrsException => ex.Message,
                    InvalidDataException {Message:"Forbidden"} => "富途读取需要管理员权限。",
                    _=>"读取异常，请检查连接或报表。"
                };
                errors.Add($"{account.Label} {current} · {cause}");
            }
        }
        if (closed) return;
        // 取消只中止在途请求。重新加载已经提交的窗口，锁定后绝不回显。
        if (count>0)
        {
            var accounts=await vault!.ReadAccountsAsync(CancellationToken.None);
            if (closed) return;
            if (!token.IsCancellationRequested) await LoadRatesAsync(accounts,token);
            if (closed) return;
            Display(accounts);
            if (scopeKey!=null) Scope=Scopes.FirstOrDefault(x=>x.Index>=0 && saved[x.Index].Key==scopeKey)??Scopes[0];
        }
        var summary=$"已保存 {count} 段，新增 {saved.Sum(a=>Rows(a,"成交"))-before} 笔成交";
        if (canceled || token.IsCancellationRequested) Status=$"已取消 · {summary}。再次同步可续传。";
        else if (errors.Count>0) Status=$"{summary} · {errors.Count} 个账户未完成，可续传。{errors[0]}";
        else Status=$"同步完成 · {summary} · 起点 {from:yyyy-MM-dd}";
    }
}
