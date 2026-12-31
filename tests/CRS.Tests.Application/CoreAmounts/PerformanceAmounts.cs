using System.Text.Json;
using CRS.Domain.Performance;

internal static partial class CoreAmountChecks
{
    private static void CheckPerformance(JsonElement c, JsonElement expected)
    {
        var flow = c.GetProperty("flow").GetDecimal();
        var before = c.GetProperty("before").Deserialize<decimal?>();
        var from = new DateOnly(2024, 12, 31);
        var middle = from.AddDays(365);
        var to = flow == 0 ? middle : middle.AddDays(365);
        var source = new PerformanceSource("synthetic", c.GetProperty("id").GetString()!);
        var snapshots = new List<ValuationSnapshot>();
        DateTimeOffset At(DateOnly day, int hour) => new(day.ToDateTime(new(hour, 0)), TimeSpan.Zero);
        void Nav(DateOnly day, decimal amount, ValuationMoment moment = ValuationMoment.EndOfDay)
        {
            snapshots.Add(new($"V{snapshots.Count}", "A", At(day, moment == ValuationMoment.EndOfDay ? 23 : 12),
                day, moment, [new("Cash", "USD", amount)], source, PerformanceQuality.Verified, amount, "USD", true, true));
        }
        Nav(from, c.GetProperty("start").GetDecimal());
        if (before is decimal prior)
        {
            Nav(middle, prior, ValuationMoment.BeforeFlow);
            Nav(middle, prior + flow, ValuationMoment.AfterFlow);
        }
        Nav(to, c.GetProperty("end").GetDecimal());
        var data = new PerformanceData
        {
            Accounts = [new("A", "IBKR", "synthetic", "USD", from)],
            Valuations = snapshots.ToArray(),
            Coverage = [new("A", from, to, true, source, IncomeComplete: true, CostsComplete: true)],
            Events = flow == 0 ? [] : [new("F", "A", At(middle, 12), middle,
                flow > 0 ? InvestmentEventKind.Deposit : InvestmentEventKind.Withdrawal, flow, "USD", source,
                Confirmed: true, Quality: PerformanceQuality.Verified, TimeVerified: true)]
        };
        var result = PerformanceCalculator.Calculate(data, new(["A"], from, to, "USD"));
        decimal? Metric(string key) => result.Metrics.Single(m => m.Id == key).Value;
        Equal(expected.GetProperty("profit").GetDecimal(), Metric("Profit"), "损益");
        Equal(expected.GetProperty("net").GetDecimal(), Metric("NetInvestment"), "净投入");
        Equal(expected.GetProperty("status").GetString(), Metric("Twr") is null ? "MissingFlowNav" : "Available", "流量估值");
        foreach (var name in new[] { "Twr", "Xirr" })
        {
            var target = expected.GetProperty(name.ToLowerInvariant()).Deserialize<decimal?>();
            var value = Metric(name);
            if (target is null || value is null || Math.Abs(target.Value - value.Value) > .000000001m)
                Equal(target, value, name);
        }
    }
}
