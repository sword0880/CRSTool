# PostgreSQL 任务仓储与来源预算

`PostgreSqlBudgetProvider` 实现 `IWorkerStorageProvider`。构造参数依次为调度仓储提供方、受信配置中的连接串、稳定且非空的 Worker 作用域。只委托 `OpenRepository`，预算不访问本机密钥或文件。联合打开仍由契约负责失败清理。默认宿主不引用此项目。Windows 可选构建可同时接管任务和来源预算。

## 使用边界

- 管理员先在新库执行 [budget-v1.sql](budget-v1.sql)。运行角色仅需数据库连接、模式 USAGE、版本表 SELECT、预算表 SELECT/INSERT/UPDATE 和会话锁权限。应用打开时拒绝缺失或未知版本。生产连接应使用验证服务器身份的 TLS，密码由部署侧提供。
- 主键为区分大小写的作用域与来源。时间按 UTC ticks 保存，避免数据库时间精度截断。只有行不存在才返回初始预算。原子覆盖在同步提交成功后返回。
- 一个作用域限一个物理会话。禁止事务池代理，不能让多个客户端共享或轮换持锁的后端。锁冲突直接失败，断线后需要重新打开并读回持久状态。单写者约定要求所有写入者使用同一锁协议。服务端须启用持久化与刷盘。
- 预算适配器只验证该端口替换。启用已有环境前须停写、迁移并核对各来源冷却记录，建立外部数据库备份与回退流程。切换作用域会读到独立记录。本机文件快照不包含远程数据库。

## 独立任务会话

PostgreSqlTaskProvider 实现 ITaskRepositoryProvider。由管理员为一个 Worker 创建专用数据库并执行 [tasks-v1.sql](tasks-v1.sql)。版本号、模式、触发器、序列与表均由部署侧管理，运行角色需要 crs_tasks 的 USAGE、业务表增删改查、版本表只读和序列使用权，不能授予非受信角色建表权。运行时使用受信连接串、会话级写锁及同步提交。第二个写入者必须在中断恢复前被拒绝。不要使用事务池代理。

共享任务契约使用按北京时间归一的时间文本、稳定自增游标和持久的最近执行摘要。失败后销毁会话并重新打开，不自动切换到另一份库。适配器支持单独装配并经真实数据库验证。默认数据库保持不变。Windows 可选构建的配置和维护边界见下文。

## 本地集成验证

使用独立 PostgreSQL 临时实例，仅在 127.0.0.1 的 56339 端口监听，测试角色 crstest 需要创建测试库的权限。测试仅为本机回环禁用 TLS。通过进程环境变量 CRS_TEST_PG_PASSWORD 提供临时密码。不要指向共享实例。仓库根目录执行以下命令。

```powershell
$id = [guid]::NewGuid().ToString('N')
dotnet run -c Release --project tests/CRS.Tests.PostgreSql -- init $id
# 停止并重新启动该临时数据库实例，保持数据目录不变
dotnet run -c Release --project tests/CRS.Tests.PostgreSql -- reopen $id
```

init 在三个新库运行。crs_restore_<UUID> 用于独立备份恢复、身份和序列回读。crs_test_<UUID> 用于双适配器契约和断线测试，crs_move_<UUID> 用于[离线迁移与回滚](../../../tools/background/CRS.Storage.Transfer/README.md)测试。已有同名库会中止。reopen 重新打开任务会话并核对已提交的任务及预算记录，同时在迁移库写入一条新的执行记录，验证自增序列。完成后停止临时实例并按本地策略回收临时数据。

## Windows 可选运行时

默认发行不带 Npgsql。Windows 外部存储版本需在独立构建目录运行下列命令，选用单独的依赖锁文件。切换构建选项时重新还原，不能跨选项复用 obj 中的资产文件。

```powershell
dotnet build src/Worker/CRS.Worker.Service -c Release -p:EnablePostgreSql=true -p:RestoreLockedMode=true
```

外部版本仍依赖本机 ACL、服务密钥和现有 SQLCipher 配置库（首次启用前 v3，外部专用 v4）。金融凭据与汇率继续使用原库，只检查本地模式、表和完整性，不做本地任务恢复。任务会话和来源预算统一使用同一个 PostgreSQL 数据库，由 Worker 持有两个独占会话。没有配置和激活记录时沿用本地联合打开。

### 切换步骤

1. 在停写窗口备份两端，按[离线迁移说明](../../../tools/background/CRS.Storage.Transfer/README.md)导入并独立对账。新建任务模式包含 storage_binding。早期 v1 库需要管理员补建 [tasks-v1.sql](tasks-v1.sql) 中的 storage_binding 表，禁止在现有库重跑整份建表脚本。维护角色负责绑定，Worker 仅需读取该表。
2. 使用为本次迁移单独生成的 UUID 和固定作用域完成绑定。数据库端保持其他写入者停用。使用服务账户可访问的 PostgreSQL 密码文件或相应的数据库身份验证机制。不要在 JSON、命令行、日志或插件环境中传递数据库密码。非回环地址强制 VerifyFull，仅 127.0.0.1 和 ::1 允许本机无 TLS 连接。
3. 管理员将以下结构的 UTF-8 JSON 写入 Worker 数据目录的 `storage-provider.json`，限 4096 字节。示例仅示意字段，地址、账户、作用域和绑定标识按本次部署替换。

```json
{
  "Host": "db.example.invalid",
  "Port": 5432,
  "Database": "crs_worker",
  "Username": "crs_runtime",
  "Scope": "worker-a",
  "Binding": "60c1e304-0b13-4ca1-b7fe-8d6827d790cb"
}
```

4. 仅启动含外部适配器的 Worker。取得预算锁和任务锁、核对版本及绑定后，首次恢复任务前持久化 `storage-provider.active`。之后逐字节匹配两份文件，配置缺失、格式变化、连接失败或默认发行遇到外部配置时拒绝启动。禁止在运行中编辑或删除两份文件。变更配置需要单独停机核验。
5. 核对 IPC 计划、历史和来源预算。此版本未将远程数据库纳入 Windows 安装器快照，冷恢复或升级必须另行协调远程备份与恢复。旧版宿主不识别激活记录，禁止在外部写入后直接降级或删除配置切回本地。Linux 仍使用原存储。

### 隔离宿主验证

联合契约测试通过后，重启临时 PostgreSQL，读取 crs_move_<UUID> 的 crs_tasks.storage_binding.binding。用默认测试构建运行 `CRS.Tests.Background.exe --external-storage-host <可选宿主完整路径> <测试UUID的N格式> <绑定UUID>`。测试在独立目录生成 DPAPI 密钥、空本地库、空插件索引和专用管道，仅连接本机 56339 端口。断言健康 PID、已迁移历史和本地预算文件未创建，随后终止该测试子进程。测试密码通过 CRS_TEST_PG_PASSWORD 传入，禁止用于现用服务。

## 切换保护与恢复接管

首次成功核验外部任务锁、预算锁、作用域和绑定后，宿主先在现有加密调度库的单一事务中将 application_id 从 1129468738 改为 1129468739，user_version 从 3 改为 4。再落盘激活副本，最后才允许远端恢复未结任务。已封存的本地库仍供外部版读取金融配置和汇率，不能作为本地任务来源。未启用外部存储的用户保持原有标识和 v3 模式。

- 两个配置文件丢失、回退到只识别旧库的程序或直接从存储适配器尝试重开，都不能重新调度封存库中的旧计划。激活写入失败时保持停机，核对迁移记录、外部绑定和配置后再启动。禁止手工修改库标识和版本，禁止用旧快照绕过保护。
- [恢复独立目标](../../../tools/background/CRS.Storage.Transfer/README.md)必须保留服务账户及密钥、已封存的辅助库和对应插件数据。新目标通过独立核验且已分配新绑定后，隔离原端，在停机窗口由管理员备份旧配置与激活副本，按新目标、原作用域和新绑定更新两份文件，确认字节完全相同再启动。配置和激活副本均不含密码。旧库若已接收新结果，必须先对账。
- 此保护依赖本地加密库和服务权限未被回滚。不能识别管理员恢复整套旧目录，也不能跨服务器阻止另一台机器运行旧服务。Windows 安装器的本地快照不涵盖 PostgreSQL，不能作为外部模式的完整灾备包。
