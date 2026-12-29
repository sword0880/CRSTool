using System.IO;
using System.Windows;
using System.Windows.Controls;
using CRS.Application;
using CRS.DesktopClient.Views;
using CRS.DesktopClient.Views.Pages;
using CRS.DesktopClient.Views.Settings;
using CRS.DesktopClient.ViewModels;
using CRS.Infrastructure;

internal static partial class WorkspaceWindowChecks
{
    internal static async Task AccountsAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var vault = new VaultInteractionChecks.FakeVault();
        await vault.CompleteEnrollmentAsync(true);
        var shell = new ShellViewModel(new WorkspaceCases(),new SilentInteraction(),new SettingsViewChecks.Settings(),vault);
        var window = new MainWindow(shell,startWorkspace:false){Width=1280,Height=800,ShowActivated=false};
        window.Show();
        try
        {
            if (!window.Navigate("accounts")) throw new Exception("无法打开投资账户");
            await Task.Delay(500);
            var page = Find<InvestmentAccountsPage>(window) ?? throw new Exception("账户页面未加载");
            var vm=shell.Accounts;
            var ibkr=(await AccountReports.FileAsync("tests/fixtures/ibkr_activity.xml",default)).Single();
            var futu=await AccountReports.FileAsync("tests/fixtures/futu_performance.xlsx",default);
            if (ibkr.Label.Contains("UTEST001") || ibkr.Lines.Count(x=>x.Section=="成交")!=2 ||
                !futu.Any(a=>a.Lines.Any(l=>l.Section=="成交"))) throw new Exception("报表解析异常");
            vm.Display([ibkr,..futu]);
            if (vm.Overview.Length != futu.Length+1 || vm.Trades.Length<=2) throw new Exception("双券商汇总缺失");
            var tabs=(TabControl)page.FindName("Details");
            await Task.Delay(350);
            Capture(window,Path.Combine(directory,"accounts.png"));
            tabs.SelectedItem=page.FindName("HistoryTab");
            window.Width=1040;
            window.Height=700;
            await Task.Delay(400);
            var grid=(DataGrid)page.FindName("TradesGrid");
            if (!grid.IsVisible || grid.Items.Count!=vm.Trades.Length) throw new Exception("交易表格未绑定");
            Capture(window,Path.Combine(directory,"trades.png"));
            vm.Scope=vm.Scopes[1];
            if (vm.Trades.Length!=2 || vm.Movements.Length!=6 || vm.Trades.Any(x=>x.Account!=ibkr.Label))
                throw new Exception("账户过滤错误");
            vm.Hidden=true;
            if (vm.Trades.Any(x=>x.Quantity!="••••" || x.Price!="••••") || grid.ClipboardCopyMode!=DataGridClipboardCopyMode.None)
                throw new Exception("金额遮罩错误");
            var settings = new SettingsWindow(shell.Settings!){ Owner=window,ShowActivated=false };
            shell.Settings!.SelectedSection=shell.Settings.Sections.Single(s=>s.Key=="financial-data");
            settings.SelectAccount("IBKR");
            settings.Show();
            await Task.Delay(450);
            var financial=(FinancialDataSettingsView)settings.FindName("FinancialDataSection");
            var input=(PasswordBox)financial.FindName("IbkrToken");
            var query=(TextBox)financial.FindName("IbkrQuery");
            if (!input.IsVisible) throw new Exception("IBKR 设置不可见");
            query.Text="123456";
            input.Password="testtoken123456";
            var save=(Button)financial.FindName("IbkrSave");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(350);
            if (input.Password.Length!=0 || vault.IbkrFlexCredential?.QueryId!="123456" || shell.Import.QueryId!="123456")
                throw new Exception("IBKR 设置未同步导入");
            Capture(settings,Path.Combine(directory,"ibkr.png"));
            settings.Close();
            window.PrepareLock();
            if (vm.Trades.Length!=0 || vm.Overview.Length!=0 || vm.Scopes.Length!=0) throw new Exception("锁定后残留");
            Console.WriteLine("PASS 投资账户双券商文件、WPF 汇总与成交、账户筛选、金额遮罩、IBKR 设置与锁定清理");
        }
        finally { window.PrepareLock(); window.Close(); }
    }
}
