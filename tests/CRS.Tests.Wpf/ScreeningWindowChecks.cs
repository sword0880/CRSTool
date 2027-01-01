using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CRS.Worker.Ipc;

internal static class ScreeningWindowChecks
{
    internal static async Task RunAsync(string path, string directory)
    {
        Directory.CreateDirectory(directory);
        var assembly = Assembly.LoadFrom(Path.GetFullPath(path));
        Type Plugin(string name) => assembly.GetType("CRS.Plugins.EquityResearch.Wpf." + name, true)!;
        var available = false;
        var requests = new List<string>();
        Task<BackgroundResponse> Read(BackgroundRequest request, CancellationToken token)
        {
            using var json = JsonDocument.Parse(request.Payload!);
            var operation = json.RootElement.GetProperty("operation").GetString()!;
            requests.Add(request.Command + "/" + operation);
            return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId,
                available ? "Ok" : "Maintenance", Payload: operation == "GetCoverage" ?
                    """{"version":1,"data":[]}""" : """{"version":1,"data":null}"""));
        }
        var client = Activator.CreateInstance(Plugin("ScreeningClient"),
            (Func<BackgroundRequest, CancellationToken, Task<BackgroundResponse>>)Read)!;
        var page = (UserControl)Activator.CreateInstance(Plugin("ScreeningPage"), client, CancellationToken.None)!;
        T View<T>(string name) where T : FrameworkElement => (T)page.FindName(name);
        var window = new Window { Content=page, Width=1040, Height=640, ShowActivated=false, ShowInTaskbar=false, Opacity=0 };
        page.Background = (System.Windows.Media.Brush)page.FindResource("BrandCanvasBrush");
        window.Show();
        await window.Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var tabs = View<TabControl>("Sections");
        tabs.SelectedItem = View<TabItem>("PortfolioTab");
        window.UpdateLayout();
        var hint = View<TextBlock>("PortfolioHint");
        var status = View<TextBlock>("Status");
        var refresh = View<Button>("Refresh");
        var market = View<ListBox>("Market");
        void CheckFailure()
        {
            if (!hint.IsVisible || !hint.Text.Contains("尚未读取") || hint.Text.Contains("暂无") || !status.Text.Contains("维护") ||
                !refresh.IsEnabled || View<Button>("Export").IsEnabled || View<FrameworkElement>("Filters").IsEnabled)
                throw new Exception($"读取失败反馈异常 {hint.Text} / {status.Text}");
        }
        WorkspaceWindowChecks.Capture(window, Path.Combine(directory, "initial.png"));
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window, directory, "maintenance", CheckFailure);
        available = true;
        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        tabs.SelectedIndex = 0;
        window.UpdateLayout();
        if (!View<TextBlock>("Empty").Text.Contains("暂无筛选记录") || !status.Text.Contains("尚未生成") || !hint.Text.Contains("暂无 A 股筛选记录"))
            throw new Exception("恢复后未区分空记录");
        window.Width=1280;
        window.Height=800;
        await window.Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        WorkspaceWindowChecks.Capture(window, Path.Combine(directory, "empty.png"));
        available = false;
        tabs.SelectedItem = View<TabItem>("PortfolioTab");
        market.SelectedIndex = 1;
        window.UpdateLayout();
        CheckFailure();
        available = true;
        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!hint.Text.Contains("港股筛选批次") || !status.Text.Contains("尚无港股数据") || !requests.SequenceEqual(new[] {
            "QueryPlugin/GetRun", "QueryPlugin/GetRun", "QueryPlugin/GetCoverage",
            "QueryPlugin/GetHongKong", "QueryPlugin/GetHongKong" }))
            throw new Exception($"{status.Text} / {string.Join(",",requests)}");
        window.Close();
        Console.WriteLine("PASS A 股和港股读取失败、恢复及只读请求序列");
    }
}
