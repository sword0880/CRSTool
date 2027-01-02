using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;
using CRS.DesktopClient.Views.AI;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

internal static class UtilityDialogChecks
{
    internal static async Task RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        await CheckSelectionAsync(directory);
        await CheckLogAsync(directory);
        foreach (var state in new[] { "first", "daily", "hello", "recovery" })
            await CheckVaultAsync(directory, state);
    }

    private static async Task ShowAsync(Window window)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Opacity = 0;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        ((Panel)window.Content).Background = window.Background;
        window.Show();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static async Task CheckVaultAsync(string directory, string state)
    {
        // 仅预置内存状态，不调用系统认证或磁盘备份。
        using var vault = new VaultInteractionChecks.FakeVault();
        var settings = new VaultInteractionChecks.Settings();
        if (state != "first")
        {
            await vault.CreateAsync(settings.Current.DatabaseDirectory, "synthetic");
            if (state == "hello") await vault.SetLoginMethodAsync(true, "", "");
            vault.LocalAvailable = state != "recovery";
            vault.Lock();
        }
        var model = new VaultViewModel(vault, settings, new SilentInteraction());
        var window = new VaultWindow(model);
        await ShowAsync(window);
        var password = (PasswordBox)window.FindName("PasswordInput");
        var code = (PasswordBox)window.FindName("CodeInput");
        var panel = (StackPanel)window.FindName("DirectoryPanel");
        var primary = state switch
        {
            "first" => (System.Windows.Input.ICommand)model.CreateCommand,
            "daily" => model.VerifyCodeCommand,
            "hello" => model.VerifyWindowsHelloCommand,
            _ => model.UnlockCommand
        };
        var action = WatchEditorChecks.Elements<Button>(window).Single(b => ReferenceEquals(b.Command, primary));
        action.BringIntoView();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window, directory, "vault-" + state, () =>
        {
            if (panel.IsVisible != (state == "first") || password.IsVisible != (state is "first" or "recovery") ||
                code.IsVisible != (state == "daily") || code.MaxLength != 6 ||
                WatchEditorChecks.Elements<TextBlock>(window).Any(t => t.IsVisible && t.Text.Contains("正在读取已保存")) ||
                vault.IsUnlocked || model.ContinueCommand.CanExecute(null))
                throw new Exception(state + " 验证入口或敏感内容可见性异常");
            var blue = window.FindResource("BrandWorkspaceActionBrush");
            // 缩放时窗口可能移到鼠标下方。按实际交互状态精确验色，两种蓝色都计入主操作数。
            var pressed = window.FindResource("BrandWorkspacePressedBrush");
            var expected = action.IsMouseOver || action.IsPressed ? pressed : blue;
            var primaryCount = WatchEditorChecks.Elements<Button>(window).Count(b => b.IsVisible && b.IsEnabled &&
                (Equals(b.Background, blue) || Equals(b.Background, pressed)));
            if (!action.IsEnabled || !action.IsVisible || !Equals(action.Background, expected) || primaryCount != 1)
                throw new Exception($"{state} 身份验证主操作异常 Enabled={action.IsEnabled} Visible={action.IsVisible} Hover={action.IsMouseOver} " +
                    $"Background={action.Background} Expected={expected} Count={primaryCount}");
        });
        if (state == "daily") code.Password = "123456";
        if (password.IsVisible) password.Password = "synthetic";
        if ((state == "daily" && model.Code.Length != 6) || (password.IsVisible && model.Password.Length == 0))
            throw new Exception("模拟输入未到达验证模型");
        if (state == "first")
        {
            await model.CreateCommand.ExecuteAsync(null);
            window.UpdateLayout();
            if (!code.IsVisible || !model.VerifyCodeCommand.CanExecute(null) || model.ContinueCommand.CanExecute(null) ||
                password.IsVisible || password.Password.Length != 0 || model.RecoveryKey.Length == 0)
                throw new Exception("模拟首次设置后验证入口或密钥确认状态异常");
        }
        window.AbortForLock();
        if (code.Password.Length + password.Password.Length + model.Code.Length + model.Password.Length != 0 ||
            vault.IsUnlocked || vault.PasswordUnlocks != 0 || model.RecoveryKey.Length != 0)
            throw new Exception("关闭后存在残留或意外解锁");
    }

    private static async Task CheckSelectionAsync(string directory)
    {
        // 只渲染色块，不读取桌面、剪贴板或会话。
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(Brushes.AliceBlue, null, new Rect(0, 0, 640, 320));
            draw.DrawRectangle(Brushes.LightSteelBlue, null, new Rect(160, 80, 320, 160));
        }
        var image = new RenderTargetBitmap(640, 320, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var crop = new ScreenshotCropWindow(image);
        await ShowAsync(crop);
        var confirm = (Wpf.Ui.Controls.Button)crop.FindName("UseSelection");
        var border = (System.Windows.Shapes.Rectangle)crop.FindName("SelectionBorder");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = crop.GetType();
        void Drag(Point from, Point to)
        {
            type.GetField("start", flags)!.SetValue(crop, from);
            type.GetMethod("UpdateSelection", flags)!.Invoke(crop, [to]);
            type.GetField("start", flags)!.SetValue(crop, null);
            crop.UpdateLayout();
        }
        if (confirm.IsEnabled) throw new Exception("无选区时允许确认");
        await WorkspaceWindowChecks.CheckCompactDpiAsync(crop, directory, "selection", () =>
        {
            var rect = (Rect)type.GetMethod("ImageBounds", flags)!.Invoke(crop, null)!;
            Drag(rect.TopLeft, rect.TopLeft + new Vector(2, 2));
            if (confirm.IsEnabled) throw new Exception("过小选区仍允许确认");
            Drag(rect.BottomRight, new Point(-10, -10));
            if (!confirm.IsEnabled || !border.IsVisible || Math.Abs(border.Width - rect.Width) > 0.1 ||
                Math.Abs(border.Height - rect.Height) > 0.1 || crop.Selection != null ||
                !Equals(border.Stroke, crop.FindResource("BrandWorkspaceActionBrush")) ||
                confirm.Appearance != Wpf.Ui.Controls.ControlAppearance.Primary ||
                !WatchEditorChecks.Elements<Button>(crop).Any(b => b.IsCancel && b.IsVisible))
                throw new Exception("反向选区、确认或取消操作异常");
        });
        crop.Width += 100;
        await crop.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        if (border.IsVisible || confirm.IsEnabled) throw new Exception("缩放后保留了旧选区");
        crop.Close();
    }

    private static async Task CheckLogAsync(string directory)
    {
        using var stop = new CancellationTokenSource();
        using var lifetime = new CancellationTokenSource();
        var fixture = new ExecutionLogViewChecks.FixtureControl();
        var start = fixture.Record.StartedUtc;
        fixture.Record = fixture.Record with
        {
            EndedUtc = start.AddSeconds(91), Result = "Succeeded",
            Progress = Enumerable.Range(1, 90).Select(i => new ExecutionProgressEvent(i, start.AddSeconds(i),
                new("RequestStarted", new(2026, 10, 14), "SSE"))).ToArray()
        };
        var pipe = "CRS.ExecutionLog.Layout." + Guid.NewGuid().ToString("N");
        var server = new BackgroundPipeServer(fixture, pipe).RunAsync(stop.Token);
        using var model = new ExecutionLogViewModel(fixture.Record, new BackgroundPipeClient(pipe), lifetime.Token);
        var dialog = new ExecutionLogWindow(model);
        try
        {
            await ShowAsync(dialog);
            if (model.RefreshCommand.ExecutionTask is { } refresh) await refresh.WaitAsync(TimeSpan.FromSeconds(10));
            var text = (TextBox)dialog.FindName("LogEditor");
            var close = (Button)dialog.FindName("CloseButton");
            await WorkspaceWindowChecks.CheckCompactDpiAsync(dialog, directory, "log", () =>
            {
                var view = (ScrollViewer)text.Template.FindName("PART_ContentHost", text);
                if (!text.IsReadOnly || view.ScrollableHeight <= 0 || !model.Status.Contains("服务采样") ||
                    !close.IsCancel || !close.IsEnabled || !close.IsVisible ||
                    close.TranslatePoint(new Point(), dialog).Y + close.ActualHeight > dialog.ActualHeight ||
                    WatchEditorChecks.Elements<Button>(dialog).Count(b => b.IsVisible &&
                        b.Style == dialog.FindResource("UiPrimaryButton")) != 1)
                    throw new Exception("日志内容、主操作或关闭入口错误");
            });
            var original = text.Text;
            model.Search = "无匹配的合成关键词";
            if (text.Text != "没有符合条件的日志。") throw new Exception("日志筛选未生效");
            model.Search = "";
            if (text.Text != original) throw new Exception("日志清空筛选未恢复");
            lifetime.Cancel();
            await dialog.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (dialog.IsVisible) throw new Exception("结束会话后日志窗口未关闭");
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            stop.Cancel();
            try { await server; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
