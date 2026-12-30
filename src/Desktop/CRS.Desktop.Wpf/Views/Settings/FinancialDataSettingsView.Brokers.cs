using System.Windows;
using System.Windows.Controls;
using CRS.DesktopClient.ViewModels;
using CRS.Application.Abstractions;
using CRS.Infrastructure;

namespace CRS.DesktopClient.Views.Settings;

public partial class FinancialDataSettingsView
{
    private CancellationTokenSource? brokerTask;
    internal void SelectAccount(string provider) => Providers.SelectedItem = provider=="IBKR" ? IbkrTab : FutuTab;

    private void ClearBrokerInputs()
    {
        brokerTask?.Cancel();
        IbkrToken.Clear();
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
}
