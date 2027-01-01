using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static class WatchPaneChecks
{
    internal static void Run(string assemblyPath, string directory)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Inspect(assemblyPath, directory); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new InvalidOperationException("侧栏验收失败", failure);
    }

    private static void Inspect(string assemblyPath, string directory)
    {
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var resources = app.Resources.MergedDictionaries;
        resources.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Light });
        resources.Add(new Wpf.Ui.Markup.ControlsDictionary());
        foreach (var name in new[] { "BrandPalette", "SharedStyles" })
            resources.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/CRS.Desktop.Wpf;component/Styles/{name}.xaml") });

        // 使用真实的插件视图。预检窗口不加载业务，已取消的会话也不能发出任何请求。
        var assembly = Assembly.LoadFrom(Path.GetFullPath(assemblyPath));
        Type PluginType(string name) => assembly.GetType("CRS.Plugins.XueqiuWatch.Wpf." + name, true)!;
        var client = Activator.CreateInstance(PluginType("WorkerWatchClient"), true);
        var page = (UserControl)Activator.CreateInstance(PluginType("WatchPage"),
            BindingFlags.Instance | BindingFlags.NonPublic, null, [client, new CancellationToken(true)], null)!;
        var window = new Window { Width=1100, Height=720, ShowActivated=false, ShowInTaskbar=false, Opacity=0, Content=page };
        window.Show();
        page.IsEnabled = true;
        Directory.CreateDirectory(directory);
        T Get<T>(string name) where T:class => (T)page.FindName(name);
        void Snapshot(string name)
        {
            window.UpdateLayout();
            var image = new RenderTargetBitmap((int)page.ActualWidth,(int)page.ActualHeight,96,96,PixelFormats.Pbgra32);
            image.Render(page);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(directory,name+".png"));
            png.Save(file);
        }
        foreach (var kind in new[] { "Stock", "Portfolio" })
        {
            if (kind=="Portfolio")
            {
                Get<TabControl>("ViewTabs").SelectedItem=Get<TabItem>("PortfolioTab");
                Get<Grid>("StockView").Visibility=Visibility.Collapsed;
                Get<Grid>("PortfolioView").Visibility=Visibility.Visible;
            }
            window.UpdateLayout();
            var toggle = Get<Button>("Toggle"+kind+"sButton");
            var content = Get<FrameworkElement>(kind+"PaneContent");
            var search = Get<TextBox>(kind+"Search");
            var detail = Get<FrameworkElement>(kind=="Stock" ? "DetailPane" : "PortfolioPane");
            search.Text="合成筛选";
            var before=detail.ActualWidth;
            Snapshot(kind+"-open");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Snapshot(kind+"-closed");
            if (content.IsVisible || !toggle.IsVisible || !toggle.Focusable || detail.ActualWidth<=before+100 ||
                !AutomationProperties.GetName(toggle).StartsWith("展开"))
                throw new Exception(kind+" 收起后正文未扩展或缺少入口");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            if (!content.IsVisible || search.Text!="合成筛选" || Math.Abs(detail.ActualWidth-before)>1 ||
                !AutomationProperties.GetName(toggle).StartsWith("收起"))
                throw new Exception(kind+" 展开后丢失筛选或尺寸");
            window.Width=640;
            Snapshot(kind+"-narrow");
            window.Width=1100;
            window.UpdateLayout();
        }
        window.Close();
        Console.WriteLine("PASS 两个侧栏展开、收起、宽度、筛选和可访问名称");
    }
}
