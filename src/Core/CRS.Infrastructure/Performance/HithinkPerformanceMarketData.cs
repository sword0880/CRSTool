using System.Text.Json;
using CRS.Application.Performance;
using CRS.Common.Net;
using CRS.Domain.Performance;

namespace CRS.Infrastructure;

internal sealed class HithinkPerformanceMarketData(IFinancialDataGateway? gateway=null) : IPerformanceMarketData
{
    private readonly YahooPerformanceMarketData yahoo = new();

    public async Task<PerformanceDocument> FetchAsync(string symbol, DateOnly from, DateOnly to, string currency, CancellationToken cancellation)
    {
        var benchmark = PerformanceBenchmarks.Get(symbol);
        var today = DateOnly.FromDateTime(CRS.Timing.BeijingClock.Now.DateTime);
        // The provider offers a rolling five-year window; request the complete range from one provider.
        if (benchmark.Currency != "CNY" || from.AddDays(-7) < today.AddYears(-5) || gateway is null || !(await gateway.ReadSettingsAsync(cancellation)).Enabled)
            return await yahoo.FetchAsync(symbol, from, to, currency, cancellation);
        if (from >= to || to > today || currency is not ("CNY" or "USD" or "HKD"))
            throw new CrsException("指数查询区间或报告币种无效。");
        return await FetchHithinkAsync(benchmark, from, to, currency, cancellation);
    }

    private async Task<PerformanceDocument> FetchHithinkAsync(PerformanceBenchmark benchmark,DateOnly from,DateOnly to,string currency,CancellationToken cancellation)
    {
        var symbol=benchmark.Symbol;
        var ticker = benchmark.Ticker.Replace(".SS", ".SH", StringComparison.Ordinal);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            var (quotes,responses) = await FetchChunksAsync(ticker,from.AddDays(-7),to,deadline.Token);
            if (!quotes.Any(q => q.Date <= from) || !quotes.Any(q => q.Date >= to.AddDays(-7)))
                throw new CrsException("同花顺返回的指数数据未覆盖所选区间，原有资料已保留。");
            var fx = currency == benchmark.Currency ? new YahooPerformanceMarketData.QuoteResponse([], "") :
                await YahooPerformanceMarketData.FetchFxAsync(benchmark.Currency, currency, from, to, deadline.Token);
            if (currency != benchmark.Currency && fx.Quotes.Length == 0) throw new CrsException("指数汇率数据缺失。");
            var raw = JsonSerializer.SerializeToUtf8Bytes(new { Provider = "Hithink Finance", Symbol = symbol, Ticker = ticker, From = from, To = to, Responses = responses, YahooFx = fx.Json });
            var hash = PerformanceCodec.Hash(raw);
            var prices = quotes.Select(q => new SecurityPrice($"Hithink:{symbol}:{q.Date:yyyy-MM-dd}", symbol, "INDEX", benchmark.Currency, q.Date, q.Close, new(hash, $"{ticker}:{q.Date:yyyy-MM-dd}"), PerformanceQuality.Reconstructed))
                .Concat(fx.Quotes.Select(q => new SecurityPrice($"Yahoo:FX:{symbol}:{benchmark.Currency}{currency}:{q.Date}", benchmark.Currency + currency, "INDEX_FX", currency, q.Date, q.Close, new(hash, $"{benchmark.Currency}{currency}:{q.Date}"), PerformanceQuality.Reconstructed))).ToArray();
            return new(hash, $"同花顺 {symbol} {from:yyyy-MM-dd} - {to:yyyy-MM-dd}", new PerformanceData { Prices = prices }, raw, "HithinkIndexJSON");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new CrsException("同花顺指数更新超时。"); }
        catch (HithinkFinanceException error) { throw new CrsException(error.Message); }
        catch (Exception error) when (InvalidProviderResponse(error))
        { throw new CrsException("同花顺指数或汇率数据无效，原有资料已保留。"); }
    }

    private async Task<((DateOnly Date,decimal Close)[] Quotes,List<string> Responses)> FetchChunksAsync(string ticker,DateOnly from,DateOnly to,CancellationToken token)
    {
        var quotes=new List<(DateOnly Date,decimal Close)>();
        var responses=new List<string>();
        for(var cursor=from;cursor<=to;)
        {
            var end=cursor.AddDays(Math.Min(179,to.DayNumber-cursor.DayNumber));
            var reply=await gateway!.FetchAsync(new("index",ticker,cursor,end),token);
            if (reply.Status!="Ok" || reply.Response is null) throw new CrsException("Hithink: "+reply.Status);
            responses.Add(System.Text.Encoding.UTF8.GetString(reply.Response));
            quotes.AddRange(Parse(reply.Response,cursor,end,allowEmpty:end.DayNumber-cursor.DayNumber<7));
            cursor=end.AddDays(1);
        }
        return (quotes.ToArray(),responses);
    }

    private static bool InvalidProviderResponse(Exception error) => error is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or OverflowException or HttpRequestException;

    internal static (DateOnly Date, decimal Close)[] Parse(byte[] response, DateOnly from, DateOnly to,bool allowEmpty=false)
    {
        using var json = JsonDocument.Parse(response);
        var data = json.RootElement.GetProperty("data");
        if (data.GetProperty("adjust").ValueKind != JsonValueKind.Null) throw new CrsException("指数复权口径不符。");
        var quotes = data.GetProperty("item").EnumerateArray().Select(row =>
            (Date: HithinkFinanceClient.BeijingDate(row.GetProperty("date_ms").GetInt64()), Close: row.GetProperty("close_price").GetDecimal())).ToArray();
        if ((!allowEmpty && quotes.Length == 0) || quotes.Any(q => q.Date < from || q.Date > to || q.Close <= 0) || quotes.Select(q => q.Date).Distinct().Count() != quotes.Length)
            throw new CrsException("同花顺指数日线缺失、重复或超出查询区间。");
        return quotes.OrderBy(q => q.Date).ToArray();
    }
}
