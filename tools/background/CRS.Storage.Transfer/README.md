# SQLCipher 任务和预算离线迁移

`CRS.Storage.Transfer` 是独立的 .NET 10 类库，仅供可信维护进程调用。Worker、安装器和 Desktop 不引用它。它没有命令行密码参数，也不会自动寻找、停用或改写现用服务。完成对账后由管理员显式配置可选 Windows 宿主。

## 输入与演练

1. 停止所有源写入，完成中断恢复和 WAL 合并，确认没有在运行的任务或命令。用同一停机窗口生成一对受保护的完整副本。文件名为 `scheduler-config.db`（v3）和 `source-budgets.db`（v1）。保留备份和来源清单，外部核对两个文件属于同一代。文件内部没有共同快照编号，工具无法仅凭正确密钥证明它们同时生成。不要删除日志文件凑齐条件。
2. 管理员在专用 UTF-8 库预装 [任务](../../../src/Worker/CRS.Worker.Storage.PostgreSql/tasks-v1.sql) 和 [预算](../../../src/Worker/CRS.Worker.Storage.PostgreSql/budget-v1.sql) 两套 v1 模式。采用直连和单独的迁移角色，需要 COPY、表锁和重启标识列的权限。限制访问，命令载荷、历史和审计信息仍可能包含敏感内容。
3. 通过安全配置传入连接串、固定作用域和已解封的 32 字节主密钥。调用方持有主密钥，负责用后清除。下例只演练，返回表名和行数，事务已回滚。

```csharp
var report = OfflineTransfer.Import(snapshotDirectory, masterKey, connectionString, scope);
```

4. 核对来源清单、行数和作用域。仍在停写窗口且已完成目标备份时，才对相同输入显式传入 `commit: true`。只允许导入空任务库和空预算作用域。迁移会短时锁整张预算表，需与其他作用域协调。来源库的金融配置、供应商密钥、汇率等不在迁移范围内，仍需原存储。
5. 在启用写入前核对任务状态、最近结果、待处理命令、历史、告警、预算和新库备份恢复能力。禁止双写。默认 Worker 不自动消费迁移后的库。

## 失败边界

- 两套会话锁都取得后才导入。按白名单流式 COPY，同一事务内重设标识列并逐字段回读。默认演练、校验失败、提交前取消或故障均不保留已写行和序列变动。取消在表和行边界生效。
- 提交时断线属于结果未知。保持停写，重连核对目标和源快照，禁止盲目重试、清空目标或直接切回旧库。
- 确认目标尚无新事实时，可放弃目标并使用保留的原库。目标已开始接收新事实或无法排除新写入时，须先对账和恢复最新数据。工具不做反向同步。

## 回归

按[适配器说明](../../../src/Worker/CRS.Worker.Storage.PostgreSql/README.md)运行临时实例的 init 和 reopen。另可运行 `dotnet run -c Release --project tests/CRS.Tests.PostgreSql -- cold`。冷启动检查使用临时密钥与新建的小型加密调度库，交替运行 12 个新进程，不访问 PostgreSQL、不清理系统文件缓存。输出为驱动准备、连接构造、打开、加密驱动确认、首次读模式和总计毫秒，不包含进程加载与后续迁移。

## 提交后对账与启用

导入事务内的校验只能证明当时的内容。继续保持停写，重新打开相同的两个源快照，并对已提交的目标执行独立对账。

```csharp
var compared = OfflineTransfer.Reconcile(snapshotDirectory, masterKey, connectionString, scope);
// 确认 compared.Rows 及来源清单后，另行分配、保存本次绑定标识。
var sealedResult = OfflineTransfer.Reconcile(snapshotDirectory, masterKey, connectionString, scope, bindingId);
```

- 第一次调用默认不写数据，成功返回每张表核实的行数。对账要求两套会话锁和目标表锁，不适用于在线流量。核验三组标识列时直接读取序列状态，不消耗序号。需要额外的序列 SELECT 权限。
- 第二次调用在同一事务内重新执行九表逐行逐字段比较，按源序号核验下一值，再写入单行绑定。空标识、错作用域、不同绑定、数量相同但字段不同、缺行、多行或序列漂移都会失败。以同一标识重试要再次通过全部校验。绑定是本次部署身份，不能证明后续数据始终不变。
- 已有 v1 模式须先由管理员按任务建表脚本补建 storage_binding，配置见[运行时说明](../../../src/Worker/CRS.Worker.Storage.PostgreSql/README.md)。运行角色不应持有迁移或改绑权限。
