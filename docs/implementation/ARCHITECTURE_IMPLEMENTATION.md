# 架构机制与整改边界

<a id="arch-followup"></a>
<a id="arch-optimization"></a>
<a id="arch-remediation"></a>
<a id="architecture-remediation-continued"></a>
<a id="nationalteam-boundary-remediation"></a>

本文归纳已经进入实现的机制；项目清单和依赖以[当前架构](../architecture/CURRENT_ARCHITECTURE.md)为准，未关闭风险以[架构状态](../architecture/ARCHITECTURE_STATUS.md)及[发布验收](../validation/RELEASE_ACCEPTANCE.md)为准，不另维护一份完成状态台账。

<a id="worker-storage-provider"></a>
## Worker 存储初始化与提供方替换

- 入口保留目录权限、独占租约、恢复模式、升级快照、密钥与迁移回执检查。Windows、保留数据恢复探测及 Linux 试运行经 [存储提供方](../../src/Worker/CRS.Worker.Storage.Contracts/IWorkerStorageProvider.cs) 创建仓储。SQLCipher 的连接、附属文件保护、数据库版本与故障转换归 [适配器](../../src/Worker/CRS.Worker.Storage.SqlCipher/SqlCipherWorkerStorage.cs)。
- 调度库检查应用标识、模式版本与完整性。启动修复先归一历史时间，再按插件和任务对缺失摘要的历史排序，时间相同按行号选最新一条。已存在的摘要即便源历史已被保留策略裁剪也不覆盖。中断执行、取消意图和重试命令与迁移共用事务。只有建库或版本变化时才写版本页头。
- Windows 启动诊断使用执行方法入口后的累计毫秒。权限、升级检查、密钥复验、迁移、调度库打开、完整性、模式、时间、摘要、恢复提交、通知、预算分段记录。串行阶段按相邻时间点求差。两路并行时比较各自起止点，最终以两路全部完成的时间为准。迁移事务内只记录内存时间，不输出路径、数据或密钥。
- Windows 启动只在权限、独占租约、升级和迁移检查后调用 OpenAsync。已有两个加密库时，调度仓储和来源预算各自打开独立连接。后者预先用禁止建库的方式验证密钥，等调度库成功后才检查模式并迁移。仅当两路均成功时宿主接管资源。失败和取消必须排空两路，避免后台仍在使用即将清零的密钥。首次建库保持顺序。ParallelOpen、SchedulerConnected、SchedulerOpened 和 BudgetConnected 是累计时间点，重叠区间不能相加。
- 契约及 SQLCipher 分别独立编译为 CRS.Worker.Storage.Contracts 和 CRS.Worker.Storage.SqlCipher。两者按目标框架匹配 IPC 类型，适配器无宿主项目依赖。宿主传入平台路径防护。Linux 试运行和保留数据验证沿用单库接口，Windows 离线快照验证、导出审计以及插件私库仍有特定数据库格式。
- [新数据库接入步骤](../../src/Worker/CRS.Worker.Storage.Contracts/README.md)覆盖契约和恢复验收。新数据库后端实现 IWorkerStorageProvider、仓储会话与 ISourceBudgetStore，业务代码只接收所需接口。实现 OpenAsync 时可按后端要求串行打开或使用共享会话，必须保证仓储和预算可分别释放，连接和事务不得穿透端口。需要保持任务修订与乐观并发、命令去重、状态与回执原子提交、汇率快照合并、来源预算持久化和故障分类。调度库和来源预算仍是单写者模型。
- 后端切换还需适配部署快照、恢复副本隔离、密钥保护、数据导入与迁移回执。远端数据库应为恢复探测提供独立数据副本，不能指向生产表。插件私库、桌面保险库及备份格式另有边界，不能仅替换连接串。未实现第二种生产数据库或跨库数据迁移。
- 最小验证集为 `--storage-startup`、`--task-storage-boundary`、`--beijing-time`、`--annual-exchange-rates`、`--financial-data`、`--source-budget-process <包>` 和恢复演练。新后端还需对照同一输入的计划、命令、历史和汇率结果，并演练故障写入和重新打开。

## 升级回退与金融数据边界

[默认版本恢复](../../src/Desktop/CRS.Desktop.Wpf/Services/DesktopDefaultRollback.cs) 在新进程启动前绑定目标身份。机器级切换由已安装的 [管理器](../../src/Installer/CRS.Desktop.Installer/Installation/DesktopPackageInstaller.Rollback.cs) 在安装锁内完成。最近已确认且仍完整的目标由清理器和回退逻辑共用，回退只更换开始菜单默认入口，保留最新安装终态与载荷。

[维护契约](../../src/Shared/CRS.Maintenance.Contracts) 独立承载资料清理和日志设置模型。Application 和 Worker.Abstractions 直接引用。Common 用类型转发保持旧程序集调用兼容。验证脚本加载未重编译的上一版 Worker.Abstractions，调用清理历史映射并比较类型身份。宿主与插件共享维护程序集时核验文件指纹，独立插件需按目标基线构建。

[桌面启动确认](../../src/Installer/CRS.Installer.Core/Transactions/InstallationMaintenance.Startup.cs) 使用受保护事务目录，读取或生成记录均绑定安装终态。WPF 只发布已渲染信号，Windows 管理器核验进程并写入记录，清理器决定保留范围。详见[保留规则](../architecture/INSTALLATION_DIRECTORY_CLEANUP_PLAN.md)。

Windows Worker 从同一份信任索引按最多两个进程并发启动插件，每个包独立核验，启动完成后按原顺序注册。单个插件失败仍隔离，取消时回收已创建的会话。进程内加载、维护迁移和 Linux 启动方式不变。启动日志中 StorageReady、PluginsReady、PipeListener 为服务进入执行方法后的累计时间，Load 为单个包完整加载耗时，进程创建和管道往返另由隔离测试计时。调度启动与升级健康确认仍在业务管道开放前完成。

[金融数据读取接口](../../src/Shared/CRS.FinancialData.Contracts/FinancialDataContracts.cs) 由独立纯 BCL 项目提供。历史客户端经 Common 转发，Worker.Abstractions 直接引用新项目。[管理消息](../../src/Worker/CRS.Worker.Ipc/FinancialDataManagement.cs) 由 IPC 层维护，沿用现有命令与 JSON 字段。Worker 的 [HithinkHttpClient](../../src/Worker/CRS.Worker.Service/Sources/HithinkHttpClient.cs) 限制请求端点、禁用重定向并将响应限制为 4 MiB。时间换算使用公共时钟，旧插件仍可调用原来的静态日期方法。

[CRS.ExchangeRates](../../src/Shared/CRS.ExchangeRates) 独立于 Common 和插件契约。Windows 与 Linux Worker 使用同一官方报价适配器，年度缓存调度、持久化和重试留在 Worker。Infrastructure 读取相同的快照格式，负责历史估值和业务换算。IPC 只传递已有命令及 JSON。

本机桌面开发升级使用 [New-LocalDesktopCandidate.ps1](../../tools/desktop/New-LocalDesktopCandidate.ps1)，随宿主重新构建并验收两份桌面插件。参见[本机开发安装](DESKTOP_UI.md#桌面插件独立更新)。本机安装序号和 GitHub 发行版本独立维护。

本机后台开发发行可使用 [New-LocalWorkerCandidate.ps1](../../tools/background/New-LocalWorkerCandidate.ps1)。它调用原有发布和打包脚本，生成未签名的 ZIP 和解包目录，复核清单并在包外记录 `build-evidence.json`。记录包含提交号、工作树内容摘要、构建参数、SDK、Mihomo、清单、归档与插件索引摘要。构建前后输入不一致时停止，不能将无证据的输出用于本机部署。该记录用于定位本机构建，不能替代发布者签名或复现未提交的源码。

<a id="worker-agent-handoff"></a>

## Worker 插件升级代理交接

对应 [ARCH-101、206、207、301 的第一期](../architecture/ARCHITECTURE_REMEDIATION_PLAN.md#update-remediation)，遵循[版本升级目标架构](../architecture/UPDATE_ARCHITECTURE.md)。本次先按命名空间拆分。代理复用管理器自包含载荷，在独立 Windows 服务进程中运行。

- **安装与权限。** Setup 通过 `--register-manager true` 安装或修复 `CRSUpdateAgent`。服务以 LocalSystem 运行固定的已安装管理器 `--update-agent` 入口。Worker 继续以 LocalService 运行。单独运行旧管理器的 `upgrade` 不会新增服务，旧安装需通过新版 Setup 注册代理。管理器 `status` 分别报告两个服务，将权限不足与服务不存在区分开。
- **交接。** 本机管道仅开放给 Worker 服务 SID 和系统账户，双方核对 SCM 进程。代理自行获取固定仓库的正式发行元数据，根据已确认基线校验目标资产，接收有上限的包字节，在受保护目录完成校验。仅在代理就绪、Worker 空闲且事务已终结后提交。现有升级事务负责停服、快照、启动、指纹和插件健康验证。
- **故障隔离。** 新旧尝试回执按基线、插件 ID、版本和摘要匹配。交接失败后在维护锁下核对事务，未决事务禁止重开业务准入。代理失联或 GitHub 不可用时保持业务服务原有权限，不回退到直接启动管理员进程。
- **验证范围。** `--worker-plugin-discovery` 覆盖发现、缓存、代理协议、错误资产、回执隔离及预约释放。Windows Setup 验收加入真实服务握手及非 Worker 客户端拒绝检查。仍需隔离 SCM 实测自动安装、强杀恢复及插件连续和交替更新。

<a id="worker-plugin-bundle"></a>

### Worker 插件连续升级

[WorkerCoreFingerprint](../../src/Update/CRS.Update.Core/WorkerCoreFingerprint.cs) 由 Worker 和安装器共享。按序列化前的属性名做 Ordinal 排序，保持数组顺序，文件摘要统一大写。计算 SHA-256 时排除两个插件的升级来源标记、受信索引文件摘要以及 `Plugins/crs.national-team/` 和 `Plugins/crs.xueqiu-watch/` 两个目录。宿主版本、协议、Runner、共享依赖和心跳插件仍参与计算。此值只用于兼容性匹配。

| 环节 | V1 | V2 |
| --- | --- | --- |
| 发行 | 保留完整清单、索引及已有配套包 | 从已验证的基线和候选生成 `plugin-update.json` 与目标插件目录，解压复验后加入同一发行的摘要列表 |
| 发现 | 文件名匹配当前完整清单摘要前 12 位 | 文件名匹配 `core-` 和全部 64 位核心摘要。同版本优先选择 V2 |
| 安装 | 保持原完整清单和来源标记校验 | 根据事务记录验证本机当前发行和索引，保留其他插件，就地读取、在私有目录中合成候选 |

[WorkerPluginBundle](../../src/Installer/CRS.Installer.Core/Packages/WorkerPluginBundle.cs) 将本机完整摘要写入候选来源标记，复用全量文件校验、插件契约校验和事务恢复。代理复核正式资产、协议、实际核心和完整基线。未确认的基线、同版或降级、夹带文件、核心变化和不支持的迁移均拒绝安装。旧机器先通过新版 Setup 更新管理器与代理，再使用 V2。旧客户端仍可使用与自身完整清单匹配的 V1 包。

回归命令在仓库根目录执行。

```powershell
dotnet run --project tests/CRS.Tests.Background -c Release -- --worker-plugin-discovery
dotnet run --project tests/CRS.Tests.Installer -c Release -- --plugin-bundle-checks
```

第二组测试从相同原始发行生成六个独立包，依次更新观点追踪三次，再按国家队、观点追踪、国家队的顺序切换。文件、快照、事务日志及策略走实际实现，服务控制和健康回报使用测试替身。该测试不代表 Windows 真机停服、重启及业务健康验收。

<a id="worker-upgrade-recovery-slice"></a>

## Worker 升级停服前预检与本地恢复缓存

对应[第二期](../architecture/ARCHITECTURE_REMEDIATION_PLAN.md#update-remediation)（ARCH-101、102、303）的首个切片。本节只记录已实现的代码和测试替身结果，第二期关闭条件仍开放。

- **空间预检。** [UpgradeSpacePreflight](../../src/Installer/CRS.Installer.Core/Transactions/UpgradeSpacePreflight.cs) 按程序卷和数据卷分别估算暂存与快照空间，候选声明存储迁移时数据空间按两倍计算，另留 64 MB 余量。预检在暂停清理前、取得维护锁后和停服后各执行一次。前两次失败时不停服、不写事务。
- **启动前自动恢复。** 停服后、请求启动候选前失败时，仅在平台声明 `SupportsAutomaticRestore` 且日志仍为 `Prepared`、`BackedUp`、`Staged` 或 `Switched`，同时 `NewFactsPossible=false`、无迁移回执、恢复目录无冲突的情况下，才在原维护锁内恢复旧程序并按 `RolledBack` 启动。原始错误仍向调用方抛出。数据与快照不一致、旧程序校验失败或候选已开始启动时进入 `NeedsManualRepair`。提交后的清理异常不再停掉已健康的 Worker。
- **本地恢复缓存。** [WorkerRecoveryCache](../../src/Installer/CRS.Installer.Core/Packages/WorkerRecoveryCache.cs) 位于 `%ProgramFiles%\CRS\WorkerRecovery`，与程序目录同级。目录仅允许 SYSTEM 和 Administrators 写入，以发行清单 SHA-256 命名，每次读取都完整复验。部署、升级、恢复和代理插件提交后，管理器在部署互斥锁内按事务日志缓存已确认的当前发行；已提交的升级同时保留上一代。当前发行在缓存中核验通过后，才淘汰其他条目。相同文件在缓存条目之间硬链接，硬链接失败或内容不符时改为复制，不链接活动程序目录。空间不足 1 GB 余量、目录 ACL 不受信任或日志未决时不写入，也不影响事务结果。
- **修复基线来源。** 修复按已验证的现有程序、本地恢复缓存、固定仓库的正式发行包的顺序取得原发行。只有残留清单而无事务日志时，不信任现有程序，但仍可使用缓存。缓存条目来自日志确认的发行。管理员以 `--repair-from-version` 指定版本时，缓存只在该版本唯一对应一个有效条目时使用。全部来源不可用时报错，程序、服务、日志和数据均不变。`status` 输出 `RecoveryCacheDirectory` 与 `RecoveryCacheManifestSha256`。

```powershell
dotnet run --project tests/CRS.Tests.Installer -c Release -- --upgrade-preflight-checks
dotnet run --project tests/CRS.Tests.Installer -c Release -- --recovery-cache-checks
```

第一组 20 项覆盖空间不足、停服后各阶段失败的自动恢复、数据变化与旧程序损坏时拒绝回退，以及提交后异常。第二组 12 项覆盖缓存复用与淘汰、篡改重建、错误硬链接回退、空间不足、不受信任目录、中断暂存、版本歧义、来源顺序，以及程序与服务同时缺失、GitHub 不可用时“有缓存可修复、无缓存必须拒绝”。两组均使用文件系统实测和服务替身。

### 安装超时监控

[InstallerActivity](../../src/Installer/CRS.Installer.Core/Diagnostics/InstallerActivity.cs) 只做诊断，不结束、不通知任何进程，事务日志仍是唯一依据。

- **心跳。** 所有会修改状态的管理器命令，以及代理每次插件事务，都在 `%ProgramData%\CRS\InstallerActivity\<PID>.json` 原子写入命令、阶段、阶段开始、最近文件进度和心跳时间，每 5 秒刷新一次。目录位于 Worker 数据目录之外，仅 SYSTEM 和 Administrators 可写，LocalService 的 Worker 无法伪造或删除。正常退出时删除记录。已退出超过 7 天的记录在下次启动时清理。没有 `--progress-v1` 时阶段只写心跳，不输出进度行。
- **判定。** 进程已退出或 PID 已被复用时为 `Exited`，无法查询进程身份时为 `Unverified`。心跳停止 30 秒为 `Unresponsive`。超过阶段上限加 15 秒宽限为 `StageTimeout`，上限沿用现有代码：安装锁 90 秒、暂停清理 60 秒、停服 65 秒、目录切换 12 秒、下载修复基线 4 分钟、启动服务 45 秒、SCM 注册 60 秒。启动健康检查由协调器声明“启动超时加迁移预算加 60 秒”。没有上限的阶段 5 分钟无进度为 `NoProgress`，整体超过 45 分钟为 `OverallTimeout`。
- **结束进程的边界。** 备份、暂存、目录切换、启动、健康检查、提交、恢复和修复阶段即使判定卡住，也标为 `TerminationUnsafe` 并提示禁止结束进程，按事务日志恢复。`status` 输出 `InstallerActivity`，列出每个活动安装器的判定、阶段时长、静默时长和处理建议。

```powershell
dotnet run --project tests/CRS.Tests.Installer -c Release -- --installer-activity-checks
```

5 组检查覆盖各类判定、PID 复用、不可查询进程、禁止结束的阶段、原子写入、阶段切换时重置上限、文件进度、过期清理、非法命令标签，以及真实协调器在等待健康前声明 360 秒上限（300 秒启动超时、无迁移）。

真机 SCM 停服、强杀与断电模拟，以及 Desktop 任务中心展示心跳判定，仍待隔离 Windows 环境验证或后续开发。

<a id="update-catalog-slice"></a>

## 统一插件注册、发行目录与兼容性解析

对应[第三期](../architecture/ARCHITECTURE_REMEDIATION_PLAN.md#update-remediation)（ARCH-206、301、302）的首个切片。新增仅依赖 BCL 的 `CRS.Update.Core` 项目，替换原先以源码链接共享的宿主核心指纹。

- **插件注册表。** [PluginRegistry](../../src/Update/CRS.Update.Core/PluginRegistry.cs) 是独立发版插件的唯一列表，记录插件 ID、显示名、发行标签前缀、资产通道名、升级来源标记，以及 Worker 入口、存储契约和 Desktop 入口。这些标识已写入已安装清单、标签和资产名，不得改动。启动时校验格式和唯一性。Worker 发现与下载、自动激活、升级代理契约、安装器策略、V2 插件包、插件恢复命令、`plugin-archive` 参数校验、宿主核心指纹排除项、Desktop 插件通道和任务中心显示名都改为读取注册表，不再各自维护插件列表。测试同时核对插件发布工作流的选项和打包脚本的 `ValidateSet` 与注册表一致。
- **发行目录。** [ReleaseCatalog](../../src/Update/CRS.Update.Core/ReleaseCatalog.cs) 统一读取固定仓库的 GitHub 发行列表。各组件使用同一套过滤规则：排除草稿、预发行和未完成上传的资产，限制分页和响应大小，只保留 `sha256:` 形式的摘要。分页未读完时标记为不完整。403 和 429 抛出带重试时间的限流异常，重试时间来自 `Retry-After` 或 `x-ratelimit-reset`。代理按标签单独回读发行时使用同一规则。
- **兼容性解析。** [WorkerPluginCompatibility](../../src/Update/CRS.Update.Core/WorkerPluginCompatibility.cs) 在新版本中优先选 V2（宿主核心指纹）资产，没有时选 V1（完整清单）资产，同名资产重复时拒绝。最高版本需要更高 Worker 时，选取更低的兼容版本，同时报告最新版本和受限原因。没有 Worker 包的发行（例如只含桌面包）不算 Worker 更新。缺少摘要时报 `Unverifiable`，已撤销报 `Revoked`，分页不完整时报 `Unknown`，均不推定为已是最新。任务中心为两种新状态增加了说明文字。

```powershell
dotnet run --project tests/CRS.Tests.Installer -c Release -- --release-catalog-checks
```

7 组检查覆盖注册标识稳定、V1 资产名不变、回退到较低兼容版、仅桌面发行、旧客户端仍选 V1、缺少摘要、重复资产、撤销、不完整分页、分页读取与单标签回读结论一致、限流重置时间，以及发布工作流与注册表一致。原有 `--worker-plugin-discovery` 在新实现下全部通过，行为不变。

### 第三期后续验证（2026-12-25）

以 [PR #102](https://github.com/sword0880/CRSTool/pull/102) 合并提交 `482b0077` 为基线。Desktop 主程序和插件的 API 发现均使用 `ReleaseCatalog`，公开 Git 标签和校验清单路径保留，Atom 仅供查看。插件目录和自动检查按实际 Desktop 和 Worker 版本选包，优先显示能安装的最高版本，并说明更新版本的限制。旧包无兼容说明时沿用 Worker 2.0.5 下限。带兼容说明的包须校验说明摘要，API 返回的附件长度与说明中的包长度必须一致。

撤销来源为主分支的 [撤销清单](../../release/plugin-revocations.json)，操作和离线规则见[撤销说明](../DESKTOP_PLUGIN_REVOCATION.md)。清单绑定插件 ID、版本、标签和插件清单摘要。安装前必须联网刷新，已有插件可用上次验证的快照离线启动。

本机 Windows 上以原始 Actions 构建产物为基准，执行插件发布工作流的回读步骤。重新查询标签指向的提交，核对 GitHub 资产清单、长度和摘要，逐个重新下载并验证文件、校验清单和兼容说明。

| 原始构建 | 标签 | 构建提交 | 验证结果 |
| --- | --- | --- | --- |
| [雪球](https://github.com/sword0880/CRSTool/actions/runs/51280276613) | `plugin-xueqiu-watch-v1.0.5` | `4e133ea0` | 5 个文件通过 |
| [国家队](https://github.com/sword0880/CRSTool/actions/runs/51276995388) | `plugin-national-team-v2.0.6` | `5a0e864e` | 4 个文件通过 |

本次仅回读已有发行，未创建新标签或公开新版本。版本检查工作流执行 `tests/Test-PluginReleaseReadback.ps1`，模拟正常发行、错误提交、缺失兼容说明、包长度不符和额外附件。真实发布后的首次执行仍需在下一次正式发版时核对。

本机复验还覆盖了雪球和国家队各两次真实版本热切换、60 次页面访问、忙时延期、页面创建失败、抛异常和超时回滚。针对 Windows 短暂拒绝移动目录的问题，插件暂存和恢复改用已有的 `DirectoryActivation.Move`，在原事务锁内限时重试，保持禁止覆盖和拒绝链接的约束。

[原 WPF 检查](https://github.com/sword0880/CRSTool/actions/runs/51716788343) 在雪球续查时失败。修复 `013c2fcd` 将需要续查的作者放入下一批，首批仅请求第 1 至 8 页，重启后等待到期再从第 7 页核对锚点。45 天回补、2101 位作者、原帖与隔离 Worker 数据检查通过。使用 `-WorkerBuildVersion 2.0.14` 生成本机包，C# 安装管理器升级事务 `faed163d9a42468f91e4663f762a4093` 已提交，服务运行、三项插件已启动，安装后重新核对清单 SHA-256 为 `15E35430F5476706310A09B5D62AA34DF97D7A94CD5525BFFD5EE15CF0C87096`。仓库的正式发行版本未提升。

<a id="desktop-startup-confirmation"></a>

### 第四期 · Desktop 自更新启动确认与插件状态

Desktop 文件提交与运行确认分开。旧进程退出工作区后，以当前用户启动新程序，按启动尝试 ID、子进程 PID、目标路径和实际版本验证首次认证窗口渲染。每次尝试只可启动一次。无法启动或显示认证窗口前异常退出时，旧进程使用自身原路径打开恢复入口，并跳过自动更新。正常退出、无效回执和等待超过 90 秒分别记录，仍在运行的候选不会被强杀。首次更新启动与恢复启动均不清理个人版本目录。

回执保存在当前用户的 `%LocalAppData%\CRSTool\DesktopVersions\maintenance\startup\<尝试ID>`。请求、进程、首次渲染、结果和解锁后的实际插件清单分别写入。未登录时插件验证保持待定。回执只用于本用户的运行诊断，不能用作管理员安装或删除程序文件的授权依据。同一用户从相同源版本升级到相同目标时，自动安装只尝试一次，仍可手动重试。

首次解锁后，“设置 → 关于”单独展示本次更新启动时的桌面版本及插件状态。写入 `plugins.json` 前重新核对首次渲染回执的尝试 ID、进程、路径及桌面版本。已启动的插件显示实际版本，禁用、失败、状态待核实、无插件和宿主不可用分别提示。插件记录仅包含标识、版本与状态，不保存异常正文。当前进程再次解锁或重新检查更新时保留首次结果。日常启动不显示这段信息，后续热更新的当前状态以插件管理为准。

Windows 本机 `--desktop-release-checks` 使用独立的 WPF 测试子进程，验证带内容窗口的首次渲染、进程提前异常退出、重复启动拦截和恢复入口启动。另用隔离目录检查版本和路径不符、错误 PID、无效回执、超时及跨进程自动安装去重。`--desktop-lifecycle-checks` 和 `--automatic-lock-checks` 均通过。测试没有解锁用户保险库，也未替换已安装的 Desktop。

[2026-12-26 安装更新核查](../validation/WINDOWS_UPDATE_AUDIT_2026-12-26.md)记录了本机 Desktop 1.0.22、Worker 2.0.23 的升级、自动清理和富途只读数据源验收。

第四期仍在进行。尚需完成跨组件计划的持久化与中断续作、任务中心与设置的跨组件状态展示、机器级安装器和 Worker 清理时对已确认版本的共同保护，以及两代正式客户端的真实更新验收。

## 联合导入与业务原子性

`DesktopWorkflow`显式建立`IDesktopCalculationSession`。解析同源回调只准备绩效投影，计算成功后适配器在同一连接和事务内保存原件、版本、税务结果及归档；提交前检查取消和原保险库会话。任一必需投影失败则整次联合导入失败，不以警告掩盖半份提交。

原件及编码投影有容量预算，按摘要去重并在结束清理副本。初始化与业务提交分离；重复计算可追加税务历史，绩效原件仍幂等。手工表单只映射输入，账户、事件、净值和覆盖校验属于应用用例；历史重放保留冻结版本、币种与Provisional，不用当前日期重新推断历史状态。

券商共享原件、独立税务/绩效投影及版本审计见[券商来源事实](../architecture/BROKER_SOURCE_FACTS.md)；北京时间实现见[时间规范](BEIJING_TIME.md)。

## 显式端口与只读隔离

必需仓储能力必须显式实现，不能通过空集合、默认null或延迟抛错伪装为可用。初始化验证必需能力并实际打开独立只读事务；失败释放连接，不回退临时库、内存库或写会话。

每次查询建立独立ReadOnly连接和延迟事务，读取不初始化或迁移数据库。证券、日期、LIMIT及行/字节预算在适当层执行，取消只中断本次读取；关闭先排空在途读再释放主连接。查询不登记或“修复”金融事实，Q15损坏/恢复由明确后台巡检事务提交。

页面依赖功能端口，完整仓储族只留在装配和执行会话。公共文件、时间、指纹和并发能力进入Common；金融模型、来源许可和私有存储继续归业务模块。删除无调用旧页面与适配壳，避免同时维护两套执行路径。

## 插件监督与来源预算

每插件独立Runner，父进程先设置Job Object，再经私有继承句柄交付绑定包摘要、随机挑战及实际PID的启动材料。Runner重新验证受信包并持目录独占租约；旧进程确认退出前不能释放写入所有权。缺失运行闭包时明确失败，不回退进程内执行。

监督协议、桌面IPC、加载契约和业务版本分别管理。结果未知保留真实失败及原命令身份，重启预算只限制故障插件，不因普通业务拒绝或证据损坏重启。固定诊断与业务回执分开，见[查询及IPC](QUERY_PERFORMANCE.md)。

宿主共享来源额度、插件来源策略、冷却及恢复边界见[共享来源预算](../architecture/SHARED_SOURCE_BUDGETS.md)。更换域名、请求ID或插件实例不能绕过同源冷却。

## 维护、容量与灾备

合法资料增长与安全故障分开：容量达到预警阈值不应直接当ACL攻击；权限、所有者、链接或路径异常仍失败关闭。运行中完整巡检可取消且不叠加，不占据调度协调循环。清理策略独立见[运行资料清理](RUNTIME_DATA_CLEANUP.md)。

2026-11-05：完整巡检改为最多连续工作20ms或128项，按实际耗时安排休息，默认工作占空比10%；一轮完成后再休息30秒，不追赶积压定时周期。根目录及顶层文件/目录的权限由独立30秒检查覆盖，完整巡检仍遍历所有历史维护副本。任一检查故障会取消另一检查，宿主立即停止；正常关闭会排空两项检查。完成日志记录目录项数、总耗时、工作耗时和休息耗时。

限速延长完整巡检周期，非顶层文件权限漂移的发现时间仍取决于文件数量及系统I/O；不把分批巡检视为即时变更监控。启动全树检查保持同步，不套用运行时限速，也未删除历史副本。计时、覆盖与部署边界见[Worker CPU优化验证](../validation/WORKER_IDLE_CPU_20261105.md)。

升级事务先持久记录维护状态、停止并快照，再切换已核验程序；候选打开数据前记录可能产生新事实，应用健康不自动等于Commit。存在新事实风险时不能把旧数据库覆盖回来，失败候选和原程序保留。具体操作见[维护与恢复](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)。

恢复导出的内部一次性授权、持久防重放和加密审计，不代表生产导出入口及跨机恢复已完成。Prepared/Consuming/Authorized重启作废，Sealed仅表示封装完成；审计失败不能交付密文，丢失索引不能初始化空索引替代。独立凭据交付、目标服务身份重封装、全部库只读验证、显式激活和双Windows演练仍需专项验收，见[服务密钥恢复](../architecture/WORKER_SERVICE_KEY_RECOVERY.md)。

## 验证入口

- 基本门禁：`tests/Verify-Architecture.ps1`、`tests/Verify-ProjectGraph.ps1`。
- 原子提交：`CRS.Tests.Infrastructure --calculation-commit`。
- 国家队端口/读取：`--repository-contracts`、`--application-boundaries`、`--read-isolation`。
- Worker隔离/容量：`--supervised-plugins`、`--storage-growth`。
- 灾备内部状态：`--service-key-recovery`、`--recovery-export-authorization`、`--recovery-export-persistence`。

上述入口的完整环境和参数见[测试说明](../../tests/README.md)。隔离成功不能代替签名、SCM维护、实际源站、跨机恢复或金融结果独立签认。

## 进程监督启动与插件诊断

独立进程首次加载保留两个并行槽，按已读取的受信清单文件数从多到少提交，条目数相同时保留原序。文件数仅用于估计核验工作量。包验证、进程隔离、生命周期截止时间、取消排空和按清单顺序移交结果不变。Runner 经有界队列发送 PackageCheck、CreateSession、PluginStart 分段耗时，分别覆盖包验证、建立会话及启动回调。父进程 Load 已包含上述过程，统计时不能重复相加。诊断拥塞时可丢弃记录。雪球股票目录的现名映射与正文识别索引分别构建，见[模块说明](../../src/Plugins/XueqiuWatch/README.md)。

## 来源预算替换和雪球启动

PostgreSqlBudgetProvider 仅替换 ISourceBudgetStore，任务库委托给 IWorkerStorageProvider。共享存储契约测试覆盖两种数据库的联合重开，额外验证单写者、故障关闭和 PostgreSQL 重启。默认 Worker 保持 SQLCipher。切换前的运维边界见[适配器说明](../../src/Worker/CRS.Worker.Storage.PostgreSql/README.md)。

雪球现有库跳过重复建表，通过 Runner 原有异步诊断队列记录分段时间，仍在 Started 前完成目录解码和代码映射。HtmlText 移至独立 CRS.Text，通过类型转发兼容现有插件。

## 任务会话与 SQLCipher 启动

任务仓储通过 ITaskRepositoryProvider 独立打开，关系型事务集中在 CRS.Worker.Storage.Relational。SQLCipher 和 PostgreSQL 复用同一套任务行为测试。正式服务仍装配 SQLCipher，独立 PostgreSQL 测试不会带入正式连接配置。Windows 启动时驱动准备与快照及权限检查重叠，不缓存用户密钥、不降低加密参数、不提前打开用户库。CRS.Common 中的 JSON 分块、时间换算与时间转换器转移到纯 BCL 项目 CRS.Serialization 和 CRS.Timing。
