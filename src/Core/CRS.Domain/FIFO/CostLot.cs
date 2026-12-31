using System.Text.Json.Serialization;

namespace CRS.Domain;

public sealed class CostLot
{
    public required SecurityKey Key { get; init; }
    public required string Symbol { get; init; }
    public required DateTimeOffset BuyTime { get; init; }
    public bool HasOffset { get; init; }
    public required string RecordId { get; init; }
    public required string SourceFile { get; init; }
    private bool frozen;
    private decimal quantity,cost,fee;
    public decimal Quantity { get=>quantity; set {CheckMutable(); quantity=value;} }
    /// <summary>来源给出的本金或含费总成本，具体含义由成本口径字段决定。</summary>
    public decimal Cost { get=>cost; set {CheckMutable(); cost=value;} }
    /// <summary>仅用于审计展示的买入费用披露，不一定参与成本扣减。</summary>
    public decimal Fee { get=>fee; set {CheckMutable(); fee=value;} }
    /// <summary>成本口径；未知口径的 LOT 不得参与完整收益计算。</summary>
    public CostBasisMode CostBasisMode { get; init; } = CostBasisMode.PrincipalPlusFees;
    /// <summary>展示用买入费用字段，避免报告把已含费用再次计入总成本。</summary>
    [JsonIgnore]
    public decimal FeeDisclosure => Fee;
    /// <summary>按成本口径取得唯一可从 FIFO 扣减的剩余总成本。</summary>
    [JsonIgnore]
    public decimal TotalCost => ResolveTotalCost(Cost, Fee, CostBasisMode);

    internal static decimal ResolveTotalCost(decimal cost, decimal fee, CostBasisMode mode) => mode switch
    {
        CostBasisMode.PrincipalPlusFees => cost + fee,
        CostBasisMode.TotalCostIncludesFees => cost,
        _ => throw new CrsException("成本口径未知，不能计算总成本。")
    };
    /// <summary>复制批次余额，避免计算时修改调用方提供的期初记录。</summary>
    public CostLot Copy() {var copy=(CostLot)MemberwiseClone(); copy.frozen=false; return copy;}
    /// <summary>只冻结结果副本，FIFO 工作批次通过 Copy 重新取得可写副本。</summary>
    public void Freeze()=>frozen=true;
    private void CheckMutable() {if(frozen) throw new CrsException("年末成本已冻结，请通过新的计算任务修改。");}
}
public sealed record RoundingState(SecurityKey Key, decimal CostDelta, decimal FeeDelta)
{
    // 旧结转没有此字段，保持其原始 JSON 和摘要不变。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartialLotBasis? PartialLot { get; init; }
}

/// <summary>部分卖出的队首批次。跨年继续使用相同分母和本批开始前的累计金额。</summary>
public sealed record PartialLotBasis(string RecordId, decimal Quantity, decimal Cost, decimal Fee,
    decimal CostBefore, decimal FeeBefore);
