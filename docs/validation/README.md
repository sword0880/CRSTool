# 验证与验收

本目录区分测试要求、当前发布门槛和有日期的执行记录。**发布状态以 [发布验收](RELEASE_ACCEPTANCE.md) 及对应可复核产物为准**；待办以 [KNOWN_ISSUES](../KNOWN_ISSUES.md) 为准。测试数量、技术往返一致和历史覆盖率均不能代替独立税额签认或真实业务验收。

## 2027-01-01 分批验收

| 批次 | 验收范围 |
| --- | --- |
| [第一批](CRS_BATCH1_20270101.md) | 跨平台构建与价值红利选股 |
| [第二批](CRS_BATCH1_20270101.md#第二批远端联合回归与本机安装2027-01-01) | 金额隐私、暂停诊断、计划分页与任务进度 |
| [第三批](CRS_BATCH3_20270101.md) | 存储盘点、维护策略和安装前后核对 |
| [第四批](CRS_BATCH4_20270101.md) | 界面与跨模块回归、[续验](CRS_BATCH4_20270101.md#第四批续验--2027-01-01)及安装回执 |
| [第五批](#第五批文档整理) | Markdown 整理和引用检查 |

### 第五批文档整理

以第四批快进后的提交 `7151dcd7` 为基线。第三批盘点并入同批验收，首批保留原锚点。价值红利接口以源码和 W3 规则说明为准。历史安装命令补充现行维护入口。未发现内容完全相同或可安全删除的整份文件。无入链的部署授权及两个 AI 兼容页均保留。

从仓库根运行 [Markdown 检查](../../tests/Verify-Markdown.ps1) 并带 `-Inventory` 查看入链。核对[版本检查工作流](../../.github/workflows/release-version-checks.yml)、项目图测试和打包脚本引用。检查覆盖本地目标与锚点，外部链接可用性未验证。

本机检查通过。184 份 Markdown 的本地引用与锚点均可解析。[项目图回归](../../tests/Test-ProjectGraph.ps1)补齐工具项目，并按实际依赖行构造负例。84 个项目核对一致，循环依赖、清单不符、依赖漂移及未登记项目均被拒绝。[发布输入检查](../../tests/Test-ReleaseWorkflowInputs.ps1)通过。

## 投资策略研究

[2026-12-30 学知利行两个长盈组合的调仓与原帖核验](XUEQIU_XUEZHILIXING_20261230.md)记录分页缺口、调仓方向、行情对照及分档仓位设计。

## 桌面界面

[2026-12-28 观点追踪、插件故障隔离、单版本清理与 Worker 启动复测](CRS_LOCAL_VALIDATION_20261228.md)

[界面验收与复测步骤](DESKTOP_UI_ACCEPTANCE.md)汇总分辨率、交互状态、回归结果与日志。版本库只保留能解释关键差异的合成样例图。重复尺寸、临时排障图及完整截图集放入本机 `artifacts/`，避免提交含账户、订阅或凭证的截图。

## 发布与通用验证

- [当前发布验收](RELEASE_ACCEPTANCE.md)
- [验证范围与门槛](TEST_SPEC.md)
- [真实样本进展](REAL_SAMPLE_PROGRESS.md)
- [P0 修复记录](P0_FIX_PROGRESS.md)
- [插件与后台任务反方架构审查](WORKER_ARCHITECTURE_REVIEW.md)
- [Linux Worker 试运行与服务验证](../../tests/README.md#linux-worker-迁移验证)
- [Linux 阶段一可移植性验证](LINUX_PORTABLE_VALIDATION_20261206.md)
- [Windows 源端冷备导出验证（2026-12-05）](WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md)
- [Windows C# 安装维护迁移与旧 PowerShell 入口清理验收（2026-12-18）](WINDOWS_INSTALLER_CSHARP_CLEANUP_20261218.md)
- [国家队架构调整后的反方复核（2026-10-26）](NATIONAL_TEAM_POST_REFACTOR_REVIEW_20261026.md)
- [投资绩效 P0 场景追踪与真实资料缺口](PERFORMANCE_ACCEPTANCE.md)

## 业务专项验证

- [国家队数据源与验证记录](national-team/README.md)
- [ETF 报告目录响应回放](../../tests/fixtures/national-team/etf-reports-20261027/README.md)

## 历史复核与故障证据

以下记录用于追溯当时的环境、问题和验证条件。当前放行结论以本页上方的发布验收为准。

- [架构复核](ADVERSARIAL_ARCH_REVIEW_20261022.md) · [Worker 复核](WORKER_ADVERSARIAL_REVIEW_20261023.md) · [服务密钥恢复](WORKER_SERVICE_KEY_RECOVERY_STAGE1_20261023.md)
- [后台任务审计](BACKGROUND_TASK_AUDIT_20261106.md) · [对应整改](BACKGROUND_TASK_REMEDIATION_20261106.md)
- [市场活跃度同步排查](MARKET_ACTIVITY_SYNC_INVESTIGATION_20261022.md) · [零值与中断](MARKET_ACTIVITY_ZERO_AND_INTERRUPTION_20261022.md)
- [国家队证据范围](NATIONALTEAM_EVIDENCE_SCOPE_20261023.md) · [并发实装](NATIONAL_TEAM_CONCURRENCY_INSTALLED_20261023.md)
- [Windows 11 离线安装验收](WINDOWS_11_OFFLINE_INSTALLER.md)

[返回文档首页](../README.md)
