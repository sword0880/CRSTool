using CRS.Domain;

internal static class FifoAllocationChecks
{
    private static readonly SecurityKey Key = new("TEST", "DEMO", "USD");

    public static void Run()
    {
        foreach (int[] split in new int[][] { [3], [1, 2], [2, 1], [1, 1, 1] })
        {
            CheckHalf(split, false);
            CheckHalf(split, true);
        }
        CheckEarlyCarry();
        Console.WriteLine("FIFO 分摊通过：分批半分、两种成本口径、1,225 种跨年拆分及全历史清仓。");
    }

    private static void CheckHalf(int[] split, bool inclusive)
    {
        var sales = split.Select((qty, i) => Trade(2025, i + 2, qty)).ToArray();
        var engine = new FifoEngine();
        CostLot[] opening = inclusive ? [new CostLot
        {
            Key = Key, Symbol = "DEMO", BuyTime = new(2024, 12, 1, 0, 0, 0, TimeSpan.Zero),
            Quantity = 6, Cost = 60.01m, Fee = .01m, CostBasisMode = CostBasisMode.TotalCostIncludesFees,
            RecordId = "OPEN", SourceFile = "opening.xml"
        }] : [];
        Trade[] trades = inclusive ? sales : [Trade(2025, 1, 6, true), .. sales];
        var matches = engine.Calculate(trades, opening, [], [], 2025, Rate);
        // 60.01 × 3/6 = 30.005，买费披露 0.01 × 3/6 = 0.005。
        if (matches.Count != split.Length || matches.Sum(m => m.Cost) != 30.01m ||
            matches.Sum(m => m.BuyFee) != .01m || matches.Sum(m => m.Gain) != 2.99m ||
            matches.Sum(m => m.GainCny) != 20.93m || engine.Issues.Count != 0)
            throw new Exception($"分批 {string.Join("+", split)} 含费口径={inclusive}，预期成本 30.01，实际 {matches.Sum(m => m.Cost)}。");
        var lot = engine.EndingLots.Single();
        if (lot.Quantity != 3 || lot.TotalCost != 30.005m || lot.Fee != .005m ||
            engine.EndingRounding.Single() is not { CostDelta: -.005m, FeeDelta: -.005m, PartialLot.Quantity: 6m })
            throw new Exception("期末成本或半分余差不正确。");

        var close = Trade(2026, 5, 3);
        var next = new FifoEngine();
        var last = next.Calculate([close], engine.EndingLots, engine.EndingRounding, [], 2026, Rate).Single();
        if (last.Cost != 30m || last.BuyFee != 0m || last.Gain != 3m || next.EndingLots.Count != 0 ||
            next.EndingRounding.Single() != new RoundingState(Key, 0m, 0m) || lot.Quantity != 3)
            throw new Exception("次年清仓成本、费用、余差或期初保护失败。");
        if (!inclusive && new FifoEngine().Calculate([.. trades, close], [], [], [], 2026, Rate).Single() != last)
            throw new Exception("全历史与分年清仓结果不同。");
    }

    private static void CheckEarlyCarry()
    {
        // 不论年末停在哪一股，卖到一半时累计本金为 5 × 总股数，买费半分进一。
        for (int size = 4; size <= 100; size += 2)
        for (int sold = 1; sold < size / 2; sold++)
        {
            var first = new FifoEngine();
            var before = first.Calculate([Trade(2025, 1, size, true), Trade(2025, 2, sold)],
                [], [], [], 2025, Rate).Single();
            var next = new FifoEngine();
            var after = next.Calculate([Trade(2026, 3, size / 2 - sold)],
                first.EndingLots, first.EndingRounding, [], 2026, Rate).Single();
            if (before.Cost + after.Cost != size * 5 + .01m || before.BuyFee + after.BuyFee != .01m)
                throw new Exception($"买入 {size} 股、先卖 {sold} 股，跨年累计卖到一半时成本或费用不符。");
        }
    }

    private static decimal Rate(int year, string currency) => 7m;

    private static Trade Trade(int year, int day, int qty, bool buy = false) =>
        new(Key, "DEMO", new(year, 1, day, 10, 0, 0, TimeSpan.Zero), false, buy ? "BUY" : "SELL",
            qty, buy ? 10 : 11, qty * (buy ? 10 : 11), buy ? .01m : 0m, buy ? -qty * 10 - .01m : qty * 11,
            $"T{day}", "synthetic.xml", day, "STK", null);
}
