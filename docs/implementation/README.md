# 实施文档

本目录记录当前代码实现、模块所有权、运行时行为和可复核验证事实。当前状态汇总见[架构状态](../architecture/ARCHITECTURE_STATUS.md)，未关闭事项见[问题清单](../KNOWN_ISSUES.md)，发布决定见[发布验收](../validation/RELEASE_ACCEPTANCE.md)。

## 架构、后台与界面

| 功能 | 内容 |
| --- | --- |
| [架构实施](ARCHITECTURE_IMPLEMENTATION.md) | 导入事务、窄端口、读写隔离、Runner及恢复边界 |
| [后台运行](WORKER_RUNTIME.md) | 服务、Quartz计划、权限、并发、取消与部署 |
| [AI 双入口与附件实现](AI_DUAL_ENTRY_POC.md) | MCP/OpenAI 共用只读网关、真实工具映射、模型适配、附件解析与会话生命周期 |
| [任务中心](TASK_CENTER.md) | 当前活动、历史筛选、手动执行与日志口径 |
| [查询性能](QUERY_PERFORMANCE.md) | 快照、完整分页、批量传输、取消与测量限制 |
| [桌面与设置](DESKTOP_UI.md) | 导航、设置草稿、标题栏、桌面自动更新与官方插件独立升级 |
| [Desktop 界面重设计计划](../architecture/DESKTOP_REDESIGN_PLAN.md) | 已确认的视觉方案、组件复用与 [WPF 窗口验收](../validation/DESKTOP_UI_ACCEPTANCE.md) |
| [WPF 桌面生命周期](../architecture/DESKTOP_LIFECYCLE.md) | 锁定、重新认证、进程退出、更新重启和状态机测试 |
| [品牌视觉](BRAND_VISUAL_SYSTEM.md) | 调色板、公共样式、状态色及界面验收 |
| [北京时间](BEIJING_TIME.md) | 时间生成、计划、历史混合偏移与日期事实 |
| [公共文档](DOCUMENTS.md) | PDF/Excel 读取生成与业务解析边界 |

## 数据管理与保护

| 功能 | 内容 |
| --- | --- |
| [数据库与备份管理](DATABASE_BACKUP_MANAGEMENT.md) | 设置页内管理、隔离测试、备份与恢复 |
| [运行资料清理](RUNTIME_DATA_CLEANUP.md) | 扫描及清理进度、保留范围、预览与执行 |
| [加密数据库升级](DATABASE_UPGRADE.md) | 私人业务库结构升级、升级前备份与程序集归档 |
| [备份容量](BACKUP_CAPACITY.md) | 分块加密容器、资源配额与读取保护 |
| [锁定中断](LOCK_INTERRUPTION.md) | 备份/恢复取消、旧会话隔离及提交边界 |
| [Windows Hello 与手机验证](WINDOWS_HELLO.md) | 首次选择、认证凭证及恢复限制 |
| [敏感导出](SENSITIVE_EXPORT.md) | 导出确认、目的地、暂存与诊断保护 |

## 税务、来源与绩效

| 功能 | 内容 |
| --- | --- |
| [富途字段](FUTU_FIELD_MAPPING.md) | 来源结构、字段投影与未知资料 |
| [导入一致性](INPUT_CONSISTENCY.md) | 原件读取、摘要及事务一致性 |
| [规范快照](CANONICAL_VALIDATION.md) | 版本、结构、上限与损坏拒绝 |
| [冻结证据](FROZEN_EVIDENCE.md) | 不可变结果、固定编码、程序集与载荷摘要 |
| [FIFO](CAPITAL_GAIN_FIFO_SPEC.md) | 身份、排序、成本、费用与结转 |
| [核心业务整改计划](CORE_BUSINESS_REMEDIATION_PLAN.md) | 七阶段任务、独立金额验收、跨年分摊和账户退税复核 |
| [税额引擎当前实现](TAX_ENGINE_SPEC.md) | 当前 PolicyVersion、公式和代码边界；法律适用性见税务规则验证规范 |
| [金额展示](AMOUNT_PRESENTATION.md) | 公式金额、预计值及未知与零的区别 |
| [投资绩效](PERFORMANCE_ANALYTICS.md) | 导入、净值/TWR/XIRR、证据、历史与导出 |

## 国家队与市场研究

| 功能 | 内容 |
| --- | --- |
| [模块架构](NATIONAL_TEAM_ARCHITECTURE.md) | Core/Jobs/Watch 所有权、存储迁移与并发 |
| [ETF 配置与份额](NATIONAL_TEAM_ETF.md) | 实际配置、日历、份额图、成交同步与恢复 |
| [股票持仓](NATIONAL_TEAM_EQUITY.md) | 股票列表、具名资料、期间变化与行业方向 |
| [披露证据与通知](NATIONAL_TEAM_EVIDENCE.md) | 报告目录、原件审核、具名历史与预警证据 |
| [NAV 事实与金额研究](NATIONAL_TEAM_NAV.md) | 保留的后台净值、修订及复算；独立桌面页面已移除 |
| [行业、周期与联合研究](NATIONAL_TEAM_MARKET_RESEARCH.md) | 公布 PE、独立质量证据、广度审核及模型门槛 |
| [南向年度累计净买入](SOUTHBOUND.md) | 金额连续性、年度图、缩放及版本合同 |

## 维护规则

1. 先更新所属功能文件；跨功能只引用，不重复复制实现或测试流水。
2. 保留口径、权限、数据边界、验证入口、重要证据身份和开放问题。
3. 历史测试结果只说明当轮输入，不代表当前安装状态、真实金融覆盖或发布通过。
4. 日期化报告用于审计快照；长期维护的状态只更新固定文件名。
5. 改名或合并时核对 Markdown 相对链接、锚点、Solution 和脚本引用。

[返回文档首页](../README.md)
