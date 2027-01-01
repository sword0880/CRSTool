using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CRS.DesktopClient.ViewModels;

public partial class PerformanceViewModel
{
    // 概览只保留日期和币种分组，避免把账户别名或原始金额绑定到隐藏控件。
    private PerformanceAccountOverviewTotal[] dashboardTotals = [];
    private bool dashboardRevealed;
    private int dashboardRead;
    [ObservableProperty] private string dashboardCoverage = "暂无账户快照";

    public string DashboardAction => dashboardRevealed ? "隐藏金额" : "显示金额";
    public string DashboardFigures => dashboardTotals.Length == 0 ? "暂无可确认的净资产或现金" :
        string.Join("\n", dashboardTotals.Take(3).Select(t =>
            $"{t.Date:yyyy-MM-dd}  {t.Currency}  " + (dashboardRevealed
                ? $"净资产 {t.NetAssetsDisplay}   现金 {t.CashDisplay}"
                : "净资产 ••••••   现金 ••••••")));

    private bool HasDashboardFigures() => !closed && dashboardTotals.Length > 0;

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
        DashboardCoverage = "暂无账户快照";
        NotifyDashboard();
    }

    private void NotifyDashboard()
    {
        OnPropertyChanged(nameof(DashboardAction));
        OnPropertyChanged(nameof(DashboardFigures));
        ToggleDashboardAmountsCommand.NotifyCanExecuteChanged();
    }
}
