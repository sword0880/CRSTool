using System.IO;
using System.Windows;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class WatchPage
{
    private bool portfolioRunning;
    private sealed record ProbeRow(string Title, string Description, string Reference);

    private async void RefreshPortfolio(object sender, RoutedEventArgs e) => await RunAsync(RefreshPortfolioWorkspaceAsync);

    private async Task RefreshPortfolioAsync()
    {
        PortfolioVerify.IsEnabled = false;
        PortfolioState.Text = "正在读取本机诊断状态…";
        PortfolioFeedback.Text = "";
        PortfolioLogin.Text = "登录状态待确认";
        PortfolioLoginTime.Text = "";
        var login = (await client.AskAsync(new("login-status"), lifetime)).Login
            ?? throw new InvalidOperationException("Worker 未提供登录状态。");
        ShowLoginStatus(login);
        PortfolioLogin.Text = login.UpdatedAt == null ? "尚未配置雪球登录" : "后台已保存登录会话";
        PortfolioLoginTime.Text = login.UpdatedAt is { } updated
            ? $"上次变更  {updated:yyyy-MM-dd HH:mm:ss}（北京时间）"
            : "请先在雪球登录设置中保存 Cookie。";
        PortfolioState.Text = "暂时无法确认接口状态";
        var status = await client.ReadPortfolioAsync(lifetime);
        PortfolioHistory.ItemsSource = status.History.Select(row => new ProbeRow(
            $"{row.StartedUtc:MM-dd HH:mm:ss}    {Describe(row)}",
            string.IsNullOrWhiteSpace(row.Checkpoint) ? "暂无详细报告" : row.Checkpoint.Replace("；", Environment.NewLine),
            $"执行编号  {row.ExecutionId}")).ToArray();
        PortfolioEmpty.Visibility = status.History.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var latest = status.History.FirstOrDefault();
        var busy = portfolioRunning || status.Busy;
        PortfolioState.Text = !status.Available ? "请升级本机 Worker 及雪球插件。" :
            busy ? "验证已提交，等待后台返回结果…" :
            latest == null ? "尚未验证" : $"上次验证  {latest.StartedUtc:yyyy-MM-dd HH:mm:ss}  ·  {Describe(latest)}";
        if (!status.Available || busy || login.UpdatedAt == null) return;
        if (login.RestrictedUntil is { } until && until > DateTimeOffset.UtcNow)
        {
            PortfolioFeedback.Text = $"雪球访问暂停至 {until:MM-dd HH:mm:ss}，届时请刷新状态。";
            return;
        }
        PortfolioVerify.IsEnabled = true;
        // 旧版 Worker 只提供文本报告。仅用于提示，限制是否已解除始终由 Worker 判断。
        if (latest?.Checkpoint?.Contains("code=400016", StringComparison.Ordinal) == true)
            PortfolioFeedback.Text = login.UpdatedAt > latest.StartedUtc
                ? "已保存新会话。请在冷却结束后手动验证。"
                : "请先更新雪球登录会话，并确认该账号能查看 ZH162137。";
        else if (latest?.Checkpoint?.Contains("冷却至", StringComparison.Ordinal) == true)
            PortfolioFeedback.Text = latest.Checkpoint;
        if (latest?.Checkpoint is { } report && latest.EndedUtc is { } end)
        {
            var start = report.IndexOf("至少等待", StringComparison.Ordinal);
            var stop = start < 0 ? -1 : report.IndexOf('秒', start);
            if (stop > start + 4 && int.TryParse(report.AsSpan(start + 4, stop - start - 4), out var seconds)
                && seconds is > 0 and <= 86400 && end.AddSeconds(seconds) > DateTimeOffset.UtcNow)
            {
                PortfolioVerify.IsEnabled = false;
                PortfolioFeedback.Text += $" 建议在 {end.AddSeconds(seconds + 1):HH:mm:ss} 后刷新状态再验证。";
            }
        }
    }

    private static string Describe(ExecutionRecord row) => row.Result switch
    {
        "Succeeded" => "已读取组合数据，待核对",
        "Running" => "正在验证",
        "Cancelled" => "已取消",
        "Rejected" when row.Checkpoint?.Contains("code=400016", StringComparison.Ordinal) == true => "访问受限（400016）",
        "Rejected" when row.Checkpoint?.Contains("冷却至", StringComparison.Ordinal) == true => "冷却中，未发出请求",
        "Rejected" => "未通过验证",
        _ => "验证未完成"
    };

    private async void VerifyPortfolio(object sender, RoutedEventArgs e)
    {
        if (portfolioRunning || !PortfolioVerify.IsEnabled || lifetime.IsCancellationRequested) return;
        portfolioRunning = true;
        PortfolioVerify.IsEnabled = false;
        PortfolioState.Text = "正在提交只读验证…";
        PortfolioFeedback.Text = "";
        try
        {
            var request = await client.StartPortfolioAsync(lifetime);
            PortfolioState.Text = "后台正在验证，可切换到其他页签。";
            var row = await client.WaitForPortfolioAsync(request, lifetime);
            PortfolioState.Text = Describe(row);
            portfolioRunning = false;
            if (PortfolioView.IsVisible && !updating) await RunAsync(RefreshPortfolioAsync);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or BackgroundServiceException or UnauthorizedAccessException)
        {
            PortfolioState.Text = "未确认验证结果";
            PortfolioFeedback.Text = error switch
            {
                WatchAccessException { Code: "Forbidden" } => "请以管理员权限打开 CRS。",
                WatchAccessException { Code: "AlreadyRunning" or "PluginBusy" } => "后台正在处理任务，请稍后刷新状态。",
                _ => "请刷新状态核对记录，避免重复提交。"
            };
        }
        finally { portfolioRunning = false; }
    }
}
