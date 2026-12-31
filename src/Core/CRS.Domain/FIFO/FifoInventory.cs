namespace CRS.Domain;

/// <summary>每次计算独占库存和成本账。仅在期初复制、整仓迁移与期末导出时转换批次。</summary>
internal sealed class FifoInventory(List<Issue> issues, HashSet<SecurityKey> uncertain)
{
    private readonly Dictionary<SecurityKey, Queue<CostLot>> stocks = [];
    private readonly Dictionary<SecurityKey, FifoCostLedger> ledgers = [];

    internal void Restore(IEnumerable<RoundingState> rounding, IReadOnlyList<CostLot> openingLots,
        IReadOnlyList<Trade> trades, int year, CancellationToken cancellation)
    {
        foreach (var r in rounding)
        {
            if (Math.Abs(r.CostDelta) > .005m || Math.Abs(r.FeeDelta) > .005m || ledgers.ContainsKey(r.Key))
                throw new CrsException("结转舍入余额重复或超出半分。");
            ledgers[r.Key] = new(r);
        }
        foreach (var lot in openingLots)
        {
            cancellation.ThrowIfCancellationRequested();
            if (lot.Quantity <= 0 || lot.Cost < 0 || lot.Fee < 0) throw new CrsException("期初批次数量或成本无效。");
            if (lot.CostBasisMode == CostBasisMode.Unknown)
            {
                uncertain.Add(lot.Key);
                issues.Add(new("MISSING_COST", "期初 LOT 未声明成本是否含费，不能形成完整收益。", lot.Key.Account,
                    lot.Symbol, lot.Key.Currency, DateOnly.FromDateTime(lot.BuyTime.Date), lot.SourceFile, lot.RecordId,
                    lot.Key.Instrument, true));
                continue;
            }
            if (trades.Any(t => t.Key == lot.Key && t.Time.Year < year)) throw new CrsException("期初批次与历史成交重叠。");
            Get(lot.Key).Enqueue(lot.Copy());
        }
        foreach (var (key, ledger) in ledgers)
            ledger.Restore(stocks.GetValueOrDefault(key)?.FirstOrDefault());
    }

    internal FifoCostLedger Ledger(SecurityKey key)
    {
        if (!ledgers.TryGetValue(key, out var ledger))
            ledgers[key] = ledger = new FifoCostLedger();
        return ledger;
    }

    // 获取当前证券库存队列；首次出现时创建独立库存。
    internal Queue<CostLot> Get(SecurityKey key)
    {
        if (!stocks.TryGetValue(key, out var q)) stocks[key] = q = new();
        return q;
    }

    internal void Move(FifoAccountTransfer transfer, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var source = Get(transfer.From);
        var target = Get(transfer.To);
        // 仅完整库存、无同证券目标库存时保留原始成本顺序和舍入余差。
        if (uncertain.Contains(transfer.From) || uncertain.Contains(transfer.To) ||
            source.Sum(l => l.Quantity) != transfer.Quantity || target.Count != 0 || ledgers.ContainsKey(transfer.To))
        {
            uncertain.Add(transfer.From);
            uncertain.Add(transfer.To);
            issues.Add(new("FUTU_UPGRADE_COST_GAP", "券商升级转入转出已配对，但原账户成本库存不完整或目标账户存在历史库存。",
                transfer.To.Account, Currency: transfer.To.Currency, Date: transfer.Date, File: transfer.File,
                Instrument: transfer.To.Instrument, AffectsCost: true));
            return;
        }
        foreach (var lot in source)
            target.Enqueue(new CostLot
            {
                Key = transfer.To, Symbol = lot.Symbol, BuyTime = lot.BuyTime, HasOffset = lot.HasOffset,
                RecordId = lot.RecordId, SourceFile = lot.SourceFile, Quantity = lot.Quantity,
                Cost = lot.Cost, Fee = lot.Fee, CostBasisMode = lot.CostBasisMode
            });
        source.Clear();
        if (ledgers.Remove(transfer.From, out var ledger)) ledgers.Add(transfer.To, ledger);
    }

    internal void Export(Dictionary<SecurityKey, decimal> quantities, List<CostLot> lots, List<RoundingState> rounding)
    {
        foreach (var (key, queue) in stocks)
        {
            quantities[key] = queue.Sum(l => l.Quantity);
            if (!uncertain.Contains(key)) lots.AddRange(queue.Select(l => l.Copy()));
        }
        rounding.AddRange(ledgers.Where(p => !uncertain.Contains(p.Key)).Select(p => p.Value.Balance(p.Key)));
    }
}
