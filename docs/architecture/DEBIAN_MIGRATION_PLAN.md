# CRS Linux 兼容性审计与迁移计划

静态审计日期为 2026-12-04，使用当时本地与 GitHub `main` 共有的基线 `d2f8e58a2df6ff7126ab0a5e7bf2e2b46467ea61`。目标是 Linux，生产发行版待定，文件名沿用原始交付要求。下表基于项目图、源码、包锁、发行脚本和架构文档，Worker 实测结果见[分阶段迁移与放行顺序](#分阶段迁移与放行顺序)。

## 结论与迁移范围

**建议先让 Linux 运行无人值守 Worker，再按实际使用需求决定是否迁移个人保险库界面及 AI。** 当前完整程序无法原样在 Linux 上运行。领域计算和后台业务规则已有可复用边界，首先要替换的是服务身份、密钥保护、IPC 授权、插件进程监督与发行。WPF 的界面及宿主需要为 Linux 用户另做前端，现有 Windows 桌面可以继续运行。即使两个平台各自完成本机通信，也不会自动获得跨主机连接能力。

| 目标 | 交付范围 | 上线边界 |
| --- | --- | --- |
| Linux 无人值守后台 | 一套 Worker、Quartz、插件、加密任务存储、本机受控查询及维护入口 | 先用空目录和离线样本验收，以同一任务身份接管前要停止旧机调度。个人保险库继续由交互会话独立管理。 |
| Windows 操作 Linux Worker | 有实际需求时另建远程查询/管理入口及 Windows 客户端适配 | 保留读与管理权限分离、稳定请求 ID、端点身份、双向认证、审计及超时后回查。现有本机 Named Pipes 协议不直接发布到网络。 |
| Linux 完整交互 | 新入口覆盖导入、税务、绩效、保险库、受保护导出及需要的插件页面 | 本机图形界面或本机 Web 方案另作产品决策。先验收解锁、隔离、锁屏和导出，再考虑任何远程访问。AI 是独立的后续范围。 |

审计入口为 [`CRS.sln`](../../CRS.sln)、[`Directory.Build.props`](../../Directory.Build.props)、[`Directory.Packages.props`](../../Directory.Packages.props)、各 `.csproj` 与 `packages.lock.json`。参照 [当前架构](CURRENT_ARCHITECTURE.md)、[开发规范](CRS开发规范.md)、[Worker 运行](../implementation/WORKER_RUNTIME.md)、[数据库提供方边界](DATABASE_PORTABILITY.md) 与 [测试入口](../../tests/README.md)。项目目标框架仅作筛选，以下按实际调用链判定。目录项中另行列出的例外优先。

## 可直接复用

下表指业务源码预计可原样复用，具体项目仍须在选定 Linux 环境运行对应测试。

| 文件或目录 | 依据 | 风险与验证项 |
| --- | --- | --- |
| `src/Core/CRS.Domain/{Trades,FIFO,TaxRules,Performance,ExchangeRates}/` | 根目标 `net10.0`，无外层项目引用。 | 固定 Windows 样本和规则版本，比较成交顺序、FIFO 批次、金额精度、汇率及绩效结果。 |
| `src/Core/CRS.Application/{Imports,TaxCalculation,Performance,Reconciliation,Reporting,Workflows}/` | 项目依赖领域与 Common，用例通过端口访问基础设施。认证契约例外见下节。 | 验收重跑幂等、取消、四维结果状态、快照和输入指纹。 |
| `src/Shared/CRS.Security/{Authentication,Cryptography,Recovery,Vault}/` | 复用 TOTP、Argon2、加解密与恢复封套等通用原语。设备密钥保管在 Infrastructure。 | 跑跨平台向量与封套往返，覆盖防重放、错误凭据、损坏及版本不符。 |
| `src/Shared/CRS.Common/{Concurrency,Net,Serialization,Text}/`、`src/Shared/CRS.Feed/` | 共享并发、HTTP、序列化、文本及 Feed 模型和解析。 | 用固定 HTTP 响应检查编码、TLS、超时、限流及错误分类。路径、证据及时间例外见下节。 |
| `src/Core/CRS.Infrastructure/{Brokers,Imports}/`、`src/Shared/CRS.Documents/{Excel,Pdf/PdfReader.cs}/` | 券商解析与 NPOI/PdfPig 读取可沿用。导出、跨目录路径及保险库接线另验。 | 用 IBKR Flex XML、富途 XLSX／文本 PDF 样本核对中文、日期、金额、重复导入和来源散列。 |
| `src/Worker/CRS.Worker.Abstractions/`、`src/PluginHost/CRS.Plugin.Abstractions/` | 作业、存储维护和窄能力契约为普通 .NET 项目，UI 类型和 OS 身份授权在外层。 | 固定插件兼容版本、任务 ID、权限语义和序列化契约。 |
| `src/Plugins/CRS.Plugins.Heartbeat/HeartbeatEntry.cs`、`tests/Plugin/Fixtures/CRS.Worker.FixturePlugin/` | 心跳和隔离测试插件通过后台契约接入。现有 Worker 发布脚本支持 `-HeartbeatOnly`，其发行流程仍是 Windows 专用。 | 用作 Linux 初次冒烟样本，覆盖发现、调度、结果提交与健康回读。 |
| `src/Worker/CRS.Worker.Service/{Runtime,Persistence,Sources,ExchangeRates,Maintenance,Documents}/` 的业务主体 | Quartz 计划重建、任务幂等、来源预算、清理、汇率、收件箱和仓储逻辑可沿用。装配、调度时区、文件语义及原生存储单独验收。 | 比较 Misfire、取消终态、宕机恢复、并发及共享预算。数据库不可用应进入故障状态。 |
| `src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Core/`、`src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Core/` | 规则、DTO、协议及端口与 WPF 页分离。 | 验收公开研究口径、覆盖缺口、雪球帖子及证券多标的索引。 |
| `src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs/{Application,Background}/`、`src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Feeds/` | 可复用作业与抓取编排。雪球 `XueqiuPostApi.cs` 已使用 `SocketsHttpHandler`，以实际 Jobs 代码核对 HTTP/代理路径。 | 离线比对作者时间线、RSS 回退、原文入库和股票索引。后续用受控样本验证实时来源。 |
| `src/AI/{CRS.AI.Contracts,CRS.AI.Adapters}/` | 只读 DTO 及 MCP/OpenAI 协议映射与 Windows 授权入口分离。 | 校验工具白名单、参数边界及合成响应，授权与审计由 Gateway 单独验收。 |

## 需要抽离

将可复用逻辑与平台调用拆开，保留现有 Windows 接线。Linux 平台实现及其验收见下一节。

| 文件或目录 | 抽离范围及依据 | 风险与验证项 |
| --- | --- | --- |
| `src/Worker/CRS.Worker.Service/Program.cs`、`CRS.Worker.Service.csproj`、`Deployment/` | 组合根同时包含 Generic Host、`AddWindowsService`、CommonApplicationData、`Runner/*.exe`、`Mihomo/mihomo.exe`、权限、密钥、升级及运行时接线。抽出共享启动次序与依赖装配，注入宿主、路径、端点及二进制定位。 | 校验权限→独占租约→升级预检→密钥→迁移→库及插件→健康的顺序。`--console` 仍走 Windows 相关路径。 |
| `src/Worker/CRS.Worker.Ipc/{Protocol.cs,BackgroundCommandTracker.cs,VpnContracts.cs,Gateway/}`、`PluginDocumentClient.cs` | 从 `net10.0-windows` IPC 项目抽出可共享的消息、请求控制和 AI 白名单。管道实现和端点身份独立。 | 保留协议版本、大小限制、读取与管理分离、超时后同请求 ID 回读及错误语义。审计身份由系统凭据派生。 |
| `src/Worker/CRS.Worker.PluginHost/{BackgroundPluginCatalog.cs,BackgroundPluginCatalog.Maintenance.cs,IsolatedPluginSession.cs,IsolatedStorageMigration.cs,RunnerProtocol.cs}`、`src/Worker/CRS.Worker.PluginRunner/` | 保留受信包校验、生命周期、有界协议和标准输入输出通道。`VerifiedContext` 硬编码 `runtimes/win-x64/native/{name}.dll`，Runner 项目目标为 Windows，子进程监督调用 Windows 实现。 | 将 RID/原生库解析、进程启动及资源限制移出通用层。验证清单内加载、散列、路径逃逸/符号链接拒绝、Runner 崩溃、无响应回收和后代进程退出。 |
| `tests/{Publish-NationalTeamPackage.ps1,Publish-XueqiuWatchPackage.ps1}`、国家队与雪球 `plugin.json` | 两套清单均声明 WPF 入口与后台入口。国家队脚本同时发布 Jobs 和 WPF，并只保留 `win-x64` 原生运行时目录。雪球已有 `-BackgroundOnly` 分支。抽出只含 Jobs 的 Linux 发行与对应清单。 | 检查实际产物不携带 WPF 运行依赖，自带目标 RID 的原生资产。后台入口、Schema、维护入口和受信散列全部能由宿主解析。 |
| `src/Shared/CRS.Storage.Files/Integrity/VerifiedContentLease.cs`、`src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs/Infrastructure/{Evidence,ExitAlerts}/` | `RawEvidenceStore` 和 `PreparedExitAlertEvaluation` 共享原件租约。Windows 使用文件共享锁。Linux 使用专用账号的按内容摘要只增量原件库，租约保留已核验句柄，并在复用与提交前复查原件身份。 | 在目标 Linux 验证同字节替换、截断、重命名、大小写路径、符号链接和真实批次提交。上线前记录大规模原件库的复验耗时。 |
| `src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs/Infrastructure/`、`src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Storage/`、`src/Core/CRS.Infrastructure/{Persistence,Storage/SqlCipher}/` | 保留 SQLite 仓储、版本迁移与事务。两个 Jobs 项目均引用 SQLCipher 包。国家队公开研究域目前使用普通 SQLite，须区分实际连接方式、SQLCipher 原生提供器及历史加密库。 | 在目标 RID 实际装载提供器，覆盖明文/加密库的各自格式、升级、WAL、锁争用及一致性恢复。 |
| `src/Core/CRS.Application/Abstractions/{IVaultService.cs,IWindowsHelloVerifier.cs}`、`src/Core/CRS.Infrastructure/{Security/VaultManager.cs,Storage/SqlCipher/SqlCipherVaultBackend.LocalUnlock.cs,Storage/SqlCipher/SqlCipherVaultBackend.WindowsHello.cs}` | 应用层 `IVaultService` 已暴露 Hello 状态和方法。抽离本机解锁能力与替代认证接线，保留主密码、恢复、锁定和既有 Windows 行为。 | 测试关闭 Linux 本机快速解锁时的可用认证路径、跨机恢复、错误/过期凭据及锁定时撤销会话。 |
| `src/Core/CRS.Infrastructure/Configuration/DesktopSettingsStore.cs`、`Exports/{ExportDestinationPolicy.cs,AtomicExport.cs,PasswordProtectedReports.cs}`、`src/Shared/CRS.Documents/Pdf/` | 抽离配置根路径、目标路径判等和 PDF 字体选择。`ExportDestinationPolicy` 的 `GetLongPathNameW` 已有 Windows 分支，Linux 仍需校验别名与目录边界。Linux PDF 允许指定中文字体文件。 | 覆盖 XDG 路径、符号链接及大小写、同文件覆盖、文件原子提交、中文字体/字形、正确和错误密码，以及 XLSX/PDF 密码保护。 |
| `src/Shared/CRS.Common/Time/BeijingClock.cs`、`src/Worker/CRS.Worker.Service/{Runtime,Maintenance,ExchangeRates}/` | `BeijingClock.ZoneId` 为 `China Standard Time`，多个 Quartz 调用用保存的时区 ID 创建触发器。统一解析 Windows/IANA ID，兼容已有计划。 | 验证 `Asia/Shanghai`、历史 ID、跨日、来源市场时区和不同宿主 `TZ`，比较下一次触发时间及记录的业务日期。 |
| `src/Shared/CRS.Notifications/`、`src/Worker/CRS.Worker.Service/Network/{WorkerVpn.cs,BackgroundRuntime.Vpn.cs}` | 通知合约、MailKit SMTP、Webhook 分发和作业代理编排可保留。通知设置及 VPN 订阅含 DPAPI，VPN 引擎和系统身份接线应隔离。 | 验证 SMTP TLS、Webhook 错误与脱敏、明确的代理选择、节点不可用行为。目标 Linux 引擎包需核对版本、架构及散列。 |
| `src/AI/{CRS.AI.Query,CRS.AI.Infrastructure,CRS.AI.Gateway,CRS.AI.Client,CRS.AI.Models}/` | 五个项目目标为 `net10.0-windows`。拆出工具策略、响应映射、模型供应商 HTTP、附件处理、MCP loopback 和审计规则。保留 IPC 端口，替换服务发现、Windows 身份、ACL 和凭据存储。 | 对只读 ETF 工具、限额、审计落盘失败、禁止任意文件/SQL、附件限制及日志内容做回归。 |

## Linux 端需要重写的实现

| 现有文件或目录 | Windows 依赖与 Linux 替代边界 | 验收条件 |
| --- | --- | --- |
| `src/Desktop/CRS.Desktop.Wpf/`、`src/PluginHost/{CRS.Plugin.Wpf,CRS.PluginHost}/`、`src/Plugins/{CRS.Plugins.Demo,NationalTeam/CRS.Plugins.NationalTeamWatch,XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf}/` | 项目使用 WPF/XAML、WPF-UI、WPF 图表及 Windows 桌面 API。Linux 完整交互需新建 UI 与插件展示宿主。优先复用用例、DTO 与纯展示映射。 | 验收导入、任务中心、插件页面、图表、文件选择、剪贴板、锁定和受保护导出。截图等桌面能力按选定前端与环境独立验收。 |
| `src/Worker/CRS.Worker.Service/{Program.cs,Security/StorageSecurity.cs,Security/StorageSecurity.Monitor.cs}` 的 OS 接线 | SCM/`LocalService`/SID/NTFS ACL 换成目标服务管理器、专用服务账号、持久状态目录和有约束的权限巡检。可先以 systemd 为候选。 | 非 root 起服，程序目录对服务账号不可写，配置与状态权限最小化。验证权限漂移、多实例、冒名路径、正常停止、重启与健康状态。 |
| `src/Worker/CRS.Worker.Ipc/{BackgroundPipeClient.cs,BackgroundPipeServer.cs,PipeServerIdentity.cs}` | 现有管道依赖 Windows ACL、模拟调用者及 SCM/PID 验证。Linux 可采用专用目录内的 Unix domain socket、内核 peer credentials 及明确的 UID/GID 授权。 | 分开只读与管理端点，拒绝未授权用户、伪造端点和非预期服务身份。验证连接重建、路径权限、端点冒名与协议不匹配。 |
| `src/Worker/CRS.Worker.PluginHost/RunnerProcessJob.cs` | `kernel32.dll` Windows Job Object 负责进程树回收以及 CPU、内存、进程数限制。Linux 需要等价的进程监督，例如经授权的独立 cgroup/服务管理器限制。 | 验证停止、故障与超时均能回收同一 Runner 的全部后代，限制实际生效。仅对首个进程发信号不足以验收。 |
| `src/Worker/CRS.Worker.Service/Security/ServiceKey.cs`、`src/Core/CRS.Infrastructure/Security/DeviceKeyStore.cs`、`src/Desktop/CRS.Desktop.Wpf/Composition/WindowsHelloVerifier.cs` | Worker `LocalMachine` DPAPI 且校验服务 SID，保险库设备槽为 `CurrentUser` DPAPI，Hello 为 Windows 专属验证。分别建设 Linux 服务密钥保护与用户认证路径。 | 已有库缺密钥或身份不符时失败关闭。验证备份/恢复、新账号、更换主机、权限不足、停用快速解锁及主密码恢复。原 DPAPI 文件无法在 Linux 解包。 |
| `src/Shared/CRS.Notifications/Channels/Email/EmailNotificationService.cs`、`Configuration/WebhookSettingsStore.cs`、`src/Worker/CRS.Worker.Service/Network/WorkerVpn.cs`、`src/AI/CRS.AI.Models/Configuration/AiModelSettingsStore.cs` 中的凭据保管 | DPAPI 保护的 SMTP、Webhook、VPN 和模型凭据需要分别接入 Linux 凭据源，并明确重新配置或授权迁移路径。 | 验证重启后解密、管理员/普通用户隔离、轮换、错误凭据失败和日志遮蔽。 |
| `src/AI/CRS.AI.Gateway/{Hosting,Transport,Audit}/` 的平台实现、`src/AI/CRS.AI.Infrastructure/Audit/{AiAuditArchive.cs,AuditArchiveAccess.cs}` | 替换 `WindowsGatewayService.cs`、`WindowsAiReadClient.cs`、`LocalPipeSecurity.cs`、`GatewayStorage.cs`、`GatewayAuditCommand.cs` 的 SCM、SID、IPC 与审计 ACL 接线。 | Gateway 与 Worker 身份分立。验证只读授权、审计追加与归档职责分离、探测失败、文件轮换后权限及敏感字段最小化。 |
| `tools/background/`、`tests/Publish-BackgroundService.ps1`、`.github/workflows/{worker-release.yml,worker-upgrade-recovery-checks.yml}`、`tools/ai/Install-AiGateway.ps1`、WPF `Services/{WorkerGitHubReleases.cs,WorkerReleaseInstaller.cs,WorkerUpdateService.cs}` 的本机部署接线 | Windows 包名、Runner/Mihomo `.exe`、SCM/权限和更新安装流程需要 Linux 发行及事务式升级入口。可沿用清单验证、状态机和错误分类。现有工作流使用 Windows runner。 | 独立 Linux 产物，版本、RID、散列、插件集和健康可复核。覆盖首装、升级中断、已提交后起服失败、恢复和卸载保留数据。参照 [Worker 升级与恢复](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)。 |

## Linux 环境与依赖门槛

| 依赖 | 当前证据 | 目标环境验证 |
| --- | --- | --- |
| .NET 与项目图 | 根默认 `net10.0`，WPF 使用 `net10.0-windows10.0.19041.0`。Linux Worker 使用独立宿主和 Runner。根启用警告即错误、集中版本及包锁。 | Ubuntu 24.04 x86_64 已用作本机验收基线。目标发行版可另选，需具备 .NET 10、systemd 254+ 和委派的 cgroup v2，并在目标机复跑原生依赖、安装与接管验收。ARM64 需要独立制包和验收。 [Microsoft .NET Linux 安装](https://learn.microsoft.com/en-us/dotnet/core/install/linux) · [WPF 平台范围](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/overview/) |
| SQLCipher / SQLite | `Microsoft.Data.Sqlite.Core` 10.0.12、`SQLitePCLRaw.bundle_e_sqlcipher` 2.1.11、Dapper 2.1.89，Worker 包锁含 `SQLitePCLRaw.lib.e_sqlcipher`。 | 在目标 RID 解包、检查 ELF 及共享库依赖，并从实际发布目录启动。验证 `PRAGMA cipher_version`、旧库密钥验证、受保护的控制库、公开库、WAL 恢复、错误密钥和明文拒绝。 |
| PDF/Excel | `CRS.Documents` 依赖 PdfPig、PDFsharp、NPOI、SkiaSharp。包锁已有 `SkiaSharp.NativeAssets.Linux.NoDependencies` 3.119.4。 | 验证原生资产能从发布包加载、中文字体可用及导出可读。用实际阅读器和自动测试校验密码保护。 |
| HTTP、时区与文件系统 | `Quartz` 4.1.0、MailKit、平台 CA、ICU/时区数据，以及 Windows 文件语义出现在实际代码中。 | 用目标系统验证 CA、代理/TLS、中文/编码、TZ、区分大小写、权限与同卷原子替换。使用实际本地文件系统复核 SQLite 锁及快照。 |
| 浏览器与代理二进制 | 集中声明了 Playwright 版本，当前雪球 Jobs `.csproj` 与 API 抓取主路径没有直接 Playwright 引用。Windows 打包脚本固定 Mihomo Windows 归档。 | 仅在实际部署启用的入口确有浏览器依赖时列出 Linux 浏览器与系统库并验证子进程资源约束。对启用代理的部署单独核对 Mihomo Linux 产物和回环绑定。 |

## 数据接管与回退

| 数据域 | 建议迁移路径 | 必须通过的验证 |
| --- | --- | --- |
| Worker 任务、计划、执行及来源预算 | 优先空库演练，再决定是否保留既有历史。冷备档案暂存、ServiceKey 重新封装和 Linux 恢复式首装已通过合成资料演练。真实旧库须在确认源端停写后按授权流程导出、传输并恢复。 [ServiceKey 跨机恢复](WORKER_SERVICE_KEY_RECOVERY.md) | 在选定 Linux 主机核对计划、作业 ID、预算、回执、下一触发时间和散列。恢复后保持全部旧计划暂停。确认旧 Worker 停写、业务资料对账及来源与通知验证后，再按范围启用 Linux 计划。 |
| 国家队与雪球插件 | 按插件和 Schema 版本确认普通库、加密库、全文原件、归档、索引及清单的实际路径与密钥来源，统一做一致性快照。 | 核对原件/文章计数、历史查询、索引、缺口状态和版本。重复导入无重复业务事实。 |
| 个人保险库 | 完整交互阶段再以用户授权的加密备份、主密码及受支持恢复流程验收。设备绑定槽需重新建立。 [保险库指南](../guides/VAULT_GUIDE.md) | 在目标端验证恢复、登录、账本、冻结税务结果、历史证据和受保护导出。禁止把密钥交给公开数据 Worker 或 AI Gateway。 |
| 外部服务凭据 | 由操作者在目标机重新配置，或走明确授权、具备审计的迁移入口。 | 凭据不进入发行包、普通日志或明文迁移文件。验证轮换、丢失和拒绝路径。 |

切换前保留源机程序、原始加密资料、经验证的一致性快照及版本指纹。新端可能产生业务事实后，沿用现有升级状态机的约束，保留新事实并做受控协调，禁止自动用旧库覆盖。明确记录何时仅可撤回程序、何时需继续同一候选或人工恢复。

## 分阶段迁移与放行顺序

2026-12-04 启动了阶段 1 的 Worker 专项。新增 `CRS.Tests.WorkerLinux`，复用现有插件装载器、Quartz、SQLCipher 任务仓储及消息源码。本机 Windows Release 构建与测试已通过，覆盖心跳触发、加密落盘、重开回读、错误密钥和篡改插件拒绝。Ubuntu 工作流和本机原生验证结果见下文。 [Linux Worker 迁移验证](../../tests/README.md#linux-worker-迁移验证)

阶段 2 已将 [本机通信组件](../../src/Worker/CRS.Worker.Ipc.Linux/) 接入 [Linux 前台试运行宿主](../../src/Worker/CRS.Worker.Service.Linux/)。宿主用现有 Quartz 运行时和 SQLCipher 仓储执行受信心跳，使用专用目录与独占租约保护状态，从私有凭据目录读入密钥，并在收到退出信号后排空运行时。`worker-health.sock` 对同服务 UID 提供只读 `GetHealth`，独立的 `worker-control.sock` 仅接受内核确认的本机 root。两处端点的文件权限均为 `0600`，运行目录归服务 UID 所有，权限为 `0700`。管理客户端同时核对运行目录所有者和连接后取得的对端 UID。 [Linux Unix socket 接口](https://www.man7.org/linux/man-pages/man7/unix.7.html) · [Linux statx 接口](https://man7.org/linux/man-pages/man2/statx.2.html)

管理端按命令校验字段与帧大小，开放任务列表、历史、回执、任务触发和取消、计划暂停/恢复、改期及创建受支持的插件计划。计划时区沿用北京时间。写请求沿用持久请求 ID 与现有存储审计，审计调用者为内核身份派生的 `uid:0`。通信失去确认时，操作者可用 `GetCommand` 回查原请求，再以同一 ID 和原参数重试。试运行宿主仅注册心跳，因此端到端管理验收以该诊断任务为样本。上线前仍需覆盖实际业务计划、并发、超时及服务账号切换。 [验证方法](../../tests/README.md#linux-worker-迁移验证)

Linux 心跳现由 [独立 Runner](../../src/Worker/CRS.Worker.PluginRunner.Linux/) 执行，沿用受信包哈希、随机挑战和 PID 校验。宿主要求委派 cgroup v2，每个 Runner 在加载插件前加入独立子组，配置 CPU、内存与线程上限。用内核 `cgroup.kill` 回收整个组并确认组空后才允许下次启动。Runner 和宿主目前仍使用同一服务账号。Ubuntu 检查覆盖异常退出后的重建与孤立子进程清理，结果待 Linux 实跑。 [Linux cgroup v2](https://docs.kernel.org/admin-guide/cgroup-v2.html)

[Linux 试运行打包脚本](../../tests/Publish-LinuxWorkerTrial.ps1) 可编译纯后台的心跳、国家队和雪球，筛出目标 RID 的原生库并写入可信清单。Linux 插件装载器依当前 RID 读取包内 `.so`，查不到登记项即拒绝。离线业务检查用真实 Runner 修改 ETF 验证池配置，写入雪球加密库并重启核对，Linux 还测试原生库漏登记时拒绝从系统路径载入替代库。 [原生库加载](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/native-library-loading) · [.NET RID 目录](https://learn.microsoft.com/en-us/dotnet/core/rid-catalog)

2026-12-04 本地 Windows Release 验证通过共用调度、加密持久化、40 项 Runner 故障回归和 8 项诊断取消回归。原生库改造后，真实 Runner 离线读写与重启回读通过，国家队公开库仍使用普通 SQLite，雪球私有库仍使用 SQLCipher。Linux x64 试运行产物已核对独立 Runner、三个插件文件清单及原生库架构。Windows 候选的 234 个文件通过清单校验，隔离启动及真实概览查询通过。本机开发服务的升级事务已提交，服务及三项插件均健康，已安装清单 SHA256 为 `FCC65724481708FBDE5C3524361A104DDD5B1D896E89DF1C74927FD4A9855112`。Linux 的宿主启停、IPC、cgroup 及 `.so` 实际装载与拒绝回退仍待实跑。

管理端接入后，Windows 本地 Release 构建、命令白名单校验、共用调度及持久回执测试和架构检查通过。Ubuntu 验证增加了服务 UID 拒绝、root 管理客户端、错误服务 UID、原请求回读及重启后的幂等重放用例。Windows 本机没有可用的 Linux 发行环境，以上内核相关用例待实跑。

2026-12-04 Linux 宿主增加 `--offline-business`，由宿主核对国家队和雪球可信包，并在独立 Runner 中分别初始化公开 SQLite 库和私有 SQLCipher 库。宿主使用服务密钥派生独立业务密钥，试运行资料落在 `STATE_DIRECTORY/offline-business/plugins/`。健康探测报告三个插件状态，任一业务包缺失或初始化失败时启动失败。业务会话与 Quartz 隔离，以免离线试运行启动联网任务。已加入 Linux 宿主的缺包、两次启动、健康探测、原生数据库创建及调度隔离用例，等待 Ubuntu 上执行。

本次 Release 构建、架构门禁、Windows 共用调度和业务 Runner 离线读写回归通过。Linux x64 试运行包已生成，核对了独立 Runner、目标原生资产与三个插件共 75 个文件的 SHA256。Linux 宿主及内核行为待实测。

Linux 试运行包增加 `crs-worker-trial.service`，使用专用账号、私有状态和运行目录、`LoadCredential` 与独立 cgroup。宿主兼容 systemd 保留 root 所有权并通过单一具名 UID 授权的凭据，校验 ACL 的实际访问项，拒绝其他 UID、组访问或写权限。Ubuntu 工作流将安装试运行包并用健康端点确认三项插件，再触发心跳，验证服务重启后仍可查询同一持久回执。服务定义使用 `DelegateSubgroup`，需要 systemd 254 或更新版本，并以 Ubuntu 24.04 为首个验证目标。 [systemd 凭据与目录配置](https://www.freedesktop.org/software/systemd/man/254/systemd.exec.html) · [cgroup 委派配置](https://www.freedesktop.org/software/systemd/man/259/systemd.resource-control.html)

服务定义纳入发行包后，Release 构建、架构门禁、Linux 凭据 ACL 正反例、共用调度、Windows 业务 Runner 回归和验收脚本语法检查通过。Linux x64 产物再次核对服务定义、独立 Runner、原生资产与 75 个插件文件。systemd 实际首装和重启由 Ubuntu 工作流验收，尚无运行结果。

`--scheduled-business` 将心跳、国家队和雪球接入同一个 Quartz 运行时。已有任务首次注册为暂停，雪球动态仍需显式建计划。管理员可经本机管理端点触发单次任务或调整计划，宿主重启保留已保存的计划、执行记录和回执。调度库、业务库及加密来源预算放在 `STATE_DIRECTORY/scheduled-business/`，与前一轮离线业务资料分开。来源预算复用国家队官方来源的域名分组与持久冷却，雪球沿用插件自己的限流和冷却逻辑。

本次 Windows 平台回归使用真实插件 Runner 和 Quartz 验证了默认暂停、手动证据巡检及持久回执。隔离库验证了已启用计划在重开后保持原修订、新任务默认暂停、模拟 429 的冷却跨重开保留，以及同一来源切换域名仍受冷却约束。

Ubuntu 安装验收使用打包入口核对离线、调度和恢复模式，也检查显式联网首装与默认网络隔离。调度用例覆盖业务任务默认暂停、雪球动态建计划、手动运行国家队证据巡检、重启保留计划和回执，以及已启用巡检的启动补跑。阶段 2 后续需要实际执行这组验收并补充业务取消、重试和故障恢复证据。实际联网采集、事务升级、生产发行和旧库接管仍需单独验收。

阶段 3 的试运行首装增加全包 `SHA256SUMS` 与架构标记。可信发行指纹独立于收到的包核对，校验覆盖宿主、Runner、插件、原生资产和 systemd 单元。首装脚本先核对原包和暂存副本，再发布 root 持有的程序目录及服务定义，并生成独立试运行凭据。脚本注册服务后由管理员显式启动。Ubuntu 工作流从这个首装入口验证无效服务定义的回退，以及有效安装、健康检查和重启。此入口限定空状态首装，后续仍需验证已有部署的事务升级及业务资料保全。操作入口见 [Linux Worker 迁移验证](../../tests/README.md#linux-worker-迁移验证)。

Linux x64 首装候选包已核对 118 个发行文件。本地通过了内容篡改、文件增删、硬链接、清单指纹不匹配和目录越界的拒绝用例，以及 Bash 语法检查。符号链接、实际 systemd 首装回退和重启仍在 Ubuntu 工作流验收范围内，尚无该工作流的运行结果。

同机 Linux 试运行升级已接入持久事务记录和停启保护。切换前验证新旧指纹，阻止 systemd 启动，取得停写租约并校验快照内容、文件清单和权限。事务记录先于程序切换及候选启动写入。候选获准启动前可恢复原程序，恢复会重新检查停写快照。候选获准启动后只可重试同一指纹，并保留业务资料及快照。候选健康确认要求服务 PID 与三个插件状态一致。此入口适用于带维护停启保护的首装基线及相同 systemd 单元，当前覆盖 Linux 同机试运行升级。跨机密钥恢复、生产发布和业务旧库接管继续单独验收。 [systemd 启动条件](https://www.freedesktop.org/software/systemd/man/259/systemd.unit.html) · [GNU sync](https://www.gnu.org/software/coreutils/manual/html_node/sync-invocation.html)

本地使用合成状态通过快照内容、目录变化、备份篡改和硬链接拒绝用例。新的 Linux x64 试运行包已生成。systemd 的准备后恢复、候选切换、回执连续性和启动失败后拒绝旧版恢复已加入 Ubuntu 工作流，仍待执行。

Windows 历史资料接管先增加 Linux 端只读验包。入口核对由恢复密钥封装认证的清单、预期包标识和 Windows 源发行指纹，并复查调度库、来源预算、雪球观点库、国家队两类 SQLite 库及原件内容。报告给出任务、回执、未完成执行、VPN 关联、业务记录和未找到的原件引用。验包拒绝不受支持的文件、SQLite 日志侧车、错误密钥和仍包含有效登录配置的雪球库。只读检查结束前重新核对输入摘要。 [SQLite 只读 URI](https://www.sqlite.org/uri.html)

本地 Release 构建与架构门禁通过。用真实 Worker 组件生成的合成库完成只读对账，输入内容保持原摘要。回归覆盖错误密钥、错误源发行指纹、原件篡改及缺失、额外 WAL 和未移除的雪球登录配置。Ubuntu 工作流已加入发行包验包命令的测试，Linux 实跑和跨机导入仍无验收结果。

Linux 已增加历史资料暂存与复验入口。通过只读检查的源包写入独立私有目录，按 Linux 业务调度布局保存数据库与原件，仅将 `scheduler-config.db` 映射为 `scheduler-linux.db`。再次只读对账后发布暂存回执，服务密钥以恢复秘密封装，认证回执原字节及目标 Linux 指纹。暂存根和两层状态目录均有待激活标记，正常 Worker 启动入口会拒绝这些目录。复验重新核对暂存文件、回执、两端发行指纹和对账结果。

本地 Release 构建和 Windows 平台回归通过。真实 Worker 组件生成的合成库已验证目标布局、重新解封、只读复验、重复暂存保全以及回执和原件篡改拒绝。新 Linux x64 试运行包已核对 118 个文件。打包命令、Linux 目录权限与待激活启动拦截已加入 Ubuntu 验收，待目标环境执行。

Linux 已增加显式恢复式首装。root 在独立工作目录重新验证暂存及目标发行，服务密钥通过标准输入交给 `systemd-creds` 生成主机绑定凭据。仅导入副本调整调度状态，所有旧计划默认暂停，旧机未完成的命令和执行保留为中断，历史与业务库重新对账。安装器使用 systemd 停启标记保护状态发布，安装成功后由管理员明确启动，已有程序、状态或凭据会拒绝覆盖。真实双机停写接管以及目标 Linux 的 systemd 启动和重启仍待验收。 [systemd 主机绑定凭据](https://www.freedesktop.org/software/systemd/man/255/systemd-creds.html)

本地已通过 Release 构建、架构门禁、脚本语法检查与恢复准备回归。隔离库包含一个运行中命令及后续排队命令，验证二者在恢复副本中转为中断，历史仍可回读，原暂存摘要保持一致。本地没有可用的 Linux 安装环境，未执行真实 systemd 恢复首装与重启。

Windows 已增加内部冷备导出组件。它检查源发行指纹，沿用 Worker 升级的维护锁和独占停写租约，只复制清单允许的五个数据库及内容寻址原件。雪球登录配置在独立副本中清除，原库和机器绑定密钥文件保持原样。Windows 源端和 Linux 目标端共用清单与数据库检查。持久授权索引固定在源端，管理员一次性确认通过后才发布包含密钥封装的本机恢复包。 [验证记录](../validation/WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md)

Windows 冷备导出现在只发布一个 `.crsw` 加密文件，涵盖全部数据库、原件、清单和密钥封装。Linux 通过 `--stage-windows-transfer` 验证包身份、发行指纹、完整内容和结束标记，再发布原有的待激活暂存。解包失败会清理私有工作目录。 [传输格式](WORKER_SERVICE_KEY_RECOVERY.md#整包传输格式-crsxfer1)

Windows 开发发行已接入显式冷备维护入口。管理员停止普通宿主并取得停写租约后，固定本机维护标记。Windows 服务以原身份启动专用管道，接收已提升管理员的一次性授权和二进制恢复秘密。维护状态跨服务重启保留，并阻止常规调度、原机升级与回退。下一步在真实 Linux 主机完成首装、停写接管、对账与重启，再确认业务计划启用范围。 [源端授权和恢复设计](WORKER_SERVICE_KEY_RECOVERY.md)

跨机验收使用同一份合成冷备交接。Windows 运行实际维护程序，使用真实国家队与雪球库结构导出合成原件、计划及未完成命令。2026-12-07 GitHub 的两个 Ubuntu 恢复档位收到同一 Windows 档案，均通过 Linux 暂存、systemd 恢复首装及重启回读。目标机实际业务接管仍需用源端停写后的档案复验。 [跨机交接验证记录](../validation/WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#2026-12-07-github-候选验收)

Linux 空库首装可显式使用 `--scheduled`，通过已有的 systemd 环境配置选择调度模式，自动任务初始为暂停。该模式新增本机 root 的 ETF 跟踪池、雪球作者和线索只读命令。雪球线索默认按北京时间当天筛选，支持指定历史日期和分页。原有健康通道继续只返回健康和插件状态。 [本机管理入口](../../tests/README.md#linux-worker-迁移验证)

空库调度首装和恢复式首装可附加 `--online`，使用主机网络。其余首装保留私有网络。联网配置纳入 Linux 发行清单，安装器只接受关闭 `PrivateNetwork` 的固定覆盖。升级校验首装登记、加载配置及候选包，覆盖缺失或多出配置时拒绝停服切换。新建与导入计划须按已验证的范围分别启用。目标主机仍须核验 DNS、实际请求出口、来源授权及冷却恢复，并确认 Windows 停写后再启用 Linux 计划。 [运行选项](../../tests/README.md#linux-worker-迁移验证) · [systemd 网络命名空间](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html#PrivateNetwork=)

Linux 调度宿主已提供仅本机 root 使用的雪球登录设置。恢复后的空登录状态可通过 `--xueqiu-login status` 核对，管理员可用 `set` 从标准输入重新配置现有账号的登录信息，也可用 `clear` 清除。凭据进入雪球现有 SQLCipher 库，管理响应仅返回保存时间与平台冷却截止时间。登录配置操作沿用已有冷却状态，管理员可在隔离网络下先完成设置。来源实时访问、凭据有效性和 405 后的恢复仍须在目标环境验收。 [Linux 凭据操作](../../tests/README.md#linux-雪球登录设置)

本机管理员可分页查询加密调度库中尚待外部处理的失败通知，并按执行 ID 对照历史。查询保留队列和渠道处理状态，延期重试与来源等待沿用原有调度分类。合成 Windows 冷备增加一条可与原执行关联的通知，对账覆盖恢复和重启回读。 [失败通知查询](../../tests/README.md#linux-失败通知查询)

Linux 业务调度及恢复式首装可显式使用 `--online --smtp`。SMTP 凭据在目标主机封装并由 systemd 注入，所有外部渠道停用时保留失败队列。启用后复用既有失败通知的稳定消息 ID 和按渠道尝试语义，由 MailKit 强制 TLS 和系统证书校验。隔离 Ubuntu 已通过回环 SMTP 的 TLS 受理和实际收件。恢复旧库前，在目标机的空库演练中验证正式中继、证书吊销信息可达及指定收件方收到邮件。 [Linux SMTP 配置](../../tests/README.md#linux-smtp-失败通知) · [回环线路验收](../validation/WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#smtp-回环线路验收)

已安装的业务调度宿主可原位切换隔离网络、联网和联网加 SMTP。模式切换和包升级共用维护租约。事务先核对当前发行指纹与目标凭据，再停止服务、发布受管配置并重读 systemd 属性。切换中断后可续跑或恢复原配置。恢复保持现有业务数据，切换前已停止的服务保持停止。实际 systemd 切换和生产网络访问仍待目标机验收。 [网络切换操作](../../tests/README.md#linux-原位切换网络和-smtp) · [systemd 配置重载](https://www.freedesktop.org/software/systemd/man/latest/systemctl.html#daemon-reload)

调度宿主可同时或单独启用钉钉、PushPlus 和 SMTP。Webhook 复用现有固定 HTTPS 渠道、钉钉加签、响应分类和 429 冷却，凭据在 Linux 目标机重新配置。首装可选 `--online --webhook`，原机可切换到 `online-webhook` 或与 SMTP 并用的 `online-smtp-webhook`。目标机 systemd 装载与真实渠道受理、收件仍待现场验证。 [Webhook 凭据及验证](../../tests/README.md#linux-webhook-失败通知)

首轮 Ubuntu 验收发现离线宿主缺少国家队 Runner 启动期所需的本地来源预算。修复将离线预算放在独立的 `offline-business` 状态目录，保留包校验、网络隔离和业务调度暂停。复验的七个 Linux 档位均完成业务 Runner 启动并通过。 [首轮验收](https://github.com/sword0880/CRSTool/actions/runs/47528166078) · [GitHub 复验](https://github.com/sword0880/CRSTool/actions/runs/47721284292)

本机隔离的 Ubuntu 24.04.5 x86_64 已通过修复版的空库首装和 Windows 合成冷备恢复。systemd 验收覆盖三个插件的健康状态、重启回读、调度默认暂停、证据巡检和事务升级。故意破坏候选包的插件索引后，升级保留 `Starting` 现场并拒绝直接回退。恢复验收确认旧计划暂停，旧机未完成工作转为中断，历史、业务资料及失败通知均可重启后回读。生产目标上的发行、网络与双机接管需独立验收。 [本机 Ubuntu 验证记录](../validation/WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#本机-ubuntu-原生复验)

Ubuntu 原位切换验收发现 systemd 可回收正常停止的服务单元。维护脚本修复后从原 `Starting` 现场完成提交，在同一发行上通过隔离、仅 SMTP、仅 Webhook 和组合模式往返。每次均保留调度库和已完成的心跳回执，三个插件通过健康核对。验收凭据停用，虚拟机断网。 [网络切换复验](../validation/WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#本机-ubuntu-原生复验)

Linux x64 候选包包含验包、首装和升级所需的维护脚本，清单核对覆盖这些文件。Ubuntu 工作流每次构建一份可下载候选包，各首装与恢复作业核对压缩包和发行清单后使用该候选包，便于把验收结果绑定到可供复核的字节。 [候选包及验证入口](../../tests/README.md#linux-worker-迁移验证)

签名候选工作流在 Linux 验收通过后，为同一份 x64 压缩包的版本、提交及压缩包和内部清单指纹签署 CMS 回执。目标机核对签名链、代码签名用途和独立取得的发布者证书指纹，再展开压缩包并验证发行清单。正式证书和目标机验收仍是生产放行门槛。 [签名候选操作](../deployment/WORKER_UPGRADE_AND_RECOVERY.md#linux-签名候选)

隔离 Ubuntu 在 `Ready` 和候选已写入回执的 `Starting` 各经历一次硬断电。重启后分别验证原版恢复和同一候选续跑，核对了停写快照、原密钥及执行回执。已修复从安装目录发起升级时验包脚本被移动的问题，并在真实 systemd 复验。 [断电及修复验收](../validation/WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#linux-升级硬断电验收)

国家队份额采集和预警评价已接入 Linux 原件租约。首次核验使用同一只读句柄计算内容 SHA256，按 Linux 的大小写语义区分路径。复用与提交前以 `statx` 核对文件身份、大小和状态变化时间，拒绝发生变化的已核验原件。只增量原件库和专用服务账号是此机制的写入边界，运维修复应在 Worker 停写后进行。Windows 继续持有禁止改写和替换的句柄。 [Linux `statx` 接口](https://man7.org/linux/man-pages/man2/statx.2.html)

| 阶段 | 实施范围 | 放行证据 |
| --- | --- | --- |
| 0. 固定基线 | 选定 Linux 发行版/版本、架构、服务管理器和首期需要的插件。记录 Windows 样本的规则版本、结果、计划和数据格式。 | 可复现的提交、包锁、合成数据、预期结果与平台矩阵。 |
| 1. 纯业务验证 | 用独立项目目标运行 Domain、Application、Security，以及 NationalTeam 的无界面测试。基础设施增加 SQLCipher、券商解析和中文加密导出的 Linux 用例。 | 锁定还原与 Release 构建通过，金额、来源、冻结结果、认证和存储回归一致。Windows 原有门禁通过。 |
| 2. Linux Worker 试运行 | 抽离宿主和协议，实现本机认证 IPC、服务密钥、权限和 Runner 进程监督。先用空状态和受信 fixture 插件，再接真实 Jobs 的离线数据。 | 专用账号首次启动，非授权用户被拒，健康与插件清单相符。验证重启、取消、重复命令、证据租约、并发、子进程清理和存储故障。 |
| 3. Worker 发行与接管 | 建立原生发行、事务升级、健康探测、恢复入口。验证需要启用的通知、代理和真实来源，再决定空库上线或迁入旧库。 | 干净 Linux 机器验证安装、重启、升级失败恢复、插件/指纹、停写快照和业务对账。源与目标没有重叠调度。 |
| 4. 前端与跨机操作 | 按需求增加 Windows 到 Linux Worker 的远程接入，或交付 Linux 前端与用户保险库。两个目标可以独立规划。 | 远程接入通过身份与授权审计才启用。Linux 前端通过导入、认证、锁定、恢复、税务、绩效和导出的端到端验收。 |
| 5. AI | 在已验收的 Worker 与身份隔离基础上移植 Gateway、本机 MCP 和实际需要的模型接入。 | 权限、只读查询、审计失败关闭、归档、附件和端点暴露面验收。远程 MCP 另行决策。 |

Domain、Application、Security、SectorResearch 和 IndustryPe 已在本机 Ubuntu 24.04.5 x86_64 完成锁定还原、Release 构建和独立测试。Ubuntu 持续集成复用这五个测试入口。 [阶段一验证记录](../validation/LINUX_PORTABLE_VALIDATION_20261206.md) · [Linux 阶段一工作流](../../.github/workflows/linux-portable-checks.yml)

Infrastructure 的 IBKR 来源事实与税务依据、Excel 及加密导出通过 Ubuntu 原生验证。Linux 保险库完成主密码和验证码验证后可以进入加密库会话，设备密钥槽由 Windows 认证路径维护。富途历史重算仍存在两平台共同的汇总差异。 [阶段一验证记录](../validation/LINUX_PORTABLE_VALIDATION_20261206.md)

Linux 中文密码 PDF 通过文泉驿正黑的默认查找、显式字体文件配置、独立解密和逐字回读，包含分页、金额、取消与锁定用例。 [字体配置](../../src/Shared/CRS.Documents/README.md) · [中文 PDF 验证](../validation/LINUX_PORTABLE_VALIDATION_20261206.md#中文密码-pdf)

共享文档更新后，Linux x64 试运行包重新通过发行校验、完整 Worker 平台用例，并在两台干净的断网 Ubuntu 主机复验空库调度首装、事务升级、通知配置切换，以及 Windows 合成冷备恢复和重启回读。Windows 本机开发服务也已完成同批改动的事务升级、停写快照核对及 IPC 历史回读。 [Linux 候选记录](../validation/WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#共用-linux-x64-试运行候选) · [Windows 开发包回执](../validation/LINUX_PORTABLE_VALIDATION_20261206.md#windows-本机-worker-开发包)

```bash
dotnet --info
for project in CRS.Tests.Domain CRS.Tests.Application CRS.Tests.Security; do
  dotnet restore "tests/$project/$project.csproj" --locked-mode || exit 1
  dotnet run --project "tests/$project/$project.csproj" -c Release --no-restore || exit 1
done
```

- 扩展阶段 1 使用 `tests/CRS.Tests.Infrastructure` 及 `tests/Plugin/{CRS.Tests.IndexResearch,CRS.Tests.IndustryPe,CRS.Tests.SectorResearch}`，按实际用例拆出平台依赖。`CRS.Tests.Background`、`CRS.Tests.AiQuery`、`CRS.Tests.Verification` 当前目标为 Windows，按新平台边界迁移相应测试。
- `CRS.Tests.WorkerEtf` 当前含 WPF，需把后台覆盖抽成独立测试目标。`CRS.Tests.Wpf`、`CRS.Tests.SectorUi`、`CRS.Tests.NationalTeamWatch`、`CRS.Tests.PluginHost`、`CRS.Tests.PluginRecovery` 保留 Windows 检查，并为未来新前端/宿主增加对应测试。
- 项目增删及引用变动时，同步 [当前架构](CURRENT_ARCHITECTURE.md) 的项目表，运行 `tests/Verify-ProjectGraph.ps1` 和 `tests/Verify-Architecture.ps1`。Linux 测试证据进入 [验证目录](../validation/README.md)，运行与发布状态分别维护在 [架构状态](ARCHITECTURE_STATUS.md) 与 [发布验收](../validation/RELEASE_ACCEPTANCE.md)。
