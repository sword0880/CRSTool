# 架构与开发约定

- [产品说明](PRD.md) · [品牌素材](../../images/README_交付说明.md) · [公共组件](../../src/Shared/CRS.Common/README.md) · [订阅解析](../../src/Shared/CRS.Feed/README.md)
- [架构反方复核](ADVERSARIAL_ARCHITECTURE_REVIEW_20261023.md) · [市场周期信号复核](MARKET_CYCLE_SIGNAL_ADVERSARIAL_REVIEW_20261024.md)

- [当前架构](CURRENT_ARCHITECTURE.md)：源码项目、依赖方向、进程边界和数据所有权。
- [2026-12-26 整体架构复核](ARCHITECTURE_REVIEW_20261226.md) 记录跨进程依赖、实际发行包、已实施优化及下一步验收条件。
- [2026-12-29 过度设计与结构异常复核](ARCHITECTURE_REVIEW_20261229.md)：命令表重复、Checkpoint 指标、并行平台栈、热切换、测试与文档成本及整改优先级。
- [架构状态](ARCHITECTURE_STATUS.md)：当前实现、最近合并、部署证据和未关闭风险。
- [项目目录](PROJECT_STRUCTURE.md)：Solution、项目和源码布局。
- [WPF 桌面生命周期](DESKTOP_LIFECYCLE.md)：锁定、认证、退出、更新重启及 Windows 会话事件边界。
- [插件化总体架构](PLUGIN_ARCHITECTURE.md)：WPF/Worker 双宿主、插件契约、生命周期和故障边界。
- [Desktop 宿主与业务插件独立发行整改方案](DESKTOP_PLUGIN_PACKAGING_PLAN.md)：宿主纯核心发行、用户自主选择插件、存量安装迁移、兼容性和发布门禁。
- [版本升级目标架构](UPDATE_ARCHITECTURE.md) · [升级整改顺序与验收条件](ARCHITECTURE_REMEDIATION_PLAN.md#update-remediation)
- [Windows 安装目录自动清理与分平台打包方案](INSTALLATION_DIRECTORY_CLEANUP_PLAN.md) 涵盖本机审计、版本保留与隔离回收、平台依赖筛选和符号归档。
- [后台任务服务设计](BACKGROUND_SERVICE_DESIGN.md)：Windows Service、Quartz.NET、IPC 和恢复边界。
- [Linux 兼容性审计与迁移计划](DEBIAN_MIGRATION_PLAN.md)
- [AI Gateway / MCP 双入口架构](AI_GATEWAY_MCP_ARCHITECTURE.md)：当前 AI 项目结构、目标连接方式、安全和发布门槛。
- [AI 双入口与附件实现](../implementation/AI_DUAL_ENTRY_POC.md)：真实工具映射、Gateway、MCP、Responses API、附件和测试。

## 设计约束与专项决策

- [开发规范](CRS开发规范.md)
- [应用接口](API_SPEC.md)
- [数据库提供方边界](DATABASE_PORTABILITY.md)
- [共享来源预算](SHARED_SOURCE_BUDGETS.md)
- [后台插件进程隔离](WORKER_PLUGIN_PROCESS_ISOLATION.md)
- [Worker 服务密钥恢复](WORKER_SERVICE_KEY_RECOVERY.md)
- [国家队功能分类与增长治理](NATIONAL_TEAM_FEATURE_CLASSIFICATION_20261026.md)
- [国家队市场周期研究需求](NATIONAL_TEAM_MARKET_REGIME_REQUIREMENTS_20261024.md)
- [架构整改计划（唯一主计划）](ARCHITECTURE_REMEDIATION_PLAN.md)
- [当前未关闭问题](../KNOWN_ISSUES.md)
- [发布验收](../validation/RELEASE_ACCEPTANCE.md)

PRD 与 SAD 是产品和系统设计背景；整改任务定义以唯一主计划为准，完成状态以问题清单、架构状态和可复核证据为准。安全、税务和计算证据规范见[规范目录](../specifications/README.md)。专项验收见[验证目录](../validation/README.md)。

[返回文档首页](../README.md)

- [CRS.Feed 公共 Feed Engine](FEED_ENGINE.md)
