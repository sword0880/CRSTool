using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using CRS.Worker.Ipc;

namespace CRS.Plugins.EquityResearch.Wpf;

// 只消费雪球插件的只读操作，不装载另一个插件的程序集或读取其私有库。
internal sealed partial class ScreeningClient
{
    private const string WatchId = "crs.xueqiu-watch";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private sealed record Writer(string Account, string Name, string? Group, bool Archived);
    private sealed record DirectoryPage(Writer[] Authors, int? NextOffset);
    private sealed record WatchStock(string Market, string Code, string Name, string Industry);
    private sealed record Post(string Account, string Url, DateTimeOffset? PublishedAt, string? Excerpt,
        int? Stance, int? Attribution, string? Evidence, WatchStock? Security);
    private sealed record Posts(Post[] Rows, int Total);
    private sealed record Response(DirectoryPage? AuthorDirectory, Posts? Detail, Posts? Mentions, string? Error, VoiceIndex[]? MentionIndex);

    private async Task<Response> WatchAsync(string operation, object filter, CancellationToken token)
    {
        var payload = JsonSerializer.Serialize(new { operation, filter }, Web);
        for (var retry = 0; ; retry++)
        {
            var response = await send(new(WorkerProtocol.Version, Guid.NewGuid(),
                WorkerProtocol.PrivatePluginData, WatchId, Payload: payload), token);
            token.ThrowIfCancellationRequested();
            if (retry < 6 && response.Code is "Busy" or "RateLimited" or "PluginBusy")
            {
                await Task.Delay(350 * (retry + 1), token);
                continue;
            }
            if (response.Code is "Forbidden" or "AccessDenied")
                throw new ScreeningException("没有读取雪球观点的权限，请使用有权限的账户。");
            if (response.Code != "Ok" || response.Payload is null ||
                JsonSerializer.Deserialize<Response>(response.Payload, Web) is not { } result ||
                result.Error != null && !(operation == "mention-index" && result.Error == "未知的观点追踪操作。"))
                throw new ScreeningException("雪球观点暂不可用，请检查观点追踪插件和后台状态后重试。");
            return result;
        }
    }

    private static WatchStock ToWatchStock(StockRow stock)
    {
        var symbol = stock.Code;
        if (Regex.IsMatch(symbol, @"\AHK\.[0-9]{5}\z"))
            return new("港股", symbol[3..], stock.Name, "");
        if (Regex.IsMatch(symbol, @"\A[0-9]{6}\.(SH|SZ)\z"))
            return new(symbol.EndsWith(".SH", StringComparison.Ordinal) ? "沪市" : "深市", symbol[..6], stock.Name, "");
        throw new ScreeningException("该市场暂不支持按代码匹配雪球观点。");
    }

    public async Task<VoiceReport> VoicesAsync(RunSummary run, StockRow? single, int days,
        Action<int,int> progress, CancellationToken token, bool indexOnly = false)
    {
        if (days is not (30 or 90 or 365)) throw new ArgumentOutOfRangeException(nameof(days));
        var stocks = new List<StockRow>();
        if (single != null) stocks.Add(single);
        else
        {
            var codes = new HashSet<string>();
            while (stocks.Count < run.Eligible)
            {
                var data = await RowsAsync(run.RunId, new(RowScope.Eligible), stocks.Count, token);
                if (data.Total != run.Eligible || data.Rows.Any(r => !r.Eligible || !codes.Add(r.Code)))
                    throw new InvalidDataException();
                stocks.AddRange(data.Rows);
            }
        }

        if (indexOnly && single == null)
        {
            var rows = await ReadVoiceIndexAsync(run, stocks, days, progress, token);
            return new(run.RunId, run.AsOf.AddDays(1 - days), run.AsOf, 0, rows);
        }
        return await ReadVoiceStocksAsync(run, stocks, days, (_, count) => progress(count, stocks.Count), token);
    }

    // 每批只查询提及作者和时间。旧 Worker 明确不支持时沿用原有明细查询。
    internal async Task<VoiceStock[]> ReadVoiceIndexAsync(RunSummary run, IReadOnlyList<StockRow> stocks,
        int days, Action<int,int> progress, CancellationToken token)
    {
        var rows = new List<VoiceStock>();
        foreach (var batch in stocks.Chunk(50))
        {
            var byKey = batch.ToDictionary(stock =>
            {
                var security = ToWatchStock(stock);
                return $"{security.Market}:{security.Code}";
            });
            var result = await WatchAsync("mention-index", new { days, asOf = run.AsOf, stockKeys = byKey.Keys }, token);
            if (result.Error != null)
                return (await ReadVoiceStocksAsync(run, stocks, days, (_, n) => progress(n, stocks.Count), token)).Rows;
            var found = new Dictionary<string,VoiceIndex>();
            foreach (var item in result.MentionIndex ?? throw Changed())
            {
                var date = DateOnly.FromDateTime(item.Latest.ToOffset(TimeSpan.FromHours(8)).DateTime);
                if (!byKey.ContainsKey(item.Key) || !found.TryAdd(item.Key,item) ||
                    item.People < 1 || item.Names.Length != Math.Min(3,item.People) ||
                    date > run.AsOf || date < run.AsOf.AddDays(1-days)) throw Changed();
            }
            foreach (var (key,stock) in byKey)
                rows.Add(new(stock, [], found.GetValueOrDefault(key)));
            progress(rows.Count, stocks.Count);
        }
        return rows.ToArray();
    }

    // 同页共用一份作者目录。每只股票的立场和提及全部读取后再通知界面。
    public async Task<VoiceReport> ReadVoiceStocksAsync(RunSummary run, IReadOnlyList<StockRow> stocks, int days,
        Action<VoiceStock, int> completed, CancellationToken token)
    {
        var authors = new Dictionary<string,Writer>(StringComparer.Ordinal);
        for (var offset = 0; ; )
        {
            var dir = (await WatchAsync("author-directory", new { offset }, token)).AuthorDirectory
                ?? throw new ScreeningException("雪球插件未提供作者目录。");
            foreach (var author in dir.Authors)
                if (!author.Archived && !authors.TryAdd(author.Account, author)) throw Changed();
            if (dir.NextOffset is not { } next) break;
            if (next <= offset || next > 1_000_000) throw Changed();
            offset = next;
        }
        var from = run.AsOf.AddDays(1 - days);
        var rows = new List<VoiceStock>();
        foreach (var stock in stocks)
        {
            var security = ToWatchStock(stock);
            var lines = new List<VoiceLine>();
            var seen = new HashSet<(string,string)>();
            var latest = new HashSet<string>();
            // latest 不支持历史截止日，需先限制真实发表日再取同作者最新有效立场。
            foreach (var operation in new[] { "detail", "mentions" })
            {
                int? total = null;
                var offset = 0;
                var received = new HashSet<(string,string)>();
                do
                {
                    var result = await WatchAsync(operation, new { days = 0, security, mode = "timeline",
                        offset, watchlistOnly = true, pagedAuthors = true, mentionPageSize = 20 }, token);
                    var page = (operation == "detail" ? result.Detail : result.Mentions) ?? throw Changed();
                    total ??= page.Total;
                    if (page.Total != total || page.Total < offset + page.Rows.Length ||
                        page.Rows.Length == 0 && offset < total) throw Changed();
                    var pastWindow = false;
                    foreach (var post in page.Rows)
                    {
                        if (post.PublishedAt is not { } at) continue;
                        var local = at.ToOffset(TimeSpan.FromHours(8));
                        var date = DateOnly.FromDateTime(local.DateTime);
                        if (date < from) { pastWindow = true; break; }
                        if (date > run.AsOf || !authors.TryGetValue(post.Account, out var author)) continue;
                        var key = (post.Account, post.Url);
                        if (!received.Add(key) && post.Url.Length != 0) throw Changed();
                        string kind;
                        if (operation == "detail")
                        {
                            if (post.Security?.Market != security.Market || post.Security.Code != security.Code) throw Changed();
                            // 对应观点追踪协议 Attribution.Author=0，Stance 的 1/2/3 分别为看多、看空、中性。
                            if (post.Attribution != 0 || post.Stance is not (1 or 2 or 3)) continue;
                            kind = post.Stance switch { 1 => "已标看多", 2 => "已标看空", _ => "已标中性" };
                            if (!latest.Add(author.Account)) kind = "历史" + kind[2..];
                        }
                        else kind = VoiceLine.Clue(post.Excerpt ?? "", security.Code, stock.Name);
                        if (post.Url.Length > 0 && !seen.Add(key)) continue;
                        lines.Add(new(author.Account, author.Name, author.Group, local, kind,
                            operation == "detail" ? post.Evidence ?? "" : post.Excerpt ?? "", post.Url));
                    }
                    offset += page.Rows.Length;
                    if (pastWindow) break;
                } while (offset < total);
            }
            rows.Add(new(stock, lines.OrderByDescending(x => x.Time).ToArray()));
            completed(rows[^1], rows.Count);
            if (rows.Count < stocks.Count) await Task.Delay(120, token);
        }
        return new(run.RunId, from, run.AsOf, authors.Count, rows.ToArray());
    }

    // 导出以本次汇总的批次和日期为准，补齐未点开过的原文。
    internal async Task<VoiceReport> CompleteVoiceReportAsync(RunSummary run, VoiceReport report,
        Dictionary<string,VoiceStock> details, Action<int,int> progress, CancellationToken token)
    {
        if (report.RunId != run.RunId || report.AsOf != run.AsOf) throw Changed();
        var missing = report.Rows.Where(x => x.Index != null && !details.ContainsKey(x.Stock.Code))
            .Select(x => x.Stock).ToArray();
        if (missing.Length > 0)
            await ReadVoiceStocksAsync(run, missing, report.AsOf.DayNumber - report.From.DayNumber + 1, (row,n) =>
            {
                details[row.Stock.Code] = row;
                progress(n, missing.Length);
            }, token);
        var rows = report.Rows.Select(x => x.Index == null ? x : details[x.Stock.Code]).ToArray();
        if (rows.Where((x,i) => x.Index != null || x.Lines.Length == 0 && report.Rows[i].People > 0).Any()) throw Changed();
        return report with { Rows = rows };
    }

    private static ScreeningException Changed() => new("雪球记录在读取时发生变化或返回不完整，请重新读取。");
}

internal sealed record VoiceReport(string RunId, DateOnly From, DateOnly AsOf, int Authors, VoiceStock[] Rows)
{
    internal VoiceStock[] VisibleRows(bool single) =>
        Rows.Where(x => single || x.People > 0).OrderByDescending(x => x.Latest).ToArray();
}

internal sealed record VoiceIndex(string Key, int People, string[] Names, DateTimeOffset Latest);

internal sealed record VoiceStock(StockRow Stock, VoiceLine[] Lines, VoiceIndex? Index = null)
{
    private string Names(string kind) => string.Join("、", Lines.Where(x => x.Kind == kind).Select(x => x.Author));
    public string Bullish => Names("已标看多");
    public string Bearish => Names("已标看空");
    public string Neutral => Names("已标中性");
    public string Discussed => Index is { } info
        ? string.Join("、", info.Names) + (info.People > info.Names.Length ? "等" : "")
        : string.Join("、", Lines.DistinctBy(x => x.Account).Select(x => x.Author));
    public int People => Index?.People ?? Lines.DistinctBy(x => x.Account).Count();
    public string OpenLabel => $"查看{Stock.Name}（{Stock.Code}）的雪球观点";
    public string PeopleLabel => $"{Stock.Name}（{Stock.Code}）有 {People} 人提及，查看雪球观点";
    public DateTimeOffset? Latest => Index?.Latest ?? Lines.FirstOrDefault()?.Time;
    public string LatestTime => Latest?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm") ?? "—";
    public string DetailHeading
    {
        get
        {
            if (People == 0) return $"{Stock.Name} · 未见记录";
            var parts = new List<string> { $"{Stock.Name} · {People} 人提及" };
            foreach (var kind in new[] { "已标看多", "已标看空", "已标中性" })
                if (Names(kind) is { Length: > 0 } names) parts.Add($"{kind} {names}");
            return string.Join(" · ", parts);
        }
    }
}

internal sealed record VoiceLine(string Account, string Author, string? Group, DateTimeOffset Time, string Kind, string Text, string Url)
{
    public string Date => Time.ToString("yyyy-MM-dd HH:mm");
    public string Source => $"{Text}\n{Url}";

    // 仅标记可供回读的同句措辞。提问、转引和多股并列不能当作作者对单只股票的推荐。
    internal static string Clue(string excerpt, string code, string name)
    {
        var own = excerpt.Split("//@", 2, StringSplitOptions.None)[0];
        if (string.IsNullOrWhiteSpace(name)) return "提及";
        foreach (var sentence in own.Split(['。','\n','；','！']))
        {
            if (!sentence.Contains(code, StringComparison.Ordinal) && !sentence.Contains(name, StringComparison.Ordinal)) continue;
            if (sentence.IndexOfAny(['?','？','“','”','「','」']) >= 0 || sentence.Count(c => c == '$') > 2 ||
                sentence.Contains("转发") || sentence.Contains("回复@")) continue;
            if (Regex.IsMatch(sentence, "如果|假如|等到|要是|将来|才会|除非")) return "条件措辞";
            if (Regex.IsMatch(sentence, "我(?:个人|仍然|继续|明确)?推荐(?:买入|关注)?[：: ]*"+@"(?:\$[^$]{1,25}\([A-Z]*"+code+@"\)\$|"+Regex.Escape(name)+")") &&
                !Regex.IsMatch(sentence, "不|没|曾经|之前|去年|当时|以前|有人|别人|让我|问我")) return "推荐措辞待核";
            if (Regex.IsMatch(sentence, "继续持有|第一重仓股|我持有|我的持仓")) return "持仓措辞";
            if (Regex.IsMatch(sentence, "减仓|减持|清仓|卖出")) return "减持措辞";
        }
        return own.Length < excerpt.Length && !own.Contains(code) && !own.Contains(name) ? "转引提及" : "提及";
    }
}
