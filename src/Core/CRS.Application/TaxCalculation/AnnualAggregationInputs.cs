namespace CRS.Application;

/// <summary>在合并明细前逐来源核对归属。保留校验顺序，空缺事实与越界事实分别处理。</summary>
internal sealed record AnnualAggregationInputs(List<string> Accounts, List<AppliedRate> Rates,
    List<TaxCalculationInputs> Facts)
{
    internal static AnnualAggregationInputs Prepare(string taxpayerScopeId, int year,
        IReadOnlyCollection<CalculationResult> results)
    {
        var accounts = ValidateScope(taxpayerScopeId, year, results);
        var rates = CollectRates(year, results);
        var facts = CollectFacts(year, results);
        return new(accounts, rates, facts);
    }

    private static List<string> ValidateScope(string taxpayerScopeId, int year,
        IReadOnlyCollection<CalculationResult> results)
    {
        if (string.IsNullOrWhiteSpace(taxpayerScopeId)) throw new CrsException("纳税人范围标识不能为空。");
        if (results.Count == 0) throw new CrsException("至少需要一份账户计算结果才能进行年度聚合。");
        // 汇总也必须拒绝封存后被修改的来源，不能从损坏记录派生新任务。
        foreach (var source in results) RunEvidenceSeal.Verify(source);
        if (results.Any(r => r.Year != year)) throw new CrsException("年度聚合不能混入不同年度的计算结果。");
        if (results.Any(r => r.IsAnnualAggregate || r.Broker == "MULTI"))
            throw new CrsException("请选择原始账户任务，不能再次纳入已生成的年度汇总任务。");

        if (results.Any(r => r.CoveredAccounts.Count == 0 || r.CoveredAccounts.Any(string.IsNullOrWhiteSpace)))
            throw new CrsException("年度聚合需明确每份运行的账户范围。");
        if (results.Any(r => r.TaxpayerScopeId != taxpayerScopeId))
            throw new CrsException("年度聚合的账户运行必须属于同一纳税人范围。");
        var accountKeys = results.SelectMany(r => r.CoveredAccounts.Select(a => (Broker: r.Broker, Account: a))).ToList();
        var duplicate = accountKeys.GroupBy(key => key).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new CrsException($"年度聚合发现重复账户：{duplicate.Key.Broker} / {duplicate.Key.Account}，请选择该账户的一份任务。");
        return accountKeys.Select(k => k.Account).ToList();
    }

    private static List<AppliedRate> CollectRates(int year, IEnumerable<CalculationResult> results)
    {
        var rateGroups = results.SelectMany(r => r.Rates).GroupBy(r => (r.Year, r.Currency)).ToList();
        if (rateGroups.Any(g => g.Key.Year != year || string.IsNullOrWhiteSpace(g.Key.Currency) || g.Any(r => r.Value <= 0)))
            throw new CrsException("来源任务的冻结汇率存在错年度或无效币种、数值，不能聚合。");
        if (rateGroups.Any(g => g.Distinct().Count() != 1))
            throw new CrsException("同年度同币种的汇率数值或来源不一致，不能聚合。");
        return rateGroups.Select(g => g.First()).OrderBy(r => r.Currency, StringComparer.Ordinal).ToList();
    }

    private static List<TaxCalculationInputs> CollectFacts(int year, IEnumerable<CalculationResult> results)
    {
        var inputs = results.Where(r => r.TaxInputs is not null).Select(r => r.TaxInputs!).ToList();
        if (inputs.Any(i => i.Version != 1 || i.RuleVersion != TaxEngine.PolicyVersion || string.IsNullOrWhiteSpace(i.Broker)))
            throw new CrsException("年度事实或规则版本不兼容，不能聚合。");
        foreach (var run in results.Where(r => r.TaxInputs is not null))
        {
            var facts = run.TaxInputs!;
            if (facts.Broker != run.Broker || facts.Income.Any(i => i.Year != year || !run.CoveredAccounts.Contains(i.Account))
                || facts.ForeignTax.Any(t => t.Year != year || !run.CoveredAccounts.Contains(t.Account))
                || run.Matches.Any(m => m.SellDate.Year != year || !run.CoveredAccounts.Contains(m.Key.Account) || m.Key.Broker != facts.Broker))
                throw new CrsException("年度事实的账户、券商或年度超出运行范围。");
        }
        return inputs;
    }

    // 仅使用已核对的来源汇率，缺失时禁止回退到当前配置。
    internal decimal Rate(int year, string currency)
    {
        var rate = Rates.SingleOrDefault(r => r.Year == year && r.Currency == currency)
            ?? throw new CrsException($"年度聚合缺少 {year} 年 {currency} 冻结汇率。");
        if (rate.Value <= 0) throw new CrsException("年度聚合汇率必须为正数。");
        return rate.Value;
    }
}
