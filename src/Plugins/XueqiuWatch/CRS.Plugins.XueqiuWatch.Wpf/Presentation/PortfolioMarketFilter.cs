using System.IO;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

// 组合代码本身不含市场。只缓存当前修订对应的市场，持仓明细仍由本机 Worker 管理。
internal sealed class PortfolioMarketFilter
{
    private readonly Dictionary<string, (Guid Revision, HashSet<string> Markets)> cache = [];

    internal void Clear() => cache.Clear();

    internal void Remember(PortfolioHeader header, PortfolioSnapshot? snapshot)
    {
        var markets = new HashSet<string>();
        foreach (var stock in snapshot?.Holdings ?? [])
        {
            if (stock.Weight is not > 0) continue;
            var code = stock.Code.Trim().ToUpperInvariant();
            if (code.Length == 6 && code.All(char.IsAsciiDigit))
            {
                markets.Add(WatchProtocol.AShareMarket);
                continue;
            }
            // 同时接受行情接口的 HK.00700、US.AAPL 与雪球标签格式。
            if (code.StartsWith("HK.") || code.StartsWith("US.")) code = code.Remove(2, 1);
            if (code.Length > 32 || code.Contains('$') || code.Contains(')')) continue;
            foreach (var (security, _, _) in WatchInput.StockTags($"$持仓({code})$"))
                markets.Add(security.Market is "沪市" or "深市" or "北交所" ? WatchProtocol.AShareMarket : security.Market);
        }
        cache[header.Symbol] = (header.Revision, markets);
    }

    internal async Task<PortfolioPage> ReadAsync(PortfolioCommand query, string? market,
        Func<PortfolioCommand, CancellationToken, Task<PortfolioPage>> read, CancellationToken token)
    {
        if (market is null or "全部") return await read(query, token);
        // Worker 先按分组和搜索过滤。市场要跨所有页筛选，再按原有置顶、未读、调仓顺序分页。
        var first = await read(query with { Offset = 0 }, token);
        var headers = new List<PortfolioHeader>(first.Items);
        while (headers.Count < first.Total)
        {
            var page = await read(query with { Offset = headers.Count }, token);
            if (page.Items.Length == 0 || page.Total != first.Total)
                throw new InvalidDataException("组合清单已变化，请刷新。");
            headers.AddRange(page.Items);
        }
        if (headers.DistinctBy(h => h.Symbol).Count() != first.Total)
            throw new InvalidDataException("组合清单已变化，请刷新。");

        var matches = new List<PortfolioHeader>();
        foreach (var header in headers)
        {
            token.ThrowIfCancellationRequested();
            if (header.State is "已归档" or "待预览" && header.Synced == null) continue;
            if (!cache.TryGetValue(header.Symbol, out var entry) || entry.Revision != header.Revision)
            {
                var detail = await read(new(header.Symbol, "detail", header.Revision), token);
                Remember(header, detail.Snapshot);
            }
            if (cache[header.Symbol].Markets.Contains(market)) matches.Add(header);
        }
        return first with
        {
            Items = matches.Skip(query.Offset).Take(30).ToArray(), Total = matches.Count, All = matches.Count,
            New = matches.Count(h => h.Unread > 0), Errors = matches.Count(h => h.Issue != null),
            Paused = matches.Count(h => h.State == "已暂停")
        };
    }
}
