using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CRS.Common.Net;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.Views.Settings;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

internal sealed class FinancialSourceChecks : IBackgroundControl
{
    private volatile bool available;
    private int writes;

    public Task<BackgroundResponse> HandleAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
    {
        if (request.Command != "GetFinancialDataSettings")
        {
            Interlocked.Increment(ref writes);
            return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "InvalidRequest"));
        }
        return Task.FromResult(available
            ? new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "Ok",
                Payload: JsonSerializer.Serialize(new FinancialDataSettings(true,true,7,"Ready",null)))
            : new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "Unavailable"));
    }

    internal static async Task RunAsync(string directory)
    {
        using var stop = new CancellationTokenSource();
        var fixture = new FinancialSourceChecks();
        var pipe = "CRS.SourceView." + Guid.NewGuid().ToString("N");
        var server = new BackgroundPipeServer(fixture,pipe).RunAsync(stop.Token);
        var view = new FinancialDataSettingsView(new WorkerFinancialDataGateway(new BackgroundPipeClient(pipe)));
        var window = new Window { Width=620, Height=520, ShowActivated=false, ShowInTaskbar=false,
            WindowStyle=WindowStyle.None, ResizeMode=ResizeMode.NoResize,
            Content=new Border { Padding=new Thickness(16), Child=view } };
        try
        {
            window.Show();
            var save = (Button)view.FindName("SaveSource");
            var test = (Button)view.FindName("TestSource");
            var refresh = (Button)view.FindName("RefreshSource");
            var clear = (CheckBox)view.FindName("ClearBox");
            var key = (PasswordBox)view.FindName("KeyBox");
            var state = (TextBlock)view.FindName("KeyStatus");
            var enabled = (CheckBox)view.FindName("EnabledBox");
            async Task WaitAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                do { await Task.Delay(40,timeout.Token); } while (!refresh.IsEnabled);
                window.UpdateLayout();
            }
            void CheckUnavailable()
            {
                if (save.IsEnabled || test.IsEnabled || key.IsEnabled || enabled.IsChecked != null || clear.IsChecked != false ||
                    !refresh.IsEnabled || !state.Text.Contains("未确认"))
                    throw new Exception("读取失败时仍可提交或未标明配置未知");
            }
            await WaitAsync();
            await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,"source-unavailable",CheckUnavailable);
            fixture.available = true;
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync();
            if (!save.IsEnabled || !test.IsEnabled || !key.IsEnabled || key.Password.Length != 0 ||
                enabled.IsChecked != true || !state.Text.Contains("••••"))
                throw new Exception("恢复后操作状态或凭据遮罩错误");
            WorkspaceWindowChecks.Capture(window,Path.Combine(directory,"source-ready.png"));
            key.Password = "synthetic-draft";
            clear.IsChecked = true;
            fixture.available = false;
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync();
            CheckUnavailable();
            view.Visibility = Visibility.Collapsed;
            if (key.Password.Length != 0 || fixture.writes != 0)
                throw new Exception("离页残留凭据或发生读取设置以外的请求");
            Console.WriteLine("PASS 金融数据源不可用、恢复、再次断开、离页清空和只读请求");
        }
        finally
        {
            window.Close();
            stop.Cancel();
            try { await server; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
