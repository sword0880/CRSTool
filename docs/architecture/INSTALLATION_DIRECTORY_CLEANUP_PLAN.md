# CRS Windows 安装目录自动清理与分平台打包方案（第二版）

2027-01-01 开发版将安装事务只读统计接入[存储维护中心](../implementation/RUNTIME_DATA_CLEANUP.md)。统计复用 InstallationDirectoryAuditReader。缺少回执、未完成事务和非标准目录仍由安装器核对，桌面端没有获得新的程序目录删除权限。[实际盘点和验证范围](../validation/CRS_BATCH1_20270101.md)。

第三批新增[跨目录引用与隔离回收验收](../validation/CRS_BATCH3_20270101.md)。Desktop 在当前用户身份下只处理带下载校验回执的规范安装包。安装终态、载荷清单、启动回退和租约都参与决策。Worker 机器目录只交叉核对恢复清单，缺归档目录和回滚失败载荷均保留。用户回收权限不延伸至程序、数据库或机器隔离区。

> **第二版实施记录**。第 1、2 节是 2026-12-25 基于 `98cba86f` 的升级前快照。第 3 至 5 节保留设计和验收目标。实际交付范围及运行入口见第 6 节，不能根据升级前的版本号判断当前清理资格。

查阅当前目录含义可直接跳到[文件夹用途和保留规则](#folder-reference)。排查计划任务请看[运行和排查](#61-运行和排查)。

## 1. 决策与预期收益

1. **先避免旧版被删残。** 机器级程序由各产品的 C# 安装器维护。收回两处在原路径递归删除旧版的入口，统一为“核验 → 整目录隔离 → 延迟回收”。Worker 保留业务资料清理职责。
2. **确认启动后保留一版 Desktop。** Windows 管理器核实新版已启动、载荷完整、开始菜单指向新版后回收符合条件的旧程序。确认前仍保护回退目标。Worker 独立保留当前程序和一份已核验的上代程序。
3. **按目标平台生成载荷。** 在生成可信索引、发行清单和签名前完成文件选择。已经安装的所有代次保持原样，随正常升级整代退出。

| 机会 | 本机逻辑大小 | 何时可能释放 |
| --- | ---: | --- |
| 1.0.12 回滚遗留的 staged | 399.51 MiB | 完成历史证据认领、解除引用并经过隔离期 |
| 1.0.13 和 1.0.14 两个残缺目录 | 93.15 MiB | 无占用、无引用，历史清单子集核验通过并经过隔离期 |
| 单个新 Desktop 代次 | 约 201.31 MiB | 新包排除非 Windows 和其他 Windows 架构原生资产 |
| 单个新 Worker 代次 | 约 111.08 MiB | 新包排除非目标架构资产和外置调试符号 |

前两项合计约 **492.66 MiB**，属于待核验的历史存量。后两项是按现有目录逐文件分类的估算，不能与存量直接相加。按两份 Desktop 和两份 Worker 全部换代估算，长期可少约 **625 MiB**。实际结果以新包解压及磁盘复测为准。表内是文件长度之和，未计压缩、硬链接和文件系统分配差异。隔离阶段不释放空间。

## 2. 本机复核结果

`C:\Program Files\CRS` 共 2,635 个文件，约 2,275.76 MiB。一级目录与原记录一致。关键修正如下。

| 路径（相对安装根） | 现场事实 | 处置 |
| --- | --- | --- |
| `Desktop\1.0.16`、`1.0.15` | 分别 385/385、384/384 个文件与各自回执逐项匹配。最新事务 `f25ba4c3…` 已提交 1.0.16，公共开始菜单也指向它 | 当前版和可用历史版，保留 |
| `Desktop\1.0.13`、`1.0.14` | 各自回执都列出 383 个文件，实存 50、47 个。剩余文件哈希全部匹配，无额外文件 | 标记“旧版残缺”，不计入可用回滚数，不在原处继续删 |
| `Maintenance\Desktop\3bc3383cc3964f5da5666968a86dca5d\staged` | 1.0.12，383 个文件、418,914,478 字节，清单和 SHA-256 全匹配。12 月 21 日事件依次是 Prepared、Staged、DesktopInstallRecoveredRolledBack | 历史回滚候选。只考虑 staged 子树，旁边的回执和临时文件另判 |
| `Background` 及 `Maintenance\Background\faed163d9a42468f91e4663f762a4093\previous` | 2.0.13 → 2.0.14，Committed，布局 1。两份程序分别以升级日志中的对应清单摘要执行 CLI verify，均通过。服务从 Background 运行 | **保留** 417.11 MiB 的 previous。它是最新上代，并非过期垃圾 |
| `Desktop\maintenance`、`WorkerInstaller` | 含桌面恢复入口和独立 Worker 管理器。后者被 WPF 升级、诊断和更新代理代码引用 | 常驻。另有 10 个桌面安装器/日志零字节临时文件，不混删 |
| `Maintenance\WorkerInstaller` | 本机为空，管理器自更新使用独立工作区 | 留给管理器自身，通用清理不接管 |

首次采样时 1.0.13、1.0.14、1.0.15 都有 WPF 进程，复测时已未见，旧目录仍在。本次未干预进程。1.0.15、1.0.16 安装日志都报告移除 0 个目录。现有代码会在原路径递归删除，若中途遇锁，前面已删除的文件无法恢复。现场结果与该风险一致，现有日志不能证明缺失文件具体由谁、何时删除。**运行状态必须在执行时重查。**

### 2.1 可复查的证据与盲区

在仓库根目录使用现有只读命令。CLI 的路径参数仅供诊断，不能沿用为提权清理入参。

```powershell
dotnet run --project src/Installer/CRS.Installer.Cli -c Release -- directory-audit `
  'C:\Program Files\CRS\Background' `
  'C:\ProgramData\CRS\Background' `
  'C:\Program Files\CRS\Desktop'
dotnet run --project tests/CRS.Tests.Installer -c Release -- --directory-audit-checks
```

- [审计器](../../src/Installer/CRS.Installer.Core/Diagnostics/InstallationDirectoryAuditReader.cs)只关联两份当前日志。7 个事务均完成盘点，2 个终态待评估，5 个 Desktop 历史事务为 `UnknownKeep`。预期退出码 2，退出码 0 也不授予删除权。
- 以 `Desktop\maintenance\installer.jsonl` 的完整事务 ID 关联 `Maintenance\Desktop\<id>\payload.json`。除上表两笔外，`e88fb5a5…`、`4ea6ed6b…`、`5acadb06…`、`32963a54…` 分别对应 1.0.9、1.0.13、1.0.14、1.0.15。这四个工作区只有回执或临时文件。短 ID 仅用于展示。
- 对每份回执比较版本、文件相对路径集合、逐文件 SHA-256，区分缺失、变更和新增。Worker 用 `upgrade.json` 的 `CandidateReleaseHash`、`PreviousReleaseHash` 分别执行 `verify <目录> --manifest-sha256 <摘要>`。这些检查证明与本地记录一致，不单独证明发行来源、可启动性或清理授权。

### 2.2 现有实现需要纠正的地方

| 现有入口 | 实际行为与约束 |
| --- | --- |
| [DesktopPackageInstaller](../../src/Installer/CRS.Desktop.Installer/Installation/DesktopPackageInstaller.cs) → [InstalledDesktopVersions](../../src/Installer/CRS.Installer.Core/Transactions/InstalledDesktopVersions.cs) | 提交后调用，传入本次目标。按版本号跳过前两个目录，没有核对所有会话中的进程和完整回执。捕获异常后返回成功移除数，日志固定写保留数 2 |
| [WorkerDataCleanup.Desktop](../../src/Worker/CRS.Worker.Service/Maintenance/WorkerDataCleanup.Desktop.cs) | 另有一套筛选、加锁及递归删除。两套均有兼容无日志安装的路径。WPF 启动时的 [DesktopVersionRetention](../../src/Desktop/CRS.Desktop.Wpf/Services/DesktopVersionRetention.cs) 仅针对旧的 DesktopVersions |
| [UpgradeCoordinator.PruneOldPrograms](../../src/Installer/CRS.Installer.Core/Transactions/UpgradeCoordinator.cs) | 提交后先验证本次 previous，只检查其他已提交归档的 previous。保留当前上代符合现有设计 |
| [WorkerDataCleanup.UpgradeReceipts](../../src/Worker/CRS.Worker.Service/Maintenance/WorkerDataCleanup.UpgradeReceipts.cs) | 脱离副本判断只查数据区和清理垃圾区，未覆盖 Program Files 工作区。须先补引用检查，防止程序副本仍在而归档凭据先被清掉 |
| [WindowsManagerRegistration](../../src/Installer/CRS.Installer.Windows/Installation/WindowsManagerRegistration.cs) | 独立部署并替换 WorkerInstaller。另有 [WorkerRecovery](../../src/Installer/CRS.Installer.Windows/Installation/WindowsRecoveryCache.cs) 可能使用硬链接，本机未见，仍应明确保护 |

## 3. 拟建任务「安装目录维护」

### 3.1 归属、触发和权限

采用**一套策略、两个产品各自执行**。规则、计划生成、证据核验、隔离状态机放在 `CRS.Installer.Core`。Windows 端负责进程、文件占用、快捷方式、服务、锁和计划任务。避免引入第三个常驻服务，也支持只装 Desktop 或只装 Worker 的机器。

- **执行端**。各安装器在成功安装或修复后注册自己的 Windows 计划任务 `\CRS\DesktopMaintenance`、`\CRS\WorkerMaintenance`，卸载时移除对应任务。以 SYSTEM 启动受保护的已安装 C# 入口，固定参数 `maintenance-cleanup --scheduled`（拟新增）。工作目录、程序、策略和任务定义不可由普通用户改写。校验路径、所有者、ACL、安装身份及协议，不从下载目录执行，不接收外部路径、脚本、通配符或任意删除请求。
- **权限边界**。本机 Worker 使用 LocalService，安装根未见授予它的修改权限，亦未查到已注册的 CRSUpdateAgent。不要给 Worker 扩大 Program Files 权限或假设代理一定存在。Worker 原有每日资料清理继续负责数据区，`DesktopVersion` 改成只读摘要，旧客户端提交执行请求时返回“由安装器维护”，不允许旧队列绕过。
- **节奏（建议默认值）**。提交或回滚后先持久化终态，释放安装锁后触发一次。另在本机时间每日 04:00、04:15 分别补扫，错过则开机空闲后补跑一次，任务已在执行则合并。锁竞争、占用或短暂 I/O 错误按 15 分钟、1 小时、4 小时重试，之后等次日。单次预算 5 分钟，超时在安全检查点暂停。遇到证据冲突只报告，不高频重试。
- **失败处理**。注册失败、执行文件缺失或版本过低时显示“自动维护未就绪”，由该产品下次修复或安装重建。清理失败不改写安装终态，不停止服务、不关闭 WPF、不要求开机强删。支持分别暂停自动执行和立即只读预览。
- **兼容升级**。先发布禁用原地删除并补齐回执保护的 Worker 和 Desktop 安装器，再分别启用新任务。机器上仍有旧清理入口时仅预览。独立 Desktop 无 Worker 时按本产品协议判定。回退到旧组件前停用相应任务并保留隔离记录，不重新开启旧删除逻辑。

### 3.2 记录足够的证据

1. 保持 `Background`、`Desktop\<version>`、两处安装器和 `Maintenance\<产品>\<id>` 原位，避免迁移破坏路径绑定与同卷切换。新增各产品受保护的 `%ProgramData%\CRS\InstallationMaintenance\<产品>\`，保存版本化终态记录、计划、隔离账本和结果。与 Worker 可写数据区分开。隔离载荷留在同卷 `Maintenance\Quarantine\<产品>\<操作ID>\`。
2. 在安装锁内按“产品 + 完整事务 ID”保存终态，记录动作（首装、升级、修复、插件）、前后版本与清单摘要、程序布局、回执摘要、实际激活代次、终态时间和恢复引用。Desktop 保存可验证的历史提交顺序，不能依赖可能为空的 PreviousVersion。Worker 同时关联 `upgrade.json`、`maintenance\<id>.json` 和插件恢复范围。终态落盘失败时保留并补录，不因下一次覆盖当前日志而丢失历史。
3. 清理过期回执前检查程序工作区、隔离账本和未决引用。资料清理与安装器通过维护锁协调，证据缺失或过时就保留，禁止仅按数据区是否有同名目录判定。只清理第 6 节规定的结案记录。业务快照、恢复缓存、安装日志和未结事项不裁剪。
4. **历史迁移仅一次**。对旧 Desktop 事务，用受保护的完整事件链、唯一回执、同一产品/ID/版本、可信发行 ZIP 摘要及文件清单交叉认领。独立核验原包或受信发行索引绑定的清单，不把本地 JSONL 当作授权。要求后续已提交可用版本、快捷方式与现场一致。历史残缺目录另要求有匹配的提交事件，实存内容严格为回执子集，无新增、改写、冲突目录或异常数据流。生成只读清单，由管理员显式确认该批对象及摘要后写入受保护记录，执行时重验。证据不足继续保留，不按时间自动转正。后续新事务满足策略即可无人值守。

### 3.3 选择规则（保护优先）

先从可信记录构建引用集合，再决定每个对象。无法判断时默认保留。记录时间统一用 UTC，保留期以可信终态或隔离时间计算。

| 对象 | 默认策略 |
| --- | --- |
| Desktop 正式版本 | 当前提交、启动凭据、载荷和快捷方式一致后仅保留当前版。尚未确认时保留最近完整上代和最近经启动确认且完整的不同版本，找不到已确认的回退目标时保留旧提交。始终保护占用、未决和被引用的目录 |
| Desktop staging | 已回滚、清单完整、无恢复引用、已有后续健康提交的 `staged`，隔离后观察 24 小时。已提交但仍有 staged 视为异常，另外核查。部分解压、修复重试、`damaged-installed`、`abandoned-candidate` 默认仅报告 |
| Worker 程序代次 | 当前已提交且健康，服务路径、发行指纹和插件状态一致，上代 previous 完整，才考虑更早的已提交归档。通过 `UpgradeFiles.Paths` 解析布局，逐个核验 PreviousReleaseHash。用事务和指纹区分同版本插件升级。当前回滚、未决、冷恢复或上代不完整时冻结程序回收。已核验的历史回滚候选按异常处理，快照及人工修复证据保留 |
| 临时文件与空目录 | 仅对安装器有写入记录、已结束、持锁复核无句柄的专属临时文件，满 24 小时后回收。历史无归属的零字节文件只报告。仅移除已结案、无引用且实际为空的所属事务子目录，绝不删除锁文件 |
| 保护范围 | 当前 Background 整树（含 Runner、Plugins、Mihomo）、安装管理器、WorkerRecovery、业务资料、数据库、密钥、配置、用户插件、日志、回执、未知目录。任何产品内都不按扩展名挑文件删 |

### 3.4 运行与中断恢复

1. **只读计划。** 扩展现有审计器，区分 `Keep / Blocked / Review / Eligible / Quarantined`；列出来源、相对路径、文件数、字节、命中原因、关联版本、最早执行时间。预览不建锁文件、不写账本。手工执行只接收已生成的计划 ID，自动执行在内部重新计划。
2. **持锁重验。** Desktop 使用 `Desktop\maintenance\installation.lock`，Worker 按现有先后顺序获取 `Global\CRS.WorkerWindowsDeployment` 和数据根 `maintenance.lock`。不交叉持有两个产品锁。重新读取首装、升级、修复、插件事务和冷恢复标记。无日志、损坏、未决或身份不符时冻结对应范围。比较预览指纹，变化即作废。
3. **排除占用与越界。** 枚举所有会话中相关进程的映像、加载模块及文件占用，核实受管快捷方式、服务 ImagePath、启动入口和恢复引用。相关进程路径不可读、共享冲突或锁持有者未知均延期。逐层拒绝路径越界、重解析点、异常硬链接、异常权限与超限树，检查目录文件 ID、卷和清单。对新桌面版增加贯穿进程生命周期的共享租约，清理时需独占；旧版仍需系统占用检查。
4. **整目录隔离。** 持久化 `Planned` 及源/目标身份、清单和摘要，再在同卷受保护目录中原子改名，目标必须不存在。失败保留原状，禁止降级为复制或原地递归删。改名后立即复核身份与占用，冲突时仅在源位置仍空且身份一致时移回，其他情况停止并告警。成功后记 `Quarantined`。安装路径完全退出后才允许回收。
5. **分类回收。** 正常完整版本在同一轮持锁复核后立即回收。已核验的残缺版本、回滚暂存和隔离移动中断的目录观察满 24 小时后重新持锁复核。写入 `Purging` 后按已登记清单逐项删除，最后仅删空目录。发现额外文件、哈希或身份变化立即停止。完成记 `Purged`。开始删除后只能从原可信包修复。
6. **掉电重试。** 若停在 Planned，检查源和目标的文件 ID，仅源存在则重排，仅目标匹配则补记隔离，两边都在或都不在转人工核查。Purging 只续作账本中未完成且仍匹配的项，已删项不再计数。无可信记录的隔离目录不自动接管。

在「任务中心 → 服务状态 → 安装与更新管理」显示最近执行、下次计划、当前/上代、受保护原因、预计可隔离、隔离中和已删除逻辑字节。示例为“1.0.13 · 已缺少 333 个文件 · 等待历史核验”。区分跳过、部分完成与失败，记录真实保留数，不用计划保留数替代实测。CLI 与 UI 复用同一结果，普通用户只看脱敏摘要。

## 4. Windows 安装包精简方案

### 4.1 来源与改动点

这里要区分托管 DLL、平台原生库和符号。文件名中带 Linux、依赖描述里列出其他 RID，都不能单独作为排除依据。下表按实际交付的物理文件统计，避免将历史副本重复算入一份新包。

| 生产路径 | 证据 | 拟改动 |
| --- | --- | --- |
| [Desktop 整包](../../tests/Publish-Plugins.ps1) | 正式入口使用 `-HostOnly`，保留空索引。含插件的开发预览只用于集成测试 | 核验 win-x64 目录与 ZIP，不允许业务插件进入安装器。独立插件按各自的回执和代次管理 |
| [Worker 整包](../../tests/Publish-BackgroundService.ps1) | 正式 Service、Runner 已是 win-x64 自包含，插件另行 publish；各插件在不同位置先后生成哈希 | 保持自包含。所有插件写清单前分别选择文件，再生成整包索引，覆盖 Heartbeat 和安装管理器 |
| [雪球后台](../../tests/Publish-XueqiuWatchPackage.ps1) | BackgroundOnly 缺少 RID 筛选，SQLCipher 带入 25.42 MiB 非 Windows 资产和 4.20 MiB 其他 Windows 架构资产 | 保留插件内的 x64 SQLCipher；独立更新与预装使用相同规则 |
| [国家队后台](../../tests/Publish-NationalTeamPackage.ps1) | 已筛 win-x64，仍将 Jobs 和 WPF 发布至同一目录。符号占 80.87 MiB，单个 libSkiaSharp.pdb 为 84,033,536 字节 | 先拆出符号。后续独立评估 Jobs-only，验证入口、存储迁移、宿主契约及独立升级后再拆双入口，收益未计入估算 |
| [桌面插件增量](../../tools/desktop/New-DesktopPluginRelease.ps1)、[后台插件增量](../../tools/background/New-WorkerPluginRelease.ps1) | 前者过滤部分运行时和符号，后者对发布目录直接编制增量清单 | 统一校验新插件目录。旧宿主与未变插件仍按原基线哈希校验，不顺手修改其他插件或重写已发布版本 |
| [Linux 试运行包](../../tests/Publish-LinuxWorkerTrial.ps1) | 独立目标 linux-x64 / linux-arm64，有原生 SQLCipher 和 ELF 架构校验 | 保留现有路径与校验，独立输出、缓存和清单。Linux CI 还调用通用 BackgroundService 脚本，禁止给所有调用强加 Windows 默认值 |

[Desktop 依赖锁](../../src/Desktop/CRS.Desktop.Wpf/packages.lock.json)显示 NPOI 2.8.1 传递引入 SkiaSharp.NativeAssets.Linux.NoDependencies。本机依赖描述还列出 SQLitePCLRaw.lib.e_sqlcipher 和 OpenTK.redist.glfw。按平台选择发布资产即可，保留正常的包依赖、许可证与跨平台构建能力。

### 4.2 一套发布检查，按宿主和插件选择不同布局

建议在 `tools/release` 增加共享构建模块，显式输入目标 RID、角色（宿主、安装器、预装插件、独立插件）、发布模式及受控暂存根。只用于构建和 CI。

1. **隔离还原。** 正式 Desktop 使用同一套 `-r win-x64`、自包含参数和独立的还原输出进行 restore / publish，再使用 `--no-restore`。锁文件及中间目录与可移植构建、插件和 Linux 隔离。不可只给 publish 加 RID 而复用缺少该目标的资产文件。每个目标必须发布到空目录。
2. **宿主与安装器。** 以目标 RID 解析后的输出为准，允许必要的根目录原生 DLL、托管组件、语言资源和 `runtimes/win/lib` 等通用 Windows 托管依赖。本机后者有 System.ServiceProcess.ServiceController.dll。保留 WPF 框架依赖、Worker/Runner 与安装器各自的自包含模式。单文件安装器同时检查打包前的输入。
3. **插件。** 第一阶段保留可移植发布再按目标 RID 正向选取原生目录，输出至干净的新目录。保留 `runtimes/win-x64/native/` 和需要的托管依赖。[后台加载器](../../src/Worker/CRS.Worker.PluginHost/BackgroundPluginCatalog.cs)按该相对路径查可信索引，[桌面加载器](../../src/PluginHost/CRS.PluginHost/VerifiedPluginLoad.cs)通过依赖解析器定位并核验路径。禁止把插件的库全部摊到根目录，也不跨代共享可变 DLL。
4. **外置符号。** 在生成文件索引前将项目及 NuGet 附带的 PDB 排除出正式载荷。自有代码在构建时产出匹配符号，按产品、版本、提交、RID、相对路径和二进制指纹归档至受控 CI 产物，验证能够匹配，第三方符号按许可处理。仅设置 DebugType=None 无法挡住第三方原生符号。
5. **冻结顺序。** 完成平台选择、符号分离、共享组件检查、必要签名和所有文件写入，再计算插件文件哈希 → `trusted-plugins.json` / `trusted-background-plugins.json` → Worker `release.json` 或桌面归档 → 相应签名、发布摘要和基线引用。最终 ZIP、内嵌载荷与增量包解包后只读复检。任何后续修改都需重新生成全部受影响的上层摘要。

### 4.3 上线门禁

- **内容硬失败。** Windows 正式新载荷出现非目标原生 RID、ELF、Mach-O、`.so`、`.so.*`、`.dylib`、非目标静态库或外置 PDB 即失败。扫描嵌套插件、Runner、管理器和压缩包。识别原生 PE 的机器类型，避免误杀 AnyCPU 托管程序集。未知原生资产需有明确归属与测试。Linux 包按自身 RID 和 ELF 架构反向校验。
- **缺失也失败。** 验证清单与实物双向一致，目标原生库齐全且从预期路径加载。Windows 实跑 WPF 总览、插件导航、图表、文档导入、加密库读写，Worker 自包含冷启动、Runner、三个插件、独立升级及失败恢复。Linux x64 执行现有试运行验收，arm64 单独记录构建和原生运行结果，不能用 x64 代替。
- **规模回归。** 对 Desktop、Worker、管理器和每个插件输出文件数、解压字节、归档字节、按 RID/符号分组的清单及增长最大的文件。首个通过实测的新包作为同角色同 RID 基线。建议增长超过 5% 或 10 MiB 时告警，超过 15% 且超过 10 MiB 时阻断，批准并记录原因后才更新基线。禁止项不受体积阈值豁免。
- **覆盖入口。** 将共享模块、发布脚本和检查脚本加入 PR 路径触发器，在 `desktop-release.yml`、`worker-release.yml`、`plugin-release.yml`、`worker-linux-checks.yml` 及本地生产打包入口复用。增量包仅对新载荷执行新规则，同时验证重建后的完整基线，不因旧版存量资产阻塞整个迁移。

## 5. 实施顺序与验收

以下沿用原 DIR 编号列出设计时的交付范围。已落地行为见第六节，实际安装回收结果和未关闭项见[2026-12-26 安装更新核查](../validation/WINDOWS_UPDATE_AUDIT_2026-12-26.md)。清理和精简可独立交付，先阻断已知的原地删除风险。

| 批次 | 任务 | 交付与验收 |
| --- | --- | --- |
| P0 · DIR-003/004 | 旧版保护 | 统一两处机器级删除入口，先切换为只读。复现两个旧 WPF 会话、文件独占、旧快捷方式、版本降级与修复，断言受保护目录的完整文件集合和摘要前后不变 |
| P0 · DIR-001/007/009 | 证据与预览 | 按产品和事务归档，覆盖首装、升级、插件、修复及历史认领。把现场 7 笔事务和两份残缺目录做成脱敏夹具。断言当代 previous 保留，缺日志、伪造高版本、摘要冲突、链接和越界均不可执行 |
| P1 · DIR-002/008/010 | 自动执行 | 实现任务注册和移除、重试、隔离、恢复及结果展示。测试只有 Desktop、只有 Worker、两者共存、并发升级、权限拒绝、空间不足、重启、隔离前后断电、清理中插入文件和重复运行。失败不改变服务、业务数据及安装终态 |
| P1 · DIR-005/006/011 | 发布精简 | 先实施预装与增量的统一资产规则、符号归档和门禁，再单独验证 Desktop RID 发布。比较同一提交调整前后的文件清单和包体，验收全新安装及从含旧资产版本连续升级两代 |
| P2 · 存量收敛 | 本机验证 | 先跑一个仅报告周期，核查当前版本和上代。历史批次经认领后先隔离再观察，复测快捷方式、服务健康、插件、安装指纹和可恢复性，隔离到期复核后再回收。记录实测释放量和剩余例外 |

**回退办法。** 清理异常时关闭对应执行开关，保留只读审计和账本，按第 3.4 节恢复尚未回收的对象。发布异常时停止分发该候选，保留原可信包和符号，按既有恢复策略修复或发更高版本更正包。Worker 跨越新数据写入边界后仍服从现有恢复规则，不靠替换目录降级。

## 6. 已实现的维护入口

<a id="folder-reference"></a>

### 文件夹用途和保留规则

正常情况下，`C:\Program Files\CRS` 存程序、安装器和升级时用到的程序副本，`C:\ProgramData\CRS` 存服务数据、恢复资料和维护账本。下表中的 `<版本>` 形如 `1.0.21`，`<id>` 是一次安装或升级的 32 位十六进制事务编号。同一个版本可能有多次安装事务，不能仅凭目录名或修改日期决定是否删除。

#### 程序目录

以下路径相对于 `%ProgramFiles%\CRS`。

| 文件夹 | 谁在使用、存放什么 | 何时清理 |
| --- | --- | --- |
| `Desktop\<版本>` | 桌面客户端的程序、依赖和随包发布的插件。开始菜单指向当前版 | Windows 确认新版成功启动且入口与完整载荷匹配后只保留当前版。旧版占用、未决或回执异常时等待复核 |
| `Desktop\maintenance` | 桌面安装管理器、当前安装日志、安装锁和历史事件。桌面更新、修复、恢复及清理任务都依赖这里 | 常驻。只检查约定格式的过期空临时文件 |
| `Desktop\maintenance\repair-leases` | 桌面安装器核验同版安装或修复包时使用的临时工作区 | 由创建它的安装器管理，普通维护不递归删除 |
| `Background` | Windows 后台服务当前程序，服务路径保持固定 | 常驻。只在部署事务中切换整个版本 |
| `Background\Runner`、`Background\Plugins`、`Background\Mihomo` | 插件运行器、已安装的后台插件、随包网络组件 | 随所属版本管理，不能按某个 DLL 或子目录单独回收 |
| `WorkerInstaller` | 独立的 Worker 安装管理器，更新代理、升级、恢复和计划任务使用 | 常驻。与下面的 `Maintenance\WorkerInstaller` 用途不同 |
| `WorkerRecovery` | Worker 修复或灾难恢复所用的已核验发行缓存 | 由恢复缓存逻辑管理，安装目录清理不触碰 |
| `Maintenance` | 机器级安装维护总目录，根部的两个 `*-maintenance.json` 是各产品最近一次维护报告 | 保留总目录和最新报告，各产品分别持锁处理自己的子目录 |

#### 升级事务和隔离区

以下路径相对于 `%ProgramFiles%\CRS\Maintenance`。

| 文件夹 | 用途 | 何时清理 |
| --- | --- | --- |
| `Desktop\<id>` | 桌面安装事务。一般包含 `payload.json` 文件清单和 `terminal.json` 终态证明 | 当前版、上代、观察中、未决或需要修复的事务保留。已结案且载荷已回收的记录核验后删除，最后移除空目录 |
| `Desktop\<id>\staged` | 解压并验证、等待激活的桌面候选版本 | 只处理已有后续正式提交且确认回滚的候选。合格后隔离观察 24 小时 |
| `Desktop\<id>\damaged-installed`、`abandoned-candidate` | 同版修复时保留的损坏版本或放弃的候选，用于核查修复现场 | 保留。存在这些子目录时也不删除旁边的安装回执 |
| `Background\<id>` | Worker 升级事务，终态证明与服务数据区的归档相互核对 | 当前事务和上代仍需使用。旧程序确认回收后才可移除相应终态记录和空目录 |
| `Background\<id>\previous` | 该次升级前的完整 Worker 程序 | 最近可回滚的一份保留。更早的完整副本通过发行校验后立即隔离复核回收 |
| `Background\<id>\staged`、`failed` | 待激活或失败的 Worker 候选版本 | 未决事务保留。已明确回滚、没有新业务数据且候选可验证时，进入 24 小时观察期 |
| `WorkerInstaller\<id>\staged`、`previous` | 更新 Worker 安装管理器自身时的候选和旧副本 | 管理器自身负责切换与恢复。后台维护仅在 `Maintenance\WorkerInstaller` 完全为空时移除该工作目录，下一次更新按需重建 |
| `Quarantine\Desktop\<id>`、`Quarantine\Background\<id>` | 同卷移动后的整代程序，供最终复核或等待观察期 | 仅根据对应产品的可信账本处理。无账本的目录不接管。产品隔离目录清空后可移除，共用的 `Quarantine` 根保留 |

#### 数据区

以下路径相对于 `%ProgramData%\CRS`。这些目录均不参与上述安装记录清理。

| 文件夹 | 用途和管理方 |
| --- | --- |
| `Background` | Worker 的运行资料、数据库、服务配置等。业务数据保留由各业务任务负责 |
| `Background\maintenance` | 首装及升级日志、已归档的升级事务、恢复状态，供 Worker 和安装器共同核对 |
| `Background\maintenance\<id>\snapshot` | 停机升级时保存的业务数据快照，与程序目录中的 `previous` 分开管理 |
| `InstallationMaintenance\Desktop`、`InstallationMaintenance\Background` | 仅管理员和系统可写的隔离账本，记录文件清单、目录身份、隔离时间和回收状态。程序副本及其安装回执清理后仍保留账本 |
| `InstallerActivity` | 安装和更新活动状态，用于判断安装进度、运行情况和超时 |

#### 哪些安装记录和临时文件会消失

- **结案回执**。成功回收程序后，按事务编号及摘要核对回执。桌面依次删除启动记录、文件清单和终态证明，中途停止时用已完成账本和终态证明续作。只有旧清单的早期桌面版本需同时核对安装事件、两代保留状态、原目录和隔离区。已移除且没有隔离记录的旧版还需清单满 24 小时。
- **临时文件**。只匹配安装器写入的 `desktop-installation.json.<id>.tmp`、`CRS.Desktop.Installer.exe.<id>.tmp`、`payload.json.<id>.tmp`、`terminal.json.<id>.tmp` 和本产品的 `<产品>-maintenance.json.<id>.new`。仅清理超过 24 小时、主数据流为空、未被占用且权限和链接检查通过的文件。旧版 Desktop 空临时文件与回执允许下文严格定义的来源标记。不会按扩展名清空目录。
- **空目录**。只处理产品锁保护下的已结案事务、无引用且已空置满 24 小时的规范事务目录、空的产品隔离目录和空管理器工作区。所有删除操作均要求目录为空，不跟随链接，不递归删除未知子树。
- **需要保留的证据**。正在跟踪的安装状态、回滚所需记录、观察中版本的回执、安装锁、历史事件日志、隔离账本及修复证据均保留。发现未知文件、额外子目录或核验失败，保留相关目录供复查。报告中的 `EligibleMetadata` 表示预览可清理，`Cleaned` 表示已清理，`MetadataBytes` 单列维护文件的逻辑大小。

### 6.1 运行和排查

- Desktop 1.0.17 与 Worker 2.0.15 的本地候选包配套本次安装管理器。旧 WPF 启动、Desktop 安装提交及 Worker 资料清理均已移除原路径递归清理旧桌面版本的入口。Worker 包中的 `installation-maintenance.v1` 随发行清单一起校验，旧 Worker 存在时机器级清理拒绝运行。
- 已安装管理器分别注册 `\CRS\DesktopMaintenance` 和 `\CRS\WorkerMaintenance`，本机时间 04:00 和 04:15 执行，开启错过补跑，重入合并。安装后触发一次。使用 Windows 任务计划程序可分别禁用和恢复。实际采用计划程序的 15 分钟间隔重试最多六次，未采用设计中的分级间隔。Worker 卸载清除自己的任务，现有 Desktop Setup 未提供卸载入口。
- 以管理员身份运行以下只读命令，输出按产品列出的保留、阻塞、待核验及可隔离对象。预览与执行共用固定根和独占锁。需要立即执行时，在任务计划程序运行对应任务，不能从客户端传入路径。管理员可查看 `%ProgramFiles%\CRS\Maintenance\Desktop-maintenance.json` 及 `Background-maintenance.json`。桌面任务中心显示最近摘要。执行前置检查失败时同时查看计划任务的上次结果及安装器错误。

```powershell
& "$env:ProgramFiles\CRS\Desktop\maintenance\CRS.Desktop.Installer.exe" maintenance-cleanup --preview
& "$env:ProgramFiles\CRS\WorkerInstaller\CRS.Installer.Windows.exe" maintenance-cleanup --preview
Get-ScheduledTask -TaskPath '\CRS\' | Get-ScheduledTaskInfo
```

### 6.2 数据和兼容性

终态记录 `terminal.json` 与事务同目录。切换前补录仍有当前日志的上一笔事务，其余旧事务按下述规则核验，只有事件日志的目录继续保留。隔离使用完整事务 ID，目录为 `Maintenance\Quarantine\<Desktop|Background>\<id>`。管理账本在 `%ProgramData%\CRS\InstallationMaintenance\<产品>\<id>.json`，状态包括 Planned、Quarantined、Purging 和 Purged。中断后检查目录身份和文件清单，Purging 以剩余清单续作。若清空隔离目录后尚未写完回执，仅补记完成状态。隔离记录保留供复查。

#### 机器级桌面启动确认与保留

1. WPF 持有版本租约时，在认证窗口首次 `ContentRendered` 后发布进程级命名管道。该信号仅证明窗口已渲染，不能证明用户解锁、工作区或插件健康。安装器不读取用户目录的启动回执。
2. 下一次安装切换前或计划维护时，管理器在安装锁内核验进程启动时间、路径、管道服务端 PID、程序目录权限、程序集版本、安装终态与载荷清单。匹配后在受保护的事务目录新建 `startup.json`，绑定事务、版本、终态摘要与 PID。只读预览不会补写。进程已退出或旧版没有信号时，跳过确认。
3. Windows 管理器通过 `DesktopCurrentOnly` 执行预览和维护。当前提交、完整载荷、开始菜单及受保护的启动记录一致后，旧版不再因上代或回退名额而保留。仅对通过清单、目录权限、占用及引用检查的旧版执行整目录隔离和复核回收。清理后若需旧版，需使用可信安装包恢复。
4. 若当前版尚未确认启动或入口已回退，仍保留最近完整上代、最近经启动确认且文件完整的不同版本。找不到已确认回退目标时保留更早的已提交版本。占用、未决、回滚暂存和历史异常目录仍按原规则处理，可能暂时超过一版。

#### 1.0.53 本机启动核对

2027-01-02 11:10 本机只读检查。开始菜单指向 1.0.53，受保护终态与当前安装日志的事务号、载荷回执摘要、归档摘要一致，安装目录 143 个文件逐项匹配。实际进程 09:25:59 启动，使用管理器同一 `DesktopReadySignal.Observe` 按路径和提交时间查询，返回该进程 PID。此检查没有调用写入凭据的入口。

- 07:21:19 提交后，07:21:20 的 DesktopMaintenance 任务返回 0。最近维护记录保留 1.0.53 当前、1.0.52 完整上代及 1.0.46 已确认回退。仅 1.0.46 有受保护的启动文件。此次观察到的进程晚于维护，不能证明当时存在可捕获的进程，也没有证据将原因归为写入权限失败。
- 管理器只在下次安装切换前或执行计划维护时抓取信号。任务处于就绪，查询到下次计划为 2027-01-03 04:00。进程若在此之前退出，管理器可能仍无法确认。当次计划是否捕获、受保护凭据落盘和最终目录状态待核。没有运行真实清理、变更计划或补造凭据。
- 已复跑 CRS.Tests.DesktopInstaller 的 `--startup-checks` 及 CRS.Tests.Installer 的 `--directory-audit-checks`，隔离目录验证进程信号、无信号保护、连续失败回退、单版本确认与占用重试。既有 Windows 实现确认后允许回收完整上代，与始终保留最近两版的旧要求有差异。本轮未更改策略，待保留要求核定后再决定是否调整。

#### 1.0.54 本机维护回执

2027-01-02 晚只读复核。安装日志显示 17:14:45 提交 1.0.54，事务编号与受保护终态一致。DesktopMaintenance 上次运行于 17:14:46，返回 0；同一时间的 `Desktop-maintenance.json` 记录 1.0.52 为 Purged（114448377 字节），1.0.54 为当前版本、1.0.53 为启动待确认的完整上代、1.0.46 为最近验证启动的回退版，三者均为 Keep，目录与回执一致。仅 1.0.46 有 `startup.json`，其终态摘要匹配。

下次计划时间仍为 2027-01-03 04:00。尚不能证明新版启动信号已被管理器捕获，也不能由本次结果推断确认后仍会保留上代。本次未触发任务、更新凭据或更改保留策略。

#### 更新重启失败时恢复默认入口

旧版监视器在拉起新进程前绑定本次安装事务。创建进程失败或认证窗口确认前非零退出时，先重新打开原版，再尝试恢复开始菜单。正常取消、超时、回执异常和成功渲染均不切换。仅由应用内更新重启触发，直接双击某个版本不经过此监视器。

机器级入口通过已安装的管理器执行 `rollback-default --transaction-id <id> --previous-version <版本>`，可能出现 UAC。管理器在部署互斥量与安装锁内检查当前提交、保护权限、启动记录、载荷、程序集版本、进程占用和快捷方式。旧版必须是清理器选出的最近已确认且完整的不同版本。拒绝已确认启动的新版、过期事务、跨版本请求和未知快捷方式。普通安装的降级保护继续生效。

回退前原子写入 `Desktop/maintenance/desktop-default.json`，绑定失败事务和回退事务。快捷方式原子替换是提交点。中断后若仍指向最新安装，继续按最新安装处理。若已指向旧版，清理时必须同时匹配回退记录和已确认的载荷。缺少证据或指向其他版本会阻止回收。保留最新安装日志、失败版本和回退版本，重复回退不重复覆盖。

个人安装只修改当前用户的快捷方式，核对原版入口文件和程序集摘要，并要求快捷方式仍指向本次失败的目标。提权取消或恢复无法确认时提示用户，原版仍可直接启动。

#### 历史版本和 Maintenance 残留清理

- **Desktop** 先核验当前提交版本、快捷方式和最近可用上代。缺少独立终态时，在安装锁内比对受保护的 `installer.jsonl` 事件序列和 `Maintenance/Desktop/<id>/payload.json`。只接受旧安装的明确提交或暂存后已回滚两种情况。提交版本检查 `Desktop/<version>`，回滚候选只检查原事务下的 `staged`。允许旧版误删后留下的非空文件子集，每个剩余文件的相对路径和摘要均需匹配。隔离时登记实际剩余的清单，观察期内继续缺失文件也会阻止回收。
- **Worker** 必须先通过运行状态、服务注册、当前及回滚版发行校验。旧归档仅从 `ProgramData/CRS/Background/maintenance/<id>.json` 读取。按归档布局识别早期 `Background.previous-<id>` 或 `Maintenance/Background/<id>/previous`。已回滚且未产生新业务数据的候选只接受唯一的暂存或失败目录。每个程序必须匹配归档指定的发行指纹和版本。存在独立终态时两份记录必须一致。服务身份的修改权限仅在核验后台数据归档时接受。
- **正常旧版** 当前及回滚版本保持受保护。其他已提交的完整版本，包括凭旧日志和清单确认的完整版本，在整目录改名、写入隔离账本并复核后立即删除。旧账本里的完整版本同样适用，旧 Worker 还要复核独立归档中的发行摘要。成功后只计回收字节。
- **异常观察** 旧桌面清单只剩已知文件子集、历史回滚的暂存或失败目录、移动后仍为 Planned 的恢复目录均保留 24 小时。新账本用 `Observe` 记录观察要求。旧账本按原清单和事务类型判定，沿用隔离登记时间。移动中断且没有完成隔离登记的，从成功恢复登记时起算。观察期满后在下一次任务中重新核验，额外文件或不明数据流即使到期也不能自动删除。
- **旧版 Desktop 回滚暂存** 仅在旧日志证明已暂存后回滚、原始文件清单完整且每个摘要匹配时，识别 1.0.12 样本中出现的 NTFS 附加流。所有文件要么没有附加流，要么均且仅附带 `Asia.Identifier`，内容严格匹配 29 字节 ASCII `[AsiaIdentifier]\r\nfilesrc=7\r\n`。此处的 `\r\n` 代表回车换行。该内容仅用于精确匹配，不推断创建软件或来源。账本记录是否存在该标记，隔离复查和回收前都需一致。流程不单独移除标记，满 24 小时复核后随已登记的暂存文件一起回收。目录带命名流、标记增减或改变、同名但内容不同、额外流、文件不完整均停止。正常安装目录及 Worker 不适用此例外。
- **分批执行** 每产品每轮最多成功处理两份载荷，同轮隔离并删除只占一个名额。其余标记 `Deferred` 并申请计划任务重试。任务内部期限为 15 分钟，计划程序上限为 20 分钟。只读预览区分立即回收和等待复核，候选可能分多轮处理。
- **保留范围** 缺证据、重复身份、清单外文件、摘要变化、链接、文件占用或未决事务均保留。安装回执和终态记录按[文件夹用途和保留规则](#folder-reference)单独核验。隔离账本、恢复缓存、数据库备份、修复证据及来源不明的临时文件不随程序载荷删除。不会清空整个 Maintenance 目录。

### 6.3 发布与回归

正式打包使用 `tests/Publish-Plugins.ps1 -HostOnly`、`tests/Publish-BackgroundService.ps1 -SelfContained -ManagedDeployment` 及原独立插件发行脚本。构建时可设置 `CRS_SYMBOLS_ROOT` 指向独立符号目录，默认输出在发布目录旁。CI 的符号产物绑定提交，保留 30 天。共享模块检查解压树、二进制类型和归档内容，整包参考基线为 Desktop 200 MiB、Worker 307 MiB。仅新发布的文件使用该规则，原已签署的历史代次保持不变。Linux 继续使用原独立打包入口。

```powershell
dotnet run --project tests/CRS.Tests.Installer -c Release -- --directory-audit-checks
dotnet run --project tests/CRS.Tests.Installer -c Release -- --progress-checks
dotnet run --project tests/CRS.Tests.DesktopInstaller -c Release
dotnet run --project tests/CRS.Tests.Background -c Release -- --data-cleanup
dotnet run --project tests/CRS.Tests.Background -c Release -- --automatic-cleanup
dotnet run --project tests/CRS.Tests.Background -c Release -- --cleanup-tasks
./tests/Test-WindowsPayload.ps1
```

相关文档：[Windows 安装与维护架构](WINDOWS_INSTALLER_REFACTOR.md) · [版本升级目标架构](UPDATE_ARCHITECTURE.md) · [架构整改主计划](ARCHITECTURE_REMEDIATION_PLAN.md) · [架构目录](README.md)
