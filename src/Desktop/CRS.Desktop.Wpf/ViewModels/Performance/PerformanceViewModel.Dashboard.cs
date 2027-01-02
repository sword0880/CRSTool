using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Domain.Performance;
using CRS.Application.Performance;

namespace CRS.DesktopClient.ViewModels;

public partial class PerformanceViewModel
{
    // 概览只保留日期和币种分组，避免把账户别名或原始金额绑定到隐藏控件。
    private sealed record SnapshotRow(PerformanceAccountOverviewTotal Total, string Coverage);
    private SnapshotRow[] dashboardTotals = [];
    private DashboardReturn? dashboardReturn;
    public string DashboardYield => dashboardReturn?.Rate is { } rate
        ? dashboardRevealed ? $"年初至今 · 精确 TWR {rate:P2}" : "年初至今 · 精确 TWR ••••••"
        : "年初至今 · 暂无正式收益率";
    public string DashboardPeriod => dashboardReturn?.Period ?? "";
    public string DashboardProblem => dashboardReturn?.Problem ?? "账户资料未确认";
    private bool dashboardRevealed;
    private int dashboardRead;
    [ObservableProperty] private string dashboardCoverage = "暂无账户快照";

    public bool DashboardRevealed => dashboardRevealed;
    public string DashboardAction => dashboardRevealed ? "隐藏金额" : "显示金额";
    // 只把当前允许显示的文本交给模板，隐藏时不向可视树传递原始快照。
    public sealed record DashboardFigureRow(string Period, string AssetsLabel, string Assets, string CashLabel, string Cash);
    public DashboardFigureRow[] DashboardRows => dashboardTotals.Select(row =>
    {
        var t = row.Total;
        string Amount(decimal? value, int count) => value.HasValue
            ? dashboardRevealed ? value.Value.ToString("N2") : "••••••"
            : count == 0 ? "暂无数据" : "金额超出范围";
        return new DashboardFigureRow($"{t.Currency} · {t.Date:yyyy-MM-dd} · {row.Coverage}",
            $"净资产（{t.NetAssetAccounts} 户）", Amount(t.NetAssets, t.NetAssetAccounts),
            $"现金（{t.CashAccounts} 户）", Amount(t.Cash, t.CashAccounts));
    }).ToArray();

    public string DashboardFigures => dashboardTotals.Length == 0 ? "暂无可确认的净资产或现金" :
        string.Join("\n", DashboardRows.Select(row => $"{row.Period}  {row.AssetsLabel} {row.Assets}   {row.CashLabel} {row.Cash}"));

    private bool DashboardIsCurrent(int read, CancellationToken cancellation) =>
        !closed && !cancellation.IsCancellationRequested && read == dashboardRead;

    private void ApplyDashboard(PerformanceData data, IReadOnlyDictionary<string, PerformanceAccountValuation> latest, DateOnly today)
    {
        var rows = latest.Values.Select(v => new PerformanceAccountOverviewRow("", "", v.Date, v.Currency, v.NetAssets, v.Cash)
        {
            CashByCurrency = v.CashByCurrency, NetAssetsByCurrency = v.NetAssetsByCurrency
        }).ToArray();
        // 只选每种币的最新可确认日期。较早账户只计入覆盖差异，不用旧值补齐新一期。
        var byCurrency = rows.SelectMany(row => PerformanceAccountOverviewTotal.Amounts(row)
                .Select(a => (a.Currency, a.Date)).Distinct())
            .GroupBy(a => a.Currency, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g =>
            {
                var latestDate = g.Max(a => a.Date);
                return (Latest: latestDate, Count: g.Count(), SameDay: g.Count(a => a.Date == latestDate));
            }, StringComparer.Ordinal);
        dashboardTotals = PerformanceAccountOverviewTotal.FromAccounts(rows)
            .Where(t => t.Date == byCurrency[t.Currency].Latest)
            .Select(t =>
            {
                var expected = byCurrency[t.Currency].Count;
                var sameDay = byCurrency[t.Currency].SameDay;
                var days = today.DayNumber - t.Date.DayNumber;
                var age = days == 0 ? "今日" : $"距今 {days} 天";
                var scope = sameDay == expected ? $"同日 {sameDay} 户" : $"同日 {sameDay}/{expected} 户，未含早期快照";
                return new SnapshotRow(t, $"{age} · {scope}");
            }).ToArray();
        var covered = rows.Count(r => r.HasAmounts);
        DashboardCoverage = $"有金额快照 {covered}/{data.Accounts.Length} 个账户 · 各币种分别取最新日末" +
            (covered < data.Accounts.Length ? $" · {data.Accounts.Length - covered} 户缺少可确认金额" : "");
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

    internal void HideDashboardAmounts()
    {
        if (!dashboardRevealed) return;
        dashboardRevealed = false;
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
        OnPropertyChanged(nameof(DashboardRevealed));
        OnPropertyChanged(nameof(DashboardFigures));
        OnPropertyChanged(nameof(DashboardRows));
        ToggleDashboardAmountsCommand.NotifyCanExecuteChanged();
    }
}
