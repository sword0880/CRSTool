using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

public sealed partial class FinancialDataService
{
    public FutuConnection ReadFutuConnection(string sid) => store.ReadFutuConnection(sid);
    public FutuConnection SaveFutuConnection(string sid,FutuConnectionEdit edit) => store.SaveFutuConnection(sid,edit);
    public FutuCredential ReadPersonalFutu(string sid) => store.ReadPersonalFutu(sid);
    public FutuSettings SavePersonalFutu(string sid, FutuEdit edit) => store.SavePersonalFutu(sid, edit);

    private sealed record Grant(string Sid, long Revision, string Id, string Key, string[] Markets, DateTimeOffset End)
    {
        // 随授权引用一起过期。只允许查询在本次授权中实际读到的订单。
        public ConcurrentDictionary<string,string> Orders { get; } = new();
        public string? Remember(string market,string? order)
        {
            if (order is not {Length:>0 and <=32} || !order.All(char.IsAsciiLetterOrDigit)) return null;
            var key=Digest($"{Key}/{market}/{order}");
            if (Orders.Count<6000) Orders.TryAdd(key,order);
            return key;
        }
    }
    private sealed record Continuation(string Reference, string Dataset, FutuAccountRow[] Rows, int Offset, string? Next,
        HashSet<string> Seen, DateOnly? From, DateOnly? To);
    private readonly ConcurrentDictionary<string, Grant> grants = new();
    private readonly ConcurrentDictionary<string, Continuation> continuations = new();
    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Keep<T>(ConcurrentDictionary<string,T> cache,T value)
    {
        if (cache.Count >= 512) throw new InvalidDataException();
        var key = Guid.NewGuid().ToString("N");
        cache[key] = value;
        _ = ExpireAsync();
        return key;
        async Task ExpireAsync()
        {
            await Task.Delay(TimeSpan.FromMinutes(5));
            cache.TryRemove(key, out _);
        }
    }

    public async Task<FutuAccountPage> ReadAccountAsync(string sid, FutuAccountRead request, CancellationToken token)
    {
        using var initial = store.ReadPersonalFutu(sid);
        var config = initial.Settings.Configuration;
        if (!config.Enabled || !config.HasKey) return new("NotConfigured");
        bool Valid() {
            using var current = store.ReadPersonalFutu(sid);
            return current.Settings.Configuration.Enabled && current.Settings.Configuration.Revision == config.Revision;
        }
        try
        {
            if (request.OrderKey!=null && request.Dataset!="fees") return new("InvalidRequest");
            if (request is { Dataset:"accounts", Reference:null, Cursor:null, From:null, To:null })
            {
                var result = await Fetch(FutuTradeQuery.Accounts());
                if (result.Status != "Ok") return new(result.Status);
                var choices = new List<FutuAccountChoice>();
                foreach (var row in result.Data!.Value.GetProperty("accounts").EnumerateArray())
                {
                    var id = Text(row,"account_id_str");
                    if (id is not { Length: > 0 and <= 32 } || !id.All(char.IsAsciiDigit) || choices.Count >= 64)
                        return new("InvalidResponse");
                    var markets = row.GetProperty("enable_market").EnumerateArray()
                        .Select(x => x.GetInt32() switch { 1 => "HK", 2 => "US", _ => "" })
                        .Where(x => x.Length > 0).Distinct().ToArray();
                    var firm = Label(Text(row,"security_firm"));
                    var key = Digest($"FUTU/{firm}/{id}");
                    var grant = new Grant(sid, config.Revision, id, key, markets, DateTimeOffset.UtcNow);
                    var mask = id.Length > 4 ? id[^4..] : "";
                    choices.Add(new(Keep(grants, grant), $"富途 ••••{mask}  {firm} {Label(Text(row,"acc_type"))}", markets,key,config.Revision));
                }
                return Valid() ? new("Ok", Accounts:choices.ToArray()) : new("ConfigurationChanged");
            }
            if (request.Reference is not { } reference || !grants.TryGetValue(reference, out var account) ||
                account.Sid != sid || account.Revision != config.Revision) return new("Expired");
            if (request.Dataset=="fees")
            {
                if (request is not { Cursor:null, From:null, To:null, OrderKey:{Length:64} key } ||
                    !account.Orders.TryGetValue(key,out var order)) return new("InvalidRequest");
                var result=await Fetch(FutuTradeQuery.Fees(account.Id,order));
                token.ThrowIfCancellationRequested();
                if (!Valid()) return new("ConfigurationChanged");
                if (!grants.ContainsKey(reference)) return new("Expired");
                if (result.Status!="Ok") return new(result.Status);
                var fee=ReadOrderFee(result.Data!.Value,order,key);
                return new("Ok",AccountKey:account.Key,AsOf:account.End,Fee:fee);
            }
            // 只接受历史数据集的显式日期。以北京时间零点分窗，今日止于授权快照时间。
            long end = account.End.ToUnixTimeMilliseconds() * 1000, start = end - 30L * 86400000000;
            if (request.From!=null || request.To!=null)
            {
                var zone=TimeSpan.FromHours(8);
                if (request.Dataset is not ("HK" or "US" or "cash") ||
                    request.From is not {} from || request.To is not {} to || from.Year<2000 || from>to ||
                    to>DateOnly.FromDateTime(account.End.ToOffset(zone).DateTime) || to.DayNumber-from.DayNumber>=30)
                    return new("InvalidRequest");
                long Midnight(DateOnly date) => new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue),zone).ToUnixTimeMilliseconds()*1000;
                start=Midnight(from);
                end=Math.Min(end,Midnight(to.AddDays(1)));
                if (end<=start) return new("InvalidRequest");
            }
            var page = new Continuation(reference, request.Dataset, [], 0, null, [],request.From,request.To);
            if (request.Cursor is { } cursor)
            {
                if (!continuations.TryGetValue(cursor, out var saved) || saved.Reference != reference ||
                    saved.Dataset != request.Dataset || saved.From!=request.From || saved.To!=request.To ||
                    !continuations.TryRemove(cursor, out _)) return new("Expired");
                page = saved;
            }
            if (page.Offset == page.Rows.Length)
            {
                var query = request.Dataset switch
                {
                    "funds" => FutuTradeQuery.Funds(account.Id),
                    "positions" => FutuTradeQuery.Positions(account.Id),
                    "cash" => FutuTradeQuery.CashLogs(account.Id,start,end,page.Next),
                    "HK" or "US" when account.Markets.Contains(request.Dataset) =>
                        FutuTradeQuery.Fills(account.Id,request.Dataset,start,end,page.Next),
                    _ => null
                };
                if (query == null) return new("InvalidRequest");
                var result = await Fetch(query);
                if (result.Status != "Ok") return new(result.Status);
                var data = result.Data!.Value;
                string? next = null;
                if (query.Endpoint is "fills" or "cash-logs" && !data.GetProperty("completed").GetBoolean())
                {
                    next = Text(data,"page_flag");
                    if (!FutuTradeQuery.IsSafeCursor(next) || !page.Seen.Add(next!) || page.Seen.Count > 100)
                        return new("InvalidCursor");
                }
                var rows = ProjectRows(query.Endpoint,data,account,request.Dataset);
                if (rows.Length > 3000) return new("PayloadTooLarge");
                page = page with { Rows = rows, Offset = 0, Next = next };
            }
            token.ThrowIfCancellationRequested();
            if (!Valid()) return new("ConfigurationChanged");
            var batch = page.Rows.Skip(page.Offset).Take(10).ToArray();
            var offset = page.Offset + batch.Length;
            var more = offset < page.Rows.Length || page.Next != null;
            return new("Ok", Rows:batch, Cursor:more ? Keep(continuations,page with { Offset = offset }) : null,
                AccountKey:account.Key, AsOf:account.End,From:request.From,To:request.To);
        }
        catch (SourceBudgetUnavailableException) { return new("RateLimited"); }
        catch (CryptographicException) { return new("AuthorizationFailed"); }
        catch (HttpRequestException) { return new("Unavailable"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("Unavailable"); }
        catch (Exception e) when (e is OverflowException or FormatException or InvalidOperationException or KeyNotFoundException or
            InvalidDataException or JsonException or ArgumentOutOfRangeException) { return new("InvalidResponse"); }

        async Task<FutuTradeResponse> Fetch(FutuTradeQuery query)
        {
            using var lease = await sources.AcquireAsync("futu-trade", FutuQuoteClient.Host,
                new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0), token);
            if (!Valid()) return new(0,"ConfigurationChanged",null,null,null);
            var response = await (futuTrade ?? new FutuTradeClient()).GetAsync(initial, query, token);
            lease.Complete(response.Status switch {
                "RateLimited" => 429, "Unavailable" or "InvalidResponse" => 503,
                "AuthorizationFailed" or "PermissionDenied" => 401, _ => 200 }, response.Retry);
            return response;
        }
    }

    private static FutuOrderFee ReadOrderFee(JsonElement data,string order,string key)
    {
        if (Text(data,"order_id")!=order || Text(data,"currency") is not {Length:3} currency ||
            !currency.All(char.IsAsciiLetterUpper)) throw new FormatException();
        static decimal Read(JsonElement row,string name) =>
            decimal.Parse(row.GetProperty(name).ToString(),NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture);
        var items=new List<FutuFeeItem>();
        if (data.TryGetProperty("fees",out var list))
        {
            foreach (var item in list.EnumerateArray())
            {
                if (items.Count>=32) throw new FormatException();
                items.Add(new(Label(Text(item,"type"))??"其他费用",Read(item,"amount")));
            }
        }
        return new(key,currency,Read(data,"total_fee"),items.ToArray());
    }

    private static FutuAccountRow[] ProjectRows(string endpoint, JsonElement data, Grant account,string market)
    {
        static string Field(JsonElement row, string key) => Text(row,key) switch
        {
            null => "", { Length: <= 80 } value => value, _ => throw new FormatException()
        };
        static decimal? Amount(JsonElement row,string key)
        {
            if (!row.TryGetProperty(key,out var value) || value.ValueKind == JsonValueKind.Null || value.ToString()=="") return null;
            return decimal.Parse(value.ToString(),NumberStyles.Float,CultureInfo.InvariantCulture);
        }
        if (endpoint == "funds")
        {
            var ccy = Field(data,"currency");
            if (ccy != "USD" || Amount(data,"total_assets") is not { } assets) throw new FormatException();
            return [new("","净资产",ccy,Value:assets),new("","现金折合",ccy,Value:Amount(data,"cash"))];
        }
        var items = endpoint switch
        {
            "positions" => data, "fills" => data.GetProperty("order_fills"), _ => data.GetProperty("cash_logs")
        };
        return items.EnumerateArray().Select(row =>
        {
            var symbol = Field(row,"code");
            var currency = Field(row,"currency");
            if (endpoint == "positions")
                return new FutuAccountRow(symbol,Field(row,"position_side")+" "+Field(row,"security_type"),currency,
                    Amount(row,"qty") ?? throw new FormatException(),Amount(row,"nominal_price"),Amount(row,"market_val"),
                    row.TryGetProperty("cost_price_valid",out var valid) && valid.ValueKind == JsonValueKind.True ? Amount(row,"cost_price") : null);
            if (endpoint == "fills")
                return new FutuAccountRow(symbol,Field(row,"trd_side")+" "+Field(row,"status"),currency,
                    Amount(row,"qty"),Amount(row,"price"),Time:Micro(Long(row,"create_time") ?? throw new FormatException()),
                    EventKey:Field(row,"deal_id") is { Length: > 0 } id ? Digest(id) : null,
                    OrderKey:account.Remember(market,Text(row,"order_id")));
            return new FutuAccountRow(Field(row,"symbol"),Field(row,"transaction_name"),currency,
                Value:Amount(row,"cash_change"),Time:Field(row,"created_time"));
        }).ToArray();
    }
}
