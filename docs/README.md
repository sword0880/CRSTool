# 小财牛文档中心

这里是 CRSTool（小财牛）的统一文档入口。文档按架构、业务模块、使用指南、实现、规范、部署、验证和归档分类；本页只负责导航，不复制开发日志或测试流水。

## 当前最重要的入口

| 目标 | 唯一权威入口 | 职责 |
| --- | --- | --- |
| 当前代码架构 | [当前架构](architecture/CURRENT_ARCHITECTURE.md) | 项目分层、进程、依赖与数据所有权 |
| 桌面界面与生命周期 | [桌面生命周期](architecture/DESKTOP_LIFECYCLE.md) · [桌面 UI 实现](implementation/DESKTOP_UI.md) · [界面验收](validation/DESKTOP_UI_ACCEPTANCE.md) · [保险库指南](guides/VAULT_GUIDE.md) | 锁定、身份验证、退出、更新重启和窗口回归 |
| 当前实现/部署状态 | [架构状态](architecture/ARCHITECTURE_STATUS.md) | 最近合并、已验证能力、正式部署基线和证据时点 |
| 未关闭工作 | [问题清单](KNOWN_ISSUES.md) | 当前缺口、优先级、验收条件和证据入口 |
| 是否允许发布 | [发布验收](validation/RELEASE_ACCEPTANCE.md) | ReleaseApproved 与 No-Go/Go 判断 |
| 架构整改 | [唯一整改主计划](architecture/ARCHITECTURE_REMEDIATION_PLAN.md) | ARCH 编号、整改顺序和关闭条件 |
| 核心业务整改 | [七阶段实施与验收](implementation/CORE_BUSINESS_REMEDIATION_PLAN.md) | FIFO、税款复核、独立金额基准、真实账单和绩效核对 |
| 版本升级设计 | [版本升级目标架构](architecture/UPDATE_ARCHITECTURE.md) | Desktop、Worker、插件的升级职责、兼容性与故障恢复 |
| 独立发行 | [Desktop 插件独立打包方案](architecture/DESKTOP_PLUGIN_PACKAGING_PLAN.md) · [自动准备版本](deployment/RELEASE_VERSION_MANAGEMENT.md) | 宿主与插件拆包、基线、发行与回退 |
| 数据存储 | [设置指南](guides/SETTINGS.md#工作区数据) · [提供方边界](architecture/DATABASE_PORTABILITY.md) | SQLCipher、本机 PostgreSQL 试用、Worker 与插件的数据归属 |
| 安装目录治理 | [Windows 安装目录自动清理与分平台打包方案](architecture/INSTALLATION_DIRECTORY_CLEANUP_PLAN.md) | 本机审计、版本保留与隔离回收、Windows 和 Linux 发布包验收 |
| Linux 迁移 | [Linux 兼容性审计与迁移计划](architecture/DEBIAN_MIGRATION_PLAN.md) | 代码复用边界、迁移顺序与验证门槛 |
| AI 目标架构 | [AI Gateway / MCP 架构](architecture/AI_GATEWAY_MCP_ARCHITECTURE.md) | 双入口、安全域、外部连接与目标边界 |
| AI 当前实现 | [AI 双入口与附件实现](implementation/AI_DUAL_ENTRY_POC.md) | 当前工具映射、Gateway、MCP、模型适配、附件与测试 |
| 存储及界面验收 | [第三批存储维护](validation/CRS_BATCH3_20270101.md) · [第四批界面与跨模块回归](validation/CRS_BATCH4_20270101.md) | 开发候选、安装范围、只读观察及待核项 |
| A 股只读同步 | [券商与同花顺调研](validation/A_SHARE_READONLY_SYNC_20261231.md) | 可用渠道与实盘授权缺口 |
| 投资账户中心 | [只读账户中心设计方案](modules/INVESTMENT_ACCOUNT_CENTER_DESIGN.md) | 富途、IBKR、雪球组合与作者观点的联合复盘，拟实施范围及验收条件 |
| 国家队研究 | [国家队模块文档](modules/national-team/README.md) | ETF、直接持股、披露证据、NAV、市场研究与南向 |
| 红利低波增强 | [数据缺口与策略设计](modules/DIVIDEND_LOW_VOLATILITY_DESIGN.md) | 沪深 A 股选股与回放、雪球关注作者策略提炼及案例（设计稿） |
| 桌面与插件更新 | [发布计划](specifications/RELEASE_PLAN.md#81-github-更新接入) · [桌面 UI 实现](implementation/DESKTOP_UI.md) · [Worker 升级与恢复](deployment/WORKER_UPGRADE_AND_RECOVERY.md) | WPF 自动更新、桌面插件独立更新、Worker 插件维护升级和安装包边界 |

## 文档地图

| 目录 | 内容 | 文档性质 |
| --- | --- | --- |
| [architecture/](architecture/README.md) | 总体架构、插件宿主、Worker、接口和开发规范 | 当前结构与设计约束 |
| [modules/](modules/README.md) | 业务模块需求、专项设计和入口 | 业务域入口 |
| [guides/](guides/README.md) | 使用、账户导入、认证、隐私和设置 | 用户操作指南 |
| [implementation/](implementation/README.md) | 模块实现边界、运行时和验证事实 | 实施记录 |
| [specifications/](specifications/README.md) | 税务、绩效、安全和发布规格 | 需求与规范 |
| [deployment/](deployment/WORKER_UPGRADE_AND_RECOVERY.md) | 后台服务部署、升级和恢复 | 运维操作 |
| [validation/](validation/README.md) | 测试范围、发布验收和专项验证记录 | 验证证据 |
| [archive/](archive/README.md) | 被替代的方案、评审和历史验收依据 | 只供追溯 |
| [examples/](examples/README.md) | 示例与演示资料 | 参考材料 |

## 文档权威性

发生冲突时，按以下顺序判断：

1. 当前源码、自动化测试和可复核的正式环境回执。
2. [架构状态](architecture/ARCHITECTURE_STATUS.md)：当前实现和部署证据的汇总。
3. [问题清单](KNOWN_ISSUES.md) 与 [发布验收](validation/RELEASE_ACCEPTANCE.md)：分别管理待办和发布决定。
4. implementation：具体实现、部署和历史证据。
5. architecture、modules、specifications：解释设计约束和目标，不代表已经实现。
6. archive：保留历史决策，不作为当前事实来源。

## 维护规则

- 每个主题只维护一份当前权威文档；其他入口只链接，不复制同一份状态。
- 明确区分已实现、自动化已验证、正式部署已验证、业务验收已完成。
- 当前状态文件只保留当前事实和最后确认时点；日期化过程记录放在专项实施/验证文档或归档。
- 合并文档时保留关键约束、失败记录和历史证据；对外链接需要兼容时使用短说明页指向新入口。
- 移动或重命名 Markdown 文件时检查所有相对链接与锚点。不得把单次 CI 通过写成完整发布通过。
- 在仓库根运行 `./tests/Verify-Markdown.ps1 -Inventory` 查看本地引用关系。历史快照和兼容入口即使没有入链也需保留。README 不跟随补丁号滚动更新。

[返回项目首页](../README.md)
