using CommunityToolkit.Mvvm.ComponentModel;

namespace CRS.DesktopClient.ViewModels;

public sealed record SettlementRow(string Account,string Symbol,string Side,string Time,string Result,string Reason,
    string Gross,string Fee,string Expected,string Actual,string Difference,string Source,string Evidence,bool NeedsReview)
{
    public override string ToString() => Result;
}

public partial class InvestmentAccountsViewModel
{
    private AccountSnapshot[] scopedAccounts=[];
    private Dictionary<string,AccountReconciliation> settlements=[];
    private readonly Dictionary<(string,int),string> settlementLabels=[];
    private readonly HashSet<(string,string)> orderKeys=[];
    private SettlementRow[] allSettlements=[];
    [ObservableProperty] private SettlementRow[] settlementRows=[];
    [ObservableProperty] private SettlementRow? selectedSettlement;
    [ObservableProperty] private bool reviewOnly;
    [ObservableProperty] private string settlementSearch="",settlementSummary="";

    partial void OnReviewOnlyChanged(bool value) => FilterSettlements();
    partial void OnSettlementSearchChanged(string value) => FilterSettlements();
    private string SettlementLabel(string key,int index) =>
        settlementLabels.GetValueOrDefault((key,index),"—");

    private void FilterSettlements()
    {
        SelectedSettlement=null;
        var scope=allSettlements.Where(x=>x.Symbol.Contains(SettlementSearch.Trim(),StringComparison.OrdinalIgnoreCase)).ToArray();
        SettlementRows=ReviewOnly ? scope.Where(x=>x.NeedsReview).ToArray() : scope;
        SettlementSummary=closed?"":$"流水匹配 {scope.Count(x=>x.Result=="已匹配")} · 报表相符 {scope.Count(x=>x.Result=="报表相符")} · 待核 {scope.Count(x=>x.NeedsReview)}";
    }

    private void RefreshSettlements(AccountSnapshot[] accounts)
    {
        scopedAccounts=accounts;
        settlementLabels.Clear();
        orderKeys.Clear();
        settlements=accounts.ToDictionary(a=>a.Key,AccountReconciliation.Calculate);
        var rows=new List<SettlementRow>();
        foreach (var account in accounts)
        {
            foreach (var fee in account.OrderFees??[]) orderKeys.Add((account.Key,fee.OrderKey));
            var result=settlements[account.Key];
            foreach (var check in result.Checks)
            {
                var ids=check.Trades.Concat(check.Cash).ToArray();
                var first=account.Lines[ids[0]];
                var source=string.Join(" / ",ids.Select(i=>account.Lines[i].Origin??account.Source).Distinct());
                foreach (var i in ids) settlementLabels[(account.Key,i)]=check.Status;
                var estimated=check.Trades.Any(i=>result.Fills[i]?.Allocated==true);
                string Display(decimal? value) => Format(value,check.Currency);
                string Evidence(int i)
                {
                    var line=account.Lines[i];
                    var fill=result.Fills[i];
                    return line.Section=="流水" ? $"{line.Time}  {line.Kind}  {Format(line.Value,line.Currency)}" :
                        $"{line.Time}  {line.Kind}  {Format(line.Quantity)} × {Format(line.Price)}"+
                        (fill==null?"":$"  {(fill.Allocated?"估算费用":"费用含税")} {Format(fill.Fee,fill.Currency)}");
                }
                var evidence=string.Join(Environment.NewLine,ids.Select(Evidence));
                var actual=check.Cash.Any(i=>account.Lines[i].Currency=="") ? Format(check.Actual) : Display(check.Actual);
                var difference=check.Status=="币种待核" ? "—" : Display(check.Difference);
                rows.Add(new(account.Label,first.Symbol,first.Kind,first.Time??"",check.Status,check.Reason,
                    Display(check.Gross),(estimated?"按单 ":"")+Display(check.Fees),Display(check.Expected),
                    (check.ReportOnly?"报表 ":"")+actual,difference,source,evidence,check.NeedsReview));
            }
        }
        allSettlements=rows.OrderByDescending(x=>x.Time,StringComparer.Ordinal).ToArray();
        FilterSettlements();
    }
}
