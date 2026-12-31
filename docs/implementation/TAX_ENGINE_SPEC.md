# 税额引擎当前实现与边界

更新日期为 2026-12-31。本文描述代码中的辅助算法，未完成的证据与适用边界见 [问题清单](../KNOWN_ISSUES.md)。

> **文档职责：** 本文只描述当前 TaxEngine 实际公式、PolicyVersion 和已知实现限制；不决定这些公式在某个纳税年度/证券市场是否具有法律适用性（见 [税务规则验证规范](../specifications/tax/TAX_RULE_VALIDATION.md)），也不定义一次计算的完整输入/输出证据封套（见 [计算证据规范](../specifications/calculation/CALCULATION_EVIDENCE_SPEC.md)）。FIFO 成本匹配细节见 [FIFO 计算实现约定](CAPITAL_GAIN_FIFO_SPEC.md)。法律适用性和计算证据均不能仅凭本文的代码事实认定通过。

## 规则与金额

[TaxEngine](../../src/Core/CRS.Domain/TaxRules/TaxEngine.cs) 的 PolicyVersion 为 `V4-2026-12`，继续沿用项目辅助口径。

- 股息、利息按原币事实及年度汇率转换为人民币。
- 股息利息税额按其合计的 20% 计算。
- 按券商、账户、年度和币种保留净预扣税。任一净负值提示该账户和币种的退税复核，任一非零值提示抵免凭证复核。同一账户同币种年度净零保留原处理方式。
- [预扣税复核](../../src/Core/CRS.Application/TaxCalculation/WithholdingReview.cs)供单次和年度汇总共用。辅助公式仍按币种汇总后折算，抵免值在零与该收入税额之间限额。跨账户净额相抵不解除复核。
- 目标年度 Match.GainCny 合计为资本收益；其正值按 20% 计算资本收益税。
- 公式补税为股息利息限额抵免后非负余额与资本收益税之和。

金额使用 decimal，舍入由 Domain 统一处理，前台只格式化。资本亏损不在当前算法中抵减股息利息，尚无跨年度亏损抵扣算法。该描述是现有实现事实，不是新增法律判断。

## 结果可信性

Summary.SupplementTax 是辅助公式值；CalculationResult.EstimatedTopUpCny 受完整性、对账、资料问题和临时状态等门槛控制。不满足条件时保持 null，不能把部分公式值显示为完整年度确定补税。

抵免已支持结构化国家／地区、股息／利息和税款凭证关系，按国家测算辅助限额并另存冻结任务；缺证据或法定折算未核实均关闭预计补税。普通人工依据不会自动改写税额。证券转让抵免、跨年超限结转、协定与法定折算仍未闭环，见 [抵免复核](../guides/FOREIGN_CREDIT_REVIEW.md)。

## 多账户与历史

旧规则 `V2-2026-10`、`V3-2026-12` 的年度事实不能混入当前汇总或抵免复核。历史底稿从冻结事实读取规则版本，未保留版本的记录请查原始任务。涉及跨账户退税或分批卖出时，应重新导入受影响年度原件并重建后续结转。详见[核心整改计划](CORE_BUSINESS_REMEDIATION_PLAN.md)和[使用资格矩阵](AMOUNT_PRESENTATION.md)。

WPF 历史页支持跨页选择同年度任务并确认账户归属。AnnualAggregationInputs 拒绝同券商重复账户、混合年度、不同纳税人范围及不兼容汇率。同年同币种的数值和来源都必须一致，缺少汇率时不能借用当前配置。

AnnualTaxAggregationService 汇总原币收入、净预扣税和已匹配收益后只执行一次年度税额算法。AnnualAggregationStatus 合并各来源的可信状态。缺少原币事实的旧任务保留不完整状态，预计补税保持未知。汇总任务另存全部来源及券商账户关系，不能再次作为汇总来源。原任务保持不变。

境外抵免复核由 ForeignCreditValidation 检查分配及凭证归属。ForeignCreditReview 按国家和币种汇总收入后折算，缴税和排除税款分别逐笔折算。ForeignCreditResultBuilder 另存辅助结果，保留原任务关联和复核限制。

历史结果查看与导出沿用冻结金额。SnapshotReplay 在重算前核对封存依据和执行构建，读取完整规范化输入、历史汇率及临时状态。重算后先核对输入摘要，再由 ReplayResultComparison 比较业务输出，确认一致后另存。OriginalFileVerifier 只核对重选原件。当前年度或临时汇率的结果不能自动升级为全年核准结果。重放一致性不证明券商原件完整或税务口径适用。

## 验证

税额基线、净退税、盈利亏损相抵、舍入、年度范围及不完整状态由当前控制台检查覆盖。真实全年成本、抵免证据与适用口径需独立验收，见 [当前问题](../KNOWN_ISSUES.md)。

## 富途多年度导入的历史库存校验

新导入包含目标年以前的富途活动年报时使用 `FUTU.Tax.v3`。进入 FIFO 前，[历史库存校验](../../src/Core/CRS.Application/Reconciliation/FutuHistoricalPositions.cs)按年、账户、标的、市场和币种，以期初数量加买入减卖出并计入已核实的账户升级转移，核对当年期末及可用的相邻年度期初。数量不能替代成本证明。差异产生 `POSITION_MISMATCH`，缺少历史期末持仓区段产生 `MISSING_END_POSITIONS`，均影响成本可信性。单年导入继续使用 v2，旧快照按原版本重放。税额公式与 FIFO 分摊规则不变。
