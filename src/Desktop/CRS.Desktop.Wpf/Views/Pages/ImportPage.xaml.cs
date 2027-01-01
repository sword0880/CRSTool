using System.Windows.Controls;
using CRS.DesktopClient.ViewModels;
namespace CRS.DesktopClient.Views.Pages;
/// <summary>绑定ImportPage页面模型，业务行为由应用用例负责。</summary>
public partial class ImportPage : Page
{
    public ImportPage(ShellViewModel shell)
    {
        InitializeComponent(); DataContext = shell.Import;
        // 下载结束（成功、失败或取消）后清空密码框，令牌不留在界面控件里。
        Loaded += (_, _) => shell.Import.TokenCleared += FlexToken.Clear;
        Unloaded += (_, _) =>
        {
            shell.Import.TokenCleared -= FlexToken.Clear;
            FlexToken.Clear();
        };
    }
    private void OnPasswordChanged(object sender, System.Windows.RoutedEventArgs e) => ((ImportViewModel)DataContext).Token = ((PasswordBox)sender).Password;
}
