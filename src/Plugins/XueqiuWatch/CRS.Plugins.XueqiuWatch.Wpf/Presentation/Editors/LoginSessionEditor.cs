using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class LoginSessionEditor : WatchSettingsForm
{
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
    private readonly PasswordBox cookie = new() { MaxLength = WatchProtocol.MaximumLoginCookieLength, MinHeight = 30 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
    internal WatchLoginStatus CurrentStatus { get; private set; }

    internal LoginSessionEditor(WorkerWatchClient client, WatchLoginStatus current, CancellationToken lifetime)
    {
        this.client = client;
        this.lifetime = lifetime;
        CurrentStatus = current;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        Children.Add(status);
        Children.Add(new TextBlock
        {
            Text = "在浏览器登录雪球后，可将新的 Cookie 请求头粘贴到这里。凭据加密保存在本机，下一轮任务生效。",
            TextWrapping = TextWrapping.Wrap
        });
        Children.Add(new Label { Content = "雪球 Cookie", Target = cookie, Padding = new(0, 16, 0, 6) });
        AutomationProperties.SetName(cookie, "雪球 Cookie");
        Children.Add(cookie);
        SaveAsync = () => ChangeAsync(false);
        RefreshStatus();
    }

    internal void ClearInput() => cookie.Clear();

    internal async Task ChangeAsync(bool clear)
    {
        if (!clear && cookie.SecurePassword.Length == 0) throw new ArgumentException("请粘贴新的雪球 Cookie。");
        var request = clear ? new WatchRequest("login-clear") : new WatchRequest("login-save")
        {
            Login = new() { Cookie = cookie.Password }
        };
        var previous = CurrentStatus.UpdatedAt;
        CurrentStatus = (await client.AskAsync(request, lifetime)).Login
            ?? throw new InvalidOperationException("Worker 未返回雪球登录状态。");
        cookie.Clear();
        RefreshStatus();
        status.Text += Environment.NewLine + (clear ? "已清除登录凭据。" :
            previous == CurrentStatus.UpdatedAt ? "保存时间未变化。请确认粘贴的是重新登录后获取的新 Cookie。" :
            "后台已保存新会话。可切换到「组合接口诊断」手动验证。");
    }

    private void RefreshStatus()
    {
        var message = CurrentStatus.UpdatedAt is { } updated ? $"已配置，更新时间 {updated.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm:ss}（北京时间）。" : "当前使用匿名会话。";
        if (CurrentStatus.RestrictedUntil is { } resume)
            message += $" 雪球 API 全局受限（HTTP {CurrentStatus.HttpStatus}），暂停至 {resume.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}（北京时间）。";
        message += Environment.NewLine + EndpointStatus("作者动态 API", CurrentStatus.TimelineHttpStatus,
            CurrentStatus.TimelineRestrictedUntil);
        message += Environment.NewLine + EndpointStatus("原帖详情 API", CurrentStatus.OriginalHttpStatus,
            CurrentStatus.OriginalRestrictedUntil);
        status.Text = message;

        static string EndpointStatus(string name, int? code, DateTimeOffset? until)
        {
            var state = code switch
            {
                200 => "正常（最近请求 HTTP 200）",
                { } value => $"最近请求 HTTP {value}",
                null => "尚无状态记录"
            };
            if (until is { } resume) state += $"，该接口暂停至 {resume.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}（北京时间）";
            return $"{name}：{state}。";
        }
    }
}
