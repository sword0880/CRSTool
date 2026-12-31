using System.Text.Json;
using System.Text.Json.Nodes;
using CRS.Application;
using CRS.Application.Abstractions;
using CRS.Domain;

internal static partial class CoreAmountChecks
{
    private static void CaptureReplay(string key, CalculationService service, CalculationResult original)
    {
        var replay = service.Replay(original);
        var audit = JsonNode.Parse(replay.SnapshotJson)!.AsObject();
        Equal(original.SnapshotId, replay.ParentSnapshotId, "重放父任务");
        Equal(original.SnapshotId, audit["parentSnapshotId"]!.GetValue<string>(), "重放审计来源");
        Equal(replay.SnapshotId, audit["SnapshotId"]!.GetValue<string>(), "重放运行编号");
        Equal(true, replay.IsFrozen && replay.EvidenceSeal is not null && replay.SnapshotId != original.SnapshotId,
            "重放必须独立封存");
        CaptureResult(key + "/replay", replay);
    }

    private sealed class ReconciliationImporter(ImportData data) : IBrokerImporter
    {
        public ImportData Parse(IEnumerable<string> files, string? opening = null,
            CancellationToken cancellationToken = default) => data;
    }

    private static void CheckOriginalFiles()
    {
        var folder = Directory.CreateTempSubdirectory("crs-replay-");
        var path = Path.Combine(folder.FullName, "A");
        try
        {
            Account[] rows = [new("IBKR", "A", "USD", 1, 1, 0, 0, 0)];
            var service = new CalculationService(new FixtureRates(rows, true), new FixtureImporter(rows, null),
                new NoCarry(), new FixtureEvidence(), timeProvider: new Clock());
            foreach (var full in new[] { false, true })
            {
                File.WriteAllText(path, "IBKRA");
                // 合成导入器按原件名生成来源，重选时可来自其他目录。
                var run = service.Calculate(["A"], 2025, true, true, saveCanonicalSnapshot: full);
                service.VerifyOriginalFiles(run, [path]);
                File.WriteAllText(path, "changed");
                try { service.VerifyOriginalFiles(run, [path]); throw new Exception("接受了被替换的原件"); }
                catch (CrsException ex) when (ex.Message.Contains("历史计算摘要")) { }
                if (!full) continue;
                try { service.Replay(run, new CancellationToken(true)); throw new Exception("取消后仍执行重放"); }
                catch (OperationCanceledException) { }
                Equal(run.CanonicalInputDigest, service.Replay(run).CanonicalInputDigest, "重放独立于被替换的原件");
            }
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }

    private static void CheckReconciliationEdges()
    {
        Account[] rows = [new("IBKR", "A", "USD", 1, 0, 0, 0, 10)];
        foreach (var (id, reported, status) in new (string, decimal?, string)[]
        {
            ("limit", 10.02m, "一致"), ("outside", 9.979m, "存在差异"), ("missing", null, "缺少券商收益"),
            ("quantity", 10, "成本不完整"), ("combined", 11, "存在差异")
        })
        {
            var data = new FixtureImporter(rows, null).Parse(["A"]);
            var sale = data.ReportedSales.Single();
            data.ReportedSales[0] = sale with { ReportedPnl = reported, Quantity = id == "quantity" ? 2 : 1 };
            var cash = data.CashChecks.Single();
            data.CashChecks.Add(cash with { Start = new(2024, 1, 1), End = new(2024, 12, 31), Status = "存在差异" });
            if (id == "combined")
            {
                data.Positions.Add(new(sale.Key, sale.Symbol, new(2025, 12, 31), 1));
                data.CashChecks[0] = cash with { Status = "存在差异", Reason = "余额不同" };
            }
            var service = new CalculationService(new FixtureRates(rows, true), new ReconciliationImporter(data),
                new NoCarry(), new FixtureEvidence(), timeProvider: new Clock());
            var result = service.Calculate(["A"], 2025, true, true, saveCanonicalSnapshot: true);
            Equal(status, result.PnlChecks.Single().Status, id);
            Equal(1, result.CashChecks.Count, "排除上年现金");
            if (id == "combined")
                Rows(["POSITION_MISMATCH", "PNL_REVIEW", "CASH_REVIEW"], result.Issues.Select(i => i.Code).ToArray(), id);
            CaptureResult("CHECK/" + id, result);
            CaptureReplay("CHECK/" + id, service, result);
        }
    }

    private static void CheckCreditRounding()
    {
        var source = new CalculationResult
        {
            SnapshotId = "SYNTHETIC", Year = 2025, CoveredAccounts = ["A"],
            Summary = new(100, 0, 0, 20, 0, 0, 20),
            TaxInputs = new(1, TaxEngine.PolicyVersion, [new("A", 2025, "USD", 100, 0)],
                [new("A", 2025, "USD", 25)]),
            Rates = [new(2025, "USD", 1, "fixture", "", "", null, null, false, true)]
        };
        CreditIncome Income(string country, decimal value) => new("IBKR", "A", country, "Dividend", "USD", value);
        CreditPayment Payment(string country, decimal amount, char id, string exclusion = "") =>
            new("IBKR", "A", country, "Dividend", "USD", amount, "fixture", id.ToString(), exclusion,
                [new("TaxReceipt", "receipt", new string(id, 64))]);
        var document = new ForeignCreditEvidence(1, 2025,
            [Income("US", 20.005m), Income("US", 29.995m), Income("HK", 50)],
            [Payment("US", 15, 'a'), Payment("HK", 1.005m, 'b'), Payment("HK", 1.005m, 'c'),
                Payment("HK", 2.005m, 'd', "Refunded")]);
        var assessment = ForeignCreditReview.Assess(document, 2025, [source], source.Rates);
        Rows([new CreditCountry("HK", 50, 10, 2.02m, 2.01m, 2.02m, 0),
              new CreditCountry("US", 50, 10, 15, 0, 10, 5)], assessment.Countries.ToArray(), "分国折算");
        var derived = ForeignCreditReview.Attach(source, assessment);
        Equal(7.98m, derived.Summary.SupplementTax, "抵免派生辅助金额");
        Equal<decimal?>(null, derived.EstimatedTopUpCny, "派生不解除复核");
        Equal(false, derived.IsReplayable, "派生禁用旧重放");
        var fields = JsonSerializer.SerializeToNode(derived)!.AsObject();
        var audit = JsonNode.Parse(derived.SnapshotJson)!.AsObject();
        Equal(derived.SnapshotId, audit["snapshotId"]!.GetValue<string>(), "抵免审计编号");
        fields.Remove("SnapshotId");
        audit.Remove("snapshotId");
        audit.Remove("createdUtc");
        fields["SnapshotJson"] = audit;
        Capture("CREDIT/countries", new { fields, derived.Trust });
    }
}
