# 数据库存储抽象与替换边界

桌面工作区默认使用本机 SQLite/SQLCipher，可选本机 PostgreSQL 隔离试用。[设置与恢复](../guides/SETTINGS.md#工作区数据)说明实际入口。[双库验收记录](../validation/CRS_LOCAL_VALIDATION_20261228.md#双库隔离验证)记录验证范围。

## 工作区、私有资料与迁移

- `DesktopSettingsStore` 读取连接配置，旧文件缺少 Workspace 字段时沿用 SQLite。数据库密码用当前用户 DPAPI 保护并绑定主机、端口、库名与用户。试用连接只接受 IP 回环和 SCRAM，不启用远程或 TLS。连接失败直接报错。
- `DesktopComposition` 按解锁会话注入 `IAiChatHistory` 和每个插件独立的 `IWorkspacePreferences`。SQLite 聊天复用原表。PostgreSQL 聊天和双库插件偏好采用 `WorkspaceStore`，SQL、参数、BLOB/BYTEA、版本检查及事务只在 Infrastructure。聊天头、修订和附件在同一事务内写入。外部搜索在本机解密后筛选，规模和搜索延迟尚需压测。
- 页资源 `CRS.Preferences.Read.v1` 和 `CRS.Preferences.Write.v1` 只提供宿主绑定插件标识后的 BCL 委托。旧宿主没有端口时仍可开关目录，不持久化偏好。插件卸载不删库，端口不持有插件程序集。宿主锁定后旧仓储失效。进程内插件没有操作系统沙箱。
- 工作区使用独立版本表，首次创建时事务建表，未知版本拒绝打开。数据按保险库和用途派生独立密钥，记录正文采用 AES-GCM，认证范围含记录键与修订。数据库仍可见不透明作用域、键、修订和数据大小。禁止把隐私信息放入插件键名。外部库需自行防止旧快照回放并独立备份。
- 切换只改连接，不复制历史。SQLCipher 保险库继续统一负责密钥、认证、历史计算、绩效与完整备份。`IEncryptedVaultArchive` 只写用户主动创建的已验证加密容器，分块回读校验后提交。提取、恢复至新目录并复核后才能选择新库。详细见[备份管理](../implementation/DATABASE_BACKUP_MANAGEMENT.md)。
- 主账本、雪球和国家队的 PostgreSQL 原生表可从[设置内的隔离测试](../guides/SETTINGS.md#postgresql-隔离测试)访问。临时切换仅影响测试页命令，正式库仍保留原提供方和备份方式。

## Dapper 和原生仓储

设置页通过标准输入输出控制 [CRS.DatabaseSandbox](../../tools/CRS.DatabaseSandbox/Program.cs)。这个独立测试进程在新的本机 PostgreSQL 实例中使用三个真实仓储及合成样本，不读取登录保险库或已有 PostgreSQL 配置，不连接正式 Worker。独立组件和桌面分别构建，组件缺失或启动失败时停止测试。详见[安装和生命周期](../implementation/DATABASE_BACKUP_MANAGEMENT.md#隔离测试组件)。

[CRS.Storage.Native](../../src/Shared/CRS.Storage.Native/NativeSession.cs) 负责共用连接、Dapper 参数绑定和事务。逐行处理和 SQLite 增量读取保留 ADO.NET。宿主注入未打开的连接，Jobs 独立携带存储程序集，无需引用税务层。业务和插件用例使用原仓储接口，切换提供方无需改查询。

| 入口 | 默认 | 隔离 PostgreSQL |
| --- | --- | --- |
| `VaultStorageProviders.IsolatedPostgres` | SQLCipher | `crs_ledger` 保存计算、复核、执行归档、导入历史和绩效原件。SQLCipher 保留本机认证和目标绑定 |
| `WatchStore` 的 `native` 工厂 | SQLCipher | `crs_watch` 复用观点库版本升级。登录 Cookie 单独派生密钥并以 AES-GCM 加密 |
| `NationalTeamStorageProviders.IsolatedPostgres` | SQLite | `crs_national` 保存市场数据，`crs_sources` 保存来源策略。原件继续由本地文件仓储管理 |

[PostgresDialect](../../src/Shared/CRS.Storage.Native/PostgresDialect.cs) 只适配仓储已使用的语法，涵盖元数据、标识列、二进制、日期、JSON、分页和冲突写入。Dapper 不会自动转换方言。增加 SQL Server 或 MySQL 等提供方时，数据层仍需接入驱动、建表及版本处理、查询方言、异常映射和恢复流程，并通过相同的契约测试。

隔离入口限定本机 IPv4 回环、SCRAM 和 `crs_isolated_<32位随机十六进制>` 库名。测试创建新库和新目录，仅使用合成输入。主账本与观点库会验证密钥绑定。普通 PostgreSQL 原生表中的税务金额、交易原件和观点正文仍可由数据库管理员读取，绑定不能替代加密。隔离账本禁止生成仅含本机认证库的单库备份。正式启用前须验证静态数据保护、主库与认证库联合恢复、完整业务查询、并发、故障及独立金额对账。

## 必须遵循的边界

- Domain、Application、WPF及插件用例以业务对象和仓储接口交互，不出现SQL、连接、事务对象、数据库异常或提供方类型。接口不返回IQueryable或未关闭的数据库读取器。
- 仓储接口按业务能力定义，例如IPerformanceStore、ITaskRepository和ISourceBudgetStore。接口表达读取、导入、保存冻结结果或来源预算状态，不建立接收任意SQL的“通用数据库接口”。
- 连接创建、连接字符串、参数绑定、方言、DDL、PRAGMA、数据库版本迁移及错误转换属于具体存储适配器；启动装配入口选择实现。适配器内部可复用连接/事务帮助类，但不将其传入业务层。
- 一次业务操作的原子性由仓储保证。例如绩效原件与版本元数据共同提交或共同回滚；来源预算预留必须持久提交后才能访问网络。禁止为了统一接口将事务拆成多次非原子调用。
- 数据库适配器将运行期提供方故障转换为稳定的存储错误语义，保留内部原因供诊断；读取失败不能返回空集合、默认值或零。业务校验、唯一性冲突和不可用应分别表达，重试必须考虑幂等与并发。
- SQLCipher密钥派生、设备绑定、加密备份和容量检查属于当前安全/存储实现。更换数据库时必须独立验证等价安全能力，不能用普通连接抽象声称已解决加密或备份迁移。

## 当前落地及缺口

| 范围 | 当前边界 | 仍需处理 |
| --- | --- | --- |
| 绩效 | IPerformanceStore 屏蔽具体数据库，双库共用导入、原件校验和税务提交事务 | 补齐跨库金额对账、容量边界与历史全量重放 |
| Worker 任务和共享来源预算 | 默认 SQLCipher，Windows 可选构建按任务仓储和预算契约装配 [PostgreSQL 适配器](../../src/Worker/CRS.Worker.Storage.PostgreSql/README.md) | 独立工具迁移、复核、绑定。单写者租约和断线锁定仍须遵守，隔离测试不等同于正式部署 |
| 保险库 | VaultManager 转发 IVaultStorageBackend，认证仍由 SQLCipher 管理 | 隔离原生账本仍缺联合备份和正式迁移验收 |
| 国家队插件 | 市场仓储和来源策略同组选择，预警准备使用独立快照 | 需覆盖完整采集与预警数据、旧库离线迁移和维护恢复 |

ISourceBudgetStore由注册表串行调用并接管释放。Save必须持久、原子，损坏/未知状态必须拒绝使用；当前本地实现保留原数据库格式、密钥派生、冷却与故障锁定。内存替身仅用于验证规则独立性，不是生产替代数据库。

## 后续整改和验收

1. 按业务模块盘点持久化入口，优先去掉业务规则中直接创建具体数据库实现的代码；复用已有仓储接口，不另建重复抽象。
2. 逐模块补齐事务、唯一性、排序/分页、decimal精度、时间时区、空值、取消与重试的契约；数据库实现决定参数和方言。
3. 实施另一个数据库时，提供独立适配器、迁移和备份恢复方案；使用同一套仓储契约检查原子回滚、幂等、并发、故障和重启。内存测试不能替代真实数据库验收。
4. 数据迁移与历史快照不重算、不重签；财务结果必须以独立金额验收确认一致。应用层规则及UI不应因提供方替换而修改。

验证入口：tests/Verify-Architecture.ps1检查来源预算策略及端口不得引用具体数据库；CRS.Tests.WorkerEtf --source-budget同时验证替身端口和真实SQLCipher故障/恢复。更换数据库的目标是把改动集中在存储适配器、装配和迁移，不能承诺任意数据库零改动。

## Worker任务仓储异常边界续项

EncryptedTaskRepository在18个公开操作（17个ITaskRepository操作与本地Snapshot）外层转换运行期SqliteException为IOException，保留InnerException。原SQL、参数、锁与事务主体未改，事务释放/回滚完成后才转换异常。构造阶段的库归属、Schema迁移与加密校验仍在装配边界；不承诺旧二进制或其他数据库自动兼容。

BackgroundRuntime不再识别具体SQLite类型；已适配任务/来源存储使用IO异常，尚未统一转换的插件持久化故障暂以BCL DbException兼容分类，避免丢失原有失败关闭保护。这是过渡边界，并不等于所有插件已遵守稳定异常契约；后续需逐个插件存储适配器收拢，再移除该兼容分类。

任务仓储端口明确Save/Begin/End与关联命令状态的原子提交、业务冲突分类及不透明分页游标。专项入口 CRS.Tests.Background --task-storage-boundary：真实SQLCipher事务/读取注入12项，IO与通用DbException分别覆盖Begin/End/Audit/Progress故障锁定18项，共30项。通用异常夹具验证故障分类，不构成第二数据库集成验收。证据：artifacts/task-storage-boundary-checks.log。

## 可插拔结构与配置（2026-10-20）

本节配置仅控制保险库和国家队插件。桌面工作区与可选 Worker PostgreSQL 适配器有各自的配置和生命周期。

两个进程均读取各自运行目录的 `config/storage-providers.json`，同一文件结构为：

```json
{
  "Version": 1,
  "Vault": "sqlcipher",
  "NationalTeam": "sqlite"
}
```

样例源文件为 `config/storage-providers.example.json`。部署时放到对应桌面/Worker运行目录；运行中不热切换。缺省为Vault=sqlcipher、NationalTeam=sqlite；重复字段、未知版本、非法ID、未知提供方明确拒绝，不以失败自动改用另一实现或内存库。配置不保存密码或密钥。Worker调度库/宿主预算库不受此两字段切换，继续保持自身注册和安全边界。

### 保险库

- `VaultStorageProviders`在装配时注册不可变的ID→工厂映射，拒绝覆盖内置ID。`VaultManager`持有选中的`IVaultStorageBackend`，全部公开认证、文档密码、仓储、绩效、备份恢复及锁定操作转发给同一实例。
- 原SQLCipher实现及其Session、认证表和快照代码归 `CRS.Infrastructure/Storage/SqlCipher`。原业务SQL与加密格式未改；新提供方替换整个存储族，不能让认证使用一种库而财务或备份偷偷使用另一种。
- `IVaultStorageBackend`不暴露连接/SQL；来源冻结输入仅公开只读流与摘要，不暴露底层可写字节。旧验收用的原生连接/时钟注入集中在适配器目录的测试钩子，不进入生产端口。
- 桌面组合根通过配置选择类型，DesktopOperations只依赖存储族端口。未来注册另一个实现时无需修改WPF、计算或绩效用例。

### 插件

- `NationalTeamStorageProviders`按类型选择`INationalTeamStorageProvider`，同族提供市场仓储与持久来源策略。会话先解析提供方，再创建目录、取密钥、构建网关与工作区。
- `OfficialHttpGateway`仅依赖`ISourceRequestPolicy`。普通SQLite来源策略在真实SQL入口转换故障；MarketDatabaseSession在ExecuteOperation边界转换故障并中断取消的SQL，总仓储仅转发。
- 新市场适配器继续实现既有`IMarketRepository`，来源策略必须满足持久冷却、不以未知为零及网络前预留的约束；原件存证仍通过独立证据存储能力处理。
- 注册工厂只接受随可信发行构建的代码，不从配置加载任意程序集或类型名。保险库自定义注册测试转发现有SQLCipher，国家队注册测试转发现有普通SQLite，均只证明选择/接线。国家队公开文件、离线旧库导出和连接所有权另见[专项记录](../implementation/NATIONAL_TEAM_ARCHITECTURE.md#national-team-etf-storage-boundary)。

验证入口：`CRS.Tests.Infrastructure --vault-providers`（10项）、`CRS.Tests.WorkerEtf --storage-providers`（11项）；完整回归与证据见实施续记。架构门禁禁止保险库入口暴露SQL、插件入口直接创建具体仓储，以及网关引用具体数据库策略。

2026-10-23：市场仓储必需方法不再提供默认空/抛错实现，完整存储族由 11 个业务端口组合；正式启动核验独立读取、有界证据、总览和完整性巡检并打开真实只读事务。接口编译和启动核验不能代替新数据库提供方的加密、备份、迁移和原子性验收，见[架构续项](../implementation/ARCHITECTURE_IMPLEMENTATION.md#arch-followup)。
