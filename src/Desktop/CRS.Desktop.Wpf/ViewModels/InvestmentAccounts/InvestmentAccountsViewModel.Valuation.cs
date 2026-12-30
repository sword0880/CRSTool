using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Infrastructure;

namespace CRS.DesktopClient.ViewModels;

public sealed record CombinedHolding(string Symbol,string Currency,string Quantity,string Native,string Report,
    string Weight,string Accounts,string Period,string Note);
public sealed record ValuationRateRow(string Date,string Pair,string Rate,string Source);

public partial class InvestmentAccountsViewModel
{
    private AccountPreferences preferences=new();
    private InvestmentRate[] cached=[];
    private string draftSource="手工";
    public string[] Currencies { get; } = ["CNY","HKD","USD"];
    [ObservableProperty] private string currency="CNY";
    [ObservableProperty] private string valuationHint="", securities="—";
    [ObservableProperty] private CombinedHolding[] combined=[];
    [ObservableProperty] private ValuationRateRow[] rates=[];
    [ObservableProperty] private DateOnly[] rateDates=[];
    [ObservableProperty] private DateOnly? rateDate;
    [ObservableProperty] private string usd="",hkd="";
    [ObservableProperty] private AccountChoice[] fileAccounts=[],apiAccounts=[];
    [ObservableProperty] private AccountChoice? fileAccount,apiAccount;
    [ObservableProperty] private DateTime? historyFrom,historyTo;
    [ObservableProperty] private string search="";
    [ObservableProperty] private string tradeCount="";
    public bool CanLink => FileAccounts.Length>0 && ApiAccounts.Length>2;
    partial void OnCurrencyChanged(string value) => Refresh();
    partial void OnHistoryFromChanged(DateTime? value) => ResetOrderFocus();
    partial void OnHistoryToChanged(DateTime? value) => ResetOrderFocus();
    partial void OnSearchChanged(string value) => ResetOrderFocus();
    partial void OnRateDateChanged(DateOnly? value) => ResetRateDraft();
    partial void OnUsdChanged(string value) => draftSource="手工";
    partial void OnHkdChanged(string value) => draftSource="手工";
    partial void OnFileAccountChanged(AccountChoice? value)
    {
        if (value==null) { ApiAccount=null; return; }
        var key=preferences.FileLinks.GetValueOrDefault(saved[value.Index].Key);
        ApiAccount=ApiAccounts.FirstOrDefault(a=>a.Index>=0 && saved[a.Index].Key==key)
            ?? ApiAccounts.FirstOrDefault(a=>a.Index==(key==null?-1:-2));
    }

    private void UpdateOptions()
    {
        RateDates=saved.Select(x=>x.To).Distinct().OrderDescending().ToArray();
        RateDate=RateDates.Length>0 ? RateDates[0] : null;
        ResetRateDraft();
        AccountChoice[] For(string source)=>saved.Select((a,i)=>new AccountChoice(a.Label,i)).Where(x=>saved[x.Index].Source==source).ToArray();
        FileAccount=null;
        FileAccounts=For("年度 XLSX");
        ApiAccounts=[new("待核对 · 暂不合计",-1),new("已确认是独立账户",-2),..For("富途 API")];
        FileAccount=FileAccounts.FirstOrDefault();
        OnPropertyChanged(nameof(CanLink));
    }

    private async Task LoadRatesAsync(AccountSnapshot[] accounts,CancellationToken token)
    {
        if (performance==null || accounts.Length==0) return;
        try
        {
            var dates=accounts.Select(a=>a.To).Distinct().ToArray();
            var rates=await performance.ReadCachedValuationRatesAsync(dates,token);
            token.ThrowIfCancellationRequested();
            // 绩效可沿用前一交易日。账户中心只取来源日期与资产日期完全相同的报价。
            cached=rates.Where(r=>r.Source.RowIdentity==r.Date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture))
                .Select(r=>new InvestmentRate(r.Date,r.From,r.To,r.Rate,"本机中间价")).ToArray();
        }
        catch (Exception) when (!token.IsCancellationRequested) { cached=[]; }
    }

    private void ResetRateDraft()
    {
        var day=preferences.Rates.Where(r=>r.Date==RateDate).ToArray();
        string Edit(string from)=>day.FirstOrDefault(r=>r.From==from)?.Rate.ToString(CultureInfo.InvariantCulture)??"";
        Usd=Edit("USD");
        Hkd=Edit("HKD");
        draftSource=day.FirstOrDefault()?.Source??"手工";
    }

    [RelayCommand]
    private Task DownloadRatesAsync()=>Run(async token=>
    {
        if (RateDate is not {} day) throw new CrsException("请先读取账户。");
        Status="正在查询指定日期的公开汇率…";
        var quotes=await AccountReports.DownloadRatesAsync(day,token);
        token.ThrowIfCancellationRequested();
        Usd=quotes.Single(x=>x.From=="USD").Rate.ToString(CultureInfo.InvariantCulture);
        Hkd=quotes.Single(x=>x.From=="HKD").Rate.ToString(CultureInfo.InvariantCulture);
        draftSource="Yahoo Finance";
        Status="已取得两组当日汇率，请核对后保存。";
    });

    [RelayCommand]
    private Task SaveRatesAsync()=>Run(async token=>
    {
        var next=preferences.Rates.Where(r=>r.Date!=RateDate).ToList();
        void Parse(string from,string text)
        {
            if (RateDate is not {} day || string.IsNullOrWhiteSpace(text)) return;
            if (!decimal.TryParse(text.Trim(),NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number) ||
                number is <0.000001m or >1000000m) throw new CrsException("请输入有效的正数汇率，用小数点分隔。");
            next.Add(new(day,from,"CNY",number,draftSource));
        }
        Parse("USD",Usd);
        Parse("HKD",Hkd);
        await SaveOptionsAsync(preferences with { Currency=Currency,Rates=next.ToArray() },token);
        Status="已保存报告币种和估值设置。";
    });

    [RelayCommand]
    private Task LinkAsync()=>Run(async token=>
    {
        if (FileAccount==null || ApiAccount==null) return;
        var links=new Dictionary<string,string>(preferences.FileLinks);
        var key=saved[FileAccount.Index].Key;
        links.Remove(key);
        if (ApiAccount.Index==-2) links[key]=key;
        if (ApiAccount.Index>=0)
        {
            var api=saved[ApiAccount.Index].Key;
            if (links.ContainsValue(api)) throw new CrsException("该 API 账户已关联另一份年报账户，请先解除原关联。");
            links[key]=api;
        }
        await SaveOptionsAsync(preferences with { FileLinks=links },token);
        Scope=Scopes.FirstOrDefault();
        Status="已更新富途账户关系。原始快照可在账户范围中分别查看。";
    });

    private async Task SaveOptionsAsync(AccountPreferences next,CancellationToken token)
    {
        await vault!.SaveAccountPreferencesAsync(next,token);
        token.ThrowIfCancellationRequested();
        preferences=next;
        Refresh();
    }

    [RelayCommand]
    private void ClearHistoryFilter() { HistoryFrom=HistoryTo=null; Search=""; ResetOrderFocus(); }

    private bool Matches(AccountLine line)
    {
        if (!line.Symbol.Contains(Search.Trim(),StringComparison.OrdinalIgnoreCase)) return false;
        var day=AccountPortfolio.EventDate(line);
        return (HistoryFrom==null || day>=DateOnly.FromDateTime(HistoryFrom.Value)) &&
            (HistoryTo==null || day<=DateOnly.FromDateTime(HistoryTo.Value));
    }

    private void Refresh()
    {
        var scope=Scope is { Index:>=0 } selected && selected.Index<saved.Length
            ? new AccountScopeResult([saved[selected.Index]],0,0) : AccountPortfolio.Combine(saved,preferences);
        var accounts=scope.Accounts;
        var fx=new AccountValuation(Currency,preferences.Rates.Concat(cached).Concat(saved.SelectMany(x=>x.Rates??[])));
        var details=accounts.SelectMany(a=>a.Lines.Select((line,i)=>(a,line,i))).ToArray();
        RefreshSettlements(accounts);
        var dates=accounts.Select(x=>x.To).Distinct().Order().ToArray();
        var partial=scope.Unconfirmed>0 || dates.Length>1;
        var net=AccountValuation.Total(accounts.Select(a=>fx.Convert(a.To,a.Currency,a.NetAssets)));
        AccountTotal CashFor(AccountSnapshot a)=>AccountValuation.Total(a.Lines.Where(l=>l.Section=="余额")
            .Select(l=>fx.Convert(a.To,l.Currency,l.Value)).DefaultIfEmpty(null));
        var balances=accounts.Select(CashFor).ToArray();
        var cash=AccountValuation.Total(balances.Select(x=>x.Amount));
        var holdings=fx.Holdings(accounts,net with { Complete=net.Complete && !partial });
        var securitiesTotal=AccountValuation.Total(details.Where(x=>x.line.Section=="持仓")
            .Select(x=>fx.Convert(x.a.To,x.line.Currency,x.line.Value)));
        string Show(AccountTotal total,bool incomplete=false)=>Format(total.Amount,Currency)+
            (total.Amount!=null && (!total.Complete || incomplete)?"（小计）":"");
        Net=Show(net,partial);
        Cash=Show(cash,partial || balances.Any(x=>!x.Complete));
        Securities=Show(securitiesTotal,partial || accounts.Any(a=>a.Coverage.Contains("缺持仓") || a.Coverage.Contains("持仓 SUMMARY")));
        Count=$"{accounts.Length} 个账户 · {holdings.Length} 项持仓 · {details.Count(x=>x.line.Section=="成交")} 笔成交";
        var notes=new List<string>();
        var differences=RefreshQuantities();
        if (differences>0) notes.Add($"富途有 {differences} 组数量差异，详见「数量核对」");
        if (dates.Length>1) notes.Add($"资产日期 {dates.First():yyyy-MM-dd} 至 {dates.Last():yyyy-MM-dd}，跨日仅列小计");
        if (scope.Unconfirmed>0) notes.Add($"{scope.Unconfirmed} 个年报账户待关联，暂未合计");
        if (scope.Linked>0) notes.Add($"{scope.Linked} 个富途账户已关联，重叠年度采用年报");
        if (accounts.Length>0 && !net.Complete) notes.Add("净值或汇率不全");
        if (accounts.Length>0 && (!securitiesTotal.Complete && holdings.Length>0)) notes.Add("持仓市值或汇率不全");
        ValuationHint=notes.Count==0 ? "按资产日折算 · 缺失项显示 — · 历史成交保留来源币种和时间" : string.Join(" · ",notes);
        Combined=holdings.Select(h=>new CombinedHolding(h.Symbol,h.Currency,Format(h.Quantity),Format(h.NativeValue),
            Format(h.ReportValue,Currency),h.Weight==null?"—":Hidden?"••••":h.Weight.Value.ToString("P2"),
            string.Join(" / ",h.Accounts),h.Earliest==h.Latest?$"{h.Latest:yyyy-MM-dd}":$"{h.Earliest:yyyy-MM-dd} 至 {h.Latest:yyyy-MM-dd}",h.Note)).ToArray();
        Rates=RateDates.SelectMany(date=>Currencies.Where(from=>from!=Currency).Select(from=>
        {
            var quote=fx.Resolve(date,from);
            return new ValuationRateRow(date.ToString("yyyy-MM-dd"),from+" → "+Currency,
                quote.Rate?.ToString("0.########",CultureInfo.InvariantCulture)??"—",quote.Source);
        })).ToArray();
        static string HistoryPeriod(AccountSnapshot account)
        {
            var days=account.Lines.Where(AccountHistory.IsEvent).Select(AccountPortfolio.EventDate).OfType<DateOnly>().ToArray();
            return days.Length==0 ? "—" : $"{days.Min():yyyy-MM-dd} 至 {days.Max():yyyy-MM-dd}";
        }
        Overview=accounts.Select((a,i)=>new AccountOverview(a.Label,a.Source,$"{a.From:yyyy-MM-dd} 至 {a.To:yyyy-MM-dd}",
            Format(a.NetAssets,a.Currency),string.Join(" / ",a.Lines.Where(l=>l.Section=="余额").Select(l=>Format(l.Value,l.Currency)).DefaultIfEmpty("—")),
            $"{Rows(a,"持仓")} / {Rows(a,"成交")} / {Rows(a,"流水")}",a.Coverage,a.Received.ToLocalTime().ToString("MM-dd HH:mm"),
            Format(fx.Convert(a.To,a.Currency,a.NetAssets),Currency),Show(balances[i]),HistoryPeriod(a),
            a.Sync is {} sync?string.Join("、",sync.Windows.Select(w=>w.ToString()))+
                (a.Source.StartsWith("富途")?$"（另至 {sync.Checked.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}）":"")
                :a.Source=="年度 XLSX"?"文件导入":"未记录")).ToArray();
        AccountDetail[] Lines(string section)=>details.Where(x=>x.line.Section==section)
            .OrderByDescending(x=>x.line.Time,StringComparer.Ordinal).ThenBy(x=>x.a.Key,StringComparer.Ordinal)
            .Select(x=>new AccountDetail(x.a.Label,x.line.Symbol,x.line.Kind,x.line.Currency==""?"—":x.line.Currency,
                Format(x.line.Quantity),Format(x.line.Price),Format(section=="成交" && x.line.Value is {} total ? Math.Abs(total) : x.line.Value),
                Format(x.line.Cost),x.line.Time??"",Format(x.line.Commission,x.line.CommissionCurrency),
                section=="持仓"?Format(fx.Convert(x.a.To,x.line.Currency,x.line.Value),Currency):"",x.line.Origin??x.a.Source,
                Settlement:section=="流水"?SettlementLabel(x.a.Key,x.i):"")).ToArray();
        Positions=Lines("持仓"); Movements=Lines("流水");
        RefreshTrades(accounts);
        OnPropertyChanged(nameof(Empty));
    }
}
