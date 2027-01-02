using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using CRS.Plugins.XueqiuWatch.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class PostBrowser : Window
{
    private static string PostStylesScript(string[] selectors) => $$"""
        (() => {
            if (window !== window.top) return;
            if (location.origin !== 'https://xueqiu.com' && location.origin !== 'https://www.xueqiu.com') return;
            const postPath = /^\/[0-9]{1,20}\/[0-9]{1,20}\/?$/;
            const styles = new CSSStyleSheet();
            for (const selector of {{JsonSerializer.Serialize(selectors)}}) {
                try {
                    document.querySelector(selector);
                    styles.insertRule(`${selector} { display: none !important; }`);
                } catch (error) {
                    if (!(error instanceof DOMException && error.name === 'SyntaxError')) throw error;
                }
            }
            const applyStyles = () => {
                const sheets = document.adoptedStyleSheets.filter(sheet => sheet !== styles);
                if (postPath.test(location.pathname)) sheets.push(styles);
                document.adoptedStyleSheets = sheets;
            };
            applyStyles();
            window.navigation?.addEventListener('currententrychange', applyStyles);
        })();
        """;

    private readonly WebView2 browser = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private bool closed;
    private bool ended;

    private static Button NavigationButton(string name, SymbolRegular symbol)
    {
        var button = new Button
        {
            Content = new SymbolIcon { Symbol = symbol, FontSize = 17 },
            ToolTip = name, IsEnabled = false, Width = 32, Height = 32, Padding = new(0)
        };
        button.SetResourceReference(StyleProperty, "UiToolbarIconButton");
        ToolTipService.SetShowOnDisabled(button, true);
        AutomationProperties.SetName(button, name);
        return button;
    }

    private PostBrowser(Window? owner, string url, WorkerWatchClient client, string[] selectors, CancellationToken lifetime)
    {
        if (owner is not null) Owner = owner;
        Title = "雪球原帖 · CRS 内置浏览器";
        Width = Math.Min(1080, SystemParameters.WorkArea.Width * .92);
        Height = Math.Min(780, SystemParameters.WorkArea.Height * .92);
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BrandCanvasBrush");

        var back = NavigationButton("后退", SymbolRegular.ArrowLeft20);
        back.Margin = new(0, 0, 6, 0);
        back.Click += (_, _) => { if (!lifetime.IsCancellationRequested && back.IsEnabled) browser.GoBack(); };
        var reload = NavigationButton("刷新", SymbolRegular.ArrowClockwise20);
        reload.Click += (_, _) => { if (!lifetime.IsCancellationRequested && reload.IsEnabled) browser.Reload(); };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(10, 6, 10, 6) };
        toolbar.Children.Add(back);
        toolbar.Children.Add(reload);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        status.SetResourceReference(StyleProperty, "UiStatusText");
        status.Margin = new(10, 6, 10, 6);

        var panel = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        panel.Children.Add(toolbar);
        panel.Children.Add(status);
        panel.Children.Add(browser);
        Content = panel;

        // 会话可能在页面已打开后结束。只在窗口线程释放浏览器，避免导航回调恢复旧页面。
        void EndSession()
        {
            if (closed || ended) return;
            back.IsEnabled = reload.IsEnabled = false;
            browser.Visibility = Visibility.Collapsed;
            ShowStatus("会话已结束，请关闭窗口后重新打开原帖。");
            ended = true;
            browser.Dispose();
        }
        var registration = lifetime.Register(() => Dispatcher.InvokeAsync(EndSession));
        Loaded += async (_, _) =>
        {
            if (lifetime.IsCancellationRequested)
            {
                EndSession();
                return;
            }
            ShowStatus("正在打开雪球原帖…");
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRS", "WebView2", "Xueqiu"));
                if (closed) return;
                lifetime.ThrowIfCancellationRequested();
                var options = environment.CreateCoreWebView2ControllerOptions();
                options.IsInPrivateModeEnabled = true;
                await browser.EnsureCoreWebView2Async(environment, options);
                if (closed) return;
                lifetime.ThrowIfCancellationRequested();

                var core = browser.CoreWebView2;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                var session = (await client.AskAsync(new("browser-cookie"), lifetime)).BrowserSession;
                if (closed) return;
                lifetime.ThrowIfCancellationRequested();
                ApplyCookies(core.CookieManager, session?.Cookie);
                if (selectors.Length > 0)
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(PostStylesScript(selectors));
                if (closed) return;
                lifetime.ThrowIfCancellationRequested();

                core.HistoryChanged += (_, _) => back.IsEnabled = !lifetime.IsCancellationRequested && core.CanGoBack;
                core.NavigationStarting += (_, e) =>
                {
                    e.Cancel = lifetime.IsCancellationRequested || !IsWebLink(e.Uri);
                    ShowStatus(e.Cancel ? "该链接无法在内置浏览器中打开。" : "正在加载页面…");
                };
                core.NewWindowRequested += (_, e) =>
                {
                    e.Handled = true;
                    if (!lifetime.IsCancellationRequested && e.IsUserInitiated && IsWebLink(e.Uri)) core.Navigate(e.Uri);
                };
                core.NavigationCompleted += (_, e) =>
                {
                    if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                        ShowStatus(e.IsSuccess ? "" : "页面加载失败，请检查网络后刷新。");
                };
                reload.IsEnabled = true;
                core.Navigate(url);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                EndSession();
            }
            catch (WebView2RuntimeNotFoundException)
            {
                if (!closed) ShowStatus("请安装 Microsoft Edge WebView2 Runtime，然后重新打开原帖。");
            }
            catch (ArgumentException error) when (error.Message == "未知的观点追踪操作。")
            {
                if (!closed) ShowStatus("请更新 Worker 的观点追踪插件，以同步雪球登录状态。");
            }
            catch (WatchAccessException)
            {
                if (!closed) ShowStatus("无法读取 Worker 的雪球登录状态。请检查后台服务后重新打开原帖。");
            }
            catch (CRS.Worker.Ipc.BackgroundServiceException)
            {
                if (!closed) ShowStatus("无法连接 Worker。请检查后台服务后重新打开原帖。");
            }
            catch (Exception error) when (error is COMException or IOException or InvalidOperationException
                or UnauthorizedAccessException or DllNotFoundException or OperationCanceledException or JsonException)
            {
                if (!closed) ShowStatus("无法启动内置浏览器，请检查 WebView2 Runtime 和当前用户的浏览器数据目录。");
            }
        };
        Closed += (_, _) =>
        {
            closed = true;
            registration.Dispose();
            if (!ended) browser.Dispose();
        };
    }

    internal static void Open(Window? owner, string source, WorkerWatchClient client, CancellationToken lifetime)
    {
        var url = WatchInput.SourceLink(source);
        if (url.Length == 0) throw new ArgumentException("该帖子没有可打开的原帖链接。");
        new PostBrowser(owner, url, client, PostBrowserSettings.Load().Selectors, lifetime).ShowDialog();
    }

    private static void ApplyCookies(CoreWebView2CookieManager cookies, string? header)
    {
        cookies.DeleteAllCookies();
        if (header is null) return;
        foreach (var pair in header.Split("; ", StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0) continue;
            foreach (var host in new[] { "xueqiu.com", "www.xueqiu.com" })
            {
                var cookie = cookies.CreateCookie(pair[..separator], pair[(separator + 1)..], host, "/");
                cookie.IsSecure = true;
                cookies.AddOrUpdateCookie(cookie);
            }
        }
    }

    private void ShowStatus(string text)
    {
        if (closed || ended) return;
        status.Text = text;
        status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool IsWebLink(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http";
}
