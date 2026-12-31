namespace CRS.Domain;

public sealed record FifoAccountTransfer(SecurityKey From, SecurityKey To, DateOnly Date, decimal Quantity, string File);

public sealed class FifoEngine
{
    // 显式使用远离零的中点舍入，与 Python ROUND_HALF_UP 保持一致。
    /// <summary>按人民币分的精度四舍五入，中点远离零，与原版金额规则一致。</summary>
    public static decimal Money(decimal value) => AmountPrecision.Round(value);
    public List<Issue> Issues { get; } = [];
    public HashSet<SecurityKey> Uncertain { get; } = [];
    public List<CostLot> EndingLots { get; } = [];
    public List<RoundingState> EndingRounding { get; } = [];
    public Dictionary<SecurityKey, decimal> EndingQuantities { get; } = [];

    /// <summary>隔离账户、证券和币种逐批匹配，保留原始金额及跨年舍入余额；不完整成本阻断相关库存。</summary>
    public List<Match> Calculate(IEnumerable<Trade> input, IEnumerable<CostLot> opening,
        IEnumerable<RoundingState> rounding, IEnumerable<Issue> events, int year, Func<int, string, decimal> rate,
        CancellationToken cancellation = default, IReadOnlyList<FifoAccountTransfer>? accountTransfers = null)
    {
        Issues.Clear(); Uncertain.Clear(); EndingLots.Clear(); EndingRounding.Clear(); EndingQuantities.Clear();
        var trades = FifoOrdering.Trades(input.Where(t => (t.Asset is "STK" or "ETF" ||
            t is { Asset: "FUND", Key.Broker: "FUTU" }) && t.Time.Year <= year)).ToList();
        var openingLots = FifoOrdering.Lots(opening).ToList();
        var transfers = (accountTransfers ?? []).OrderBy(t => t.Date).ToArray();
        CheckOrdering(trades, openingLots);
        var inventory = new FifoInventory(Issues, Uncertain);
        inventory.Restore(rounding, openingLots, trades, year, cancellation);
        CheckCostEvidence(trades, openingLots, transfers, events);
        var matches = new List<Match>();
        var transferIndex = 0;
        foreach (var t in trades)
        {
            cancellation.ThrowIfCancellationRequested();
            var tradeDate = DateOnly.FromDateTime(t.Time.Date);
            while (transferIndex < transfers.Length && transfers[transferIndex].Date <= tradeDate)
                inventory.Move(transfers[transferIndex++], cancellation);
            if (t.Quantity <= 0 || t.Price <= 0 || t.Fee < 0 || t.Gross < 0) throw new CrsException("成交数量、价格或费用无效。");
            var queue = inventory.Get(t.Key);
            if (t.Side == "BUY")
            {
                queue.Enqueue(new CostLot { Key = t.Key, Symbol = t.Symbol, BuyTime = t.Time, HasOffset = t.HasOffset,
                    Quantity = t.Quantity, Cost = t.Gross, Fee = t.Fee, CostBasisMode = CostBasisMode.PrincipalPlusFees,
                    RecordId = t.Id, SourceFile = t.File });
                continue;
            }
            if (t.Side != "SELL") throw new CrsException("交易方向无效。");
            if (Uncertain.Contains(t.Key) || queue.Sum(l => l.Quantity) < t.Quantity)
            {
                Uncertain.Add(t.Key);
                Issues.Add(new("MISSING_COST", "此笔或此前成本不完整，不能使用后续买入恢复可信库存。", t.Key.Account,
                    t.Symbol, t.Key.Currency, DateOnly.FromDateTime(t.Time.Date), t.File, t.Id, t.Key.Instrument, true));
                continue;
            }
            FifoSaleMatcher.MatchSale(t, queue, inventory.Ledger(t.Key), year, rate, matches, cancellation);
        }
        while (transferIndex < transfers.Length)
            inventory.Move(transfers[transferIndex++], cancellation);
        inventory.Export(EndingQuantities, EndingLots, EndingRounding);
        return matches;
    }

    private void CheckOrdering(IEnumerable<Trade> trades, IEnumerable<CostLot> openingLots)
    {
        // 同时刻跨文件或相同行序无法证明先后，不能靠文件选择顺序发布可信成本。
        foreach (var group in trades.GroupBy(t => (t.Key, t.Time)))
            if (group.Count() > 1 && (group.Select(t => t.File).Distinct(StringComparer.Ordinal).Count() > 1
                || group.GroupBy(t => t.Row).Any(rows => rows.Count() > 1)))
                Ambiguous(group.Key.Key, group.Key.Time, FifoOrdering.Trades(group).First().Symbol);
        foreach (var group in openingLots.GroupBy(l => (l.Key, l.BuyTime)))
            if (group.Count() > 1) Ambiguous(group.Key.Key, group.Key.BuyTime, group.First().Symbol);
    }

    private void CheckCostEvidence(IReadOnlyList<Trade> trades, IReadOnlyList<CostLot> openingLots,
        IReadOnlyList<FifoAccountTransfer> transfers, IEnumerable<Issue> events)
    {
        foreach (var group in trades.GroupBy(t => t.Key))
            if (group.Select(t => t.HasOffset).Concat(openingLots.Where(l => l.Key == group.Key).Select(l => l.HasOffset)).Distinct().Count() > 1)
                throw new CrsException("同账户证券混用带时区和无时区时间。");
        var keys = trades.Select(t => t.Key).Concat(openingLots.Select(l => l.Key))
            .Concat(transfers.SelectMany(t => new[] { t.From, t.To })).Distinct().ToArray();
        foreach (var e in events.Where(e => e.AffectsCost))
            foreach (var key in keys)
                if ((e.Account == "" || e.Account == key.Account) && (e.Instrument == "" || e.Instrument == key.Instrument)
                    && (e.Currency == "" || e.Currency == key.Currency)) Uncertain.Add(key);
    }

    // 保留可定位的复核事项，并隔离受影响证券；其他证券仍可独立核算。
    private void Ambiguous(SecurityKey key, DateTimeOffset time, string symbol)
    {
        Uncertain.Add(key);
        Issues.Add(new("AMBIGUOUS_FIFO_ORDER", "同一时刻的批次先后无法由来源行序证明，请核对原始成交顺序。",
            key.Account, symbol, key.Currency, DateOnly.FromDateTime(time.Date), Instrument: key.Instrument, AffectsCost: true));
    }
}
