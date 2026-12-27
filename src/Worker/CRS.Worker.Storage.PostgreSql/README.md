# PostgreSQL 任务仓储与来源预算

`PostgreSqlBudgetProvider` 实现 `IWorkerStorageProvider`。构造参数依次为调度仓储提供方、受信配置中的连接串、稳定且非空的 Worker 作用域。只委托 `OpenRepository`，预算不访问本机密钥或文件。联合打开仍由契约负责失败清理。默认宿主不引用此项目。

## 使用边界

- 管理员先在新库执行 [budget-v1.sql](budget-v1.sql)。运行角色仅需数据库连接、模式 USAGE、版本表 SELECT、预算表 SELECT/INSERT/UPDATE 和会话锁权限。应用打开时拒绝缺失或未知版本。生产连接应使用验证服务器身份的 TLS，密码由部署侧提供。
- 主键为区分大小写的作用域与来源。时间按 UTC ticks 保存，避免数据库时间精度截断。只有行不存在才返回初始预算。原子覆盖在同步提交成功后返回。
- 一个作用域限一个物理会话。禁止事务池代理，不能让多个客户端共享或轮换持锁的后端。锁冲突直接失败，断线后需要重新打开并读回持久状态。单写者约定要求所有写入者使用同一锁协议。服务端须启用持久化与刷盘。
- 预算适配器只验证该端口替换。启用已有环境前须停写、迁移并核对各来源冷却记录，建立外部数据库备份与回退流程。切换作用域会读到独立记录。本机文件快照不包含远程数据库。

## 独立任务会话

PostgreSqlTaskProvider 实现 ITaskRepositoryProvider。由管理员为一个 Worker 创建专用数据库并执行 [tasks-v1.sql](tasks-v1.sql)。版本号、模式、触发器、序列与表均由部署侧管理，运行角色需要 crs_tasks 的 USAGE、业务表增删改查、版本表只读和序列使用权，不能授予非受信角色建表权。运行时使用受信连接串、会话级写锁及同步提交。第二个写入者必须在中断恢复前被拒绝。不要使用事务池代理。

共享任务契约使用按北京时间归一的时间文本、稳定自增游标和持久的最近执行摘要。失败后销毁会话并重新打开，不自动切换到另一份库。适配器支持单独装配并经真实数据库验证。Windows 和 Linux 正式宿主尚未接入远程配置、数据迁移、快照与回退，默认数据库保持不变。

## 本地集成验证

使用独立 PostgreSQL 临时实例，仅在 127.0.0.1 的 56339 端口监听，测试角色 crstest 需要创建测试库的权限。测试仅为本机回环禁用 TLS。通过进程环境变量 CRS_TEST_PG_PASSWORD 提供临时密码。不要指向共享实例。仓库根目录执行以下命令。

```powershell
$id = [guid]::NewGuid().ToString('N')
dotnet run -c Release --project tests/CRS.Tests.PostgreSql -- init $id
# 停止并重新启动该临时数据库实例，保持数据目录不变
dotnet run -c Release --project tests/CRS.Tests.PostgreSql -- reopen $id
```

init 在两个新库运行。crs_test_<UUID> 用于双适配器契约和断线测试，crs_move_<UUID> 用于[离线迁移与回滚](../../../tools/background/CRS.Storage.Transfer/README.md)测试。已有同名库会中止。reopen 重新打开任务会话并核对已提交的任务及预算记录，同时在迁移库写入一条新的执行记录，验证自增序列。完成后停止临时实例并按本地策略回收临时数据。
