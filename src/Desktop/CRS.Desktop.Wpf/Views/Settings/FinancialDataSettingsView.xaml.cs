using CRS.Worker.Ipc;
using System.Windows;
using System.Windows.Controls;
using CRS.Common.Net;
using CRS.DesktopClient.Services;
namespace CRS.DesktopClient.Views.Settings;
public partial class FinancialDataSettingsView : UserControl
{
    private readonly WorkerFinancialDataGateway gateway;
    private FinancialDataSettings settings=new(false,false,0,"WorkerUnavailable",null);
    private bool busy;
    public FinancialDataSettingsView() : this(new WorkerFinancialDataGateway()) { }
    internal FinancialDataSettingsView(WorkerFinancialDataGateway gateway)
    {
        this.gateway = gateway;
        InitializeComponent();
        SetSourceAvailability(false);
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
    // 配置读取失败时无法确认已保存密钥或修订号，刷新入口仍须可用。
    private void SetSourceAvailability(bool available)
    {
        SaveSource.IsEnabled = TestSource.IsEnabled = available;
        EnabledBox.IsEnabled = KeyBox.IsEnabled = ClearBox.IsEnabled = available;
        if (!available)
        {
            EnabledBox.IsChecked = null;
            ClearBox.IsChecked = false;
            KeyStatus.Text = "密钥状态未确认";
            StatusText.Text = "无法读取配置，请检查 Worker 连接、版本及管理员权限后刷新。";
        }
    }

    private async Task RunAsync(Func<Task<FinancialDataSettings>> work)
    {
        if(busy)return;
        busy=true;Buttons.IsEnabled=false;
        EnabledBox.IsEnabled = KeyBox.IsEnabled = ClearBox.IsEnabled = false;
        StatusText.Text = "正在等待 Worker 响应…";
        try
        {
            settings=await work();
            SetSourceAvailability(settings.Status != "WorkerUnavailable");
            if (settings.Status == "WorkerUnavailable") return;
            EnabledBox.IsChecked=settings.Enabled;
            KeyStatus.Text=settings.HasKey?"已配置 ••••••••":"尚未配置";
            StatusText.Text=$"状态：{settings.Status}；最近成功：{settings.LastSuccess?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")??"—"}";
        }
        catch(Exception error) when(error is System.IO.InvalidDataException or CRS.Worker.Ipc.BackgroundServiceException or System.Text.Json.JsonException)
        {
            SetSourceAvailability(false);
            StatusText.Text="操作结果未确认，请检查 Worker 连接和管理员权限后刷新配置。";
        }
        finally {busy=false;Buttons.IsEnabled=true;}
    }
}
