namespace CRS.Domain;

/// <summary>一笔卖出独享累计值。先累计再舍入，当前批次只领取累计应分金额与已分金额之差。</summary>
internal struct SaleAllocation
{
    private decimal exact;
    private decimal allocated;

    internal decimal Add(decimal amount)
    {
        exact += amount;
        var share = AmountPrecision.Round(exact) - allocated;
        allocated += share;
        return share;
    }
}
