namespace CRS.Application;

/// <summary>所得归属明细；只支持已导入的股息和利息，不按币种猜测来源国家。</summary>
public sealed record CreditIncome(string Broker, string Account, string Country, string Category, string Currency, decimal Amount);
/// <summary>凭证仅冻结名称和实际文件摘要，不保存正文或本地绝对路径。</summary>
public sealed record CreditProof(string Role, string Name, string Sha256);
/// <summary>税款与所得项目、账户和缴税凭证的一对一关系；排除原因非空时不参与抵免。</summary>
public sealed record CreditPayment(string Broker, string Account, string Country, string Category, string Currency,
    decimal Amount, string Authority, string Reference, string Exclusion, SnapshotList<CreditProof> Proofs);
public sealed record ForeignCreditEvidence(int Version, int Year, SnapshotList<CreditIncome> Income, SnapshotList<CreditPayment> Payments);
/// <summary>按国家汇总本项目支持的分类所得限额，超限仅披露，不自动生成跨年抵免。</summary>
public sealed record CreditCountry(string Country, decimal IncomeCny, decimal LimitCny, decimal PaidCny,
    decimal ExcludedCny, decimal CreditCny, decimal ExcessCny);
public sealed record ForeignCreditAssessment(ForeignCreditEvidence Evidence, SnapshotList<CreditCountry> Countries, decimal CreditCny);

/// <summary>结构化抵免复核：校验原币事实、凭证关系及国家限额，结果仍需核对申报折算口径。</summary>
public static class ForeignCreditReview
{
    public static ForeignCreditAssessment Assess(ForeignCreditEvidence document, int year,
        IReadOnlyList<CalculationResult> sources, IReadOnlyList<AppliedRate> rates)
    {
        ForeignCreditValidation.Validate(document, year, sources);
        var countries = document.Income.Select(row => row.Country)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(country => AssessCountry(document, country, Rate))
            .ToList();
        return new(document, countries, countries.Sum(c => c.CreditCny));

        decimal Rate(string currency)
        {
            var values = rates.Where(r => r.Year == year && r.Currency == currency).Distinct().ToArray();
            if (values.Length != 1 || values[0].Value <= 0)
                throw new CrsException("抵免复核缺少唯一有效的冻结汇率。");
            return values[0].Value;
        }
    }

    private static CreditCountry AssessCountry(ForeignCreditEvidence document, string country,
        Func<string, decimal> rate)
    {
        // 收入按国家与币种合并后折算。已缴与排除税款分别逐笔折算，舍入点不能互换。
        var income = document.Income.Where(i => i.Country == country)
            .GroupBy(i => i.Currency)
            .Sum(g => Money(g.Sum(i => i.Amount) * rate(g.Key)));
        var limit = Money(income * .20m);
        var taxes = document.Payments.Where(t => t.Country == country).ToList();
        var eligible = taxes.Where(t => t.Exclusion == "").Sum(t => Money(t.Amount * rate(t.Currency)));
        var excluded = taxes.Where(t => t.Exclusion != "").Sum(t => Money(t.Amount * rate(t.Currency)));
        return new(country, income, limit, eligible, excluded, Math.Min(eligible, limit), Math.Max(eligible - limit, 0));
    }

    private static decimal Money(decimal amount) => FifoEngine.Money(amount);

    /// <summary>另存抵免复核结果，不改变来源任务。</summary>
    public static CalculationResult Attach(CalculationResult source, ForeignCreditAssessment assessment) =>
        ForeignCreditResultBuilder.Create(source, assessment);
}
