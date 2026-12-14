using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class PostBrowser : Window
{
    private const string PostStylesScript = """
        (() => {
            if (window !== window.top) return;
            if (location.origin !== 'https://xueqiu.com' && location.origin !== 'https://www.xueqiu.com') return;
            const postPath = /^\/[0-9]{1,20}\/[0-9]{1,20}\/?$/;
            const styles = new CSSStyleSheet();
            styles.replaceSync(`
                :is(body > nav, header nav, nav.nav, .nav.stickyFixed, .nav__placeholder):not(:is(main, article, [role="main"]) *) {
                    display: none !important;
                }
            `);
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

    private PostBrowser(Window? owner, string url)
    {
        if (owner is not null) Owner = owner;
        Title = "雪球原帖 · CRS 内置浏览器";
        Width = Math.Min(1080, SystemParameters.WorkArea.Width * .92);
        Height = Math.Min(780, SystemParameters.WorkArea.Height * .92);
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BrandCanvasBrush");

        browser.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CRS", "WebView2", "Xueqiu")
        };
        var back = new Button { Content = "后退", IsEnabled = false, Margin = new(0, 0, 8, 0) };
        back.Click += (_, _) => browser.GoBack();
        var reload = new Button { Content = "刷新", IsEnabled = false };
        reload.Click += (_, _) => browser.Reload();
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(10, 6, 10, 6) };
        toolbar.Children.Add(back);
        toolbar.Children.Add(reload);
        status.Margin = new(10, 6, 10, 6);

        var panel = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        panel.Children.Add(toolbar);
        panel.Children.Add(status);
        panel.Children.Add(browser);
        Content = panel;

        Loaded += async (_, _) =>
        {
            ShowStatus("正在打开雪球原帖…");
            try
            {
                await browser.EnsureCoreWebView2Async();
                if (closed) return;

                var core = browser.CoreWebView2;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                await core.AddScriptToExecuteOnDocumentCreatedAsync(PostStylesScript);
                if (closed) return;

                core.HistoryChanged += (_, _) => back.IsEnabled = core.CanGoBack;
                core.NavigationStarting += (_, e) =>
                {
                    e.Cancel = !IsWebLink(e.Uri);
                    ShowStatus(e.Cancel ? "该链接无法在内置浏览器中打开。" : "正在加载页面…");
                };
                core.NewWindowRequested += (_, e) =>
                {
                    e.Handled = true;
                    if (e.IsUserInitiated && IsWebLink(e.Uri)) core.Navigate(e.Uri);
                };
                core.NavigationCompleted += (_, e) =>
                {
                    if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                        ShowStatus(e.IsSuccess ? "" : "页面加载失败，请检查网络后刷新。");
                };
                reload.IsEnabled = true;
                core.Navigate(url);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                if (!closed) ShowStatus("请安装 Microsoft Edge WebView2 Runtime，然后重新打开原帖。");
            }
            catch (Exception error) when (error is COMException or IOException or InvalidOperationException
                or UnauthorizedAccessException or DllNotFoundException or OperationCanceledException)
            {
                if (!closed) ShowStatus("无法启动内置浏览器，请检查 WebView2 Runtime 和当前用户的浏览器数据目录。");
            }
        };
        Closed += (_, _) =>
        {
            closed = true;
            browser.Dispose();
        };
    }

    internal static void Open(Window? owner, string source)
    {
        var url = WatchInput.SourceLink(source);
        if (url.Length == 0) throw new ArgumentException("该帖子没有可打开的原帖链接。");
        new PostBrowser(owner, url).ShowDialog();
    }

    private void ShowStatus(string text)
    {
        status.Text = text;
        status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool IsWebLink(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http";
}
