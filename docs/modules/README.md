# 业务模块文档

本目录按业务域组织需求、专项设计和模块入口。具体实现进度仍维护在 [implementation/](../implementation/README.md)，当前架构与发布风险分别以 [架构状态](../architecture/ARCHITECTURE_STATUS.md) 和 [问题清单](../KNOWN_ISSUES.md) 为准。

## 模块

- [投资账户中心设计方案](INVESTMENT_ACCOUNT_CENTER_DESIGN.md) — 富途、IBKR 只读同步与对账，雪球组合及作者观点关联复盘，包含开发工单与验收矩阵
- [国家队与市场研究](national-team/README.md) — ETF份额、机构直接持股、披露证据、NAV、减持预警和南向研究
- [红利低波增强版与雪球作者策略研究](DIVIDEND_LOW_VOLATILITY_DESIGN.md) — 沪深 A 股数据缺口、组合构建、回测验收及管我财、学知利行、达人知命、超级鹿鼎公案例
- [管我财式 A 股选股需求](VALUE_DIVIDEND_SCREENING_REQUIREMENTS.md) — 管我财为主干、达人知命 ROE 折价排序、超级鹿鼎公低谷股息率的规则筛选、同花顺数据映射、人工检查表与分阶段验收
- [价值红利选股架构](VALUE_DIVIDEND_SCREENING_ARCHITECTURE.md) — Worker 数据网关、研究插件分层、Core 接口、工作分解及外包规则
- [价值红利 Core 任务说明](VALUE_DIVIDEND_CORE_TASK.md) — 规则引擎的逐条计算式、原因文字、测试数据与预期值，可直接交给外部开发者
- [雪球观点追踪](XUEQIU_OPINION_TRACKING_DESIGN.md) — 股票观点追踪设计与首版范围
- [雪球组合追踪](XUEQIU_PORTFOLIO_TRACKING_PLAN.md) — 组合调仓、持仓快照、净值及采集覆盖

新增模块前，先确认它是否拥有独立的业务模型、数据边界、生命周期或验收标准；纯公共能力和小型功能不应为了目录整齐而机械拆成模块。
