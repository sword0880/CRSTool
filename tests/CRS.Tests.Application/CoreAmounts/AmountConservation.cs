using System.Text.Json;
using CRS.Domain;

internal static partial class CoreAmountChecks
{
    // 每周使用额外固定种子，失败时可按相同序列复现。
    internal static void ExtendedConservation()
    {
        foreach (int seed in new[] { 31337, 104729, 8675309, 15485863 })
            CheckConservation(seed);
    }

    private const int Trials = 2048;

    private static void CheckConservation(int seed = 20261231)
    {
        var random = new Random(seed);
        var key = new SecurityKey("A", "DEMO", "USD");
        for (var index = 0; index < Trials; index++)
        {
            var history = new List<Trade>();
            var balance = 0;
            for (int year = 2025; year <= 2027; year++)
            {
                var count = random.Next(1, 5);
                for (int i = 0; i < count; i++)
                {
                    var qty = random.Next(1, 32);
                    balance += qty;
                    var buy = new Order(qty, random.Next(1, 100000) / 100m, random.Next(0, 101) / 100m, year);
                    history.Add(Trade(key, buy, true, history.Count));
                }
                int sell = year == 2027 ? balance : random.Next(1, balance + 1);
                var part = random.Next(1, sell + 1);
                foreach (var qty in new[] { part, sell - part }.Where(q => q > 0))
                {
                    var sale = new Order(qty, random.Next(1, 100000) / 100m, random.Next(0, 101) / 100m, year);
                    history.Add(Trade(key, sale, false, history.Count));
                }
                balance -= sell;
            }

            try { VerifyHistory(history); }
            catch (Exception ex)
            {
                var reduced = history.ToList();
                // 删除仍能复现同一断言的交易，保留合法的单证券交易序列。
                for (int i = reduced.Count - 1; i >= 0; i--)
                {
                    var trial = reduced.Where((_, n) => n != i).ToList();
                    if (!Valid(trial)) continue;
                    try { VerifyHistory(trial); }
                    catch (Exception other) when (other.Message == ex.Message) { reduced = trial; }
                    catch (Exception) { /* 不以其他错误替代原始失败。 */ }
                }
                var path = Path.Combine(Path.GetTempPath(), $"crs-amount-{seed}-{index}-{Guid.NewGuid():N}.json");
                File.WriteAllText(path, JsonSerializer.Serialize(new { Seed = seed, index, ex.Message, reduced, history }));
                throw new Exception($"金额守恒失败 seed={seed} case={index}，合成复现文件 {path}", ex);
            }
        }
        Console.WriteLine($"金额守恒通过 {Trials} 组三年交易，seed={seed}，逐年对照连续历史与反序输入。");
    }

    private static bool Valid(List<Trade> trades)
    {
        decimal qty = 0;
        foreach (var trade in trades)
        {
            qty += trade.Side == "BUY" ? trade.Quantity : -trade.Quantity;
            if (qty < 0) return false;
        }
        return trades.Any(t => t.Side == "SELL");
    }

    private static void VerifyHistory(List<Trade> history)
    {
        List<CostLot> lots = [];
        List<RoundingState> balances = [];
        var all = new List<Match>();
        for (int year = 2025; year <= 2027; year++)
        {
            var trades = history.Where(t => t.Time.Year == year).ToArray();
            var annual = new FifoEngine();
            var matches = annual.Calculate(trades, lots, balances, [], year, (_, _) => 7.1234m);
            var continuous = new FifoEngine();
            var direct = continuous.Calculate(history.AsEnumerable().Reverse(), [], [], [], year, (_, _) => 7.1234m);
            Rows(direct.ToArray(), matches.ToArray(), $"{year} 全历史匹配");
            // 整批清仓后跨年只结转余差，历史累计已分配的整分不再进入新年度。
            // 比较未结算余差和未售完批次本身，另逐笔比较已分配金额。
            var full = continuous.EndingRounding.SingleOrDefault();
            var split = annual.EndingRounding.SingleOrDefault();
            Equal(full?.Key, split?.Key, $"{year} 证券");
            CheckResidual(full?.CostDelta ?? 0, split?.CostDelta ?? 0, $"{year} 成本余差");
            CheckResidual(full?.FeeDelta ?? 0, split?.FeeDelta ?? 0, $"{year} 费用余差");
            Equal(full?.PartialLot?.RecordId, split?.PartialLot?.RecordId, $"{year} 结转批次");
            Equal(full?.PartialLot?.Quantity, split?.PartialLot?.Quantity, $"{year} 初始数量");
            Equal(full?.PartialLot?.Cost, split?.PartialLot?.Cost, $"{year} 初始本金");
            Equal(full?.PartialLot?.Fee, split?.PartialLot?.Fee, $"{year} 初始费用");
            Equal(0, annual.Issues.Count + continuous.Issues.Count, $"{year} 异常");
            lots = annual.EndingLots;
            balances = annual.EndingRounding;
            all.AddRange(matches);
            foreach (var sale in trades.Where(t => t.Side == "SELL"))
            {
                var edges = matches.Where(m => m.SellId == sale.Id).ToArray();
                Equal(sale.Quantity, edges.Sum(m => m.Quantity), sale.Id + " 卖量");
                Equal(sale.Gross, edges.Sum(m => m.Revenue), sale.Id + " 收入");
                Equal(sale.Fee, edges.Sum(m => m.SellFee), sale.Id + " 卖费");
                Equal(sale.Net - edges.Sum(m => m.Cost), edges.Sum(m => m.Gain), sale.Id + " 净损益");
                Equal(decimal.Round(edges.Sum(m => m.Gain) * 7.1234m, 2, MidpointRounding.AwayFromZero),
                    edges.Sum(m => m.GainCny), sale.Id + " 折算");
            }
            var buys = history.Where(t => t.Side == "BUY" && t.Time.Year <= year).ToArray();
            foreach (var buy in buys)
            {
                var left = lots.SingleOrDefault(l => l.RecordId == buy.Id);
                var remaining = buy.Quantity - all.Where(m => m.BuyId == buy.Id).Sum(m => m.Quantity);
                Equal(remaining, left?.Quantity ?? 0, buy.Id + " 买量");
                if (left is null) continue;
                CheckResidual(buy.Gross * remaining / buy.Quantity, left.Cost, buy.Id + " 剩余本金");
                CheckResidual(buy.Fee * remaining / buy.Quantity, left.Fee, buy.Id + " 剩余费用");
            }
            var delta = balances.SingleOrDefault();
            var feeDelta = delta?.FeeDelta ?? 0;
            var costDelta = delta?.CostDelta ?? 0;
            if (Math.Abs(feeDelta) > .005m || Math.Abs(costDelta) > .005m)
                throw new Exception($"{year} 超过半分余差");
            CheckResidual(buys.Sum(t => t.Gross), all.Sum(m => m.Cost - m.BuyFee) +
                lots.Sum(l => l.Cost) + costDelta - feeDelta, $"{year} 本金");
            CheckResidual(buys.Sum(t => t.Fee), all.Sum(m => m.BuyFee) + lots.Sum(l => l.Fee) + feeDelta, $"{year} 买费");
            if (lots.Count == 0)
            {
                Equal(buys.Sum(t => t.Gross + t.Fee), all.Sum(m => m.Cost), $"{year} 清仓总成本");
                Equal(buys.Sum(t => t.Fee), all.Sum(m => m.BuyFee), $"{year} 清仓买费");
            }
        }
    }

    // 仅未舍入循环小数的运算顺序可能产生 decimal 尾差，已结算金额必须完全一致。
    private static void CheckResidual(decimal expected, decimal actual, string field)
    {
        if (Math.Abs(expected - actual) > 0.00000000000000000001m)
            Equal(expected, actual, field);
    }
}
