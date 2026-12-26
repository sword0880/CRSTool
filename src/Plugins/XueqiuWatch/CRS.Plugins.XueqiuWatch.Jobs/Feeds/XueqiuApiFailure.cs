namespace CRS.Plugins.XueqiuWatch.Jobs;

internal enum XueqiuEndpoint { Timeline = 1, Original = 2, Portfolio = 3 }

internal enum XueqiuFailureKind
{
    Restricted, LoginRequired, SessionExpired, LoginOrPagination, RateLimited,
    Timeout, Network, UnexpectedHtml, InvalidResponse, HttpError, UnavailablePost, BusinessError,
    AnonymousSessionUnavailable, LoginPage, ChallengePage
}

internal sealed record XueqiuApiFailure(XueqiuFailureKind Kind, int? HttpStatus = null, int? BusinessCode = null, bool FromSession = false)
{
    internal static readonly TimeSpan EndpointDelay = TimeSpan.FromMinutes(30);

    // A 405 rejects only the request method on the current endpoint. It must not pause
    // the other endpoint. 429/567 remain shared upstream restrictions.
    internal static bool IsGlobalPause(int? status, XueqiuApiFailure? failure = null) =>
        status is 429 or 567 || status == 405 && failure?.FromSession == true;

    internal string Describe()
    {
        var reason = Kind switch
        {
            XueqiuFailureKind.LoginRequired => "需要登录",
            XueqiuFailureKind.SessionExpired => "登录会话失效",
            XueqiuFailureKind.LoginOrPagination => "会话或分页受限，原因待确认",
            XueqiuFailureKind.RateLimited => "请求限流",
            XueqiuFailureKind.Timeout => "请求超时",
            XueqiuFailureKind.Network => "连接失败",
            XueqiuFailureKind.LoginPage => "收到雪球登录页，请重新登录后更新本机会话",
            XueqiuFailureKind.ChallengePage => "收到访问验证页",
            XueqiuFailureKind.UnexpectedHtml => "收到未知 HTML 页面",
            XueqiuFailureKind.InvalidResponse => "响应格式异常",
            XueqiuFailureKind.HttpError => "HTTP 请求失败",
            XueqiuFailureKind.UnavailablePost => "原帖暂不可访问",
            XueqiuFailureKind.BusinessError => "雪球业务错误",
            XueqiuFailureKind.AnonymousSessionUnavailable => "未取得匿名令牌",
            _ => "访问受限"
        };
        if (HttpStatus is { } status) reason += $"（HTTP {status}）";
        if (BusinessCode is { } code) reason += $"（雪球 {code}）";
        return FromSession ? "匿名会话入口 " + reason : reason;
    }
}
