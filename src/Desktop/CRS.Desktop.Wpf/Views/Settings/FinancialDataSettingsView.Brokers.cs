using System.Windows;
using System.Windows.Controls;
using CRS.DesktopClient.ViewModels;
using CRS.Application.Abstractions;
using CRS.Infrastructure;
using CRS.Worker.Ipc;

namespace CRS.DesktopClient.Views.Settings;

public partial class FinancialDataSettingsView
{
    private CancellationTokenSource? brokerTask;
    private FutuSettings? personal;
    internal void SelectAccount(string provider) => Providers.SelectedIndex = provider=="IBKR" ? 3 : 2;

    private void ClearBrokerInputs()
    {
        brokerTask?.Cancel();
        IbkrToken.Clear();
        TradeKey.Clear();
    }

    private async Task BrokerAsync(FrameworkElement pane, TextBlock status, Func<CancellationToken,Task<string>> work)
    {
        brokerTask?.Cancel();
        using var running = brokerTask = new();
        pane.IsEnabled = false;
        status.Text = "正在处理…";
        try
        {
            var message = await work(running.Token);
            if (!running.IsCancellationRequested) status.Text = message;
        }
        catch (Exception error)
        {
            if (!running.IsCancellationRequested) status.Text = error is CrsException ? error.Message :
                "操作失败，请检查本机服务版本、管理员权限和工作区解锁状态。";
        }
        finally
        {
            if (brokerTask==running) brokerTask=null;
            pane.IsEnabled=true;
        }
    }

    private IVaultService Vault => (DataContext as SettingsViewModel)?.AccountVault is { IsUnlocked:true } vault
        ? vault : throw new CrsException("请先解锁个人保险库。");

    private void LoadIbkr()
    {
        var saved = Vault.IbkrFlexCredential;
        IbkrQuery.Text = saved?.QueryId ?? "";
        IbkrExpiry.SelectedDate = saved?.DeclaredExpiry?.ToDateTime(TimeOnly.MinValue);
        IbkrState.Text = saved?.Status(DateOnly.FromDateTime(DateTime.Today)) switch
        {
            null => "尚未配置",
            { Expired:true } => "声明到期日已过，请在门户重新生成令牌",
            { ExpiresSoon:true } => "令牌将在 14 天内到期，请及时替换",
            _ => "已保存 · 令牌不会回显"
        };
    }
    private void IbkrVisibility(object sender,DependencyPropertyChangedEventArgs e)
    {
        if (!IbkrPane.IsVisible) { ClearBrokerInputs(); IbkrQuery.Clear(); IbkrStatus.Text=""; return; }
        try { LoadIbkr(); }
        catch { IbkrState.Text="请解锁个人保险库后重试。"; }
    }
    private async void SaveIbkr(object sender,RoutedEventArgs e) => await UpdateIbkr(false,false);
    private async void TestIbkr(object sender,RoutedEventArgs e) => await UpdateIbkr(true,false);
    private async void DeleteIbkr(object sender,RoutedEventArgs e)
    {
        if (Confirm("清除本机 IBKR 配置？数据导入也会停止使用此令牌。门户中的令牌仍有效。")) await UpdateIbkr(false,true);
    }
    private Task UpdateIbkr(bool test,bool clear) => BrokerAsync(IbkrPane,IbkrStatus,async token =>
    {
        var typed = IbkrToken.Password.Trim();
        IbkrToken.Clear();
        var vault = Vault;
        var edit = new IbkrFlexEdit(IbkrQuery.Text,typed.Length==0?null:typed,
            IbkrExpiry.SelectedDate is {} day ? DateOnly.FromDateTime(day) : null,clear);
        if (test)
        {
            var secret = edit.Token ?? vault.IbkrFlexCredential?.Token ?? throw new CrsException("请填写服务令牌。");
            var reports = await AccountReports.DownloadAsync(new(edit.QueryId,secret,edit.DeclaredExpiry,DateTimeOffset.Now),token);
            return $"已读取 {reports.Length} 份账户报表 · 截至 {reports.Max(x=>x.To):yyyy-MM-dd}。"+
                string.Join(" / ",reports.Select(x=>x.Coverage).Distinct().Take(3));
        }
        await vault.SaveIbkrFlexAsync(edit);
        token.ThrowIfCancellationRequested();
        LoadIbkr();
        ((SettingsViewModel)DataContext).NotifyFlexChanged();
        return clear ? "已清除本机凭证。" : "已保存。可在投资账户中读取 IBKR 报表。";
    });

    private bool Confirm(string text) => MessageBox.Show(Window.GetWindow(this),text,"清除配置",
        MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;

    private async void TradeVisibility(object sender,DependencyPropertyChangedEventArgs e)
    {
        if (TradePane.IsVisible) await UpdateTrade();
        else { ClearBrokerInputs(); TradeConfirmed.IsChecked=false; }
    }
    private async void GenerateTrade(object sender,RoutedEventArgs e) => await UpdateTrade(new(personal?.Configuration.Revision??0,Generate:true));
    private void CopyTrade(object sender,RoutedEventArgs e)
    {
        try { if (personal?.PublicKey is {Length:>0} key) { Clipboard.SetText(key); TradeStatus.Text="公钥已复制，请在富途控制台登记。"; } }
        catch (System.Runtime.InteropServices.ExternalException) { TradeStatus.Text="剪贴板忙，请稍后重试。"; }
    }
    private async void SaveTrade(object sender,RoutedEventArgs e)
    {
        if (personal==null) return;
        if (TradeEnabled.IsChecked==true && TradeConfirmed.IsChecked!=true) { TradeStatus.Text="请先核对只读权限。"; return; }
        await UpdateTrade(new(personal.Configuration.Revision,TradeEnabled.IsChecked==true,TradeKey.Password));
    }
    private async void DeleteTrade(object sender,RoutedEventArgs e)
    {
        if (personal!=null && Confirm("删除本机个人富途 AppKey 和私钥？再次使用时需重新登记公钥。行情配置不受影响。"))
            await UpdateTrade(new(personal.Configuration.Revision,Clear:true));
    }
    private async void TestTrade(object sender,RoutedEventArgs e)
    {
        if (TradeKey.Password.Length>0 || TradeEnabled.IsChecked!=personal?.Configuration.Enabled)
        { TradeStatus.Text="请先保存账户设置。"; return; }
        await BrokerAsync(TradePane,TradeStatus,async token =>
        {
            var list = await gateway.AccountsAsync(new("accounts"),token);
            InvestmentAccountsViewModel.RequireSuccess(list);
            return $"已连接，可读取 {list.Accounts!.Length} 个账户。";
        });
    }
    private Task UpdateTrade(FutuEdit? edit=null) => BrokerAsync(TradePane,TradeStatus,async token =>
    {
        TradeKey.Clear();
        var result = await gateway.PersonalAsync(edit,token);
        token.ThrowIfCancellationRequested();
        personal=result;
        TradeEnabled.IsChecked=personal.Configuration.Enabled;
        TradeConfirmed.IsChecked=false;
        var generated=personal.PublicKey.Length>0;
        CopyPair.IsEnabled=TradeSave.IsEnabled=generated;
        CreatePair.IsEnabled=!generated;
        return personal.Configuration.Enabled?"已启用 · 可测试账户读取":generated?"公钥已生成 · 账户读取未启用":"请先生成独立的账户公钥。";
    });
}
