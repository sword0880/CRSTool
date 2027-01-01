using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CRS.Plugins.XueqiuWatch.Core;

public enum Stance { Pending, Bullish, Bearish, Neutral }
public enum Attribution { Author, Mention, Repost }
public enum StockListSort { Default, RecentMention, MostMentions }

public enum AuthorPriority { Normal, High, Low }

public sealed record Author(string Account, string Name, string Note = "", bool Active = true,
    bool Archived = false, long Revision = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public AuthorPriority? Priority { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AwaitingNickname { get; init; }
}

public sealed record Security(string Market, string Code, string Name, string Industry)
{
    public string Key => $"{Market}:{Code}";
    public string DisplayCode => Market switch
    {
        "沪市" => $"{Code}.SH",
        "深市" => $"{Code}.SZ",
        "北交所" => $"{Code}.BJ",
        "港股" => $"{Code}.HK",
        _ => Code
    };
}

public sealed record Opinion(Guid Id, string Account, Security? Security, DateTimeOffset PublishedAt,
    Stance Stance, Attribution Attribution, string Content, string Evidence, string Url,
    string Question = "", string Finding = "", long Revision = 0, DateTimeOffset RecordedAt = default,
    long PostBodyRevision = 0);

public sealed record MentionIndexRow(string Key, int People, string[] Names, DateTimeOffset Latest);

public sealed record ReviewFilter(int Days = 30, string? Account = null, string? Market = null,
    string? Industry = null, string? Search = null, Security? Security = null, string Mode = "latest", int Offset = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SortByActivity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? StockKeys { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? AsOf { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public StockListSort StockSort { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MentionPageSize { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WatchlistOnly { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthorGroup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? PublishedOn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? PublishedFrom { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? PublishedBefore { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PagedAuthors { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeCoverage { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LeadCountOnly { get; init; }
}

public sealed record StockSummary(Security Security, int Bullish, int Bearish, int Discussions,
    int Pending, DateTimeOffset LatestAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Mentions { get; init; }
}
public sealed record WatchOverview(StockSummary[] Stocks, string[] Industries, int StockCount,
    int Unmatched, DateTimeOffset? Earliest, DateTimeOffset? Latest, DateTimeOffset? LastRecorded)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HiddenStockCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StockVisibilitySupported { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StockSortSupported { get; init; }
}
public sealed record HiddenStockPage(Security[] Rows, int Total);
public sealed record StockVisibilityChange(Security Security, bool Hidden);
public sealed record StockVisibilityPage(StockVisibilityChange[] Rows, int Total);
public sealed record OpinionDetail(Opinion[] Rows, int Total);
public sealed record StockMention(string Account, string Url, DateTimeOffset FirstSeen, DateTimeOffset? PublishedAt,
    string Excerpt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Stance? RecordedStance { get; init; }
}
public sealed record AuthorMentionCount(string Account, int Count);
public sealed record StockMentionPage(StockMention[] Rows, int Total)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthorMentionCount[]? AuthorCounts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AuthorCountTotal { get; init; }
}
public sealed record WatchRequest(string Operation, ReviewFilter? Filter = null, Author? Author = null,
    Opinion? Opinion = null, Guid ChangeId = default, PostBodyRequest? Body = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StockVisibilityChange? StockVisibility { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WatchLoginInput? Login { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PortfolioCommand? Portfolio { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CollectionFrequency? Frequency { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CollectionMonitorFilter? MonitorFilter { get; init; }
}

public sealed class WatchLoginInput
{
    public required string Cookie { get; init; }
}

public sealed class WatchBrowserSession
{
    public required string Cookie { get; init; }
}

public sealed record WatchLoginStatus(DateTimeOffset? UpdatedAt, DateTimeOffset? RestrictedUntil)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HttpStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TimelineHttpStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TimelineRestrictedUntil { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OriginalHttpStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OriginalRestrictedUntil { get; init; }
}

public sealed record WatchReply(WatchOverview? Overview = null, OpinionDetail? Detail = null,
    Author[]? Authors = null, Security[]? Securities = null, string? Error = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LeadPage? Leads { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthorDirectoryPage? AuthorDirectory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StockMentionPage? Mentions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MentionIndexRow[]? MentionIndex { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HiddenStockPage? HiddenStocks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StockVisibilityPage? StockVisibility { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PostBodyInfo? Body { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? BodyBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WatchLoginStatus? Login { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WatchBrowserSession? BrowserSession { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PortfolioPage? Portfolio { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CollectionFrequency? Frequency { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CollectionMonitorPage? Monitor { get; init; }
}

public sealed record PostLead(string Account, string Url, DateTimeOffset FirstSeen, string Title = "",
    string Summary = "", string Content = "", DateTimeOffset? PublishedAt = null, long PostBodyRevision = 0,
    PostBodySource BodySource = PostBodySource.Manual)
{
    public string? OriginalPageState { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OriginalPageTimeVerified { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OriginalPageHttpStatus { get; init; }
}
public sealed record TimelineCoverage(string State, DateTimeOffset CheckedAt, int Matches, int Pages);
public sealed record AuthorCoverage(string Account, TimelineCoverage? Timeline, bool BackfillPending)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TodayCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastSucceededAt { get; init; }
}
public sealed record AuthorDirectoryPage(Author[] Authors, AuthorCoverage[] Coverage, int? NextOffset);
public sealed record LeadPage(Author[] Authors, AuthorCoverage[] Coverage, PostLead[] Rows, int Total)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TimelineSupported { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BackfillSupported { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AccessRestrictedUntil { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? AppliedPublishedOn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? AppliedPublishedFrom { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? AppliedPublishedBefore { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WatchLoginStatus? Login { get; init; }
}

public static class WatchProtocol
{
    public const string PluginId = "crs.xueqiu-watch";
    public const string LeadJobId = "discover-post-leads";
    public const int NewAuthorHistoryDays = 30;
    public const int AuthorGroupMaxLength = 30;
    public const int LeadsPerPage = 25;
    public const int MaximumPayload = 4096;
    public const int MaximumLoginCookieLength = 2800;
    public const int StocksPerPage = 200;
    public const int VisibilityStocksPerPage = 200;
    public const int OpinionsPerPage = 6;
    public const int DetailRowsPerPage = 20;
    public const int AuthorDirectoryPageSize = 50;
    public const int MentionAuthorPageSize = 200;

    public const string AShareMarket = "A股";
    public static IReadOnlyList<string> MarketGroups { get; } = Array.AsReadOnly(new[] { AShareMarket, "港股", "美股" });
    public static readonly string[] Markets = ["沪市", "深市", "北交所", "港股", "美股"];
    public static DateTimeOffset BeijingNow => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
    public static DateOnly BeijingToday => DateOnly.FromDateTime(BeijingNow.DateTime);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        IgnoreReadOnlyProperties = true
    };

    // 保持旧版 WatchReply 字段名。目录首读无需构造组合、正文和监控页的 JSON 元数据。
    private sealed record DirectoryEnvelope(AuthorDirectoryPage? AuthorDirectory, string? Error = null);
    public static string EncodeDirectory(AuthorDirectoryPage directory) => Encode(new DirectoryEnvelope(directory));
    public static WatchReply DecodeDirectory(string payload)
    {
        var row = Decode<DirectoryEnvelope>(payload);
        return new(Error: row.Error) { AuthorDirectory = row.AuthorDirectory };
    }

    public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Decode<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)
        ?? throw new InvalidDataException("观点追踪数据为空。");

    public static IReadOnlyList<Author> InitialAuthors { get; } = Array.AsReadOnly<Author>(
    [
        new("1760673340", "HIS1963")
    ]);
}
