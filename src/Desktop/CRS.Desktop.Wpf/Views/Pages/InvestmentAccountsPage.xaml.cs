using System.Windows;
using System.Windows.Controls;
using CRS.DesktopClient.ViewModels;

namespace CRS.DesktopClient.Views.Pages;

public partial class InvestmentAccountsPage : Page
{
    public InvestmentAccountsPage(ShellViewModel shell)
    {
        InitializeComponent();
        // 账户模型跨页面复用，绑定前和离开时都收起金额，刷新与切换账户沿用本次选择。
        shell.Accounts.Hidden = true;
        DataContext = shell.Accounts;
        Unloaded += (_,_) => shell.Accounts.Hidden = true;
        Loaded += async (_,_) => await shell.Accounts.OpenAsync();
    }
    private void OpenManagement(object sender,RoutedEventArgs e)
    {
        ManageAccounts.ContextMenu.PlacementTarget = ManageAccounts;
        ManageAccounts.ContextMenu.IsOpen = true;
    }
    private void Configure(object sender,RoutedEventArgs e) =>
        (Window.GetWindow(this) as MainWindow)?.OpenSettings((string)((MenuItem)sender).Tag);
    private async void Remove(object sender,RoutedEventArgs e)
    {
        var model = (InvestmentAccountsViewModel)DataContext;
        if (model.HasAccount && MessageBox.Show(Window.GetWindow(this),"从当前保险库移除 "+model.Scope!.Label+" 的快照、历史成交及流水？不影响原件、税务、绩效和连接配置。",
            "移除快照",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
            await model.RemoveAsync();
    }
}
