# 当前架构

> 本文只描述当前源码中的分层、进程、依赖和数据所有权；部署证据见 [ARCHITECTURE_STATUS.md](ARCHITECTURE_STATUS.md)，未关闭事项见 [KNOWN_ISSUES.md](../KNOWN_ISSUES.md)。

## 1. 解决方案分层

桌面工作区、加密保险库、Worker 任务与插件私有库各自选择存储实现。[数据库提供方边界](DATABASE_PORTABILITY.md)列出实际接入范围、事务和迁移限制。

源码按职责组织在 `src/AI`、`src/Worker`、`src/Desktop`、`src/Core`、`src/Shared`、`src/PluginHost`、`src/Plugins`、`src/Installer` 和 `src/Update`。解决方案的 `src` 节点采用相同分组。

| 领域 | 主要项目 | 职责与边界 |
| --- | --- | --- |
| 领域与应用 | CRS.Domain、CRS.Application | 业务规则、用例和应用端口；不依赖 WPF、MCP 或具体数据库 |
| 基础设施与安全 | CRS.Infrastructure、CRS.Security | 数据访问、加密、安全机制和外部基础设施适配 |
| 通用能力 | CRS.Common、CRS.Timing、CRS.Serialization、CRS.Text、CRS.Net.Http、CRS.Concurrency、CRS.Storage.Files、CRS.Storage.Native、CRS.Documents、CRS.Feed、CRS.ExchangeRates、CRS.Maintenance.Contracts、CRS.FinancialData.Contracts | Common 保留通用机制和旧类型转发。Documents 处理文档，ExchangeRates 读取和校验报价，Maintenance.Contracts 定义清理任务和日志设置 |
| WPF 桌面 | CRS.Desktop.Wpf、CRS.Plugin.Abstractions、CRS.Plugin.Wpf、CRS.PluginHost、src/Plugins | 主窗口、导航、设置、插件 UI、用户交互及 Worker 更新客户端协调 |
| Worker 后台 | CRS.Worker.Abstractions、CRS.Worker.Ipc、CRS.Worker.PluginHost、CRS.Worker.PluginRunner、CRS.Worker.Service | 后台契约、授权 IPC、插件执行、Quartz 调度、持久任务、健康和维护 |
| AI | CRS.AI.Contracts、CRS.AI.Query、CRS.AI.Adapters、CRS.AI.Infrastructure、CRS.AI.Transport、CRS.AI.Gateway、CRS.AI.Client、CRS.AI.Models | 统一只读工具契约、查询、协议适配、审计、Gateway、MCP/Responses 入口和模型供应商适配 |
| 安装与更新 | CRS.Update.Core、CRS.Installer.Core、Windows / Desktop 安装器与 CLI | 发行校验、安装事务、升级与恢复、目录维护 |
| 测试 | tests/CRS.Tests.*、tests/Plugin | 领域、应用、基础设施、Worker、WPF、AI、安全和架构验证 |

具体项目清单以 CRS.sln 和项目文件为准。目录名称或历史设计稿不能替代实际项目引用。

## 2. 进程与调用边界

| 进程/入口 | 主要职责 | 不允许越过的边界 |
| --- | --- | --- |
| WPF | 私人保险库交互、税务/绩效工作台、插件 UI | 不直接执行后台采集，不绕过 Application 直接操作业务库 |
| Worker Service | 无人值守公开数据采集、Quartz 作业、受控查询和维护 | 不持有用户个人保险库解密密钥，不承载 WPF 类型 |
| AI Gateway | 身份授权、审计、限流及受控 Worker 只读查询 | 不持有个人 SQLCipher 密钥，不开放任意 SQL、文件路径或写入业务工具 |
| AI Client / MCP | 本机协议入口和客户端适配 | 当前仅 loopback；不将本机 HTTP 端口直接暴露公网 |
| 模型适配 | Responses API 及已接入的其他供应商协议 | 模型输出不是金融事实，不回写账本、税表或发布事实 |

Worker Service 是唯一 Quartz 调度宿主。WPF 与 Worker 通过版本化 IPC/Named Pipes 契约通信；不得在 WPF 或 AI Gateway 中再创建第二套后台调度器。

WPF 侧有三条互不混淆的维护链。Worker 业务版本更新仍由 `BackgroundServiceViewModel.Updates` 展示状态、由 `WorkerUpdateService` 协调 GitHub 检查、环境门禁、下载/安装和临时包生命周期；`WorkerGitHubReleases` 负责发行数据传输，`WorkerReleaseInstaller` 负责 Worker 本机维护安装。桌面主程序更新由 `DesktopUpdateService` 处理：检查 `desktop-v*` 正式发行、下载并校验 ZIP/清单/资产摘要，等待用户确认后，机器级安装调用独立 C# Desktop Installer，个人目录安装按版本分目录激活；机器级清理保护当前版本、最近完整上代和最近经启动确认的不同版本。找不到已确认的回退目标时暂缓回收历史提交，未决事务继续受保护。详见[安装目录维护](INSTALLATION_DIRECTORY_CLEANUP_PLAN.md)。桌面插件更新由 `DesktopPluginReleaseService`、`DesktopPluginUpdateStore` 和 `PluginRuntime` 处理，按插件通道及当前 WPF 版本/构建选择候选包，核验插件清单、逐文件哈希、Worker 协议和共享程序集，待下次启动验证页面后才确认版本；启动失败时回退到上一可用版本。Worker 插件则通过管理员 C# 安装管理器独立升级与恢复，不由 WPF 自动热替换。安装器结束后仍需重新读取 Worker 健康快照核实版本与运行状态，不能把安装进程退出直接等同于服务升级成功。

## 2.1 WPF 桌面生命周期边界

WPF 进程级生命周期由 `CRS.DesktopClient.Services.DesktopLifecycle` 单点管理，状态转换通过锁保护，窗口关闭不再天然等于进程退出。

| 状态 | 所有权与含义 |
| --- | --- |
| `Starting` | 进程启动，尚未开始首次认证 |
| `Locked` | 无活动业务工作区，保险库保持锁定 |
| `Authenticating` | 正在执行已配置的身份验证流程 |
| `Active` | 已认证，工作区和业务会话有效 |
| `Locking` | 正在取消工作、清理并销毁旧工作区 |
| `Exiting` | 进程退出和一次性资源释放 |
| `Updating` | 已获准的桌面更新重启，当前进程准备退出 |

生命周期边界：
- 锁定只销毁当前工作区/业务会话，不释放进程级组合根，也不调用 `Application.Shutdown`。
- 解锁由独立认证流程完成；认证成功后创建全新的工作区，旧 ViewModel、仓储和异步任务不得复活。
- 进程退出由显式退出请求和唯一的 `OnExit` 清理路径处理；清理顺序包含定时器、系统事件、工作区、保险库及组合根资源。
- 桌面更新重启独立进入 `Updating`，只有该状态才允许 `OnExit` 启动已暂存的新程序。
- Windows SessionSwitch 的锁屏、注销、ConsoleDisconnect、RemoteDisconnect，以及 Suspend/Resume 电源事件作为锁定信号；重复事件由状态转换门禁抑制。
- Windows Hello 是认证提供方，不是生命周期状态；RDP 是会话事件来源，不是进程退出条件。

详细合法转换、测试入口和扩展规则见 [WPF 桌面生命周期](DESKTOP_LIFECYCLE.md)。自动化门禁存在不代表真实 Windows 锁屏、RDP、休眠或安装包验收已完成。

## 3. NationalTeam 模块边界

- NationalTeam.Core：领域规则、DTO 和窄端口，不依赖 WPF 或数据库实现。
- NationalTeam.Jobs：采集、来源策略、类型化用例、Store、任务和一致性读写。
- NationalTeamWatch：工作台页面、展示模型和功能客户端，通过 Worker 授权管道交互。
- Windows 发行按宿主拆包。国家队和雪球在 Worker 只发布 Jobs 及其依赖，完整发行和独立插件更新通过 `tools/background/Get-WorkerPluginManifest.ps1` 生成后台清单，保留国家队迁移入口。桌面正式包只发布 UI 入口。开发预览可同时包含两个入口。
- 公开市场研究数据与个人税务保险库分属不同数据域；ETF 份额、全市场成交额不能直接归因为国家队真实买卖。
- 具名披露、NAV、行业估值、周期和退出研究都必须保留来源、知识时点、修订、审核状态和缺口；资料不足时失败关闭。

## 4. 数据与存储所有权

| 数据域 | 当前存储/所有者 | 约束 |
| --- | --- | --- |
| 用户税务、交易和绩效保险库 | SQLCipher，由交互式桌面会话解锁 | 明文 SQLite 不自动迁移或覆盖；后台 Worker/AI 不得绕过用户解锁读取 |
| Worker 控制与任务数据 | 受保护的 SQLCipher 控制库 | 由 Worker 服务身份和维护协议管理 |
| NationalTeam 公开研究数据 | 普通 SQLite，由 Worker/领域 Store 管理 | 普通 SQLite 不等于可直接向外部开放；仍须通过授权只读查询 |
| AI 最小审计 | 受控本地 JSONL 审计文件 | 安装/运维方预创建目录和 ACL；不记录提示词、原始附件或业务响应 |

## 5. AI 双入口与附件

- WPF 内置助手通过 Models 调用模型供应商。只读工具请求经 Transport 进入独立 Gateway，授权、审计及查询实现只随服务端发布。
- ChatGPT 等外部 MCP 客户端通过 MCP 协议调用同一受控只读工具边界；本机 MCP 当前只监听 127.0.0.1，远程连接需受支持的远程 HTTPS 或 Secure MCP Tunnel。
- 当前实际开放的公开研究查询工具只有 ETF overview 和 coverage 两类；目标架构中的其他工具不能写成已开放。
- WPF 与 MCP 共用附件解析策略。首版只接受 UTF-8 TXT/MD/CSV/JSON；原始文件不写入本机临时文件或聊天历史。完整规则见 [AI 双入口与附件实现](../implementation/AI_DUAL_ENTRY_POC.md#ai-附件处理)。

## 6. 依赖方向

- Domain 不引用 Application、Infrastructure、WPF、Worker、AI 或数据库实现。
- Application 依赖领域和抽象端口，不引用 UI、MCP SDK、OpenAI SDK 或具体存储。
- Common 仅为兼容历史二进制引用纯 BCL 的 CRS.Timing、CRS.Serialization、CRS.Text、CRS.Net.Http、CRS.Concurrency、CRS.Maintenance.Contracts、CRS.FinancialData.Contracts 和 CRS.Storage.Files。同花顺网络实现已迁入 Worker，金融管理消息位于 Worker IPC，官方汇率已独立到 CRS.ExchangeRates。旧并发、文件存储、维护与金融数据类型使用 CLR 转发，见[整体架构复核](ARCHITECTURE_REVIEW_20261226.md)。
- Worker 通过 [IWorkerStorageProvider](../../src/Worker/CRS.Worker.Storage.Contracts/IWorkerStorageProvider.cs) 打开调度仓储与来源预算存储。汇率、调度、金融配置和 Linux 通知读取分别依赖用途明确的接口。提供方在宿主装配时确定，当前仍使用 SQLCipher。[更换存储的范围和验收](../implementation/ARCHITECTURE_IMPLEMENTATION.md#worker-storage-provider)。
- Documents 只提供通用文档处理；券商/税务解析规则归各自领域。
- Worker 插件通过版本化契约与窄端口工作；桌面 UI 不共享 Worker DI 容器或数据库连接。
- AI 适配器只调用固定白名单工具，不接收任意 SQL、路径、插件 operation 或用户自报身份。

## 7. 当前状态的判断规则

源码存在不代表已部署；离线测试通过不代表 Windows 服务安装成功；服务运行不代表金融数据覆盖或模型有效；模型输出不代表税务金额正确。发布判断只看 [发布验收](../validation/RELEASE_ACCEPTANCE.md) 及可复核证据。
## 8. 解决方案项目清单与直接依赖

> 本节与 `CRS.sln` 及各 `.csproj` 的直接项目引用保持一一对应。测试门禁会校验项目名称、生产项目直接依赖及关键跨进程引用链；新增、删除或调整项目引用时必须同步更新本表。依赖清单是机器可验证的架构事实，不应为追求篇幅而省略。

| 项目 | 直接项目依赖 | 职责 / 边界 |
| --- | --- | --- |
| CRS.Domain | 无 | 交易事实、FIFO、税务及绩效规则 |
| CRS.Application | CRS.Common, CRS.Domain, CRS.Maintenance.Contracts | 用例、端口、冻结结果、DesktopWorkflow |
| CRS.Security | 无 | 密码学、认证和保险库机制 |
| CRS.Infrastructure | CRS.Storage.Native, CRS.ExchangeRates, CRS.Domain, CRS.Application, CRS.Security, CRS.Documents | 券商解析、持久化、汇率、导出、装配 |
| CRS.Desktop.Wpf | CRS.Application, CRS.Infrastructure, CRS.Installer.Core, CRS.PluginHost, CRS.Worker.Ipc, CRS.AI.Models | 桌面进程，具体基础设施仅由 Composition 装配 |
| CRS.Plugin.Abstractions | CRS.Common | 桌面插件的 BCL 契约 |
| CRS.Concurrency | 无 | 查询优先级、公平调度、等待上限及读取作用域。纯 BCL |
| CRS.Timing | 无 | 北京时间换算、显示和 JSON 转换 |
| CRS.Serialization | 无 | 有界 JSON 分块、校验与重组 |
| CRS.Text | 无 | HTML 纯文本提取，保留历史命名空间。纯 BCL |
| CRS.Net.Http | 无 | 有界 HTTP 正文读取、Retry-After 解析。纯 BCL |
| CRS.Common | CRS.Timing, CRS.Serialization, CRS.Text, CRS.Net.Http, CRS.Concurrency, CRS.FinancialData.Contracts, CRS.Maintenance.Contracts, CRS.Storage.Files | 通用机制与旧类型转发 |
| CRS.Storage.Files | 无 | 物理路径、已核验原件、认证文件与暂存文档。纯 BCL，无数据库依赖 |
| CRS.Storage.Native | 无 | Dapper 参数绑定、SQLite 和隔离 PostgreSQL 会话、方言及事务。宿主注入驱动工厂，Jobs 可独立打包 |
| CRS.FinancialData.Contracts | 无 | 金融数据读取网关、设置和请求响应类型。纯 BCL，无供应商实现 |
| CRS.Maintenance.Contracts | 无 | 清理任务、日志设置和原件保留标记。纯 BCL，无宿主依赖 |
| CRS.ExchangeRates | 无 | 官方汇率读取、报价快照校验和历史年度汇率格式。只引用 BCL |
| CRS.Feed | CRS.Common | 公共 Feed 抓取与标准化；不负责调度、持久化和来源业务规则 |
| CRS.Documents | 无 | 公共PDF文字/坐标读取、Excel工作表读取及工作簿生成；文件/行列限额、原始值与显示值分离；依赖PdfPig、NPOI及其运行库，不含券商、税务或持仓规则 |
| CRS.Plugin.Wpf | CRS.Plugin.Abstractions, CRS.Common | WPF页面贡献、通用分类菜单与宿主顶栏移交契约；时间转换器只适配绑定 |
| CRS.PluginHost | CRS.Installer.Core, CRS.Plugin.Wpf, CRS.Update.Core | 桌面可信包、页面、插件事务和生命周期 |
| CRS.Update.Core | 无 | 仅依赖 BCL 的升级规则：插件注册表、GitHub 发行目录读取、Worker 插件兼容性解析和宿主核心指纹 |
| CRS.Installer.Core | CRS.Update.Core | Worker 发行校验、安装升级事务和恢复策略 |
| CRS.Installer.Windows | CRS.Installer.Core | Windows 安装管理器入口、SCM 操作和目录权限 |
| CRS.Desktop.Installer | CRS.Installer.Core | 桌面系统安装入口，校验发行并按版本部署和切换快捷方式 |
| CRS.Installer.Cli | CRS.Installer.Core | 跨平台只读诊断和发行包校验 |
| CRS.Worker.Abstractions | CRS.Common, CRS.FinancialData.Contracts, CRS.Maintenance.Contracts | 后台会话、任务、查询及存储上下文契约 |
| CRS.Worker.PluginHost | CRS.Worker.Abstractions | 后台包验证及会话加载。监督模式可提前只读核验，存储就绪后才允许创建会话 |
| CRS.Worker.PluginRunner | CRS.Worker.PluginHost | 每插件监督进程、私有 stdio 双向协议与能力代理。宿主独立记录进程创建和握手耗时，握手包含子进程端的核验与启动 |
| CRS.Worker.PluginRunner.Linux | CRS.Worker.PluginHost | Linux 监督协议入口，复用现有 Runner 的握手、私有 stdio 与能力代理 |
| CRS.Worker.Ipc | CRS.Worker.Abstractions | Windows 命名管道、请求协议及身份授权。桌面、管理和候选 Gateway 公开 ETF 查询各有独立访问控制 |
| CRS.Worker.Ipc.Linux | CRS.Worker.Abstractions | Linux 本机 Unix socket 通信，分别校验健康端点的同服务 UID 和管理端点的本机 root 身份，复用消息源码。管理端点提供固定的 ETF 跟踪池、雪球作者和线索只读操作。 |
| CRS.AI.Contracts | 无 | AI 只读工具的 BCL 契约、Schema 与调用者标记；源码已进入 main，远程发布未验收 |
| CRS.AI.Query | CRS.AI.Contracts, CRS.Worker.Ipc | 固定 NationalTeam 只读查询 Facade、参数/分页上限、质量检查与脱敏 |
| CRS.AI.Infrastructure | CRS.AI.Query | 最小 AI 审计事件追加、维护互斥及离线归档校验 |
| CRS.AI.Transport | CRS.AI.Contracts, CRS.Worker.Ipc | 本机管道协议、Windows 只读客户端、服务身份校验。对外只暴露 WindowsAiReadClient |
| CRS.AI.Gateway | CRS.AI.Contracts, CRS.AI.Query, CRS.AI.Infrastructure, CRS.AI.Transport, CRS.Worker.Ipc | 独立 Windows 服务宿主与本地命令入口；校验 Windows 用户身份、授权/撤销并通过专用 Worker 管道查询公开 ETF；尚未作为正式发行部署 |
| CRS.AI.Adapters | CRS.AI.Contracts | MCP 与 OpenAI 两种工具协议描述与调用分发 |
| CRS.AI.Client | CRS.AI.Contracts, CRS.AI.Adapters, CRS.AI.Transport, CRS.AI.Models | 本机 MCP Streamable HTTP 与 OpenAI Responses 命令行入口；MCP 当前仅监听 loopback，不等于远程 ChatGPT 已接通 |
| CRS.AI.Models | CRS.AI.Adapters, CRS.AI.Contracts, CRS.AI.Transport, CRS.Common | OpenAI Responses、Anthropic/MiMo/DeepSeek 等模型适配、用户凭证、工具调用及统一附件解析/内存会话 |
| CRS.Notifications | CRS.Common | 公共多渠道通知契约、渠道注册表与邮件适配器；不依赖业务插件或Worker |
| CRS.Worker.Storage.Contracts | CRS.ExchangeRates, CRS.Worker.Ipc, CRS.Worker.Ipc.Linux | 任务、来源预算、金融配置与年度汇率的端口。按目标框架二选一引用 IPC 消息 |
| CRS.Worker.Storage.Relational | CRS.Worker.Storage.Contracts | 两种关系型数据库共用的任务事务、回执、恢复、进度与分页 |
| CRS.Worker.Storage.PostgreSql | CRS.Worker.Storage.Relational | PostgreSQL 任务仓储与来源预算，默认发行不装配 |
| CRS.Worker.Storage.SqlCipher | CRS.Worker.Storage.Relational | SQLCipher 连接、迁移、事务、故障转换和联合打开策略 |
| CRS.Worker.Service | CRS.Worker.Storage.PostgreSql, CRS.Worker.Storage.Contracts, CRS.Worker.Storage.SqlCipher, CRS.ExchangeRates, CRS.Storage.Files, CRS.Worker.PluginHost, CRS.Worker.Ipc, CRS.Update.Core, CRS.Notifications | Windows Service 与 Quartz 调度。仅 EnablePostgreSql=true 构建可启用外部任务和预算库 |
| CRS.Worker.Service.Linux | CRS.Worker.Storage.Contracts, CRS.Worker.Storage.SqlCipher, CRS.ExchangeRates, CRS.Storage.Files, CRS.Worker.Ipc.Linux, CRS.Worker.PluginHost, CRS.Update.Core | Linux 试运行宿主，以 cgroup v2 监督独立 Runner，复用 Quartz、加密仓储与持久管理命令。首装核对全包指纹，systemd 提供主机绑定凭据。空库首装默认离线。业务调度和恢复首装初始暂停计划。联网、SMTP 和 Webhook 可在首装时选择或在原机事务中调整，包升级保留已登记的配置。面向本机 root 提供失败通知只读查询和调度模式下的雪球登录设置。与 Windows 冷备导出共享认证传输、清单格式、数据库检查和原件对账。 |
| CRS.Plugins.Demo | CRS.Plugin.Wpf | 桌面页面验证插件 |
| CRS.Plugins.EquityResearch.Core | 无 | 价值红利选股规则 R1–R15、ROE 折价排序与年度调仓纯函数 |
| CRS.Plugins.EquityResearch.Jobs | CRS.Plugins.EquityResearch.Core, CRS.Worker.Abstractions | 经 Worker 研究数据网关同步同花顺数据，读取全市场 Parquet，私有 SQLCipher 研究库、筛选运行与查询协议 |
| CRS.Plugins.EquityResearch.Wpf | CRS.Worker.Ipc, CRS.Plugin.Wpf | 价值红利选股清单、证据卡、人工检查与 CSV 导出；经 IPC 读取，前后台协议链接 `ScreeningProtocol.cs` |
| CRS.Plugins.Heartbeat | CRS.Worker.Abstractions | 后台心跳插件 |
| CRS.Plugins.NationalTeam.Core | CRS.Common | ETF 领域与只读契约文件实体归属 Core；无跨项目源码链接 |
| CRS.Plugins.NationalTeam.Jobs | CRS.Storage.Native, CRS.Plugins.NationalTeam.Core, CRS.Worker.Abstractions, CRS.Plugin.Abstractions, CRS.Common, CRS.Documents | 后台采集、市场库、来源策略及查询 |
| CRS.Plugins.NationalTeamWatch | CRS.Plugins.NationalTeam.Core, CRS.Worker.Ipc, CRS.Plugin.Wpf | ETF 桌面展示，经 IPC 读取及提交管理命令 |
| CRS.Plugins.XueqiuWatch.Core | 无 | 雪球观点模型、验证、证券候选与数据契约 |
| CRS.Plugins.XueqiuWatch.Jobs | CRS.Storage.Native, CRS.Plugins.XueqiuWatch.Core, CRS.Worker.Abstractions | 通过 Worker 管理员管道访问插件 SQLCipher 观点库；直接调用雪球作者与原帖 API |
| CRS.Plugins.XueqiuWatch.Wpf | CRS.Documents, CRS.Plugins.XueqiuWatch.Core, CRS.Worker.Ipc, CRS.Plugin.Wpf | 观察名单及 Excel 导入、观点录入、横向股票矩阵与个股明细 |
| CRS.Tests.Domain | 领域和复杂度门禁 |
| CRS.Tests.Application | 用例和历史复算 |
| CRS.Tests.Infrastructure | 适配器和持久化 |
| CRS.Tests.Security | 密码学与认证 |
| CRS.Tests.Wpf | 绑定、交互和窗口 |
| CRS.Tests.Verification | 样本及发布验证 |
| CRS.Tests.PluginHost | 桌面插件宿主 |
| CRS.Tests.PluginRecovery | UI插件包、页面资源与只读服务边界；Worker恢复另行验证 |
| CRS.Tests.NationalTeamWatch | ETF 业务与来源 |
| CRS.Tests.IndexResearch | 指数序列、估值及持久修订研究 |
| CRS.Tests.IndustryPe | 行业公布PE、修订、来源与历史位置 |
| CRS.Tests.SectorResearch | 行业质量、估值研究与反方规则 |
| CRS.Tests.SectorUi | 行业研究界面、分类导航与查询取消 |
| CRS.Tests.EquityResearch | 价值红利规则引擎的基准样本、单项与组合用例 |
| CRS.Tests.EquityResearch.Jobs | 价值红利后台的 Parquet 导入、私有库、同步续跑、覆盖率预览与查询协议，使用模拟网关 |
| CRS.Tests.EquityResearch.Wpf | 价值红利选股页面、协议序列化与模拟管道响应 |
| CRS.Storage.Transfer | 独立维护工具和 API，SQLCipher 迁移、PostgreSQL 加密备份、定时回滚演练、失败告警与提交后复核。命令不启用目标，不参与 Worker 发行 |
| CRS.Tests.PostgreSql | 任务和预算联合契约、故障和重启验证。另用合成税务交易、雪球和国家队资料做双库仓储回归 |
| CRS.Tests.Background | Worker、管道、权限和调度 |
| CRS.Tests.Installer | 安装管理器的发行校验、事务和恢复回归 |
| CRS.Tests.DesktopInstaller | 隔离 Windows 实际快捷方式、安装中断与重复恢复验证 |
| CRS.Tests.WorkerLinux | 无界面 Worker 平台验证，覆盖真实 Quartz 运行时、SQLCipher 仓储、Linux 宿主和本机健康通信、业务宿主离线启动与重启，以及国家队及雪球 Runner 离线持久化。 |
| CRS.Tests.WorkerEtf | ETF 双入口及后台存储 |
| CRS.Tests.AiQuery | AI 工具一致性、参数与权限、只读质量、共享审计、本机 Gateway 授权与撤销、MCP 握手/Responses 回传、附件解析与 MCP fileParams 会话集成 |
| CRS.Worker.FixturePlugin | 后台故障与慢查询夹具，不进入发行包 |
| CRS.Worker.EtfFixture | 隔离 ETF 服务夹具 |
