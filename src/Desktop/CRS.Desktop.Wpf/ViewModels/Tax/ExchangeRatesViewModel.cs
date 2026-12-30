using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CRS.DesktopClient.ViewModels;

/// <summary>展示年度汇率和官方报价日期。</summary>
public partial class ExchangeRatesViewModel : ObservableObject
{
    public WorkspaceState State { get; }
    [ObservableProperty] private int year;
    // 页面内保留汇率读取提示，避免空列表看起来像按钮没有响应。
    [ObservableProperty] private string rateStatus = "打开页面时自动读取所选年度的汇率。";
    public ObservableCollection<AppliedRate> Rates { get; } = [];
    public ExchangeRatesViewModel(WorkspaceState state)
    {
        State = state; year = state.Year;
        state.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(state.IsBusy)) RefreshCommand.NotifyCanExecuteChanged(); };
    }
    private int request;
    internal Task PendingRead { get; private set; } = Task.CompletedTask;
    partial void OnYearChanged(int value)
    {
        Rates.Clear();
        RateStatus = $"正在读取 {value} 年汇率……";
        PendingRead = ReadAsync(false, delay: true);
    }
    private bool CanOperate() => State.IsIdle;
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task RefreshAsync() => ReadAsync(true);
    public Task LoadOnOpenAsync() => PendingRead.IsCompleted ? PendingRead = ReadAsync(false) : PendingRead;
    private async Task ReadAsync(bool refresh, bool delay = false)
    {
        var current = ++request;
        var requestedYear = Year;
        if (delay) await Task.Delay(250);
        if (current != request) return;
        if (requestedYear < 2000 || requestedYear > CRS.Timing.BeijingClock.Today.Year)
        {
            RateStatus = $"请选择 2000 至 {CRS.Timing.BeijingClock.Today.Year} 年之间的年度。";
            return;
        }
        await State.WaitForIdleAsync(default);
        if (current != request) return;
        var success = await State.RunAsync(async () =>
        {
            RateStatus = State.Status = $"正在读取 {requestedYear} 年官方汇率……";
            var rows = await State.UseCases.RatesAsync(requestedYear, refresh);
            if (current != request) return;
            Rates.Clear(); foreach (var row in rows) Rates.Add(row);
            RateStatus = State.Status = rows.Count == 0
                ? $"{requestedYear} 年暂无可用汇率。"
                : $"{requestedYear} 年已读取 {rows.Count} 个币种，报价日期和测算口径见下表。";
        });
        // 后台统一处理异常；页面同步显示失败原因，不停留在“正在读取”。
        if (!success && current == request) RateStatus = State.Status;
    }
}
