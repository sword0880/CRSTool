# 验证与验收

本目录区分测试要求、当前发布门槛和有日期的执行记录。**发布状态以 [发布验收](RELEASE_ACCEPTANCE.md) 及对应可复核产物为准**；待办以 [KNOWN_ISSUES](../KNOWN_ISSUES.md) 为准。测试数量、技术往返一致和历史覆盖率均不能代替独立税额签认或真实业务验收。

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

[返回文档首页](../README.md)
