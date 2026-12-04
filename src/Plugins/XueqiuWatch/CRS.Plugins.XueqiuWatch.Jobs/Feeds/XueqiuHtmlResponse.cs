using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal static class XueqiuHtmlResponse
{
    private const int MaximumPrefix = 16 * 1024;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Title = new(@"<title\b[^>]*>\s*([^<]{0,120})</title\s*>", Options);
    private static readonly Regex NonVisibleMarkup = new(@"<!--(?s:.*?)(?:-->|$)|<script\b[^>]*>(?s:.*?)(?:</script\s*>|$)", Options);
    private static readonly HashSet<string> LoginTitles = new(StringComparer.OrdinalIgnoreCase)
        { "雪球登录", "登录雪球", "登录 - 雪球", "雪球 - 登录", "雪球 - 用户登录" };
    private static readonly HashSet<string> ChallengeTitles = new(StringComparer.OrdinalIgnoreCase)
        { "访问验证", "安全验证", "人机验证", "Access Verification", "Security Verification" };

    internal static async Task<XueqiuFailureKind> ClassifyAsync(HttpContent content, CancellationToken token)
    {
        // 仅检查有界页面开头。说明、脚本、响应正文和凭据均不进入诊断记录。
        using var stream = await content.ReadAsStreamAsync(token);
        var prefix = new byte[MaximumPrefix];
        var count = 0;
        while (count < prefix.Length)
        {
            var read = await stream.ReadAsync(prefix.AsMemory(count), token);
            if (read == 0) break;
            count += read;
        }

        var markup = NonVisibleMarkup.Replace(Encoding.UTF8.GetString(prefix, 0, count), "");
        var title = WebUtility.HtmlDecode(Title.Match(markup).Groups[1].Value).Trim();
        if (LoginTitles.Contains(title)) return XueqiuFailureKind.LoginPage;
        return ChallengeTitles.Contains(title) ? XueqiuFailureKind.ChallengePage : XueqiuFailureKind.UnexpectedHtml;
    }
}
