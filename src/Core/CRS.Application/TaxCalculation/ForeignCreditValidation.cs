namespace CRS.Application;

/// <summary>折算前先按原币核对来源、分配、凭证归属与缴税上限。保留原来的错误优先级。</summary>
internal static class ForeignCreditValidation
{
    internal static void Validate(ForeignCreditEvidence document, int year, IReadOnlyList<CalculationResult> sources)
    {
        if (document.Version != 1 || document.Year != year || document.Income is null || document.Payments is null
            || document.Income.Any(i => i is null) || document.Payments.Any(t => t is null))
            throw new CrsException("抵免明细版本或年度不正确。");
        if (sources.Any(s => s.Year != year || s.TaxInputs is null))
            throw new CrsException("来源任务缺少原币税务事实，请重新导入后复核抵免。");
        // 旧格式或跨范围的原币事实不能仅凭表面金额吻合取得抵免资格。
        if (sources.Any(s => s.TaxInputs!.Version != 1 || s.TaxInputs.RuleVersion != TaxEngine.PolicyVersion
            || s.TaxInputs.Broker != s.Broker || s.TaxInputs.Income.Any(i => i.Year != year || !s.CoveredAccounts.Contains(i.Account))
            || s.TaxInputs.ForeignTax.Any(t => t.Year != year || !s.CoveredAccounts.Contains(t.Account))))
            throw new CrsException("抵免来源事实版本、账户或年度不一致，请重新导入。");
        var facts = sources.SelectMany(s => s.TaxInputs!.Income.SelectMany(i => new[]
        {
            new CreditIncome(s.Broker, i.Account, "", "Dividend", i.Currency, i.Dividend),
            new CreditIncome(s.Broker, i.Account, "", "Interest", i.Currency, i.Interest)
        })).Where(i => i.Amount != 0).ToList();
        var paid = sources.SelectMany(s => s.TaxInputs!.ForeignTax.Select(t =>
            (s.Broker, t.Account, t.Currency, t.Amount))).ToList();
        if (facts.Any(i => i.Amount < 0) || paid.Any(t => t.Amount < 0))
            throw new CrsException("负收入或净退税需要核对原年度，当前抵免复核不支持自动处理。");
        ValidateIncome(document, facts);
        ValidatePayments(document);
        foreach (var group in document.Payments.GroupBy(t => (t.Broker, t.Account, t.Currency)))
            if (group.Sum(t => t.Amount) > paid.Where(t => (t.Broker, t.Account, t.Currency) == group.Key).Sum(t => t.Amount))
                throw new CrsException("凭证税款超过导入的同账户同币种净税款。");
    }

    private static void ValidateIncome(ForeignCreditEvidence document, List<CreditIncome> facts)
    {
        foreach (var row in document.Income)
        {
            ValidateIdentity(row.Broker, row.Account, row.Country, row.Category, row.Currency, row.Amount);
            if (!facts.Any(f => Key(f) == Key(row))) throw new CrsException("所得分配包含未导入的账户、币种或所得项目。");
        }
        // 分配必须完整且原币严格一致，不能通过人为扩大收入增加国家抵免限额。
        foreach (var group in facts.GroupBy(Key))
            if (group.Sum(i => i.Amount) != document.Income.Where(i => Key(i) == group.Key).Sum(i => i.Amount))
                throw new CrsException("所得国家分配与导入的股息、利息原币金额不一致。");
    }

    private static void ValidatePayments(ForeignCreditEvidence document)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        var proofOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tax in document.Payments)
        {
            ValidateIdentity(tax.Broker, tax.Account, tax.Country, tax.Category, tax.Currency, tax.Amount);
            var identity = $"{tax.Country}|{tax.Authority}|{tax.Reference}";
            if (string.IsNullOrWhiteSpace(tax.Authority) || string.IsNullOrWhiteSpace(tax.Reference) || tax.Exclusion is null || tax.Proofs is null
                || !references.Add(identity))
                throw new CrsException("税款必须登记征税机关和唯一凭证编号。");
            if (!document.Income.Any(i => i.Broker == tax.Broker && i.Account == tax.Account && i.Country == tax.Country && i.Category == tax.Category))
                throw new CrsException("税款未关联同账户、国家和所得项目。");
            if (tax.Exclusion is not ("" or "Refunded" or "Penalty" or "TreatyDisallowed" or "WronglyLevied" or "Exempt"))
                throw new CrsException("抵免排除原因不受支持。");
            ValidateProofs(tax, identity, proofOwners);
        }
    }

    private static void ValidateProofs(CreditPayment tax, string identity, Dictionary<string, string> proofOwners)
    {
        if (tax.Proofs.Any(p => p is null)) throw new CrsException("抵免凭证不能包含空记录。");
        var roles = tax.Proofs.Select(p => p.Role).ToHashSet(StringComparer.Ordinal);
        if (!roles.Contains("TaxReceipt") && !(roles.Contains("DeclarationOrNotice") && roles.Contains("Payment")))
            throw new CrsException("税款缺少缴税凭证，或申报表／通知书与支付凭证组合。");
        foreach (var proof in tax.Proofs)
        {
            if (proof.Role is not ("TaxReceipt" or "DeclarationOrNotice" or "Payment") || string.IsNullOrWhiteSpace(proof.Name)
                || proof.Sha256 is null || proof.Sha256.Length != 64 || proof.Sha256.Any(c => !Uri.IsHexDigit(c)))
                throw new CrsException("凭证名称、类型或摘要无效。");
            // 同一原件不能借换编号重复抵免；共用凭证需先人工拆分并核对，当前入口明确拒绝。
            var digest = proof.Sha256.ToUpperInvariant();
            if (proofOwners.TryGetValue(digest, out var owner) && owner != identity)
                throw new CrsException("同一凭证被用于多份税款，需先核对是否重复缴税。");
            proofOwners[digest] = identity;
        }
    }

    private static (string, string, string, string) Key(CreditIncome i) => (i.Broker, i.Account, i.Category, i.Currency);

    private static void ValidateIdentity(string broker, string account, string country, string category, string currency, decimal amount)
    {
        if (string.IsNullOrWhiteSpace(broker) || string.IsNullOrWhiteSpace(account) || country is null || country.Length != 2
            || country.Any(c => c is < 'A' or > 'Z') || category is not ("Dividend" or "Interest")
            || string.IsNullOrWhiteSpace(currency) || amount <= 0)
            throw new CrsException("抵免行需填写账户、两位大写国家／地区代码、Dividend／Interest、币种和正数金额。");
    }
}
