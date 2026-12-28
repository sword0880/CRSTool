using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;
using CRS.PluginHost;

internal static partial class WorkspaceWindowChecks
{
    // 在隔离存储中加载发行包，使用真正的 UI 线程异常验证主窗体仍能导航。
    internal static async Task PluginFaultAsync(string packageRoot)
    {
        const string id = "crs.xueqiu-watch";
        var storage = Directory.CreateTempSubdirectory("CRS.PluginUiFault-");
        try
        {
            await using var runtime = new PluginRuntime(Path.Combine(packageRoot, "Plugins"), storage.FullName,
                hostVersion: CRS.DesktopClient.Services.DesktopUpdateService.CurrentVersion);
            await runtime.StartAsync();
            foreach (var state in runtime.Statuses)
                Console.WriteLine($"{state.Id} {state.State} {state.Error} {state.Failure}");
            var shell = new ShellViewModel(new WorkspaceCases(), new SilentInteraction());
            var window = new MainWindow(shell, startWorkspace: false) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(MainWindow).GetField("plugins", flags)!.SetValue(window, runtime);
            var isolated = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handle(object sender, DispatcherUnhandledExceptionEventArgs e)
            {
                var plugin = window.IsolatePluginFailure(e.Exception);
                e.Handled = plugin is not null;
                isolated.TrySetResult(plugin);
            }
            window.Show();
            try
            {
                foreach (var page in runtime.Pages)
                    typeof(MainWindow).GetMethod("RegisterHostedPluginNavigation", flags)!.Invoke(window, [page]);
                var nav = (Wpf.Ui.Controls.NavigationView)window.FindName("Navigation");
                var host = (ContentControl)window.FindName("PluginContent");
                void Open(string route) => nav.MenuItems.OfType<Wpf.Ui.Controls.NavigationViewItem>()
                    .Single(x => Equals(x.Tag, route)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Open(id + ":opinions");
                var view = (FrameworkElement)host.Content;
                var selector = ((FrameworkElement)view.FindName("AuthorFilter"));
                var setter = selector.GetType().GetProperty("SelectedIndex")!.SetMethod!.CreateDelegate<Action<int>>(selector);
                Application.Current.DispatcherUnhandledException += Handle;
                _ = window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    selector.GetType().GetProperty("ItemsSource")!.SetValue(selector, null);
                    setter(0);
                }));
                if (await isolated.Task.WaitAsync(TimeSpan.FromSeconds(15)) != id ||
                    runtime.Pages.Any(x => x.PluginId == id) || host.Content is not TextBlock ||
                    runtime.Statuses.Single(x => x.Id == id).State != PluginState.Failed ||
                    nav.MenuItems.OfType<Wpf.Ui.Controls.NavigationViewItem>().Any(x => Equals(x.Tag, id + ":opinions")))
                    throw new Exception("异常插件仍能进入或未提示故障");
                if (!window.Navigate("history")) throw new Exception("内置历史页面不可用");
                Open("crs.national-team:national-team-workspace");
                if (host.Content is not FrameworkElement other || other is TextBlock || other.GetType().Assembly == view.GetType().Assembly)
                    throw new Exception("其他插件不可用");
                Console.WriteLine("PASS 真实插件事件异常经 Dispatcher 到达主窗体，故障页和入口已隔离，历史页和市场研究可用");
            }
            finally
            {
                Application.Current.DispatcherUnhandledException -= Handle;
                window.Close();
                await window.CloseCleanup;
            }
        }
        finally { storage.Delete(true); }
    }
}
