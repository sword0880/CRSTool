using CRS.Worker.Ipc;
using System.Windows;
using System.Windows.Controls;
using CRS.Common.Net;
using CRS.DesktopClient.Services;
namespace CRS.DesktopClient.Views.Settings;
public partial class FinancialDataSettingsView : UserControl
{
    private readonly WorkerFinancialDataGateway gateway=new();
    private FinancialDataSettings settings=new(false,false,0,"WorkerUnavailable",null);
    private bool busy;
    public FinancialDataSettingsView()
    {
        InitializeComponent();
        FutuPane.IsVisibleChanged += FutuVisibilityChanged;
        HithinkPane.IsVisibleChanged+=async (_,_)=>{if(HithinkPane.IsVisible) await RunAsync(()=>gateway.ReadSettingsAsync(CancellationToken.None));else ClearInputs();};
        Loaded+=async (_,_)=>{if(HithinkPane.IsVisible) await RunAsync(()=>gateway.ReadSettingsAsync(CancellationToken.None));};
    }
    public void ClearInputs(){ClearBrokerInputs();FutuAppKey.Clear();KeyBox.Clear();ClearBox.IsChecked=false;}
    private async void RefreshClick(object sender,RoutedEventArgs e)=>await RunAsync(()=>gateway.ReadSettingsAsync(CancellationToken.None));
    private async void SaveClick(object sender,RoutedEventArgs e)
    {
        if (settings.Status=="WorkerUnavailable") return;
        var clear=ClearBox.IsChecked==true;
        var edit=new FinancialDataEdit(!clear && EnabledBox.IsChecked==true,settings.Revision,KeyBox.Password,clear);
        ClearInputs();
        await RunAsync(()=>gateway.SaveAsync(edit,CancellationToken.None));
    }
    private async void TestClick(object sender,RoutedEventArgs e)=>await RunAsync(()=>gateway.TestAsync(CancellationToken.None));
    private async Task RunAsync(Func<Task<FinancialDataSettings>> work)
    {
        if(busy)return;
        busy=true;Buttons.IsEnabled=false;
        try
        {
            settings=await work();
            EnabledBox.IsChecked=settings.Enabled;
            KeyStatus.Text=settings.HasKey?"已配置 ••••••••":"尚未配置";
            StatusText.Text=$"状态：{settings.Status}；最近成功：{settings.LastSuccess?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")??"—"}";
        }
        catch(Exception error) when(error is System.IO.InvalidDataException or CRS.Worker.Ipc.BackgroundServiceException or System.Text.Json.JsonException)
        {StatusText.Text="操作失败，请确认 Worker 版本、管理员权限，并刷新配置。";}
        finally {busy=false;Buttons.IsEnabled=true;}
    }
}
