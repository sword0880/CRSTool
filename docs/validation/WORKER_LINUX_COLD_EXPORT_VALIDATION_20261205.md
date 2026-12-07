# Windows 源端冷备导出验证

2026-12-05，CRS 本地开发工作区，Windows x64，.NET SDK 10.0.401。回归使用独立临时目录、Windows ACL、DPAPI、真实 SQLCipher 和合成业务资料。

| 验证项 | 结果 |
| --- | --- |
| Windows 与 Linux 测试项目执行 Release 构建 | 通过，零警告、零错误 |
| `CRS.Tests.Background.exe --cold-snapshot-export` | 通过。维护锁和运行锁争用均拒绝导出。错误发行指纹、SQLite 日志侧车、篡改的原件和暂存副本均失败关闭。独立副本移除雪球登录配置并保留帖子线索，源库、原件与 DPAPI 文件摘要一致。确认后可用认证封装解密并对账，重复授权编号被拒绝。 |
| `--recovery-export-authorization`、`--service-key-recovery`、`--recovery-export-persistence` | 分别通过 126、345、36 项，包含三个审计阶段的独立进程强杀及重启检查。直接使用 Windows 测试程序启动子进程。 |
| `CRS.Tests.WorkerLinux --business-package <Windows 开发包>` | 在 Windows 通过真实 Runner 离线业务回归、冷备验包、暂存、复验和恢复准备。Linux 专属的 systemd、Unix socket 与 Runner 隔离需在 Linux 执行。 |
| 架构门禁及发行指纹 | 架构门禁通过。Windows 开发包 234 个文件验哈希，Linux x64 试运行包 118 个文件验哈希。Linux `SHA256SUMS` 指纹为 `f038e0c255fa1514557b7d064fc1367b1c6136a85a9ebd8bd2d1d1828aa9ce5a`。 |
| 本机 Windows 开发部署 | 事务进入 `Committed`。SCM 与应用健康均为 `Running`，PID 均为 `47704`。心跳、国家队、雪球插件均为 `Started`。已安装指纹与候选一致，为 `79180C6B443FC98023A21168188F19E35D9BAF58087260671F9E577DCAFA83CB`。代理组件沿用已通过完整性验证的本地开发包。 |

## 整包加密续项

- Windows 源端合成冷备仅发布单个 `.crsw`，解封后仍通过数据库、原件及源文件摘要复验。
- 在 Windows 运行目标端代码，用真实插件生成的合成库验证加密传输、只读暂存、回执和恢复准备。错密钥、错包标识、错发行指纹、帧换序、结束标签篡改、截断及追加数据均拒绝。验证失败清理接收工作目录，不发布暂存。使用超过两个加密块的合成原件。
- Linux x64 试运行包 118 个文件经重新校验，`SHA256SUMS` 指纹为 `00668dec8a352b6b73e9b37784031dca61ffe75ead3b389d3d78b435a7c7ce4d`。Bash 首装与恢复测试脚本语法检查通过。Ubuntu 工作流的既有历史资料用例改用 `--stage-windows-transfer`，仍需真实 Linux 运行记录。
- Windows 开发包核对 234 个文件，沿用已校验的代理组件。本机升级事务进入 `Committed`，SCM 和应用健康均为 `Running`，PID 均为 `32184`。心跳、国家队和雪球插件均为 `Started`。已安装发行与候选指纹一致，为 `CA88B78B5074651A6DC6CAE3EDF83F5226C45833A71EF36B95A1BBC90205987A`。

## Windows 冷备维护续项

- Release 构建及架构门禁通过，维护、升级、回退和卸载脚本的 PowerShell 语法检查通过。
- `CRS.Tests.Background.exe --cold-recovery-package <完整包目录>` 在隔离 Windows 进程和合成 DPAPI/业务库中启动实际 Worker 程序。验证维护模式只开放专用管道、SCM 对端冒充被拒、低级别模拟令牌被拒、未确认连接断开后清理，以及授权后发布单个加密文件。慢读客户端可收到完整回执，强杀并重启测试宿主后仍进入停写模式。这组测试已接入 Windows 工作流。
- Worker 升级和回退事务通过 156 项隔离验证。冷备标记存在时两者在执行服务操作前被拒绝，原数据摘要保持一致。
- Windows 开发包核对 235 个文件。本机升级事务进入 `Committed`，SCM 和应用均为 `Running`，PID 均为 `25668`，心跳、国家队和雪球插件均为 `Started`。确认普通模式的冷备管道关闭。已安装发行指纹与候选一致，为 `0717F9A44139CE633DDFD071C837B5D72119C42336EB93D80E5E41428C737AB9`。
- Windows 升级恢复工作流加入维护管道和停写重启专项。回执使用有界的客户端关闭等待，避免服务端过早断开丢弃未读回执。 [Windows 命名管道断开行为](https://learn.microsoft.com/en-us/windows/win32/api/namedpipeapi/nf-namedpipeapi-disconnectnamedpipe)

实际双机停写接管、Linux 恢复首装与重启尚未验收。Windows 冷备维护和导出采用隔离资料回归，真实资料尚未进入冷备维护。 [迁移计划](../architecture/DEBIAN_MIGRATION_PLAN.md) · [源端恢复设计](../architecture/WORKER_SERVICE_KEY_RECOVERY.md)

## Windows 到 Linux 的合成交接

- Windows 开发发行启动隔离维护进程，用实际国家队 Runner 建库，写入合成雪球线索、原件、已启用计划、运行中命令和排队命令。仅交接 `handoff.json` 和 `windows-transfer.crsw`。两端从合成包标识独立得出测试专用恢复值，无需上传凭据文件。
- 本机 Windows 测试将该档案交给 Linux 迁移项目的共享解包、暂存和恢复准备代码。目录有五个数据库和一份原件，保留一项来源预算、一条雪球线索和一条国家队采集记录。一个启用计划在导入副本中暂停，两条未完成命令有 `Interrupted` 回执，一条中断执行保留在历史中。篡改交接档案会在生成暂存前被拒绝。Release 构建、架构门禁、恢复验收脚本的 Bash 语法检查通过。
- 本机复验的包标识为 `18a99728-f484-49f8-9234-3fbd7fa26cdb`，档案 SHA256 为 `B6EF6B30B07B9EA714DFDE0A482B1DCAC9AA21CFCE5DE2F8AFE94F7B57C28166`。源发行与上述维护开发版一致。目标试运行发行指纹为 `00668dec8a352b6b73e9b37784031dca61ffe75ead3b389d3d78b435a7c7ce4d`。
- Ubuntu 工作流将同一份 Windows 冷备交给实际 Linux 发行包验收，再执行 systemd 恢复首装及重启回读。本机没有 Linux 实例，本轮工作流尚未执行。

## Linux 调度首装和本机业务查询

- Windows 上的 Release 平台回归使用真实国家队和雪球 Runner，验证本机管理映射可回读 ETF 跟踪池和已保存的雪球作者备注，线索默认使用北京时间当天。拒绝任意插件操作、写入载荷、非法日期、越界偏移和超限分页。
- `--scheduled` 的首装脚本以及调度和恢复测试通过 Bash 语法检查。Ubuntu 工作流增加显式调度首装用例，并在同一 Windows 档案的恢复和重启后通过 Unix socket 回读 ETF 跟踪池、雪球作者和已保存线索。真实系统测试待执行。
- Linux x64 开发包核对 118 个文件，发行清单 SHA256 为 `39f830ed32b7dc2cad842d704c2f4f0c53087aad6598892e48e721aa069d5122`。同一 Windows 冷备以该新发行指纹重新通过本机恢复准备和历史回执对账。架构门禁通过。安装器命令行接受显式调度参数，未知模式在入口处被拒绝。

## Linux 国家队原件租约

- Windows 预警评价专项通过 36 项。覆盖准备到提交间的内核文件锁、事务整体回滚、取消清理，以及一次保留六千份合成原件的验证。Windows 份额提交专项通过，覆盖并发配置、失效重算、原件写保护和保留失败回执。
- Linux 验收加入原件核验过程中重写、同字节替换、路径大小写、链接和非常规文件、提交期间截断及句柄释放。依赖专用账号的只增量原件库。真实 Linux 文件系统行为、业务提交和大库复验耗时仍待目标环境记录。
- Release 构建和架构门禁通过。Linux x64 包核对 118 个文件，发行清单 SHA256 为 `1c5678a1c0da901b08e44201531548bda5a3a87868f1aa9c0bf0c1e3b2c95a36`。上次 Windows 合成冷备以该指纹再次通过本机恢复准备和历史对账。
- Windows 开发包核对 235 个文件，沿用此前已核验的代理组件。本机升级事务为 `Committed`，SCM 和应用健康均为 `Running`，进程为 `32724`，三个插件均为 `Started`。已安装发行指纹与候选一致，为 `EBDB7DBF8D8C7FB8C90080437F7B2FC5B4BFD2E9AF1302C12955CAB7DB123A72`。

## Linux 显式联网首装

- Linux x64 Release 试运行包核对 119 个文件，发行清单 SHA256 为 `d0734b9f2bdff15a1d61609bcf6c5c447158549b42e44efe3cb4c11713b57191`。基础 systemd 单元与上一候选包逐字节一致。受管覆盖纳入发行清单，篡改覆盖文件会被验包拒绝。
- Bash 语法、架构门禁和模拟 systemd 配置检查通过。模拟检查接受两种登记模式，拒绝网络属性不符、缺少覆盖、额外覆盖、归属错误、覆盖内容改变及缺少模式文件。同一份 Windows 合成冷备以新指纹通过本机恢复准备与对账。
- Ubuntu 验收已加入联网调度首装和联网历史恢复。用实际 Worker 进程检查网络命名空间、计划暂停和历史回读，并在联网调度用例验证升级与恢复保留网络模式、多余或缺失覆盖在停服前被拒绝。真实 Linux 系统验证与外部来源访问仍待执行。

## Linux 调度宿主雪球登录设置

- Windows 上运行 Linux 平台测试的管理白名单及真实雪球 Runner。合成凭据通过固定入口保存和回读，无效输入和无管理权限的调用被拒绝，清除后保存时间为空。返回字段只有保存时间与冷却截止时间，业务错误文本未透传。测试未访问雪球。
- 完整 Windows 离线平台测试在单独重跑时通过，覆盖共享调度、真实业务 Runner、SQLCipher 以及冷备拒绝路径。与打包并行的首轮在冷备拒绝用例处触发套件总超时。
- Linux x64 Release 发行包核对 119 个文件，发行清单 SHA256 为 `4ef9f10335129a1442de12c7294d1629b8586c0d15f65c426dc13b4b339d1073`。发行完整性与篡改拒绝、架构门禁、验收脚本语法均通过。上次 Windows 合成冷备以该新发行指纹通过暂存与恢复准备对账。
- Ubuntu 验收加入空库非调度模式拒绝、业务调度模式设置与清除、重启回读，以及历史恢复后仍为空的验证。当前机器不能执行 Linux systemd，真实系统验收、登录有效性和来源冷却恢复仍待取得现场证据。

## Linux 本机失败通知查询

- Linux 平台测试在 Windows 上通过。使用真实 SQLCipher 调度库验证终态失败入队、延期重试未入队、分页、北京时间、重开回读、非 root 拒绝及查询保留原队列。Windows 现有失败重试及通知专项通过。
- Windows 隔离冷备维护进程生成新的合成交接档案。目标代码恢复准备后，按执行 ID 将保留的 `AccessBlocked` 通知与原执行关联，同时确认旧机运行中和排队命令仍各有中断回执。Ubuntu 流程将从同一档案首装并通过本机 socket 在重启前后回读。
- Linux x64 Release 发行包核对 119 个文件，发行清单 SHA256 为 `9b00d8f158014b8ce2b99a4d8e7c612660cf969b8470205d2af575c59f1ac9d8`。真实 Linux 服务端验收和外部通知送达仍待现场证据。

## Linux SMTP 失败通知

- Windows 本地平台测试使用合成凭据和真实 SQLCipher 队列，验证 SMTP 参数拒绝、管理授权、设置脱敏、停用时队列保留、稳定邮件标识和模拟 SMTP 受理。实际 MailKit 实现连接本机明文假端点时拒绝 TLS 握手，未向外部地址发送邮件。
- Linux x64 Release 发行清单核对 124 个文件，SHA256 为 `266d670a5f901f4510a9f65052c6c9e2849ade4fddf8cd0ceac9cd1a8c44c941`。清单含 MailKit、MimeKit 和受管 SMTP 覆盖。包完整性和篡改拒绝、架构门禁、脚本语法以及原 Windows 合成冷备按新指纹恢复对账通过。锁定还原成功，当前环境无法读取 NuGet 漏洞索引，包审核返回 `NU1900`。
- Ubuntu 工作流增加使用停用凭据的 SMTP 首装、重启及升级用例，避免在验收中发送外部邮件。目标 Linux 的 systemd 运行、生产 SMTP 中继受理和实际收件仍待验证。

## Linux 已安装调度宿主的网络切换

- 原位模式切换沿用维护租约和停启保护，从当前可信发行读取受管配置，独立记录切换阶段。切换命令只发布配置并核对服务健康，不覆盖调度库、服务密钥或历史资料。
- Bash 语法和 Windows 模拟事务通过。模拟覆盖错误指纹、升级互斥、非受管覆盖拒绝、重载中断续跑、已起服时避免重复启动、健康失败后的配置恢复、保持停止及业务资料保全。文件权限、卷同步和 systemd 响应在本机通过替身验证控制流程。
- Ubuntu 工作流另用实际服务检查隔离网络与主机网络往返、启用及停用 SMTP、已有执行回执延续、切换期间对起服和包升级的保护。实际 Ubuntu 用例仍待运行。
- 本轮只更新维护脚本、验收及文档，沿用上一轮包含 SMTP 覆盖的发行指纹，无需生成新服务二进制。

## Linux Webhook 失败通知

- Windows 本地平台测试运行真实的钉钉与 PushPlus 渠道代码，使用合成凭据和模拟 HTTP 响应。验证固定 HTTPS 路由、钉钉加签、权限和配置拒绝、凭据脱敏、模拟受理及 PushPlus 429 冷却。没有向外部渠道发送通知。
- Linux x64 Release 发行清单核对 125 个文件，包含受管 Webhook 覆盖，SHA256 为 `c607ab436056ef6fefbae8135571b5db04716414df2c1fb655531400a8aeb04f`。包完整性及篡改拒绝、架构门禁、Bash 语法与 Windows 合成冷备按新指纹恢复对账均通过。生产 SMTP 和 Webhook 受理及实际送达仍待目标环境验证。
- 本机模拟网络事务通过，缺少任一已选凭据时在停服前拒绝切换，SMTP 和 Webhook 的覆盖可独立移除。该模拟使用权限和 systemd 替身，实际验收从已推送提交 `db8f64f` 触发。 [GitHub 验收运行](https://github.com/sword0880/CRSTool/actions/runs/47528166078)

## 首轮 Ubuntu 验收与离线来源预算修复

- 运行 `47528166078` 的 Windows 合成冷备作业成功。七组 Ubuntu 作业都完成了 Linux x64 打包、验包、停写快照、SMTP 与 Webhook 模拟测试、心跳启动、Unix socket 授权及重启回执。七组均在业务 Runner 启动阶段失败，后续 systemd 首装、切换和恢复未运行。 [Ubuntu 通知作业日志](https://github.com/sword0880/CRSTool/actions/runs/47528166078/job/145699853873)
- 使用 Windows 真实国家队 Runner 的缺预算复现，启动日志显示 `SourceBudgetUnavailableException`。国家队初始化会导入本地来源退避，离线宿主原先未提供预算仓储。Linux 修复在离线业务目录提供独立预算库，调度宿主继续使用原路径。新增验收核对离线目录中的持久预算及启动时的受信插件状态。
- 本机完整离线回归通过。修复版 Linux x64 包包含 125 个文件，发行清单 SHA256 为 `6f36142183bd646ac6250a63376283386107d507de4e6eab8123134faa4bec4f`。Windows 合成冷备按新指纹再次通过恢复准备与历史对账。

## 本机 Ubuntu 原生复验

- 使用官方 Ubuntu 24.04.5 LTS x86_64 云镜像，SHA256 为 `9a1e3959c9f4ad9d4752101fd4ff9a43191fb7d72e61fa20e033f9fd235ce794`。虚拟机运行 systemd 255.4 和 .NET 10.0.13，通过只读光盘接收同一份候选包和合成资料，全部网卡停用。 [Ubuntu 24.04 云镜像](https://cloud-images.ubuntu.com/releases/noble/release/)
- 第一轮本机运行通过包完整性与篡改拒绝、停写快照、通知模拟以及 Linux 心跳和 root 管理回执重启回读。平台程序在此后停止输出，正常关闭验收机以便将 systemd 空库安装独立复验。首轮串口记录保存于本地 `artifacts/linux-native-acceptance-20261205/fresh-bios-serial.txt`。
- 独立 systemd 空库服务用例退出码为 `0`。无效单元安装回退、有效首装、三个受信插件健康、心跳回执重启回读、调度模式默认暂停、雪球登录配置和国家队手动巡检均通过。事务升级通过停写保全、起服和回读，确认升级用包指纹 `1226bdb53e16785f333fb29439df227ed6f5ac058b1c7bedcc7168d4c531fbd9`。该指纹来自在同一候选包中加入测试标记后的升级用包。故意破坏插件索引的候选停在 `Starting`，起服保护仍在并拒绝直接回退。串口记录保存于本地 `artifacts/linux-native-acceptance-20261205/service-first-bios-serial.txt`。
- Windows 合成档案的 Linux 暂存及真实 systemd 恢复首装均退出 `0`。测试用接收账号先独占合成档案，再按目标指纹暂存。错误恢复秘密被拒，正确秘密通过对账和安装。源档案包含 1 项已启用计划、2 条未完成命令和 2 条执行记录。目标保留历史，暂停旧计划，将未完成命令转为中断，并在重启后核对 ETF 跟踪池、雪球作者和历史线索、失败通知及关联执行。明确选择主机网络配置，虚拟机维持断网。串口记录保存于本地 `artifacts/linux-native-acceptance-20261205/restore-owned-fixture-serial.txt`。
- 首次完整平台用例通过真实业务 Runner 重启、资源隔离、Unix socket、原件租约和未登记原生库拒绝，随后合成 SQLCipher 历史对账在 120 秒总时限结束时被取消。完整发行用例的总时限增至 4 分钟后，Linux 和 Windows 两侧平台用例均退出 `0`，30 秒快检、业务超时和发行包保持原值。Linux 结果在本地 `artifacts/linux-native-acceptance-20261205/notifications-extended-serial.txt` 的 `platform` 阶段。
- SMTP 与 Webhook 组合凭据由 systemd 装载，首装、重启、维护保护及升级通过。首次从组合档位切换到仅 Webhook 时，systemd 回收已停止的单元，旧脚本执行 `reset-failed` 收到 `Unit crs-worker-trial.service not loaded`，事务保留在 `Starting`。维护脚本现在重读服务状态，仅对 `failed` 单元执行 `reset-failed`。本地对照模拟拒绝对正常停止的单元调用该命令。
- 在原验收机保留 `Starting` 记录和业务库，使用修复后的维护脚本执行 `activate-network`。原事务提交后，依次切换到仅 SMTP、组合模式、隔离模式及组合模式，所有事务均为 `Committed`。每一步核对受管覆盖、`PrivateNetwork`、已安装指纹、三个插件的健康、同一心跳执行记录和调度库文件身份。故障模拟在 Linux 和 Windows 均退出 `0`。本机串口记录为 `artifacts/linux-native-acceptance-20261205/network-retry-serial.txt`。实际 SMTP、Webhook 送达和业务来源访问待目标机验收。

## 共用 Linux x64 试运行候选

- 本地候选的 `SHA256SUMS` 有 131 项，包含 `maintenance/` 内六个脚本。发行清单 SHA256 为 `89de0f2e719483885cd0058ffd2b0d0ab79eb0c01bb1c11fd29ab9a5ebd7affa`，本地压缩包 SHA256 为 `6da0c33ab8951b5ceacc4b94f48b8ebcae3595ab5b445d27227f23202ac7f175`。
- 工作流把两个指纹作为构建作业输出，并在摘要记录源码提交。七个验收档位都下载同一个压缩包，核对压缩包后解压，并用检出的验证器核对发行清单。包往返验证、包内脚本与仓库同版本校验、解包前拒绝压缩包篡改、篡改升级脚本拒绝及 `actionlint` 检查通过。 [Worker Linux 工作流](../../.github/workflows/worker-linux-checks.yml)
- 两台断网 Ubuntu 24.04.5 虚拟机核对了同一压缩包指纹。通知机使用包内脚本完成组合通知配置首装、包升级及 SMTP 和 Webhook 档位切换，服务用例和完整平台用例均退出 `0`。恢复机使用同一包完成 Windows 合成冷备暂存、系统服务首装和重启回读，全部退出 `0`。日志位于 `artifacts/linux-native-acceptance-20261205/shared-notifications-serial.txt` 和 `shared-restore-serial.txt`。实际渠道凭据与来源均需在目标机验收。

2026-12-06 共享文档组件改动后重新生成候选。带文泉驿正黑默认选择的 Linux x64 试运行包通过发行清单和篡改拒绝，发行清单 SHA256 为 `15b3c8c6a7d5068b190a8823def7b086ef30dc66e88cc60aa86be50851ebe19a`，本地压缩包 SHA256 为 `94c5036a3dfb27627485180c76aab28b4c55892eda2d10f01c0b6f9a50ffa5d0`。 [共享文档验证](LINUX_PORTABLE_VALIDATION_20261206.md#中文密码-pdf)

断网 Ubuntu 再次校验该压缩包和发行清单。完整 Worker 平台用例退出 `0`，覆盖真实 Runner、业务调度隔离、Unix socket 授权、进程回收、Linux 原件租约和原生依赖完整性。虚拟机退出 `0`，串口记录为 `artifacts/linux-native-acceptance-20261205/portable-wqy-worker-linux-20261206-serial.txt`。

以干净虚拟盘启动的断网 Ubuntu 恢复机再次核对同一新版压缩包。验包、停写快照、同一份 Windows 合成档案重新暂存及实际 systemd 恢复式首装均退出 `0`。保留历史和失败通知，旧计划处于暂停，原未完成命令转为中断。重启后通过本机管理端回读原数据。串口记录为 `artifacts/linux-native-acceptance-20261205/portable-wqy-exact-restore-serial.txt`。

另一台干净虚拟盘使用同一压缩包完成调度首装和组合通知配置。实装指纹为 `15b3c8c6…`，同包增加测试标记后的事务升级指纹为 `daea5360052e930d5dd18212e301892a4afa10198d26e59500bac9fd25e720f4`。通知切换、重启和回执回读通过。破坏插件索引的候选在健康检查失败后保留 `Starting`，并拒绝直接回退。systemd 服务及完整平台用例均退出 `0`，两台虚拟机正常关机。串口记录为 `artifacts/linux-native-acceptance-20261205/portable-wqy-exact-notifications-serial.txt`。

## SMTP 回环线路验收

使用已恢复的 Ubuntu 24.04.5 x86_64 和同一实装发行指纹 `15b3c8c6…`。虚拟机无网卡，SMTP 收件端和证书吊销列表端点仅监听 `127.0.0.1`。Worker 通过 systemd 封装和加载 SMTP 配置，使用正式的 MailKit `StartTls` 传输。

首轮自动投递记录为 `Failed`，收件端无邮件，原通知条目从待处理队列移除。独立管理员复测收到 `TlsVerificationFailed`。测试证书增加可访问的吊销列表后，运行中的 Worker 从回环端点获取列表，SMTP 返回 `SmtpAccepted / ServerAccepted`，收件端保存一封经 TLS 1.3 传输的测试邮件。串口记录为 `artifacts/linux-native-acceptance-20261205/portable-wqy-smtp-inspect-serial.txt` 和 `portable-wqy-smtp-crl-check-serial.txt`。 [MailKit 证书吊销校验](https://mimekit.net/docs/html/P_MailKit_MailService_CheckCertificateRevocation.htm)

在另一块干净虚拟盘重新恢复同一 Windows 合成档案。Worker 使用 TLS 自动投递一封失败通知，收件端核对邮件 ID、来源受限分类、原执行及收件地址。管理员测试邮件随后送达。证书名称不匹配时返回 `TlsVerificationFailed`，未增加收件。Worker 重启并经过一轮调度协调后，收件端仍只有上述两封邮件，待处理队列为空。测试最终退出 `0`，实装发行指纹保持一致。串口记录为 `artifacts/linux-native-acceptance-20261205/portable-wqy-smtp-clean-serial.txt`。正式 SMTP 中继、认证与指定收件方的回执待目标机验收。

## Linux 候选签名验收

使用一次性代码签名证书签署已离线验收的 x64 候选。签名工具拒绝与验收作业输出不符的压缩包 SHA256。隔离 Ubuntu 使用普通账号和 OpenSSL 验签后才展开，核对了签名绑定的压缩包和内部发行清单。错误发布者、未信任的根、仅有服务器认证用途的证书、被改写的回执、压缩包内容变化、签名有效但内部清单指纹错误，以及目标目录已存在均被拒绝。串口用例退出 `0`。证据位于 `artifacts/linux-native-acceptance-20261205/signed-linux-candidate-20261206-serial.txt`。 [签名候选入口](../deployment/WORKER_UPGRADE_AND_RECOVERY.md#linux-签名候选)

2026-12-07 用相同试验签名包在干净 Ubuntu 上走普通账号验签、展开、真实 systemd 调度首装和启动。实装清单 SHA256 为 `15b3c8c6a7d5068b190a8823def7b086ef30dc66e88cc60aa86be50851ebe19a`，健康进程与 systemd PID 一致，三个插件启动成功，九条计划保持暂停。串口退出 `0`，证据位于 `artifacts/linux-native-acceptance-20261205/signed-linux-install-20261207-serial.txt`。

## 2026-12-07 GitHub 候选验收

提交 `aa96579cc99a393bcfa2e4f423dd14c96ec7ef7c` 的 Worker Linux 作业全部通过。Windows 冷备导出和 Linux 打包成功，七个 Linux 安装档位使用同一候选。其中 `fresh` 档位成功执行一次性证书的签名和拒绝回归，`restore` 与 `restore-online` 均使用同次 Windows 作业产出的合成档案恢复。 [Worker Linux checks #2](https://github.com/sword0880/CRSTool/actions/runs/47721284292)

- GitHub 试运行包产物 `16017042836` 的外层 ZIP SHA256 为 `1a6333db43c16bfecd8058ecf048ca0ea18c9430614d3a47c95302405892c719`。
- 供 Linux 复验的内层压缩包 SHA256 为 `e9f1b6a3e351e6e395cf71f16837517957c10c534221d64e89d8525895fd8701`，发行清单 SHA256 为 `6e82e9c48608487fc08677ddc3e728729b801c96d7bd3e2b4605e6039211bbdb`。
- 本机已独立核对外层 ZIP、内层压缩包和包内清单三个指纹，保存为 `artifacts/linux-native-acceptance-20261205/crs-worker-linux-x64-47721284292-verified.zip`。
- 2026-12-07 检查到 GitHub 尚无 `worker-release` 环境。正式签发需先配置受保护环境及受信发布证书。实际目标机上的中继、来源和两机停写接管继续单独验收。 [发布环境设置](https://github.com/sword0880/CRSTool/settings/environments)

## Linux 升级硬断电验收

2026-12-07 在断网 Ubuntu 的合成磁盘副本，将本机基线 `15b3c8c6…` 升级到 GitHub 验收产物 `6e82e9c4…`。VirtualBox 在两个已确认的检查点执行虚拟机硬关机。第一处为 `Ready`，重启时 systemd 保持停启保护，停写快照通过核对，恢复原发行后读回原心跳回执。

从已安装目录发起第二次激活时，原脚本在移动旧程序目录后找不到其中的验包脚本。事务保留在 `Switching`。隔离机重启后核对停写保护及快照，使用外部已验包中的维护入口沿原事务继续。修复在移动目录前加载原有验包函数，并将已安装的维护入口纳入 Linux 服务回归。

第二处断电点为候选在 `Starting` 已启动并写入新心跳回执。硬关机后回读到新旧两条回执，原密钥和停写快照通过核对，直接恢复旧发行被拒。以原候选指纹执行 `retry-candidate`，事务到达 `Committed`，三个插件通过健康检查。串口记录为 `artifacts/linux-native-acceptance-20261205/linux-powerloss-20261207-*-serial.txt`。

修复后的 Linux 试运行包发行清单 SHA256 为 `2d9694eeab4a738e946b6689247255cbd979b6eed766d4fab15ae98557bfafc5`，压缩包 SHA256 为 `0cf096a5ef7e648be07f104e4f3a5d25f05a6a65fe1fff7779ed206fb76e0052`。另一台断网 Ubuntu 通过验包及篡改拒绝，先用外部入口安装修复包，再用已安装的维护入口切换到同包加测试标记的候选。两次都到达 `Committed`，三个插件正常，服务密钥和同一原心跳回执保持一致。串口退出 `0`，记录位于 `artifacts/linux-native-acceptance-20261205/relocatable-maintenance-upgrade-20261207-serial.txt`。该增量仍待 GitHub CI 复跑。

同一修复包还在干净的断网 Ubuntu 虚拟机执行了仓库的验包、停写快照、网络事务及 `--scheduled` 服务回归。调度首装、已安装入口升级、网络档位切换及回执回读均通过。破坏插件索引的候选按预期启动失败，事务停在 `Starting` 并拒绝恢复旧版。完整用例退出 `0`，虚拟机正常关机。串口记录位于 `artifacts/linux-native-acceptance-20261205/relocatable-full-suite-20261207-serial.txt`。

## Linux 升级空间不足验收

在上述断网验收机用独立的限容 ext4 文件系统引发真实写入失败。候选暂存空间不足时，当前服务保持原 PID 和已提交事务。停服后快照写满时，事务停在 `Prepared`，起服保护有效。释放试验占位空间后通过 `restore-previous` 恢复原发行，并核对服务密钥、合成原件的散列和两条原执行回执。复验退出 `0`，记录位于 `artifacts/linux-native-acceptance-20261205/linux-enospc-20261207-trace-serial.txt`。目标机仍需复核实际存储布局及容量。
