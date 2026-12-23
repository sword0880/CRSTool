using System.Windows.Controls;
using System.Windows.Threading;
using CRS.DesktopClient.ViewModels;
namespace CRS.DesktopClient.Views.Pages;
/// <summary>状态页只绑定宿主健康快照，不注册业务任务或访问存储。</summary>
public partial class WorkerStatusPage:UserControl
{
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(30) };
    public WorkerStatusPage()
    {
        InitializeComponent();
        refresh.Tick += (_, _) =>
        {
            if (DataContext is BackgroundServiceViewModel model && !model.IsCheckingService &&
                model.RefreshServiceStatusCommand.CanExecute(null))
                model.RefreshServiceStatusCommand.Execute(null);
        };
        Loaded += (_, _) => refresh.Start();
        Unloaded += (_, _) => refresh.Stop();
    }
}
