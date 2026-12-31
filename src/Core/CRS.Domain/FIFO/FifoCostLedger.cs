namespace CRS.Domain;

/// <summary>每个证券队列只有队首可能部分卖出。整批完成前，按本批初始金额和累计卖量分配。</summary>
internal sealed class FifoCostLedger(RoundingState? opening = null)
{
    private decimal totalCost = opening?.CostDelta ?? 0;
    private decimal totalFee = opening?.FeeDelta ?? 0;
    private decimal allocatedCost;
    private decimal allocatedFee;
    private PartialLotBasis? initial = opening?.PartialLot;

    public void Restore(CostLot? head)
    {
        if (initial is null) return;
        if (head is null || initial.RecordId != head.RecordId || initial.Quantity <= head.Quantity ||
            initial.Cost < 0 || initial.Fee < 0)
            throw new CrsException("结转分摊依据与期初队首批次不匹配。");

        var balance = CalculateBalance(initial, head);
        allocatedCost = AmountPrecision.Round(balance.Cost);
        allocatedFee = AmountPrecision.Round(balance.Fee);
        if (head.Cost != balance.RemainingCost || head.Fee != balance.RemainingFee ||
            balance.Cost - allocatedCost != totalCost || balance.Fee - allocatedFee != totalFee)
            throw new CrsException("结转批次余额或舍入余差与分摊依据不一致。");

        totalCost = balance.Cost;
        totalFee = balance.Fee;
    }

    public (decimal Cost, decimal BuyFee) Consume(CostLot lot, decimal quantity)
    {
        initial ??= new(lot.RecordId, lot.Quantity, lot.Cost, lot.Fee, totalCost, totalFee);
        lot.Quantity -= quantity;
        (totalCost, totalFee, lot.Cost, lot.Fee) = CalculateBalance(initial, lot);
        if (lot.Quantity == 0) initial = null;

        var roundedCost = AmountPrecision.Round(totalCost);
        var roundedFee = AmountPrecision.Round(totalFee);
        var allocation = (roundedCost - allocatedCost, roundedFee - allocatedFee);
        allocatedCost = roundedCost;
        allocatedFee = roundedFee;

        return allocation;
    }

    private static (decimal Cost, decimal Fee, decimal RemainingCost, decimal RemainingFee)
        CalculateBalance(PartialLotBasis basis, CostLot lot)
    {
        var cost = CostLot.ResolveTotalCost(basis.Cost, basis.Fee, lot.CostBasisMode);
        if (lot.Quantity == 0)
            return (basis.CostBefore + cost, basis.FeeBefore + basis.Fee, 0, 0);

        // 先分配含费总成本。剩余本金和费用分别保留原币精度，供跨年继续分摊。
        var sold = basis.Quantity - lot.Quantity;
        var fee = basis.Fee * sold / basis.Quantity;
        return (basis.CostBefore + cost * sold / basis.Quantity, basis.FeeBefore + fee,
            basis.Cost - basis.Cost * sold / basis.Quantity, basis.Fee - fee);
    }

    public RoundingState Balance(SecurityKey key) =>
        new(key, totalCost - allocatedCost, totalFee - allocatedFee) { PartialLot = initial };
}
