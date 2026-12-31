using System.Text.Json;
using System.Text.Json.Serialization;
using CRS.Domain;
using CRS.Domain.Performance;

internal static partial class CoreAmountChecks
{
    private sealed record Order(decimal Qty, decimal Gross, decimal Fee, int Year);
    private sealed record Account(string Broker, [property: JsonPropertyName("account")] string AccountId, string Currency, decimal Rate,
        decimal Dividend, decimal Interest, decimal Paid, decimal Gain);
    private sealed record Lot(string Buy, string Account, decimal Qty, decimal Cost, decimal Fee);
    private sealed record Edge(string Buy, string Sale, string Account, int Year, decimal Qty,
        decimal Cost, decimal BuyFee, decimal Revenue, decimal SellFee, decimal Gain);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true
    };

    internal static void Run()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "core-amounts-v1");
        Dictionary<string, JsonElement> Read(string name) =>
            JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllText(Path.Combine(directory, name)))!
                .ToDictionary(r => r.GetProperty("id").GetString()!);
        var cases = Read("inputs.json");
        var answers = Read("expected.json");
        Equal(100, cases.Count, "输入数量");
        Equal(100, answers.Count, "预期数量");
        Equal("V4-2026-12", TaxEngine.PolicyVersion, "税务规则版本，变更需复核基准");
        Equal("Performance.v2", PerformanceCalculator.Version, "绩效版本");
        var counts = new Dictionary<string, int>
        {
            ["FIFO"]=20, ["FEE"]=10, ["CARRY"]=10, ["TAX"]=15, ["FX"]=10, ["MULTI"]=10,
            ["EVENT"]=10, ["PERF"]=10, ["GAP"]=5
        };
        var errors = new List<string>();
        foreach (var (group, count) in counts)
        for (var i = 1; i <= count; i++)
        {
            var id = $"{group}-{i:00}";
            var input = cases[id];
            var expected = answers[id];
            try
            {
                switch (group)
                {
                    case "FIFO" or "FEE" or "CARRY" or "EVENT": CheckInventory(input, expected); break;
                    case "PERF": CheckPerformance(input, expected); break;
                    default: CheckTax(input, expected, group == "MULTI"); break;
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{id} {input.GetProperty("title")} {ex.Message}");
            }
        }
        if (errors.Count != 0) throw new Exception(string.Join(Environment.NewLine, errors));
        Console.WriteLine("独立金额基准通过 100/100，FIFO 20、费用 10、跨年 10、税款 15、汇率 10、多账户 10、事件 10、绩效 10、缺资料 5。");
        CheckOriginalFiles();
        CheckReconciliationEdges();
        CheckCreditRounding();
        CheckFrozenOutputs();
        CheckAggregationBoundaries();
        CheckConservation();
    }

    private static void Equal<T>(T expected, T actual, string field)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{field} 预期 [{expected}]，实际 [{actual}]");
    }

    private static void Rows<T>(T[] expected, T[] actual, string field)
    {
        Equal(expected.Length, actual.Length, field + "数量");
        for (var i = 0; i < actual.Length; i++)
            Equal(expected[i], actual[i], $"{field}[{i}]");
    }

    private static void CheckInventory(JsonElement c, JsonElement expected)
    {
        var key = new SecurityKey("A", "DEMO", "USD", c.TryGetProperty("move", out _) ? "FUTU" : "IBKR");
        var buys = c.GetProperty("buys").Deserialize<Order[]>(Options)!;
        var sales = c.GetProperty("sales").Deserialize<Order[]>(Options)!;
        var rate = c.GetProperty("rate").GetDecimal();
        var hasMove = c.TryGetProperty("move", out var movement);
        var prior = hasMove ? c.GetProperty("prior").GetInt32() : sales.Length;
        var to = key with { Account = "B" };
        var events = new List<Issue>();
        if (c.TryGetProperty("issue", out var issue))
            events.Add(new(issue.GetString()!, "来源未确认", "A", Instrument: "DEMO", AffectsCost: true));
        var trades = new List<Trade>();
        var opening = new List<CostLot>();
        for (var i = 0; i < buys.Length; i++)
        {
            var b = buys[i];
            if (c.TryGetProperty("inclusive", out var flag) && flag.GetBoolean())
                opening.Add(new CostLot { Key = key, Symbol = "DEMO", RecordId = $"B{i+1}", SourceFile = "opening",
                    BuyTime = new(2024, 1, i+1, 12, 0, 0, TimeSpan.Zero), Quantity = b.Qty, Cost = b.Gross,
                    Fee = b.Fee, CostBasisMode = CostBasisMode.TotalCostIncludesFees });
            else trades.Add(Trade(key, b, true, i));
        }
        for (var i = 0; i < sales.Length; i++)
            trades.Add(Trade(i < prior ? key : to, sales[i], false, i));
        FifoAccountTransfer[] moves = hasMove
            ? [new(key, to, new(2025, 2, prior + 1), movement.GetDecimal(), "transfer")] : [];
        var expectedEdges = expected.GetProperty("edges").Deserialize<Edge[]>(Options)!;
        var matches = new List<Match>();
        var engine = new FifoEngine();
        List<RoundingState> rounding = [];
        for (var year = 2025; year <= sales.Max(s => s.Year); year++)
        {
            engine = new();
            var current = engine.Calculate(trades.Where(t => t.Time.Year == year), opening, rounding,
                events, year, (_, _) => rate, accountTransfers: moves);
            Capture($"{c.GetProperty("id").GetString()}/{year}", new
            {
                current, engine.EndingLots, engine.EndingRounding, engine.Issues, engine.Uncertain,
                quantities = engine.EndingQuantities.ToArray()
            });
            if (engine.Uncertain.Count == 0)
            {
                var yearlyGain = expectedEdges.Where(e => e.Year == year).Sum(e => e.Gain);
                Equal(yearlyGain, current.Sum(m => m.GainCny), $"{year} 年度收益");
                var tax = TaxEngine.Calculate([], current, new Dictionary<string, decimal>(), year, (_, _) => rate);
                Equal(yearlyGain, tax.GainCny, $"{year} 税务汇总收益");
            }
            matches.AddRange(current);
            opening = engine.EndingLots;
            rounding = engine.EndingRounding;
        }
        var edges = matches.Select(m => new Edge(m.BuyId, m.SellId, m.Key.Account, m.SellDate.Year, m.Quantity,
            m.Cost, m.BuyFee, m.Revenue, m.SellFee, m.Gain)).ToArray();
        Rows(expectedEdges, edges, "匹配批次");
        Rows(expected.GetProperty("closing").Deserialize<Lot[]>(Options)!,
            opening.Select(l => new Lot(l.RecordId, l.Key.Account, l.Quantity, l.Cost, l.Fee)).ToArray(), "期末库存");
        Rows(expected.GetProperty("issues").Deserialize<string[]>()!, engine.Issues.Select(i => i.Code).ToArray(), "问题");
        var uncertain = engine.Uncertain.Count > 0;
        Equal(expected.GetProperty("status").GetString(), uncertain ? "Uncertain" : "Matched", "成本状态");
        Equal(expected.GetProperty("gain").Deserialize<decimal?>(), uncertain ? (decimal?)null : matches.Sum(m => m.GainCny), "已知收益");
    }

    private static Trade Trade(SecurityKey key, Order order, bool buy, int index) =>
        new(key, "DEMO", new(order.Year, buy ? 1 : 2, index + 1, 12, 0, 0, TimeSpan.Zero), false,
            buy ? "BUY" : "SELL", order.Qty, order.Gross / order.Qty, order.Gross, order.Fee,
            (buy ? -order.Gross : order.Gross) - order.Fee, (buy ? "B" : "S") + (index + 1),
            "synthetic", index + 1, "STK", null);
}
