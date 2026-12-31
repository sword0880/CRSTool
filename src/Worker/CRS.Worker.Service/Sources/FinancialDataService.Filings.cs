using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CRS.Common.Net;
using CRS.Worker.Abstractions;

namespace CRS.Worker.Service;

public sealed partial class FinancialDataService
{
    // 只给已从披露目录匹配证券的原件签发短期下载编号。插件从不提交网址或本地路径。
    private sealed record Filing(string Kind, string Title, DateOnly Date, string Url, string Ticket = "");
    private readonly ConcurrentDictionary<string, (DateTimeOffset Time, string Url)> tickets = new();
    private (DateTimeOffset Time, Dictionary<string,string> Orgs)? cnIssuers;
    private const string CnSite = "https://www.cninfo.com.cn";
    private const string HkSite = "https://www1.hkexnews.hk";
    private sealed class DisclosureException(string status) : Exception(status);

    private async Task<byte[]> DisclosureAsync(string url, CancellationToken token, bool pdf = false,
        Dictionary<string,string>? form = null)
    {
        using var message = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (form is not null) message.Content = new FormUrlEncodedContent(form);
        message.Headers.UserAgent.ParseAdd("Mozilla/5.0");
        message.Headers.Referrer = new(url.StartsWith(HkSite, StringComparison.Ordinal)
            ? HkSite+"/search/titlesearch.xhtml?lang=zh" : CnSite+"/new/commonUrl/pageOfSearch?url=disclosure/list/search");
        using var lease = await sources.AcquireAsync(ResearchPluginId, message.RequestUri!.Host,
            new(DateTimeOffset.MinValue,DateTimeOffset.MinValue,0),token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(pdf ? 70 : 20));
        using var response = await (exchangeClient ?? Exchange).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode)
        {
            lease.Complete((int)response.StatusCode, response.Headers.RetryAfter?.Date);
            throw new DisclosureException((int)response.StatusCode == 429 ? "RateLimited" : "Unavailable");
        }
        var bytes = await BoundedContentReader.ReadAsync(response.Content,(pdf ? 40 : 4)*1024*1024,deadline.Token);
        lease.Complete(200);
        return bytes;
    }

    private async Task<FinancialDataReply> FilingIndexAsync(FinancialDatasetRequest request, CancellationToken token)
    {
        if (request.Codes is not [string code] || request.Report is not null || request.Tag is not null ||
            request.Offset is not null || request.Limit is not null ||
            !DateOnly.TryParseExact(request.Period,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)
            || date.Year < 2005 || date > DateOnly.FromDateTime(CRS.Timing.BeijingClock.Now.Date)) return new("InvalidRequest");
        var hk = Regex.IsMatch(code,@"\AHK\.[0-9]{5}\z");
        if (!hk && !Regex.IsMatch(code,@"\A(?:6[0-9]{5}\.SH|[03][0-9]{5}\.SZ)\z")) return new("InvalidRequest");
        try
        {
            var from = date.AddYears(-1).AddDays(1);
            var list = hk ? await HongKongFilingsAsync(code[3..],from,date,token)
                          : await MainlandFilingsAsync(code[..6],from,date,token);
            var now = DateTimeOffset.UtcNow;
            foreach (var item in tickets.Where(p => p.Value.Time < now.AddMinutes(-30))) tickets.TryRemove(item.Key, out _);
            if (tickets.Count > 1024) return new("RateLimited");
            // 分派按事件保留，专项公告各取最近一份。避免把不同日期的持股状态拼成当前质押率。
            var selected = list.Where(f => f.Date >= from && f.Date <= date).DistinctBy(f => f.Url)
                .OrderByDescending(f => f.Date).ThenByDescending(f=>f.Url,StringComparer.Ordinal)
                .GroupBy(f=>f.Kind).SelectMany(g=>g.Key is "Pledge" or "Related" ? g.Take(1) : g).ToArray();
            if (selected.Length > 32) return new("PayloadTooLarge");
            return new("Ok",JsonSerializer.SerializeToUtf8Bytes(selected.Select(f =>
            {
                var id = "filing-" + Guid.NewGuid().ToString("N");
                tickets[id]=(now,f.Url);
                return f with { Ticket=id };
            })));
        }
        catch (SourceBudgetUnavailableException) { return new("RateLimited"); }
        catch (DisclosureException e) { return new(e.Message); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("Unavailable"); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException or FormatException
            or ArgumentException or InvalidDataException or IOException or HttpRequestException) { return new("InvalidResponse"); }
    }

    private async Task<List<Filing>> MainlandFilingsAsync(string code, DateOnly from, DateOnly date, CancellationToken token)
    {
        if (cnIssuers is not { } cached || cached.Time < DateTimeOffset.UtcNow.AddHours(-6))
        {
            using var directory = JsonDocument.Parse(await DisclosureAsync(CnSite+"/new/data/szse_stock.json",token));
            var map = directory.RootElement.GetProperty("stockList").EnumerateArray()
                .Where(s => Field(s,"category")=="A股").ToDictionary(s=>Field(s,"code"),s=>Field(s,"orgId"));
            cnIssuers = cached = (DateTimeOffset.UtcNow,map);
        }
        var org = cached.Orgs[code];
        if (!Regex.IsMatch(org,@"\A[A-Za-z0-9]{1,50}\z")) throw new InvalidDataException();
        var list = new List<Filing>();
        foreach (var (kind,term) in new[]{("Annual","category_ndbg_szsh"),("Distribution","实施"),("Pledge","质押"),("Related","关联交易")})
        {
            var annual=kind=="Annual";
            var form = new Dictionary<string,string>
            {
                ["stock"]=code+","+org, ["column"]="szse", ["tabName"]="fulltext", ["pageNum"]="1", ["pageSize"]="30",
                ["seDate"]=FormattableString.Invariant($"{from:yyyy-MM-dd}~{date:yyyy-MM-dd}"),
                ["sortName"]="time", ["sortType"]="desc", [annual ? "category" : "searchkey"]=term
            };
            using var doc = JsonDocument.Parse(await DisclosureAsync(CnSite+"/new/hisAnnouncement/query",token,form:form));
            var root=doc.RootElement;
            var total=root.GetProperty("totalAnnouncement").GetInt32();
            if (total==0) continue;
            var rows=root.GetProperty("announcements");
            // 专项公告只查询按时间倒序的首页，不据此判定不存在相关风险。
            if (rows.GetArrayLength()!=(kind is "Related" or "Pledge" ? Math.Min(30,total) : total))
                throw new DisclosureException("IndexTruncated");
            foreach (var row in rows.EnumerateArray())
            {
                if (Field(row,"secCode")!=code || Field(row,"orgId")!=org) throw new InvalidDataException();
                var title=Title(Field(row,"announcementTitle"));
                var relevant=kind switch
                {
                    "Annual"=>Regex.IsMatch(title,@"20\d\d年?年度报告(?:全文)?(?:[（(](?:修订|更新|更正).{0,15}[）)])?$"),
                    "Pledge"=>Regex.IsMatch(title,@"(?:股份|股东|股票|股权).{0,40}质押.*公告"),
                    "Related"=>title.Contains("关联交易") && title.Contains("公告") && !title.Contains("核查意见"),
                    _=>Regex.IsMatch(title,@"(?:分派|分配|派息|分红|派发).{0,12}实施公告$")
                };
                if (!relevant) continue;
                var path=Field(row,"adjunctUrl");
                if (!Regex.IsMatch(path,@"\Afinalpage/20[0-9]{2}-[0-9]{2}-[0-9]{2}/[0-9]{8,15}\.PDF\z") ||
                    path.Split('/')[2]!=Field(row,"announcementId")+".PDF") throw new InvalidDataException();
                var published = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(row.GetProperty("announcementTime").GetInt64())
                    .ToOffset(TimeSpan.FromHours(8)).Date);
                if (published!=DateOnly.ParseExact(path.Split('/')[1],"yyyy-MM-dd",CultureInfo.InvariantCulture)) throw new InvalidDataException();
                list.Add(new(kind,title,published,"https://static.cninfo.com.cn/"+path));
            }
        }
        return list;
    }

    private async Task<List<Filing>> HongKongFilingsAsync(string code, DateOnly from, DateOnly date, CancellationToken token)
    {
        var raw=System.Text.Encoding.UTF8.GetString(await DisclosureAsync(HkSite+
            "/search/prefix.do?callback=callback&lang=ZH&type=A&name="+code+"&market=SEHK",token)).Trim();
        if (!raw.StartsWith("callback(",StringComparison.Ordinal) || !raw.EndsWith(");",StringComparison.Ordinal)) throw new InvalidDataException();
        using var prefix=JsonDocument.Parse(raw[9..^2]);
        var id=prefix.RootElement.GetProperty("stockInfo").EnumerateArray().Single(r=>Field(r,"code")==code).GetProperty("stockId").GetInt32();
        if (id<=0) throw new InvalidDataException();
        var query=FormattableString.Invariant($"/search/titleSearchServlet.do?sortDir=0&sortByOptions=DateTime&category=0&market=SEHK&stockId={id}&documentType=-1&fromDate={from:yyyyMMdd}&toDate={date:yyyyMMdd}&title=&searchType=0&t1code=-2&t2Gcode=-2&t2code=-2&rowRange=400&lang=ZH");
        using var response=JsonDocument.Parse(await DisclosureAsync(HkSite+query,token));
        using var rows=JsonDocument.Parse(Field(response.RootElement,"result"));
        var list=new List<Filing>();
        foreach(var r in rows.RootElement.EnumerateArray())
        {
            if(Field(r,"TOTAL_COUNT")!=rows.RootElement.GetArrayLength().ToString(CultureInfo.InvariantCulture))
                throw new DisclosureException("IndexTruncated");
            if (!Regex.Split(Field(r,"STOCK_CODE"),@"<br\s*/?>").Any(c=>c.Trim()==code) || Field(r,"FILE_TYPE")!="PDF") continue;
            var title=Title(Field(r,"TITLE"));
            if (HongKongKind(title) is not { } kind) continue;
            var path=Field(r,"FILE_LINK");
            if (!Regex.IsMatch(path,@"\A/listedco/listconews/(?:sehk|gem)/20[0-9]{2}/[0-9]{4}/[0-9]{10,18}_c\.pdf\z",RegexOptions.IgnoreCase))
                throw new InvalidDataException();
            var published=DateOnly.FromDateTime(DateTime.ParseExact(Field(r,"DATE_TIME"),"dd/MM/yyyy HH:mm",CultureInfo.InvariantCulture));
            list.Add(new(kind,title,published,HkSite+path));
        }
        return list;
    }
    /// <summary>
    /// 按披露易标题分类。半年度报告、业绩说明会、演示材料、董事会日期、业绩预告和快报不是年报或全年业绩，
    /// 下载后只会得到“报告期间待核”，所以不归入这两类。
    /// </summary>
    internal static string? HongKongKind(string title)
    {
        var notice=Regex.IsMatch(title,@"半年度|中期|季度|說明會|推介會|發佈會|演示|簡報|董事會召開日期|董事會會議日期|召開|預告|預增|預減|快報|投資者關係|活動記錄|審核報告|鑒證報告|實現情況");
        return !notice && Regex.IsMatch(title,@"(?:年報|年度報告)(?:[（(].*?[）)])?$") ? "Annual"
            : !notice && Regex.IsMatch(title,@"(?:全年|年度|末期)業績") ? "Results"
            : Regex.IsMatch(title,@"股息|分派") ? "Distribution"
            : Regex.IsMatch(title,@"(?:股東|股份|股權).{0,32}(?:質押|抵押|押記)") ? "Pledge"
            : Regex.IsMatch(title,@"關連交易|關聯交易") ? "Related" : null;
    }
    private static string Field(JsonElement row,string field) => row.GetProperty(field).GetString() ?? throw new InvalidDataException();
    private static string Title(string title) => title.Length <= 400 ? Regex.Replace(title,@"<[^>]+>|\s+","") : throw new InvalidDataException();

    // 每个 Worker 只保留一份待传输原文。按偏移顺序交付，最后一块后立即释放。
    private readonly SemaphoreSlim filingGate = new(1,1);
    private sealed record Transfer(string Ticket,byte[] Pdf,byte[] Hash,int Next,DateTimeOffset Until);
    private Transfer? transfer;
    private async Task<FinancialDataReply> FilingPagesAsync(FinancialDatasetRequest request,CancellationToken token)
    {
        if (request.Codes is not { Count:0 } || request.Tag is not { Length:39 } ticket ||
            !ticket.StartsWith("filing-",StringComparison.Ordinal) || request.Offset is not int offset || offset<0 ||
            request.Period!=null || request.Report!=null || request.Limit!=null) return new("InvalidRequest");
        if (!await filingGate.WaitAsync(0,token)) return new("Busy");
        try
        {
            if (offset==0)
            {
                if (!tickets.TryRemove(ticket,out var target) || target.Time<DateTimeOffset.UtcNow.AddMinutes(-30))
                    return new("Expired");
                transfer=null;
                var pdf=await DisclosureAsync(target.Url,token,true);
                if (!pdf.AsSpan().StartsWith("%PDF-"u8)) return new("InvalidResponse");
                transfer=new(ticket,pdf,SHA256.HashData(pdf),0,DateTimeOffset.UtcNow.AddMinutes(3));
            }
            if (transfer is not { } active || active.Ticket!=ticket || active.Next!=offset || active.Until<DateTimeOffset.UtcNow)
                return new("Expired");
            var size=Math.Min(64000,active.Pdf.Length-offset);
            // 长度和整份 SHA-256 随每块发送，不跨信任边界传递路径或文件句柄。
            var block=new byte[36+size];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(block,active.Pdf.Length);
            active.Hash.CopyTo(block,4);
            Buffer.BlockCopy(active.Pdf,offset,block,36,size);
            transfer=offset+size==active.Pdf.Length?null:active with { Next=offset+size };
            return new("Ok",block);
        }
        catch (SourceBudgetUnavailableException) { return new("RateLimited"); }
        catch (DisclosureException e) { return new(e.Message); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("Unavailable"); }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException)
        { return new("Unavailable"); }
        finally { filingGate.Release(); }
    }
}
