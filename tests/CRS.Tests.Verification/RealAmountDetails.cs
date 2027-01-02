using System.Text.Json;
using CRS.Application.Abstractions;
using CRS.Infrastructure;

// 只在本地验收使用，包含真实账号、金额及成交编号，不得写入公开日志。
internal sealed record RealAmountDetails(RealTrade[] Trades, RealMatch[] Matches, RealLot[] Lots,
    ForeignTaxPayment[] Withholding, Income[] Income, RealRate[] Rates, decimal IncomeTax,
    decimal GainTax, decimal Credit, decimal? Estimated, bool CanCarry)
{
    internal static RealAmountDetails From(CalculationResult run) => new(
        run.SessionTrades.Select(t => new RealTrade(t.Id, t.Key.Account, t.Key.Currency, t.Key.Instrument, t.Key.Market, t.Side,
            t.Quantity, t.Gross, t.Fee, t.Net, DateOnly.FromDateTime(t.Time.Date))).ToArray(),
        run.Matches.Select(m => new RealMatch(m.BuyId, m.SellId, m.Key.Account, m.Key.Currency,
            m.Key.Instrument, m.Key.Market, m.Quantity, m.Cost, m.BuyFee, m.Revenue, m.SellFee, m.Gain, m.GainCny,
            m.BuyDate, m.SellDate)).ToArray(),
        run.EndingLots.Select(l => new RealLot(l.RecordId, l.Key.Account, l.Key.Currency,
            l.Key.Instrument, l.Key.Market, l.Quantity, l.Cost, l.Fee, DateOnly.FromDateTime(l.BuyTime.Date))).ToArray(),
        run.TaxInputs!.ForeignTax.ToArray(), run.TaxInputs.Income.ToArray(),
        run.Rates.Select(r => new RealRate(r.Currency, r.Value, r.SourceConfirmed, r.Provisional)).ToArray(),
        run.Summary.DividendInterestTax, run.Summary.GainTax, run.Summary.ForeignCredit,
        run.Trust.EstimatedTopUpCny, run.Trust.CanCarry);

    internal static void VerifyRoundTrip(CalculationResult initial, CalculationResult stored, CalculationResult replay)
    {
        // SessionTrades 仅在会话内存在。落库比对冻结输入，重放时逐笔核对从该输入恢复的成交。
        if (!stored.IsFrozen || !stored.IsReplayable || stored.SessionTrades.Count != 0 ||
            stored.CanonicalInputDigest != initial.CanonicalInputDigest || stored.CanonicalInputJson != initial.CanonicalInputJson ||
            stored.ImportedTradeCount != initial.ImportedTradeCount || stored.Summary != initial.Summary)
            throw new InvalidDataException("加密保存后冻结输入、成交笔数或汇总不一致。");
        var expected = From(initial);
        expected.VerifyAmounts(From(stored));
        Compare(initial.CashChecks.ToArray(), stored.CashChecks.ToArray(), "落库现金对账");
        Compare(initial.PnlChecks.ToArray(), stored.PnlChecks.ToArray(), "落库损益对账");
        Compare(initial.CashChecks.ToArray(), replay.CashChecks.ToArray(), "重放现金对账");
        Compare(initial.PnlChecks.ToArray(), replay.PnlChecks.ToArray(), "重放损益对账");
        expected.Verify(From(replay));
    }

    // 允许底稿顺序不同，逐行比较且保留重复次数。错误文本不输出身份和金额。
    internal void Verify(RealAmountDetails actual)
    {
        Compare(Trades, actual.Trades, "成交和费用");
        VerifyAmounts(actual);
    }

    private void VerifyAmounts(RealAmountDetails actual)
    {
        Compare(Matches, actual.Matches, "逐批成本与收益");
        Compare(Lots, actual.Lots, "期末库存");
        Compare(Withholding, actual.Withholding, "原币预扣税");
        Compare(Income, actual.Income, "原币收入");
        Compare(Rates, actual.Rates, "汇率");
        if (IncomeTax != actual.IncomeTax || GainTax != actual.GainTax || Credit != actual.Credit ||
            Estimated != actual.Estimated || CanCarry != actual.CanCarry)
            throw new InvalidDataException("税款、预计金额或结转资格与独立底稿不一致。");
    }

    internal static void Compare<T>(T[] expected, T[] actual, string field) where T : notnull
    {
        var counts = actual.CountBy(row => row).ToDictionary();
        if (expected.Length != actual.Length)
            throw new InvalidDataException($"{field}行数与独立底稿不一致。");
        foreach (var row in expected)
        {
            if (row is null || !counts.TryGetValue(row, out var count) || count == 0)
                throw new InvalidDataException($"{field}与独立底稿不一致。");
            counts[row] = count - 1;
        }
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
            var result = calculator.Calculate(request.Files, request.Year, false, false, saveCanonicalSnapshot: true);
            var replay = calculator.Replay(result);
            From(result).Verify(From(replay));
            var splitMatches = CheckAnnualSplit(request, result, rates);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                request.Broker, request.Year, splitMatches, Details = From(result), result.Summary,
                // 只在管道内比对，排除原件路径和诊断文本。
                Cash = result.CashChecks.Select(c => new { c.Account, c.Currency, c.Start, c.End, c.Starting,
                    c.Movement, c.CalculatedEnding, c.ReportedEnding, c.Difference, c.Status }),
                Pnl = result.PnlChecks.Select(p => new { p.Account, p.Currency, p.TradeId, p.Calculated,
                    p.Reported, p.Difference, p.Status }),
                Issues = result.Issues.Select(i => i.Code).Distinct().Order().ToArray(),
                result.EstimatedTopUpCny, result.Complete
            }));
        }
    }

    // 只验证可追到原买入和唯一升级转仓依据的证券，绝不把局部批次导出为全账户结转。
    private static int CheckAnnualSplit(Request request, CalculationResult result,
        IReadOnlyDictionary<int, IExchangeRateProvider> rates)
    {
        if (request.Broker == "FUTU" ? request.Files.Length <= 2 : request.Files.Length <= 1) return 0;
        var data = request.Broker switch
        {
            "FUTU" => new FutuImporter(request.Year).Parse(request.Files),
            "IBKR" => new IbkrImporter().Parse(request.Files),
            _ => throw new InvalidDataException("不支持的分年核验来源。")
        };
        var keys = result.Matches.Where(m => m.BuyDate.Year < request.Year).Select(m => m.Key).ToHashSet();
        var transfers = new List<FifoAccountTransfer>();
        foreach (var incoming in data.SecurityMovements.Where(m => m is { Type: "账户升级", Direction: "In" })
                     .OrderByDescending(m => m.Date))
        {
            if (!keys.Contains(incoming.Key)) continue;
            var outgoing = data.SecurityMovements.Single(m => m is { Type: "资产进出", Direction: "Out" } &&
                m.Date == incoming.Date && m.File == incoming.File && m.Key.Account != incoming.Key.Account &&
                m.Key with { Account = incoming.Key.Account } == incoming.Key &&
                Math.Abs(m.Quantity) == Math.Abs(incoming.Quantity));
            keys.Add(outgoing.Key);
            transfers.Add(new(outgoing.Key, incoming.Key, incoming.Date, Math.Abs(incoming.Quantity), incoming.File));
        }
        if (keys.Count == 0) return 0;
        var trades = data.Trades.Where(t => keys.Contains(t.Key)).ToArray();
        var accounts = keys.Select(k => k.Account).Distinct().Order().ToArray();
        CarryDocument? carry = null;
        for (var year = trades.Min(t => t.Time.Year); year <= request.Year; year++)
        {
            var engine = new FifoEngine();
            var matches = engine.Calculate(trades.Where(t => t.Time.Year == year), carry?.Lots ?? [],
                carry?.Rounding ?? [], [], year, (y, currency) => rates[y].Get(y, currency).Value,
                accountTransfers: transfers.Where(t => t.Date.Year == year).ToList());
            if (engine.Uncertain.Count != 0) throw new InvalidDataException("分年库存依据不足。");
            if (year == request.Year)
            {
                if (!matches.SequenceEqual(result.Matches.Where(m => keys.Contains(m.Key))))
                    throw new InvalidDataException("结转与连续历史逐笔不一致。");
                return matches.Count(m => m.BuyDate.Year < year);
            }
            var version = engine.EndingRounding.Any(r => r.PartialLot is not null) ? 2 : 1;
            var sample = new CarryDocument(version, year, "private-test-only", accounts,
                engine.EndingLots, engine.EndingRounding);
            carry = CarryFiles.Decode(CarryFiles.Encode(sample));
        }
        throw new InvalidDataException("分年验证缺少成交。");
    }

    private sealed record Request(string Broker, int Year, string[] Files);
}

internal sealed record RealTrade(string Id, string Account, string Currency, string Instrument, string Market, string Side,
    decimal Quantity, decimal Gross, decimal Fee, decimal Net, DateOnly TradeDate);
internal sealed record RealMatch(string Buy, string Sell, string Account, string Currency, string Instrument, string Market, decimal Quantity,
    decimal Cost, decimal BuyFee, decimal Revenue, decimal SellFee, decimal Gain, decimal GainCny, DateOnly BuyDate, DateOnly SellDate);
internal sealed record RealLot(string Buy, string Account, string Currency, string Instrument, string Market,
    decimal Quantity, decimal Cost, decimal Fee, DateOnly BuyDate);
internal sealed record RealRate(string Currency, decimal Value, bool SourceConfirmed, bool Provisional);
