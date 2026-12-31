using System.Security.Cryptography;
using System.Text.Json;
using CRS.Application;
using CRS.Application.Abstractions;
using CRS.Domain;

internal static partial class CoreAmountChecks
{
    private static void CheckTax(JsonElement input, JsonElement expected, bool multi)
    {
        var rows = input.GetProperty("accounts").Deserialize<Account[]>(Options)!;
        var missing = input.TryGetProperty("missing", out var gap) ? gap.GetString() : null;
        var rates = new FixtureRates(rows, missing != "rate");
        var run = 0;
        CalculationResult Calculate(Account[] accounts)
        {
            var files = accounts.Select(a => a.AccountId).Distinct().ToArray();
            var service = new CalculationService(rates, new FixtureImporter(accounts, missing),
                new NoCarry(), new FixtureEvidence(), timeProvider: new Clock());
            var result = service.Calculate(files, 2025, missing != "opening", true);
            var key = $"{input.GetProperty("id").GetString()}/{++run}";
            CaptureResult(key, result);
            var full = service.Calculate(files, 2025, missing != "opening", true, saveCanonicalSnapshot: true);
            CaptureResult(key + "/full", full);
            CaptureReplay(key, service, full);
            using var snapshot = JsonDocument.Parse(result.SnapshotJson);
            Equal("FIFO_TOTAL_COST_V4", snapshot.RootElement.GetProperty("algorithm").GetString(), "FIFO 版本");
            return result;
        }

        if (!multi) Verify(Calculate(rows));
        else
        {
            var sources = rows.Select(a => Calculate([a])).ToArray();
            var service = new AnnualTaxAggregationService();
            var id = input.GetProperty("id").GetString();
            var forward = service.Aggregate("LOCAL_USER", 2025, sources);
            var reverse = service.Aggregate("LOCAL_USER", 2025, sources.Reverse().ToArray());
            Verify(forward);
            Verify(reverse);
            CaptureAggregate($"{id}/forward", forward, sources);
            CaptureAggregate($"{id}/reverse", reverse, sources);
            if (rows.All(a => a.Broker == "IBKR"))
            {
                Verify(Calculate(rows), true);
                Verify(Calculate(rows.Reverse().ToArray()), true);
            }
        }

        void Verify(CalculationResult result, bool joint = false)
        {
            var s = result.Summary;
            void Amount(string field, decimal actual) => Equal(expected.GetProperty(field).GetDecimal(), actual, field);
            Amount("dividend", s.DividendCny);
            Amount("interest", s.InterestCny);
            Amount("gain", s.GainCny);
            Amount("incomeTax", s.DividendInterestTax);
            Amount("gainTax", s.GainTax);
            Amount("credit", s.ForeignCredit);
            Amount("supplement", s.SupplementTax);
            Equal(expected.GetProperty("estimated").Deserialize<decimal?>(), result.EstimatedTopUpCny, "预计补税");
            Equal(result.EstimatedTopUpCny, s.EstimatedTopUpCny, "摘要预计补税");
            Equal(expected.GetProperty("status").GetString(), result.CalculationStatus.ToString(), "计算状态");
            Equal(expected.GetProperty("reconciliation").GetString(), result.ReconciliationStatus.ToString(), "对账状态");
            var codes = expected.GetProperty("issues").Deserialize<string[]>()!;
            Rows(codes.Where(c => !joint || c != "AGGREGATION_INCOMPLETE").ToArray(),
                result.Issues.Select(i => i.Code).Distinct().Order(StringComparer.Ordinal).ToArray(), "问题代码");
            foreach (var refund in rows.Where(r => r.Paid < 0))
                if (!result.Issues.Any(i => i.Code == "NET_TAX_REFUND" && i.Account == refund.AccountId && i.Currency == refund.Currency))
                    throw new Exception("退税提示归属错误");
        }
    }

    private sealed class FixtureImporter(Account[] accounts, string? missing) : IBrokerImporter
    {
        public ImportData Parse(IEnumerable<string> files, string? opening = null, CancellationToken cancellationToken = default)
        {
            var d = new ImportData { Broker = accounts[0].Broker };
            var start = new DateOnly(2025, 1, missing == "coverage" ? 2 : 1);
            var end = new DateOnly(2025, 12, 31);
            foreach (var file in files)
            {
                var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(d.Broker + file)));
                d.Sources.Add(new(file, hash, file, start, end, true, true, missing != "positions"));
                if (d.Broker == "FUTU")
                    d.ImportProvenance = [new(1, d.Broker, hash, hash, "synthetic", TaxImportProvenance.FutuAutomaticProjectionVersion)];
            }
            foreach (var a in accounts)
            {
                var id = a.AccountId;
                var cur = a.Currency;
                void Cash(string type, decimal value)
                {
                    if (value != 0) d.Cash.Add(new(id, new(2025, 3, 1), type, cur, value, cur + type, id));
                }
                if (d.Broker == "FUTU")
                    d.AnnualIncome.Add(new(id, id, 2025, cur, a.Dividend, a.Interest, 0, id, "income", 1));
                else
                {
                    Cash("Dividends", a.Dividend);
                    Cash("Broker Interest Received", a.Interest);
                }
                Cash("Withholding Tax", -a.Paid);
                if (a.Gain != 0)
                {
                    var key = new SecurityKey(id, "DEMO", cur, d.Broker);
                    // 以一买一卖表达已知原币价差，不从预期表注入匹配结果。
                    var buy = Trade(key, new(1, 1000, 0, 2025), true, 0) with { File = id, Id = "B" + cur };
                    var sell = Trade(key, new(1, 1000 + a.Gain, 0, 2025), false, 0) with
                        { File = id, Id = "S" + cur, ReportedPnl = a.Gain };
                    d.Trades.AddRange([buy, sell]);
                    d.ReportedSales.Add(sell);
                    foreach (var t in new[] { buy, sell })
                        d.TradeAmountChecks.Add(new(id, "DEMO", cur, t.Id, t.Gross, t.Gross, t.Net, t.Net, "一致", id, "trades", 1));
                }
                var cash = a.Dividend + a.Interest - a.Paid + a.Gain;
                if (missing != "balance")
                    d.CashChecks.Add(new(id, cur, start, end, 0, cash, cash, cash, 0, "一致", "", id));
            }
            return d;
        }
    }

    private sealed class FixtureRates(Account[] rows, bool confirmed) : IExchangeRateProvider
    {
        public string Fingerprint => "fixture";
        public AppliedRate Get(int year, string currency) => new(year, currency,
            rows.Where(a => a.Currency == currency).Select(a => a.Rate).Distinct().Single(),
            "synthetic", "", "", null, null, false, confirmed);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class NoCarry : ICarryValidator
    {
        public void Validate(CarryDocument document, int year, string[] accounts) => throw new NotSupportedException();
    }

    private sealed class FixtureEvidence : ICalculationEvidence
    {
        public string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        public string HashJson(object value) => Hash(JsonSerializer.SerializeToUtf8Bytes(value));
        public string FileHash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        public string InfrastructureAssemblyHash => "synthetic";
    }
}
