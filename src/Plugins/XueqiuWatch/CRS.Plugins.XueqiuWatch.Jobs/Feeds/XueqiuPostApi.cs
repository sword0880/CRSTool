using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CRS.Common.Net;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal interface IOriginalPageReader : IAsyncDisposable
{
    Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token);
}

internal interface IAuthorTimelineReader
{
    Task<TimelinePage> ReadTimelineAsync(string account, int page, CancellationToken token);
}

internal sealed record TimelinePost(string Id, string Title, string Summary, string Content, DateTimeOffset Published);
internal sealed record TimelinePage(string State, TimelinePost[] Posts, int Returned = 0, int? LastPage = null,
    TimeSpan? RetryAfter = null, int? HttpStatus = null, XueqiuApiFailure? Failure = null)
{
    internal string? Nickname {get;init;}
}

/// <summary>在同一任务中复用雪球会话，读取指定作者的公开动态和帖子详情。</summary>
internal sealed class XueqiuPostApi : IOriginalPageReader, IAuthorTimelineReader
{
    private static readonly Uri Home = new("https://xueqiu.com/");
    // 主域行情页重定向至 www，直接用同一规范域完成匿名会话，API 请求仍关闭重定向。
    private static readonly Uri SessionHome = new("https://www.xueqiu.com/");
    private static readonly Uri SessionAddress = new(SessionHome, "hq");
    private static readonly Uri DetailAddress = new("https://api.xueqiu.com/statuses/show.json");
    private static readonly Uri TimelineAddress = new("https://api.xueqiu.com/v4/statuses/user_timeline.json");
    private static readonly Regex MoreText = new(
        @"(?:展开全文|阅读全文|查看全文)(?:[ \t]*[>＞]?(?:\n|$))",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly long EarliestPostTime = new DateTimeOffset(2005, 1, 1, 0, 0, 0, TimeSpan.Zero)
        .ToUnixTimeMilliseconds();
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private readonly CookieContainer cookies;
    private readonly HttpClient http;
    private readonly bool userSession;
    private bool hasSession;

    internal XueqiuPostApi(HttpMessageHandler transport, CookieContainer cookies, bool userSession = false)
    {
        this.cookies = cookies;
        this.userSession = userSession;
        hasSession = userSession;
        http = new(transport, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        http.DefaultRequestHeaders.Referrer = Home;
    }

    internal static XueqiuPostApi Open(IWebProxy? route, string? loginCookie = null)
    {
        var cookies = new CookieContainer();
        if (loginCookie is not null) XueqiuLoginCookie.AddTo(cookies, TimelineAddress, loginCookie);
        return new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            CookieContainer = cookies,
            UseProxy = route is not null,
            Proxy = route
        }, cookies, userSession: loginCookie is not null);
    }

    public Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string url;
        try
        {
            url = WatchInput.SourceLink(post.Url);
            if (!url.StartsWith($"https://xueqiu.com/{WatchInput.AccountId(post.Account)}/", StringComparison.Ordinal))
                return Task.FromResult(new OriginalPageRead("BodyUnavailable"));
        }
        catch (ArgumentException) { return Task.FromResult(new OriginalPageRead("BodyUnavailable")); }
        var id = url[(url.LastIndexOf('/') + 1)..];
        var address = new UriBuilder(DetailAddress) { Query = $"id={id}" }.Uri;
        return RequestAsync(address, json => ReadDetail(json, post.Account, id), failure => failure, token);
    }

    public Task<TimelinePage> ReadTimelineAsync(string account, int page, CancellationToken token)
    {
        var id = WatchInput.AccountId(account);
        var address = new UriBuilder(TimelineAddress) { Query = $"user_id={id}&count=20&page={page}" }.Uri;
        return RequestAsync(address, json => ReadTimeline(json, id), failure =>
            new TimelinePage(failure.State == "BodyUnavailable" ? "Unavailable" : failure.State, [],
                RetryAfter: failure.RetryAfter, HttpStatus: failure.HttpStatus, Failure: failure.Failure), token);
    }

    private async Task<T> RequestAsync<T>(Uri address, Func<JsonElement, T> read,
        Func<OriginalPageRead, T> fail, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var fromSession = false;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                if (!hasSession)
                {
                    fromSession = true;
                    if (await OpenSessionAsync(deadline.Token) is { } failure) return fail(WithRequestStage(failure));
                    hasSession = true;
                    fromSession = false;
                }

                using var response = await GetAsync(address, "application/json", deadline.Token);
                var result = ResponseState(response);
                if (result is null)
                {
                    var mediaType = response.Content.Headers.ContentType?.MediaType;
                    if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
                        return fail(Failed("AccessRestricted", await XueqiuHtmlResponse.ClassifyAsync(response.Content, deadline.Token), 200));
                    if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
                        mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) != true)
                        return fail(Failed("Unavailable", XueqiuFailureKind.InvalidResponse, 200));
                    var data = await BoundedContentReader.ReadAsync(response.Content, MaximumResponseBytes, deadline.Token);
                    using var document = JsonDocument.Parse(data);
                    var json = document.RootElement;
                    if (json.ValueKind != JsonValueKind.Object)
                        return fail(Failed("Unavailable", XueqiuFailureKind.InvalidResponse, 200));
                    result = BusinessError(json, address.AbsolutePath == TimelineAddress.AbsolutePath);
                    if (result is null) return read(json);
                }
                if (result is not { HttpStatus: 400 or 401 } && result.State != "SessionExpired") return fail(result);
                hasSession = false;
                if (userSession || attempt != 0)
                    return fail(result.State == "SessionExpired" ? result with { State = "AccessRestricted" } : result);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return fail(WithRequestStage(Failed("Unavailable", XueqiuFailureKind.Timeout))); }
        catch (JsonException)
        { return fail(Failed("Unavailable", XueqiuFailureKind.InvalidResponse, 200)); }
        catch (InvalidDataException)
        { return fail(Failed("BodyUnavailable", XueqiuFailureKind.InvalidResponse, 200)); }
        catch (Exception error) when (error is HttpRequestException or IOException)
        { return fail(WithRequestStage(Failed("Unavailable", XueqiuFailureKind.Network))); }

        OriginalPageRead WithRequestStage(OriginalPageRead failure) => fromSession && failure.Failure is { } detail
            ? failure with { Failure = detail with { FromSession = true } } : failure;
    }

    private async Task<OriginalPageRead?> OpenSessionAsync(CancellationToken token)
    {
        // 状态码 200 只表示页面可访问，仍须确认雪球下发了可由 API 域使用的匿名令牌。
        foreach (Cookie cookie in cookies.GetAllCookies()) cookie.Expired = true;
        using (var session = await GetAsync(SessionAddress, "text/html", token))
        {
            if (ResponseState(session) is { } failure) return failure;
        }
        if (HasToken()) return null;

        using (var home = await GetAsync(SessionHome, "text/html", token))
        {
            if (ResponseState(home) is { } failure) return failure;
        }
        using var retry = await GetAsync(SessionAddress, "text/html", token);
        return ResponseState(retry) ?? (HasToken() ? null : Failed("Unavailable", XueqiuFailureKind.AnonymousSessionUnavailable, 200));

        bool HasToken() => cookies.GetCookies(TimelineAddress)["xq_a_token"] is { Value.Length: > 0 };
    }

    private async Task<HttpResponseMessage> GetAsync(Uri address, string accept, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd(accept);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private static OriginalPageRead? ResponseState(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status is 405 or 429)
        {
            var delay = HttpRetryAfter.GetDelay(response.Headers.RetryAfter, DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(30);
            var limited = status == 429;
            return Failed(limited ? "RateLimited" : "AccessRestricted",
                limited ? XueqiuFailureKind.RateLimited : XueqiuFailureKind.Restricted, status) with
                { RetryAfter = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 60, 86400)) };
        }
        if (status is >= 300 and < 400 or 401 or 403 or 418 or 432 or 446 or 451 or 567)
            return Failed("AccessRestricted", status == 401 ? XueqiuFailureKind.LoginRequired : XueqiuFailureKind.Restricted, status);
        if (status is 404 or 410) return Failed("BodyUnavailable", XueqiuFailureKind.UnavailablePost, status);
        return status == 200 ? null : Failed("Unavailable", XueqiuFailureKind.HttpError, status);
    }

    private static OriginalPageRead? BusinessError(JsonElement status, bool timeline)
    {
        if (status.TryGetProperty("error_code", out var error) && error.ValueKind != JsonValueKind.Null &&
            Scalar(error) is not ("0" or ""))
            return Scalar(error) switch
            {
                "10020" => Failed("SessionExpired", XueqiuFailureKind.SessionExpired, 200, 10020),
                "10022" => Failed("AccessRestricted",
                    timeline ? XueqiuFailureKind.LoginOrPagination : XueqiuFailureKind.LoginRequired, 200, 10022),
                var value => Failed("Unavailable", XueqiuFailureKind.BusinessError, 200,
                    int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : null)
            };
        return null;
    }

    private static OriginalPageRead Failed(string state, XueqiuFailureKind kind, int? status = null, int? businessCode = null) =>
        new(state, HttpStatus: status, Failure: new(kind, status, businessCode));

    private static OriginalPageRead ReadDetail(JsonElement status, string author, string id)
    {
        if (Scalar(Property(status, "id")) != id || !IsAuthor(status, author) ||
            PublishedTime(status, WatchProtocol.BeijingNow) is not { } published)
            return new("BodyUnavailable");
        // 只读取该帖的正文，避免把转发原帖写成当前作者发言。
        var body = XueqiuStockLinks.ToPlainText(StringProperty(status, "text"), preserveLineBreaks: true);
        var truncated = Property(status, "truncated");
        if (body.Length == 0 || Encoding.UTF8.GetByteCount(body) > PostBody.MaximumBytes ||
            truncated.ValueKind == JsonValueKind.True || Scalar(truncated) is "1" or "true" ||
            MoreText.IsMatch(body) || (body.Length <= 200 && !string.IsNullOrWhiteSpace(StringProperty(status, "title"))))
            return new("BodyUnavailable", Published: published);
        return new("FullText", body, published);
    }

    private static TimelinePage ReadTimeline(JsonElement json, string author)
    {
        var statuses = Property(json, "statuses");
        if (statuses.ValueKind != JsonValueKind.Array || statuses.GetArrayLength() > 100)
            return new("Unavailable", [], HttpStatus: 200, Failure: new(XueqiuFailureKind.InvalidResponse, 200));
        var now = WatchProtocol.BeijingNow;
        var posts = new List<TimelinePost>();
        foreach (var status in statuses.EnumerateArray())
        {
            var id = Scalar(Property(status, "id"));
            if (id is not { Length: >= 1 and <= 20 } || !id.All(char.IsAsciiDigit) || id.All(c => c == '0') ||
                !IsAuthor(status, author) || PublishedTime(status, now) is not { } published)
                continue;
            posts.Add(new(id, StringProperty(status, "title") ?? "", StringProperty(status, "description") ?? "",
                StringProperty(status, "text") ?? "", published));
        }
        var lastPage = int.TryParse(Scalar(Property(json, "maxPage")), NumberStyles.None,
            CultureInfo.InvariantCulture, out var maxPage) ? maxPage : (int?)null;
        return new("Read", posts.ToArray(), statuses.GetArrayLength(), lastPage)
            {Nickname=VerifiedNickname(statuses,author)};
    }

    internal static string? VerifiedNickname(JsonElement statuses,string account)
    {
        if(statuses.ValueKind!=JsonValueKind.Array) return null;
        string? name=null;
        foreach(var status in statuses.EnumerateArray())
        {
            var user=Property(status,"user");
            if(!IsAuthor(status,account) || Scalar(Property(user,"id"))!=account) continue;
            var raw=StringProperty(user,"screen_name")?.Trim();
            if(string.IsNullOrEmpty(raw) || raw.Length>40 || raw.Any(char.IsControl)) continue;
            if(name!=null && name!=raw) return null;
            name=raw;
        }
        return name;
    }

    private static bool IsAuthor(JsonElement status, string author)
    {
        var direct = Property(status, "user_id");
        var nested = Property(Property(status, "user"), "id");
        return (!Missing(direct) || !Missing(nested)) &&
            (Missing(direct) || Scalar(direct) == author) && (Missing(nested) || Scalar(nested) == author);
    }

    private static DateTimeOffset? PublishedTime(JsonElement status, DateTimeOffset now) =>
        long.TryParse(Scalar(Property(status, "created_at")), NumberStyles.None, CultureInfo.InvariantCulture, out var stamp) &&
        stamp >= EarliestPostTime && stamp <= now.AddMinutes(5).ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(stamp) : null;

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? StringProperty(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private static bool Missing(JsonElement value) => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    private static string? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };

    public ValueTask DisposeAsync()
    {
        http.Dispose();
        return ValueTask.CompletedTask;
    }
}
