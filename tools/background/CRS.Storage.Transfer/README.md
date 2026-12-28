# SQLCipher 任务和预算离线迁移

`CRS.Storage.Transfer` 提供独立的 .NET 10 维护命令和可引用 API，仅供可信维护进程调用。Worker、安装器和 Desktop 不引用它。它没有命令行密码参数，也不会自动寻找、停用或改写现用服务。完成对账后由管理员显式配置可选 Windows 宿主。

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

## PostgreSQL 逻辑备份与恢复

适用范围为一个已经绑定的任务库及对应作用域的预算。备份和恢复都使用独立的 Npgsql 物理连接，先取得任务、预算两把维护锁，再锁定绑定表和九张业务表。要求运行端停写，避免持有共用预算表的锁影响其他实例。使用独立的维护账号、受保护的目录和可信的同主版本 PostgreSQL，禁止连接池代理。运行角色不需要备份、DDL 或重置序列的权限。

### 备份

1. 保存源端部署记录、作用域及绑定标识。停用计划和写入者，确认实例退出并按同一停写窗口备份本机数据。另行保留数据库角色、服务器配置、备份密钥和安装材料。SQLCipher 辅助库、插件库、金融凭据、DPAPI 密钥和文件不在远程逻辑归档中。
2. 使用独立的 32 字节随机备份密钥。通过可信维护进程调用下列方法。密钥不写在命令行或回执中，用完清零，恢复前从安全的密钥存储取回。
3. 归档采用 SQLCipher 单文件容器，按固定表、列和排序键，通过 PostgreSQL 二进制 COPY 分块写入，保留已裁剪的最新摘要和序列下一值。临时文件关闭后才在同目录发布，不覆盖旧备份。可信回执中的文件 SHA-256、来源绑定和作用域必须独立保存。不要用待恢复文件自身重新生成回执。

```csharp
var receipt = PostgreSqlBackup.Create(sourceConnection, binding, scope, archivePath, backupKey, token);
```

### 恢复和切换

1. 在独立的全新空库安装 [tasks-v1.sql](../../../src/Worker/CRS.Worker.Storage.PostgreSql/tasks-v1.sql) 和 [budget-v1.sql](../../../src/Worker/CRS.Worker.Storage.PostgreSql/budget-v1.sql)。要求相同 PostgreSQL 主版本、相同 v1 模式与默认标识列定义。维护角色需有表锁、COPY、序列查询、重启标识列及写绑定权限。归档不接受任意 SQL 或表名。
2. 先演练。文件摘要、密钥、归档头、完整性和目标空库检查通过后才写入。恢复后重新导出全部九表，比对各表的二进制流摘要和自增序列。默认回滚，包括序列变更。只有显式提交才保留数据，提交仍不激活。
3. 用新连接只读核对已恢复数据。检查业务时点、任务队列、最新事实及未结请求，确认源端已隔离，目标可安全接管，再用全新的绑定 UUID 重复核验并写入绑定。停写期间相同绑定重试幂等。以下调用分别属于不同操作步骤。

```csharp
PostgreSqlBackup.Restore(targetConnection, receipt, archivePath, backupKey);
PostgreSqlBackup.Restore(targetConnection, receipt, archivePath, backupKey, commit: true);
PostgreSqlBackup.VerifyRestored(targetConnection, receipt, archivePath, backupKey);
PostgreSqlBackup.VerifyRestored(targetConnection, receipt, archivePath, backupKey, newBinding);
```

4. 依照[宿主配置说明](../../../src/Worker/CRS.Worker.Storage.PostgreSql/README.md)在服务停机期间受控更新配置，核对 IPC 和新写入。不同服务器之间的会话锁不互通，切换前必须隔离旧端，不能同时启动两套调度。回执证明归档身份和完整性，不能证明备份时间点之后没有新事实。
5. 中断或提交结果未知时保持停写。先对原目标执行独立核验，不得清空或覆盖非空库。归档恢复不提供时间点恢复、增量日志或跨数据库原子切换。未完成的临时文件不具有可信回执，不能作为可恢复备份。

## 灾备自动化入口

在可信维护机执行 `dotnet publish tools/background/CRS.Storage.Transfer -c Release -o <工具目录>`。调度器直接启动 `dotnet <工具目录>/CRS.Storage.Transfer.dll drill`，禁用 shell 和参数回显，重定向标准输入、输出。每次只传一份无 BOM 的 UTF-8 JSON，最多 65536 字节，写完关闭输入管道。拒绝重复键与未知字段。不要把凭据拼接进脚本、命令行、任务说明或日志。

各命令都需要区分大小写的字段 `ArchivePath`（受保护目录下的绝对路径）、`SourceBinding`（源 UUID）、`Scope`（原作用域）、`BackupKey`（独立 32 字节密钥的 Base64）。`Source` 和 `Target` 是单主机直连串，显式指定数据库和有限超时。除 127.0.0.1 和 ::1 外需设置 `SSL Mode=VerifyFull`。

| 命令 | 额外字段 | 成功状态 |
| --- | --- | --- |
| `backup` | Source | Backup，生成新归档，禁止覆盖 |
| `drill` | Source、Target | Drill，备份并在独立空目标上还原对账，最后回滚，可重复用该空库 |
| `recover --commit` | Target、Sha256 | Verify，使用可信回执中的摘要，先演练再提交，最后通过新会话复核 |
| `verify` | Target、Sha256 | Verify，独立复核已提交且尚未绑定的目标 |

1. 定时任务只调用 `drill` 或 `backup`。提前协调停写并检查维护窗口，禁用并发实例，按 UTC 时间及随机编号分配新的归档名。工具不会停止 Worker，活动租约会拒绝维护。预先准备空的演练库，限定执行角色和目录 ACL，密钥由凭据管理器注入。
2. 捕获单行 JSON 的 `Code`、`Stage` 和 `Receipt`，同时核对进程退出码、预期阶段和绑定。仅全部成功才计入本次成功记录。将备份命令生成的回执（SourceBinding、Scope、Sha256）、归档定位信息、时间和密钥引用存入独立可信记录，异地保存归档并校验副本。恢复命令返回的回执来自输入，不能作为新的信任来源。
3. 退出码 2 表示输入不合法，3 表示备份失败，4 表示演练失败，5 表示提交阶段失败，6 表示独立复核失败，130 表示收到取消。缺少完整输出也视为失败。演练失败若已有新备份回执则单独保留，标记为未通过演练。失败告警，保留上次成功副本，禁止自动清库和自动切换。
4. 提交期间中断或复核失败时保持隔离，使用相同可信回执执行 `verify`。只在确认数据时点、隔离源端并核对新事实后，按上一节单独授权新绑定。CLI 不会发放绑定、改写宿主配置或安装全机定时任务。

## 每日调度与告警

在维护机用凭据管理器将一份 JSON 直接写入进程的匿名标准输入管道，再关闭管道。命令 `dotnet CRS.Storage.Transfer.dll schedule` 检查一次，适合由现有定时器每分钟调用。命令 `dotnet CRS.Storage.Transfer.dll watch` 启动时立即检查，此后每分钟检查，直到退出。两者选一种。常驻模式在进程内持有配置，轮换密钥时应重新启动。部署方负责守护进程退出监控。

输入沿用 `drill` 的 Source、Target、SourceBinding、Scope、BackupKey。调度模式的 ArchivePath 必须指向已存在的归档目录。增加以下 Schedule 对象。计划时间按 UTC 计算，窗口为允许开始的时长，支持跨午夜。

```json
{
  "Schedule": {
    "StateDirectory": "D:\\CRS-DR\\plan-1",
    "StartUtc": "18:00",
    "WindowMinutes": 60
  }
}
```

- 每个计划单独预建受限状态目录，与归档目录分开。维护账户需要独占文件锁和原子重命名能力。目录及父目录不得允许非授权写入。归档名含源绑定与窗口起始日，绝不覆盖。变更计划身份时使用全新的状态目录。
- 到点只做备份和回滚演练。预先协调停写并准备相同主版本的独立空目标。调度器不停止服务、提交恢复、分配新绑定、删除副本或自动改库。若仍有运行租约，备份会失败并告警。
- 每个 UTC 窗口生成 `.started.json`，完成备份先落盘 `.backup.json`，演练完成再生成 `.ok.json`。同日再次触发只回读成功记录，不重新演练。归档还需按独立回执在异地验证。若进程中途退出，下一次检查以 Interrupted 告警，不重放该窗口。
- 将 stderr 的 `CRS_DR_ALERT` 事件接入值班告警，并单独监控进程异常退出和每日 `.ok.json` 缺失。stdout 为逐行 JSON，watch 仅在状态变化时输出。调度保护或状态目录不可用返回 7，备份及演练错误沿用 3 和 4。若能够安全写入，失败会保留 `.alert.json`。锁冲突、无目录权限、输入非法等场景以 stderr 和退出码为准。
- 窗口前为 Waiting，窗口错过为 MissedWindow。当天失败或中断后后续检查返回 Attention。告警时先检查租约、归档、独立摘要和演练库，必要时在新的路径手动演练，保留原始凭据与记录。不要删除当天的状态来强制重试。
