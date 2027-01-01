using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Domain.Performance;
using CRS.Application.Performance;

namespace CRS.DesktopClient.ViewModels;

public partial class PerformanceViewModel
{
    // 概览只保留日期和币种分组，避免把账户别名或原始金额绑定到隐藏控件。
    private PerformanceAccountOverviewTotal[] dashboardTotals = [];
    private DashboardReturn? dashboardReturn;
    public string DashboardYield => dashboardReturn?.Rate is { } rate
        ? dashboardRevealed ? $"年初至今 · 精确 TWR {rate:P2}" : "年初至今 · 精确 TWR ••••••"
        : "年初至今 · 暂无正式收益率";
    public string DashboardPeriod => dashboardReturn?.Period ?? "";
    public string DashboardProblem => dashboardReturn?.Problem ?? "账户资料未确认";
    private bool dashboardRevealed;
    private int dashboardRead;
    [ObservableProperty] private string dashboardCoverage = "暂无账户快照";

    public string DashboardAction => dashboardRevealed ? "隐藏金额" : "显示金额";
    public string DashboardFigures => dashboardTotals.Length == 0 ? "暂无可确认的净资产或现金" :
        string.Join("\n", dashboardTotals.Take(3).Select(t =>
            $"{t.Date:yyyy-MM-dd}  {t.Currency}  " + (dashboardRevealed
                ? $"净资产 {t.NetAssetsDisplay}   现金 {t.CashDisplay}"
                : "净资产 ••••••   现金 ••••••")));

    private bool DashboardIsCurrent(int read, CancellationToken cancellation) =>
        !closed && !cancellation.IsCancellationRequested && read == dashboardRead;

    private void ApplyDashboard(PerformanceData data, IReadOnlyDictionary<string, PerformanceAccountValuation> latest)
    {
        var rows = latest.Values.Select(v => new PerformanceAccountOverviewRow("", "", v.Date, v.Currency, v.NetAssets, v.Cash)
        {
            CashByCurrency = v.CashByCurrency, NetAssetsByCurrency = v.NetAssetsByCurrency
        }).ToArray();
        dashboardTotals = PerformanceAccountOverviewTotal.FromAccounts(rows);
        var covered = rows.Count(r => r.HasAmounts);
        DashboardCoverage = $"有金额快照 {covered}/{data.Accounts.Length} 个账户 · 按日期和币种分列" +
            (dashboardTotals.Length > 3 ? $" · 仅列最近 3 组，共 {dashboardTotals.Length} 组" : "");
        NotifyDashboard();
        var brokers = data.Accounts.GroupBy(a => BrokerName(a.Broker))
            .OrderBy(g => g.Key, StringComparer.CurrentCulture)
            .Select(g => $"{g.Key} {g.Count()} 个");
        AccountBrokerSummary = data.Accounts.Length == 0 ? "暂无证券账户，导入券商资料后会显示在这里。"
            : $"共 {data.Accounts.Length} 个账户 · {string.Join(" · ", brokers)}";
    }

    private bool HasDashboardFigures() => !closed && (dashboardTotals.Length > 0 || dashboardReturn?.Rate != null);

    [RelayCommand(CanExecute = nameof(HasDashboardFigures))]
    private void ToggleDashboardAmounts()
    {
        if (!HasDashboardFigures()) return;
        dashboardRevealed = !dashboardRevealed;
        NotifyDashboard();
    }

    internal void ResetDashboard()
    {
        dashboardRead++;
        dashboardRevealed = false;
        dashboardTotals = [];
        dashboardReturn = null;
        DashboardCoverage = "暂无账户快照";
        NotifyDashboard();
    }

    private void NotifyDashboard()
    {
        OnPropertyChanged(nameof(DashboardYield));
        OnPropertyChanged(nameof(DashboardPeriod));
        OnPropertyChanged(nameof(DashboardProblem));
        OnPropertyChanged(nameof(DashboardAction));
        OnPropertyChanged(nameof(DashboardFigures));
        ToggleDashboardAmountsCommand.NotifyCanExecuteChanged();
    }
}
