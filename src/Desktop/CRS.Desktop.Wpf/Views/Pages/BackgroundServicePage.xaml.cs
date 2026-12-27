using System.Globalization;
using System.Windows.Data;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CRS.DesktopClient.ViewModels;
using CRS.Worker.Abstractions;
namespace CRS.DesktopClient.Views.Pages;
/// <summary>后台服务视图只绑定 DTO，不打开服务数据库或构建后台作业。</summary>
public partial class BackgroundServicePage : UserControl
{
    private readonly BackgroundServiceViewModel model;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(3) };

    public BackgroundServicePage(BackgroundServiceViewModel model)
    {
        this.model = model;
        InitializeComponent(); DataContext = model;
        TaskCenterTabs.SelectedItem = CurrentTasksTab;
        refresh.Tick += async (_, _) =>
        {
            if (TaskCenterTabs.SelectedItem == CurrentTasksTab) await model.RefreshTaskActivityAsync();
            else if (TaskCenterTabs.SelectedItem == ServicePlansTab) await model.RefreshManualRunAsync();
        };
        Loaded += (_, _) => ActivateSelectedTab();
        Unloaded+=(_,_)=>refresh.Stop();
        TaskCenterTabs.SelectionChanged+=(_,e)=>
        {
            if (e.Source == TaskCenterTabs) ActivateSelectedTab();
        };
    }
    public void ShowCurrentTasks() => SelectTab(CurrentTasksTab);
    public void ShowServicePlans() => SelectTab(ServicePlansTab);
    public void ShowRecentExecutions() => SelectTab(ExecutionHistoryTab);
    public void ShowServiceStatus() => SelectTab(ServiceStatusTab);

    private void SelectTab(TabItem tab)
    {
        if (TaskCenterTabs.SelectedItem == tab) ActivateSelectedTab();
        else TaskCenterTabs.SelectedItem = tab;
    }

    private void ActivateSelectedTab()
    {
        if (!IsLoaded) return;
        if (TaskCenterTabs.SelectedItem == CurrentTasksTab)
        {
            refresh.Start();
            _ = model.RefreshTaskActivityAsync();
            return;
        }

        refresh.Stop();
        if (TaskCenterTabs.SelectedItem == ServiceStatusTab)
            _ = model.OpenServiceStatusAsync();
        else if (TaskCenterTabs.SelectedItem == ServicePlansTab)
        {
            refresh.Start();
            if (!model.Busy) _ = model.RefreshCommand.ExecuteAsync(null);
        }
        else if (TaskCenterTabs.SelectedItem == ExecutionHistoryTab)
            _ = model.LoadHistoryOptionsAsync();
    }
    private void OnPlanDoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.OriginalSource is DependencyObject origin && ItemsControl.ContainerFromElement(PlansGrid,origin) is DataGridRow {Item:ServicePlanItem plan})OpenPlan(plan);
    }
    private async void OnAddPlan(object sender, RoutedEventArgs e)
    {
        var options = await model.ReadPluginPlanOptionsAsync();
        if (options is null || model.Lifetime.IsCancellationRequested || !IsLoaded) return;
        var owner = Window.GetWindow(this);
        var picker = new PluginPlanPickerWindow(options, model.Lifetime) { Owner = owner };
        if (picker.ShowDialog() == true && picker.SelectedPlan is { } plan && !model.Lifetime.IsCancellationRequested)
            new ScheduleEditWindow(new(model, plan)) { Owner = owner }.ShowDialog();
    }
    private void OnPlanKeyDown(object sender,KeyEventArgs e)
    {if(e.Key==Key.Enter && PlansGrid.SelectedItem is ServicePlanItem plan){e.Handled=true;OpenPlan(plan);}}
    private void OpenPlan(ServicePlanItem plan)
    {
        var parent=(BackgroundServiceViewModel)DataContext;
        if(parent.Lifetime.IsCancellationRequested || parent.Busy)return;
        if(plan.IsMaintenance)new MaintenancePlanWindow(plan,parent.Lifetime){Owner=Window.GetWindow(this)}.ShowDialog();
        else new ScheduleEditWindow(new(parent,plan.Job!)){Owner=Window.GetWindow(this)}.ShowDialog();
    }
    // 只响应实际数据行，双击表头、滚动条或空白处不能误开上次选择的日志。
    private void OnHistoryDoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.OriginalSource is DependencyObject origin && ItemsControl.ContainerFromElement(HistoryGrid,origin) is DataGridRow {Item:ExecutionRecord record})OpenLog(record);
    }
    private void OnHistoryKeyDown(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter && HistoryGrid.SelectedItem is ExecutionRecord record){e.Handled=true;OpenLog(record);}
    }
    private void OnViewLog(object sender,RoutedEventArgs e)
    {if(HistoryGrid.SelectedItem is ExecutionRecord record)OpenLog(record);}
    private void OpenLog(ExecutionRecord record)
    {
        var model=((BackgroundServiceViewModel)DataContext).CreateExecutionLog(record);
        if(model.Lifetime.IsCancellationRequested){model.Dispose();return;}
        new ExecutionLogWindow(model){Owner=Window.GetWindow(this)}.ShowDialog();
    }
}

/// <summary>目录异步返回或历史任务已经下线时保留原编号。</summary>
public sealed class HistoryTaskNameConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type type, object parameter, CultureInfo culture)
    {
        if(values[0] is not ExecutionRecord record)return "";
        return values[1] is IReadOnlyDictionary<(string,string),string> names
            && names.TryGetValue((record.PluginId,record.JobId),out var name) ? name : record.JobId;
    }
    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture)=>throw new NotSupportedException();
}

public sealed class HistoryResultConverter : IValueConverter
{
    public object Convert(object value, Type type, object parameter, CultureInfo culture)=>
        value is string result ? ExecutionLogViewModel.ResultLabel(result) : "";
    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture)=>throw new NotSupportedException();
}
