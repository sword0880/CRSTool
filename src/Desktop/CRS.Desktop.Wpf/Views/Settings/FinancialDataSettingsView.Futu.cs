using System.Diagnostics;
using System.Windows;
using CRS.Common.Net;
using CRS.Worker.Ipc;

namespace CRS.DesktopClient.Views.Settings;

public partial class FinancialDataSettingsView
{
    private FutuSettings? futu;
    private bool queryingFutu;
    internal bool FutuReady => futu != null && !queryingFutu;

    private async void FutuVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        FutuAppKey.Clear();
        if (FutuPane.IsVisible) await UpdateFutuAsync();
    }

    private async void RefreshFutu(object sender, RoutedEventArgs e) => await UpdateFutuAsync();

    private async void GenerateFutu(object sender, RoutedEventArgs e)
    {
        if (futu is not null) await UpdateFutuAsync(new(futu.Configuration.Revision, Generate:true));
    }

    private void CopyFutu(object sender, RoutedEventArgs e)
    {
        if (futu?.PublicKey is not {Length: > 0} pem) return;
        try { Clipboard.SetText(pem); FutuDetail.Text = "已复制公钥，请在富途控制台创建 AppKey。"; }
        catch (System.Runtime.InteropServices.ExternalException) { FutuDetail.Text = "剪贴板忙，请稍后重试。"; }
    }

    private void OpenFutu(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://open.futunn.com/zh-cn/dashboard") { UseShellExecute=true }); }
        catch (System.ComponentModel.Win32Exception) { FutuDetail.Text = "请在浏览器打开 https://open.futunn.com/zh-cn/dashboard"; }
    }

    private async void SaveFutu(object sender, RoutedEventArgs e)
    {
        if (futu is null) return;
        if (FutuEnabled.IsChecked == true && !futu.Configuration.HasKey && string.IsNullOrWhiteSpace(FutuAppKey.Password))
        {
            FutuDetail.Text = "请填写登记公钥后取得的 AppKey ID。";
            return;
        }
        await UpdateFutuAsync(new(futu.Configuration.Revision, FutuEnabled.IsChecked == true, FutuAppKey.Password));
    }

    private async void ClearFutu(object sender, RoutedEventArgs e)
    {
        if (futu is null || MessageBox.Show(Window.GetWindow(this),
            "将删除本机富途 AppKey 和签名私钥。重新接入需要重新登记公钥。确认清除？",
            "清除富途配置", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await UpdateFutuAsync(new(futu.Configuration.Revision, Clear:true));
    }

    private async void TestFutu(object sender, RoutedEventArgs e) => await UpdateFutuAsync(query:true);
    private async void QueryFutu(object sender, RoutedEventArgs e) => await UpdateFutuAsync(query:true, code:FutuCode.Text.Trim().ToUpperInvariant());

    private async Task UpdateFutuAsync(FutuEdit? edit=null, bool query=false, string? code=null)
    {
        if (queryingFutu) return;
        if (query && (FutuAppKey.Password.Length != 0 || FutuEnabled.IsChecked != futu?.Configuration.Enabled))
        {
            FutuDetail.Text = "请先保存更改，再使用新配置查询。";
            return;
        }
        queryingFutu = true;
        FutuPane.IsEnabled = false;
        FutuAppKey.Clear();
        FutuStatus.Text = query ? "正在请求富途行情…" : "正在同步 Worker 配置…";
        FutuDetail.Text = FutuMessage.Text = "";
        try
        {
            var result = query ? await gateway.QueryFutuAsync(code) : null;
            var saved = edit is null ? await gateway.ReadFutuAsync() : await gateway.SaveFutuAsync(edit);
            if (query && saved.Configuration.Revision != futu?.Configuration.Revision) result = new("ConfigurationChanged");
            futu = saved;
            var config = saved.Configuration;
            var hasPair = saved.PublicKey.Length > 0;
            FutuEnabled.IsChecked = config.Enabled;
            FutuKeyLabel.Text = config.HasKey ? "AppKey ID   ••••••••   留空保留原值" : "AppKey ID";
            CopyKey.Visibility = hasPair ? Visibility.Visible : Visibility.Collapsed;
            GenerateKey.Visibility = hasPair ? Visibility.Collapsed : Visibility.Visible;
            FutuEnabled.IsEnabled = FutuAppKey.IsEnabled = FutuClear.IsEnabled = FutuSave.IsEnabled = hasPair;
            GenerateKey.IsEnabled = CopyKey.IsEnabled = true;
            FutuTest.IsEnabled = FutuQuote.IsEnabled = config.Enabled && config.HasKey;
            var last = config.LastSuccess?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
            FutuStatus.Text = DescribeFutu(result?.Status ?? config.Status);
            FutuDetail.Text = !hasPair ? "先生成公钥，再到富途控制台登记。"
                : !config.HasKey ? "公钥已生成。复制公钥并登记后，填写 AppKey ID 并启用。"
                : $"最近成功  {last}";
            if (result?.Permissions is { } p)
                FutuDetail.Text = $"港股  {p.HongKong}     美股  {p.UnitedStates}     订阅上限  {p.SubscriptionLimit}     历史 K 线上限  {p.HistoryLimit}";
            if (result?.Snapshot is { } q)
                FutuMessage.Text = $"{q.Code}    {q.Price:0.####}   {(q.Suspended ? "停牌" : "")}    快照时间（本机）  {q.Updated?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "未知"}";
            else if (code != null) FutuMessage.Text = FutuStatus.Text;
        }
        catch (Exception ex) when (ex is System.IO.InvalidDataException or BackgroundServiceException or System.Text.Json.JsonException)
        {
            futu = null;
            FutuStatus.Text = ex.Message switch
            {
                "Forbidden" => "请以管理员身份运行 CRS",
                "InvalidSettings" => "请刷新后核对 AppKey ID 与启用状态",
                _ => "操作失败，请确认 Worker 版本和管理员权限后刷新"
            };
            FutuSave.IsEnabled = FutuClear.IsEnabled = GenerateKey.IsEnabled = CopyKey.IsEnabled = false;
            FutuTest.IsEnabled = FutuQuote.IsEnabled = false;
        }
        finally { queryingFutu = false; FutuPane.IsEnabled = true; }
    }

    private static string DescribeFutu(string status) => status switch
    {
        "Connected" => "已连接", "Disabled" => "已停用", "NotConfigured" => "尚未配置",
        "NotTested" => "已保存，待测试", "PermissionDenied" => "未获行情授权，请核对 OpenAPI 及市场权限",
        "RateLimited" => "请求受限，请稍后重试", "QuotaUnavailable" => "富途额度服务暂不可用",
        "AuthorizationFailed" => "认证失败，请核对 AppKey、公钥及系统时间",
        "InvalidSymbol" => "请核对证券代码，如 HK.00700 或 US.AAPL",
        "ConfigurationChanged" => "配置已更改，请重新查询", "NoData" => "未返回可用快照",
        "Suspended" => "标的停牌，暂无报价", "InvalidResponse" => "富途返回的数据格式异常",
        _ => "暂时无法访问富途"
    };
}
