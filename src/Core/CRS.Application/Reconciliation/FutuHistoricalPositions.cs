namespace CRS.Application;

/// <summary>连续年度资料在进入 FIFO 前先逐年核对份额。数量只能验证库存，不能替代成本。</summary>
internal static class FutuHistoricalPositions
{
    internal static void Check(ImportData data, int year, IReadOnlyList<FifoAccountTransfer> transfers,
        List<Issue> issues, CancellationToken cancellation)
    {
        if (data.Broker != "FUTU" || data.ImportProvenance?.Any(p =>
                p.ProjectionVersion == TaxImportProvenance.FutuHistoryProjectionVersion) != true) return;

        var reports = data.Sources.Where(s => s.Purpose == "AnnualActivity" && !s.Opening).ToArray();
        var available = reports.Where(s => s.HasPositions).Select(s => (s.Account, s.Start.Year)).ToHashSet();
        var trades = data.Trades.ToLookup(t => (t.Key.Account, t.Time.Year));
        var starts = data.BeginningPositions.ToLookup(p => (p.Key.Account,
            p.Date.Month == 12 ? p.Date.Year + 1 : p.Date.Year));
        var ends = data.Positions.ToLookup(p => (p.Key.Account, p.Date.Year));
        var moves = transfers.ToLookup(t => t.Date.Year);
        foreach (var report in reports.Where(s => s.Start.Year < year)
                     .OrderBy(s => s.Start).ThenBy(s => s.Account, StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            var account = report.Account;
            var prior = report.Start.Year;
            if (!report.HasPositions)
            {
                issues.Add(new("MISSING_END_POSITIONS", "历史年度缺少期末持仓，无法核对跨年成本。",
                    account, Date: report.End, File: report.File, AffectsCost: true));
                continue;
            }

            var quantity = Totals(starts[(account, prior)]);
            foreach (var trade in trades[(account, prior)])
                quantity[trade.Key] = quantity.GetValueOrDefault(trade.Key)
                    + (trade.Side == "BUY" ? trade.Quantity : -trade.Quantity);
            foreach (var move in moves[prior])
            {
                if (move.From.Account == account)
                    quantity[move.From] = quantity.GetValueOrDefault(move.From) - move.Quantity;
                if (move.To.Account == account)
                    quantity[move.To] = quantity.GetValueOrDefault(move.To) + move.Quantity;
            }

            var closing = Totals(ends[(account, prior)]);
            var next = available.Contains((account, prior + 1)) ? Totals(starts[(account, prior + 1)]) : null;
            foreach (var key in quantity.Keys.Union(closing.Keys).Union(next?.Keys.AsEnumerable() ?? [])
                         .OrderBy(k => k.Instrument, StringComparer.Ordinal)
                         .ThenBy(k => k.Currency, StringComparer.Ordinal).ThenBy(k => k.Market, StringComparer.Ordinal))
            {
                var reported = closing.GetValueOrDefault(key);
                if (quantity.GetValueOrDefault(key) == reported &&
                    (next is null || next.GetValueOrDefault(key) == reported)) continue;
                issues.Add(new("POSITION_MISMATCH", "历史成交推算数量、券商期末与相邻年度期初未对平，不能沿用该证券成本。",
                    account, Currency: key.Currency, Date: report.End, File: report.File,
                    Instrument: key.Instrument, AffectsCost: true));
            }
        }
    }

    private static Dictionary<SecurityKey, decimal> Totals(IEnumerable<Position> rows) =>
        rows.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Sum(p => p.Quantity));
}
