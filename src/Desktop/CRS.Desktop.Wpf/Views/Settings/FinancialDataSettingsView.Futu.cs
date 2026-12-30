using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using CRS.DesktopClient.ViewModels;
using CRS.Common.Net;
using CRS.Worker.Ipc;

namespace CRS.DesktopClient.Views.Settings;

public partial class FinancialDataSettingsView
{
    private FutuConnection? futu;
    private bool queryingFutu;
    internal bool FutuReady => futu != null && !queryingFutu;

    private async void FutuVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        FutuAppKey.Clear();
        if (FutuPane.IsVisible) await UpdateFutuAsync();
        else { brokerTask?.Cancel(); TradeStatus.Text = FutuMessage.Text = ""; }
    }

    private async void RefreshFutu(object sender, RoutedEventArgs e) => await UpdateFutuAsync();

    private async void GenerateFutu(object sender, RoutedEventArgs e)
    {
        if (futu is not null) await UpdateFutuAsync(new(new(futu.Quote.Configuration.Revision, Generate:true),
            futu.Account.Configuration.Revision,false));
    }

    private FutuSettings? SelectedFutu => futu switch
    {
        null => null,
        { NeedsChoice:true } => KeyChoice.SelectedIndex switch { 1 => futu.Quote, 2 => futu.Account, _ => null },
        _ => futu.Quote.PublicKey.Length>0 ? futu.Quote : futu.Account
    };

    private void ChangeKeyChoice(object sender, SelectionChangedEventArgs e)
    {
        FutuAppKey.Clear();
        UpdateKeyControls();
    }

    private void UpdateKeyControls()
    {
        var selected = SelectedFutu;
        var editable = futu is { OtherOwner:false };
        FutuKeyLabel.Text = selected?.Configuration.HasKey==true ? "AppKey ID   ••••••••   留空保留原值" : "AppKey ID";
        FutuEnabled.IsEnabled = TradeEnabled.IsEnabled = FutuAppKey.IsEnabled = FutuSave.IsEnabled =
            CopyKey.IsEnabled = editable && selected?.PublicKey.Length>0;
        GenerateKey.IsEnabled = FutuClear.IsEnabled = editable;
    }

    private void CopyFutu(object sender, RoutedEventArgs e)
    {
        if (SelectedFutu?.PublicKey is not {Length: > 0} pem) return;
        try { Clipboard.SetText(pem); FutuDetail.Text = "公钥已复制，请到富途控制台核对或登记。"; }
        catch (System.Runtime.InteropServices.ExternalException) { FutuDetail.Text = "剪贴板忙，请稍后重试。"; }
    }

    private void OpenFutu(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://open.futunn.com/zh-cn/dashboard") { UseShellExecute=true }); }
        catch (System.ComponentModel.Win32Exception) { FutuDetail.Text = "请在浏览器打开 https://open.futunn.com/zh-cn/dashboard"; }
    }

    private async void SaveFutu(object sender, RoutedEventArgs e)
    {
        if (futu is null || SelectedFutu is not {} selected) return;
        var quote = FutuEnabled.IsChecked==true;
        var account = TradeEnabled.IsChecked==true;
        var typed = FutuAppKey.Password.Trim();
        if ((quote || account) && !selected.Configuration.HasKey && typed.Length==0)
        {
            FutuDetail.Text = "请填写登记公钥后取得的 AppKey ID。";
            return;
        }
        var prompt = "";
        if (futu.NeedsChoice)
            prompt = $"将保留{(KeyChoice.SelectedIndex==2?"账户":"行情")}公钥，删除另一套本机凭据。请确认所选公钥已在富途登记。";
        if (account && (!futu.Shared || !futu.Account.Configuration.Enabled || typed.Length>0))
            prompt += "允许当前 Windows 用户通过此 AppKey 只读访问富途账户、持仓和交易记录？请仅授予读取权限。";
        if (prompt.Length>0 && MessageBox.Show(Window.GetWindow(this),prompt,"确认富途设置",
            MessageBoxButton.OKCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel)!=MessageBoxResult.OK) return;
        await UpdateFutuAsync(new(new(futu.Quote.Configuration.Revision,quote,typed),
            futu.Account.Configuration.Revision,account,AccountConfirmed:account,
            UseAccountKey:futu.NeedsChoice ? KeyChoice.SelectedIndex==2 : null));
    }

    private async void ClearFutu(object sender, RoutedEventArgs e)
    {
        if (futu is null || !Confirm("将删除本机富途行情和当前用户账户的 AppKey 与签名私钥，两项读取都会停用。重新接入需重新登记公钥。确认清除？")) return;
        await UpdateFutuAsync(new(new(futu.Quote.Configuration.Revision,Clear:true),futu.Account.Configuration.Revision,false));
    }

    private bool HasFutuChanges() => FutuAppKey.Password.Length!=0 || FutuEnabled.IsChecked!=futu?.Quote.Configuration.Enabled ||
        TradeEnabled.IsChecked!=futu?.Account.Configuration.Enabled || (futu?.NeedsChoice==true && KeyChoice.SelectedIndex>0);

    private async void TestTrade(object sender, RoutedEventArgs e)
    {
        if (HasFutuChanges()) { TradeStatus.Text="请先保存更改，再测试账户读取。"; return; }
        await BrokerAsync(FutuPane,TradeStatus,async token =>
        {
            var list=await gateway.AccountsAsync(new("accounts"),token);
            InvestmentAccountsViewModel.RequireSuccess(list);
            return list.Accounts is { Length:>0 } accounts ? $"可读取 {accounts.Length} 个富途账户。" : "没有可读取的富途账户，请检查授权范围。";
        });
    }

    private async void TestFutu(object sender, RoutedEventArgs e) => await UpdateFutuAsync(query:true);
    private async void QueryFutu(object sender, RoutedEventArgs e) => await UpdateFutuAsync(query:true, code:FutuCode.Text.Trim().ToUpperInvariant());

    private async Task UpdateFutuAsync(FutuConnectionEdit? edit=null, bool query=false, string? code=null)
    {
        if (queryingFutu) return;
        if (query && HasFutuChanges())
        {
            FutuDetail.Text = "请先保存更改，再使用新配置查询。";
            return;
        }
        queryingFutu = true;
        FutuPane.IsEnabled = false;
        FutuAppKey.Clear();
        FutuStatus.Text = query ? "正在请求富途行情…" : "正在同步 Worker 配置…";
        FutuDetail.Text = FutuMessage.Text = TradeStatus.Text = "";
        try
        {
            var result = query ? await gateway.QueryFutuAsync(code) : null;
            var saved = await gateway.ConnectionAsync(edit);
            if (query && saved.Quote.Configuration.Revision != futu?.Quote.Configuration.Revision) result = new("ConfigurationChanged");
            futu = saved;
            var config = saved.Quote.Configuration;
            var account = saved.Account.Configuration;
            var hasPair = saved.Quote.PublicKey.Length>0 || saved.Account.PublicKey.Length>0;
            FutuEnabled.IsChecked = config.Enabled;
            TradeEnabled.IsChecked = account.Enabled;
            CopyKey.Visibility = FutuClear.Visibility = hasPair ? Visibility.Visible : Visibility.Collapsed;
            GenerateKey.Visibility = hasPair ? Visibility.Collapsed : Visibility.Visible;
            KeyChoicePanel.Visibility = saved.NeedsChoice && !saved.OtherOwner ? Visibility.Visible : Visibility.Collapsed;
            // 两套旧凭据都存在时不预选，方便对照控制台中的公钥。
            if (saved.NeedsChoice)
            {
                KeyChoice.ItemsSource = new[] { "请选择要保留的公钥", "原行情公钥"+KeyFragment(saved.Quote), "原账户公钥"+KeyFragment(saved.Account) };
                KeyChoice.SelectedIndex = 0;
            }
            UpdateKeyControls();
            FutuTest.IsEnabled = FutuQuote.IsEnabled = config.Enabled && config.HasKey;
            TradeTest.IsEnabled = account.Enabled && account.HasKey;
            FutuStatus.Text = $"行情 · {DescribeFutu(result?.Status ?? config.Status)}     账户只读 · {(account.Enabled?"已启用":"未启用")}";
            FutuDetail.Text = saved.OtherOwner ? "此配置由另一位 Windows 用户管理。"
                : !hasPair ? "先生成公钥，再到富途控制台登记。"
                : saved.NeedsChoice ? "合并前，测试仍使用各自已保存的配置。"
                : SelectedFutu?.Configuration.HasKey!=true ? "复制公钥并登记后，填写 AppKey ID 并启用。"
                : config.LastSuccess is {} last ? $"最近行情成功  {last.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "AppKey 已保存。";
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
                "Forbidden" => "请以管理员身份运行小财牛",
                "RevisionConflict" => "配置已更改，请刷新后重试",
                "InvalidSettings" => "请刷新后核对 AppKey ID 与启用状态",
                _ => "操作失败，请确认 Worker 版本和管理员权限后刷新"
            };
            UpdateKeyControls();
            FutuTest.IsEnabled = FutuQuote.IsEnabled = TradeTest.IsEnabled = false;
        }
        finally { queryingFutu = false; FutuPane.IsEnabled = true; }
    }

    private static string KeyFragment(FutuSettings key) =>
        key.PublicKey.Split('\n').Select(x=>x.Trim()).LastOrDefault(x=>x.Length>0 && !x.StartsWith("---",StringComparison.Ordinal))
            is {Length:>=18} line ? " …"+line[^18..] : "";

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
