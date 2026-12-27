# Worker 数据库适配器接入

本项目提供调度、金融设置、汇率和来源预算所需的接口。SQLCipher 的实现位于 [CRS.Worker.Storage.SqlCipher](../CRS.Worker.Storage.SqlCipher)。保留原有 C# 命名空间以减少调用方改动。新实现只引用契约项目和自己的驱动，业务层不接收连接串、连接对象或事务对象。

## 接入顺序

1. 为新驱动建独立项目。匹配宿主目标框架，Windows 选用 `net10.0-windows`，Linux 选用 `net10.0`。两个目标的 IPC 消息分别来自对应平台程序集。
2. 实现 [IWorkerStorageProvider](IWorkerStorageProvider.cs)。宿主在验证数据目录、独占租约、升级状态和密钥后调用。服务外部数据库如需凭据，由宿主在构造提供方时传入受控配置。禁止从插件、请求参数或日志加载凭据。
3. 实现 [ITaskRepository](ITaskRepository.cs)、[金融设置](IFinancialDataSettingsStore.cs)、年度汇率快照与 [ISourceBudgetStore](ISourceBudgetStore.cs)。Linux 另需实现通知分页读取。保持历史游标对调用方不透明。
4. `OpenAsync` 返回前完成两项资源的校验。允许按引擎能力串行打开。失败或取消时必须等待已启动的工作结束并释放所有句柄。成功后仓储和预算各自可独立释放。服务清零密钥后不能再异步引用其缓冲区。Linux 和保留数据探测还会分别调用两个单库入口。
5. 结束任务时，在同一个写事务中读取取消意图并调用 [TaskRetryPolicy.Decide](TaskRetryPolicy.cs)。一并提交执行结果、计划、命令回执和失败通知，保留已有的并发版本冲突、未知业务结果与禁止自动重放语义。来源预算仍要求单写者。
6. 在 Windows 组合根和 Linux 宿主注册新实现。另行设计数据迁移、快照、导出和回退，演练故障恢复后再切换已有数据。Windows 冷备格式、导出日志和插件私库仍使用 SQLCipher。

## 验收要点

- 同一套输入对照计划修订号、命令幂等、历史排序与分页、通知、汇率、来源冷却以及强制退出后的恢复结果。检查存储故障不会变成空结果。
- 使用 `--storage-startup` 验证当前实现的加密文件和双库打开路径。其他引擎应以等价的连接与事务检查替换文件专属断言。
- 运行 `--task-storage-boundary`、`--task-failure-policy`、`--financial-data`、`--annual-exchange-rates`、`--beijing-time` 和 `--source-budget-process <包目录>`。当前部分测试在夹具中直接构造 SQLCipher 仓储，接入另一种引擎时也要替换这些夹具。

## 可复用契约测试

`OpenAsync` 默认顺序打开两项资源，取消或任一侧失败时释放已取得的资源。只有实现能保证两个连接独立、并行时不提前执行预算迁移，才覆盖默认实现。SQLCipher 对已有双库保留并行路径。

[StorageProviderContractChecks.VerifyAsync](../../../tests/CRS.Tests.Background/StorageProviderContractChecks.cs) 只经提供方接口操作。为每种提供方传入全新隔离目录和临时密钥，验证修订冲突、命令去重及身份、来源冷却、回执与执行、重开时的中断恢复、历史游标。当前覆盖完整 SQLCipher、SQLCipher 任务库加内存预算、SQLCipher 任务库加 [PostgreSQL 预算](../CRS.Worker.Storage.PostgreSql/README.md) 三种装配。内存预算只用于同进程重开测试，不能替代数据库的强杀恢复测试。
