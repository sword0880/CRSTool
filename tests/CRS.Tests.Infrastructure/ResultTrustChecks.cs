using CRS.Application;
using CRS.Domain;
using CRS.Infrastructure;

internal static class ResultTrustChecks
{
    internal static void Run(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "trust")).FullName;
        var store = TestStores.Create(Path.Combine(directory, "store"));
        var start = new DateOnly(2025, 1, 1);
        var end = new DateOnly(2025, 12, 31);
        var source = new SourceReport("fixture.xml", new string('a', 64), "A", start, end, true, true, true);
        var check = new CashReconciliation("A", "USD", start, end, 0, 0, 0, 0, 0, "一致", "", source.File);
        var cases = new[] { "zero", "missing", "rate", "pending", "unverified", "temporary", "unknown", "cost", "refund" };
        foreach (var id in cases)
        {
            var result = new CalculationResult
            {
                Year = 2025, SnapshotId = id, ScopeConfirmed = true, OpeningZero = true,
                Sources = [source], CoveredAccounts = ["A"], CashChecks = id == "missing" ? [] : [check],
                Summary = new(0, 0, 0, 0, 0, 0, 0, id == "zero" ? 0 : 99),
                EstimatedTopUpCny = id == "pending" ? null : 0, CarryEligible = true,
                Reconciled = true, ReconciliationStatus = ReconciliationStatus.Matched,
                DataCompleteness = id == "unverified" ? DataCompleteness.Unconfirmed : DataCompleteness.Confirmed,
                CalculationStatus = CalculationStatus.Completed, UsageLabel = UsageLabel.ReviewReady,
                Rates = [new(2025, "USD", 1, "synthetic", "", "", null, null, id == "temporary", id != "rate")],
                Issues = id switch
                {
                    "unknown" => [new("NEW_CODE", "尚未分类")],
                    "cost" => [new("MISSING_COST", "缺成本")],
                    "refund" => [new("NET_TAX_REFUND", "退税待核对")],
                    _ => []
                }
            };
            store.Save(result);
            store.AddReview(id, "人工依据", "普通说明不能改变资格");
            var loaded = store.Load(id);
            bool complete = id == "zero";
            if (loaded.Complete != complete || loaded.Trust.CanCarry != (id is not ("cost" or "temporary")) ||
                TaxSummaryPresentation.EstimatedAmount(loaded) != (complete ? 0m : null) ||
                loaded.Summary.EstimatedTopUpCny != (complete ? 0m : 99m))
                throw new Exception($"持久化、复核或冻结金额不一致 {id}");
            if (id == "cost")
            {
                try { CarryFiles.Create(loaded); throw new Exception("缺成本仍可结转"); }
                catch (CrsException) { }
            }
            if (id is "zero" or "pending" or "cost")
            {
                var path = Path.Combine(directory, id + ".xlsx");
                ExcelReports.Export(path, loaded);
                var row = CRS.Documents.Excel.ExcelReader.ReadSheet(path, "税务汇总").Last();
                if (complete ? row[1] != "0.00" : !string.IsNullOrWhiteSpace(row[1]))
                    throw new Exception($"Excel 预计金额错误 {id} [{row[1]}]");
            }
        }

        // 模拟旧索引中宽松的完整标识，禁止由摘要 99 恢复被阻断的金额。
        using (var connection = TestStores.Open(store))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE calculations SET complete=1, carry=(SELECT carry FROM calculations WHERE id='zero')";
            command.ExecuteNonQuery();
        }
        if (store.ReadHistoricalCarry("zero", default) is null || store.ReadHistoricalCarry("cost", default) is not null)
            throw new Exception("历史重算复用了缺成本任务的旧结转，或拒绝了有效结转。");
        var page = store.QueryHistory(1, 50).Rows;
        var comparisons = store.CompareImportHistory("zero", default);
        if (page.Count != cases.Length || comparisons.Count != cases.Length ||
            page.Any(r => r.Complete != (r.Id == "zero")) ||
            comparisons.Any(r => r.Complete != (r.Id == "zero") || r.EstimatedTopUpCny != (r.Id == "zero" ? 0m : null)))
            throw new Exception("历史页和同批对比未按当前资格显示冻结金额。");
        Console.WriteLine("可信性通过：九种冻结状态、普通复核、结转、Excel、旧索引与同批对比。");
    }
}
