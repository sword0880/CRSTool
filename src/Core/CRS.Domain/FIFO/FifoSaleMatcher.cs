namespace CRS.Domain;

/// <summary>消耗一笔卖出对应的队首批次。历史成交只更新库存，目标年度才折算并输出匹配。</summary>
internal static class FifoSaleMatcher
{
    internal static void MatchSale(Trade sale, Queue<CostLot> queue, FifoCostLedger ledger,
        int year, Func<int, string, decimal> rate, List<Match> matches, CancellationToken cancellation)
    {
        var remaining = sale.Quantity;
        var proceeds = new SaleAllocation();
        var fees = new SaleAllocation();
        var gainsCny = new SaleAllocation();
        while (remaining > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var lot = queue.Peek();
            var quantity = Math.Min(remaining, lot.Quantity);
            var (cost, buyFee) = ledger.Consume(lot, quantity);
            var revenue = proceeds.Add(sale.Gross * quantity / sale.Quantity);
            var sellFee = fees.Add(sale.Fee * quantity / sale.Quantity);
            // cost 是含费原币成本，买费仅披露一次。
            var gain = revenue - sellFee - cost;
            if (sale.Time.Year == year)
            {
                var gainCny = gainsCny.Add(gain * rate(year, sale.Key.Currency));
                matches.Add(new(sale.Key, sale.Symbol, DateOnly.FromDateTime(lot.BuyTime.Date),
                    DateOnly.FromDateTime(sale.Time.Date), quantity, cost, revenue, buyFee, sellFee,
                    gain, gainCny, lot.RecordId, sale.Id, lot.SourceFile, sale.File, lot.CostBasisMode));
            }
            remaining -= quantity;
            if (lot.Quantity == 0) queue.Dequeue();
        }
    }
}
