using CommunityToolkit.Mvvm.ComponentModel;

namespace CRS.DesktopClient.ViewModels;

public sealed record QuantityCheckRow(int Index,string Account,string Date,string Category,string Symbol,
    string Currency,string Annual,string Api,string Difference,string Result)
{
    public override string ToString() => Result;
}

public partial class InvestmentAccountsViewModel
{
    private AccountQuantityCheck[] quantityChecks=[];
    private int linkedPairs;
    [ObservableProperty] private QuantityCheckRow[] quantityRows=[];
    [ObservableProperty] private QuantityCheckRow? selectedQuantity;
    [ObservableProperty] private string quantitySearch="",quantitySummary="",quantityReason="",annualEvidence="",apiEvidence="";
    [ObservableProperty] private bool quantityReviewOnly;
    public string[] QuantityTypes { get; }=["全部类型","成交","持仓"];
    [ObservableProperty] private string quantityType="全部类型";

    partial void OnQuantitySearchChanged(string value) => FilterQuantities();
    partial void OnQuantityTypeChanged(string value) => FilterQuantities();
    partial void OnQuantityReviewOnlyChanged(bool value) => FilterQuantities();
    partial void OnSelectedQuantityChanged(QuantityCheckRow? value) => ShowQuantityDetails();

    private int RefreshQuantities()
    {
        var selectedKey=Scope is {Index:>=0} s && s.Index<saved.Length?saved[s.Index].Key:null;
        var apis=saved.Where(a=>a.Source=="富途 API").ToDictionary(a=>a.Key);
        var checks=new List<AccountQuantityCheck>();
        linkedPairs=0;
        foreach (var file in saved.Where(a=>a.Source=="年度 XLSX"))
        {
            if (!preferences.FileLinks.TryGetValue(file.Key,out var key) || !apis.Remove(key,out var api) ||
                selectedKey!=null && selectedKey!=file.Key && selectedKey!=key) continue;
            linkedPairs++;
            checks.AddRange(AccountQuantityReview.Compare(file,api));
        }
        quantityChecks=checks.OrderBy(c=>c.Status=="数量差异"?0:c.NeedsReview?1:2)
            .ThenByDescending(c=>c.Day).ThenBy(c=>c.Symbol,StringComparer.Ordinal).ToArray();
        FilterQuantities();
        return quantityChecks.Count(c=>c.Status=="数量差异");
    }

    // 股数和差额保留 decimal 的小数精度，避免把极小的碎股差异显示为零。
    private string FormatShares(decimal? value) => value==null?"—":Hidden?"••••":
        value.Value.ToString("#,##0.00##########################",System.Globalization.CultureInfo.InvariantCulture);

    private void FilterQuantities()
    {
        var previous=SelectedQuantity;
        SelectedQuantity=null;
        var search=QuantitySearch.Trim();
        var items=Enumerable.Range(0,quantityChecks.Length).Where(i=>
        {
            var c=quantityChecks[i];
            return (QuantityType switch {"成交"=>c.Category!="持仓","持仓"=>c.Category=="持仓",_=>true}) &&
                c.Symbol.Contains(search,StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        var differences=items.Count(i=>quantityChecks[i].Status=="数量差异");
        var pending=items.Count(i=>quantityChecks[i].NeedsReview)-differences;
        QuantitySummary=closed?"":$"差异 {differences} · 其他待核 {pending} · 相符 {items.Length-differences-pending}";
        QuantityRows=items.Where(i=>!QuantityReviewOnly || quantityChecks[i].NeedsReview).Select(i=>
        {
            var c=quantityChecks[i];
            var delta=FormatShares(c.Difference);
            if (!Hidden && c.Difference>0) delta="+"+delta;
            return new QuantityCheckRow(i,c.ApiLabel,c.Day?.ToString("yyyy-MM-dd")??"—",c.Category,c.Symbol,
                c.Currency==""?"—":c.Currency,FormatShares(c.FileQuantity),FormatShares(c.ApiQuantity),delta,c.Status);
        }).ToArray();
        SelectedQuantity=QuantityRows.FirstOrDefault(r=>previous!=null && r.Index==previous.Index &&
            r.Account==previous.Account && r.Symbol==previous.Symbol && r.Category==previous.Category && r.Date==previous.Date)
            ?? QuantityRows.FirstOrDefault();
        if (SelectedQuantity==null) ShowQuantityDetails();
    }

    private void ShowQuantityDetails()
    {
        AnnualEvidence=ApiEvidence="";
        if (closed) { QuantityReason=""; return; }
        if (SelectedQuantity is not {} selected || selected.Index>=quantityChecks.Length)
        {
            QuantityReason=linkedPairs==0?"当前范围没有已关联的富途账户。请在「汇率与关联」确认年报与 API 的对应关系。":
                QuantityRows.Length==0?"当前筛选范围没有可显示的记录。":"选中一行查看两个来源的原始明细。";
            return;
        }
        var check=quantityChecks[selected.Index];
        QuantityReason=check.Reason;
        string Evidence(string source,string label,AccountLine[] rows)
        {
            string Show(AccountLine row) => $"{row.Time??check.Day?.ToString("yyyy-MM-dd")}  {row.Symbol}  {row.Kind}  "+
                FormatShares(row.Quantity)+(row.Price==null?"":" × "+Format(row.Price,row.Currency));
            return $"{source} · {label} · {rows.Length} 条"+Environment.NewLine+
                string.Join(Environment.NewLine,rows.OrderBy(r=>r.Time,StringComparer.Ordinal).Select(Show));
        }
        if (check.FileRows.Length+check.ApiRows.Length==0) return;
        AnnualEvidence=Evidence("年报",check.FileLabel,check.FileRows);
        ApiEvidence=Evidence("API",check.ApiLabel,check.ApiRows);
    }
}
