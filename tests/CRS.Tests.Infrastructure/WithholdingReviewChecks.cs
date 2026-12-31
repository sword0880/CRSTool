using CRS.Application;
using CRS.Application.Abstractions;
using CRS.Domain;
using CRS.Infrastructure;

internal static class WithholdingReviewChecks
{
    public static void Run(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "withholding")).FullName;
        var service = CalculationServices.Create(new ConfirmedRates());
        CalculationResult Calculate(params string[] files) =>
            service.Calculate(files, 2025, true, true, saveCanonicalSnapshot: true);

        var debit = Report(directory, "A", -10);
        foreach (var refund in new[] { 10, 4 })
        {
            var credit = Report(directory, $"B{refund}", refund);
            var joint = Calculate(debit, credit);
            var repeated = Calculate(debit, credit, debit, credit);
            if (repeated.Sources.Count != joint.Sources.Count || repeated.Summary != joint.Summary ||
                repeated.CanonicalInputDigest != joint.CanonicalInputDigest)
                throw new Exception("重复选择 IBKR 年报改变来源、规范输入或年度金额。");
            var annual = new AnnualTaxAggregationService().Aggregate("LOCAL_USER", 2025,
                [Calculate(debit), Calculate(credit)]);
            foreach (var result in new[] { joint, repeated, Calculate(credit, debit), annual, service.Replay(joint) })
            {
                if (result.CalculationStatus != CalculationStatus.Partial ||
                    result.ReconciliationStatus != ReconciliationStatus.Matched ||
                    result.EstimatedTopUpCny != null || result.Summary.EstimatedTopUpCny != null ||
                    result.Summary.SupplementTax != 30 + refund || result.Summary.ForeignCredit != 10 - refund ||
                    !result.Issues.Any(i => i.Code == "NET_TAX_REFUND" && i.Account == $"B{refund}" && i.Currency == "USD") ||
                    !result.Issues.Any(i => i.Code == "TAX_CREDIT_UNVERIFIED"))
                    throw new Exception($"扣税 10、退税 {refund} 必须分别复核，实际为 {result.CalculationStatus}，预计补税 {result.EstimatedTopUpCny}。");
                var facts = result.TaxInputs!.ForeignTax;
                if (facts.Count != 2 || facts.Single(t => t.Account == "A").Amount != 10 ||
                    facts.Single(t => t.Account == $"B{refund}").Amount != -refund)
                    throw new Exception("账户原币税款事实丢失。");
            }
        }
        foreach (var file in new[] { Report(directory, "C"), Report(directory, "D", -10, 10) })
        {
            var result = Calculate(file);
            if (!result.Complete || result.EstimatedTopUpCny != 20m)
                throw new Exception("无扣税或同账户同币种年度净零被错误阻断。");
        }
        Console.WriteLine("IBKR 预扣税通过：跨账户完全及部分相抵、逆序、汇总、重放、同账户净零和无扣税。");
    }

    private static string Report(string directory, string account, params int[] taxes)
    {
        var path = Path.Combine(directory, account + ".xml");
        var rows = string.Concat(taxes.Select((amount, i) =>
            $"<CashTransaction accountId='{account}' type='Withholding Tax' currency='USD' amount='{amount}' dateTime='20250401;120000' transactionID='W{i}'/>"));
        File.WriteAllText(path, $"""
            <FlexQueryResponse type="AF"><FlexStatements>
              <FlexStatement accountId="{account}" fromDate="20250101" toDate="20251231">
                <Trades/><OpenPositions/>
                <CashTransactions>
                  <CashTransaction accountId="{account}" type="Dividends" currency="USD" amount="100"
                      dateTime="20250301;120000" transactionID="D"/>
                  {rows}
                </CashTransactions>
                <CashReport><CashReportCurrency accountId="{account}" levelOfDetail="Currency" currency="USD"
                    dividends="100" withholdingTax="{taxes.Sum()}" startingCash="0" endingCash="{100 + taxes.Sum()}"
                    fromDate="20250101" toDate="20251231"/></CashReport>
              </FlexStatement>
            </FlexStatements></FlexQueryResponse>
            """);
        return path;
    }

    private sealed class ConfirmedRates : IExchangeRateProvider
    {
        public string Fingerprint => "synthetic-withholding";
        public AppliedRate Get(int year, string currency) =>
            new(year, currency, 1m, "synthetic", "", "", null, null, false, true);
    }
}
