using System.Text.Json;
using CRS.Infrastructure;

// 只在本地验收使用，包含真实账号、金额及成交编号，不得写入公开日志。
internal sealed record RealAmountDetails(RealTrade[] Trades, RealMatch[] Matches, RealLot[] Lots,
    ForeignTaxPayment[] Withholding, Income[] Income, RealRate[] Rates, decimal IncomeTax,
    decimal GainTax, decimal Credit, decimal? Estimated, bool CanCarry)
{
    internal static RealAmountDetails From(CalculationResult run) => new(
        run.SessionTrades.Select(t => new RealTrade(t.Id, t.Key.Account, t.Key.Currency, t.Side,
            t.Quantity, t.Gross, t.Fee, t.Net)).ToArray(),
        run.Matches.Select(m => new RealMatch(m.BuyId, m.SellId, m.Key.Account, m.Key.Currency,
            m.Quantity, m.Cost, m.BuyFee, m.Revenue, m.SellFee, m.Gain, m.GainCny)).ToArray(),
        run.EndingLots.Select(l => new RealLot(l.RecordId, l.Key.Account, l.Key.Currency,
            l.Quantity, l.Cost, l.Fee)).ToArray(),
        run.TaxInputs!.ForeignTax.ToArray(), run.TaxInputs.Income.ToArray(),
        run.Rates.Select(r => new RealRate(r.Currency, r.Value, r.SourceConfirmed, r.Provisional)).ToArray(),
        run.Summary.DividendInterestTax, run.Summary.GainTax, run.Summary.ForeignCredit,
        run.Trust.EstimatedTopUpCny, run.Trust.CanCarry);

    // 允许底稿顺序不同，逐行比较且保留重复次数。错误文本不输出身份和金额。
    internal void Verify(RealAmountDetails actual)
    {
        Compare(Trades, actual.Trades, "成交和费用");
        Compare(Matches, actual.Matches, "逐批成本与收益");
        Compare(Lots, actual.Lots, "期末库存");
        Compare(Withholding, actual.Withholding, "原币预扣税");
        Compare(Income, actual.Income, "原币收入");
        Compare(Rates, actual.Rates, "汇率");
        if (IncomeTax != actual.IncomeTax || GainTax != actual.GainTax || Credit != actual.Credit ||
            Estimated != actual.Estimated || CanCarry != actual.CanCarry)
            throw new InvalidDataException("税款、预计金额或结转资格与独立底稿不一致。");
    }

    private static void Compare<T>(T[] expected, T[] actual, string field) where T : notnull
    {
        var counts = actual.CountBy(row => row).ToDictionary();
        if (expected.Length != actual.Length || expected.Any(row =>
            !counts.TryGetValue(row, out var count) || (counts[row] = count - 1) < 0))
            throw new InvalidDataException($"{field}与独立底稿不一致。");
    }

    // 只通过本机子进程管道传给独立核算脚本。始终按未确认的范围与期初导入。
    internal static void ReadPrivateSamples()
    {
        if (!Console.IsOutputRedirected || !Console.IsInputRedirected)
            throw new InvalidOperationException("真实金额仅供私有管道比对。");
        var requests = JsonSerializer.Deserialize<Request[]>(Console.In.ReadToEnd())!;
        var rates = requests.Select(r => r.Year).Distinct().ToDictionary(y => y, WorkerExchangeRateLoader.Load);
        foreach (var request in requests)
        {
            var calculator = CalculationServices.Create(rates[request.Year], request.Broker, request.Year);
            var result = calculator.Calculate(request.Files, request.Year, false, false);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                request.Broker, request.Year, Details = From(result), result.Summary,
                Issues = result.Issues.Select(i => i.Code).Distinct().Order().ToArray(),
                result.EstimatedTopUpCny, result.Complete
            }));
        }
    }

    private sealed record Request(string Broker, int Year, string[] Files);
}

internal sealed record RealTrade(string Id, string Account, string Currency, string Side,
    decimal Quantity, decimal Gross, decimal Fee, decimal Net);
internal sealed record RealMatch(string Buy, string Sell, string Account, string Currency, decimal Quantity,
    decimal Cost, decimal BuyFee, decimal Revenue, decimal SellFee, decimal Gain, decimal GainCny);
internal sealed record RealLot(string Buy, string Account, string Currency, decimal Quantity, decimal Cost, decimal Fee);
internal sealed record RealRate(string Currency, decimal Value, bool SourceConfirmed, bool Provisional);
