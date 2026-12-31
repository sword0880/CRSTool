namespace CRS.Application;

/// <summary>仅为有唯一升级依据的富途账户生成 FIFO 转仓指令，其余转仓问题继续保留。</summary>
internal static class FutuAccountTransfers
{
    internal static FifoAccountTransfer[] MatchUpgrades(ImportData data, int year, bool scopeConfirmed,
        bool hasOpeningCarry, List<Issue> issues)
    {
        if (data.Broker != "FUTU" || !scopeConfirmed || !TaxImportProvenance.UsesFutuAutomaticProjection(data.ImportProvenance))
            return [];
        // 期初结转已经包含以前年度的库存变化。
        var movements = data.SecurityMovements.Where(m => m.Date.Year <= year && (!hasOpeningCarry || m.Date.Year == year)).ToArray();
        var activityByDay = movements.ToLookup(m => (m.Key, m.Date));
        var tradeDays = data.Trades.Select(t => (t.Key, Date: DateOnly.FromDateTime(t.Time.Date))).ToHashSet();
        var matched = new List<FifoAccountTransfer>();
        var evidence = new HashSet<(string File, string RecordId)>();
        // 同份年度报表、同日、同一证券和币种的升级记录须有唯一且等量的转出。
        foreach (var group in movements.GroupBy(m => (m.File, m.Date, m.Key.Instrument, m.Key.Market, m.Key.Currency, Math.Abs(m.Quantity))))
        {
            var rows = group.Take(3).ToArray();
            if (rows.Length != 2) continue;
            var incoming = rows.FirstOrDefault(m => m is { Type: "账户升级", Direction: "In" });
            var outgoing = rows.FirstOrDefault(m => m is { Type: "资产进出", Direction: "Out" });
            if (incoming is null || outgoing is null || incoming.Quantity == 0 ||
                incoming.Key.Broker != "FUTU" || outgoing.Key.Broker != "FUTU" ||
                incoming.Key.Account == outgoing.Key.Account || incoming.Key.Instrument == "" || incoming.Key.Market == "" ||
                activityByDay[(incoming.Key, incoming.Date)].Count() != 1 ||
                activityByDay[(outgoing.Key, outgoing.Date)].Count() != 1 ||
                tradeDays.Contains((incoming.Key, incoming.Date)) || tradeDays.Contains((outgoing.Key, outgoing.Date))) continue;
            matched.Add(new(outgoing.Key, incoming.Key, incoming.Date, Math.Abs(incoming.Quantity), incoming.File));
            evidence.Add((incoming.File, $"{incoming.Sheet}:{incoming.Row}"));
            evidence.Add((outgoing.File, $"{outgoing.Sheet}:{outgoing.Row}"));
        }
        issues.RemoveAll(i => i.Code == "UNSUPPORTED_TRANSFER" && evidence.Contains((i.File, i.RecordId)));
        return matched.ToArray();
    }
}
