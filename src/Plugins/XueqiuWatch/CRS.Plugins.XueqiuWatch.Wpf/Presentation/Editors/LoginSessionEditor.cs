using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class LoginSessionEditor : WatchEditor
{
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
    private readonly PasswordBox cookie = new() { MaxLength = WatchProtocol.MaximumLoginCookieLength, MinHeight = 30 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
    private readonly Button clear;
    internal WatchLoginStatus CurrentStatus { get; private set; }

    internal LoginSessionEditor(Window? owner, WorkerWatchClient client, WatchLoginStatus current, CancellationToken lifetime)
        : base(owner, "雪球登录设置", 460)
    {
        this.client = client;
        this.lifetime = lifetime;
        CurrentStatus = current;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        Fields.Children.Add(status);
        Fields.Children.Add(new TextBlock
        {
            Text = "在浏览器登录雪球后，可将新的 Cookie 请求头粘贴到这里。凭据加密保存在本机，下一轮任务生效。",
            TextWrapping = TextWrapping.Wrap
        });
        Field("雪球 Cookie", cookie);
        var save = AsyncAction("保存", () => ChangeAsync(clear: false));
        save.IsDefault = true;
        clear = AsyncAction("清除凭据", () => ChangeAsync(clear: true));
        var close = Action("关闭", Close);
        close.IsCancel = true;
        Finish(save, clear, close);
        Closed += (_, _) => cookie.Clear();
        RefreshStatus();
    }

    private Task ChangeAsync(bool clear) => WithFeedbackAsync(async () =>
    {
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
            "后台已保存新会话。关闭后可在「组合追踪」手动验证。");
    }, lifetime);

    private void RefreshStatus()
    {
        var message = CurrentStatus.UpdatedAt is { } updated ? $"已配置，更新时间 {updated:yyyy-MM-dd HH:mm:ss}（北京时间）。" : "当前使用匿名会话。";
        if (CurrentStatus.RestrictedUntil is { } resume)
            message += $" 雪球 API 全局受限（HTTP {CurrentStatus.HttpStatus}），暂停至 {resume:MM-dd HH:mm}（北京时间）。";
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
            if (until is { } resume) state += $"，该接口暂停至 {resume:MM-dd HH:mm}（北京时间）";
            return $"{name}：{state}。";
        }
        clear.IsEnabled = CurrentStatus.UpdatedAt is not null;
    }
}
