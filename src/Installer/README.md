# CRS C# 安装管理器

Windows Worker 的正式安装、升级、恢复、插件包维护和冷备维护入口已迁移到 C#。Inno Setup 提供安装向导、管理员授权和载荷释放，随后调用 C# 安装管理器。正式用户环境不再调用 PowerShell 执行维护事务。

## 项目

- `CRS.Installer.Core`：发行包验证、事务日志、安装/升级状态机和恢复策略。
- `CRS.Installer.Windows`：Windows SCM、ACL、文件系统操作、管理员命令及 Worker 维护入口。
- `CRS.Installer.Cli`：跨平台只读诊断和发行包核验。
- `CRS.Desktop.Installer`：独立精简的 Windows x64 桌面安装入口，不包含 Worker SCM、DPAPI 或插件 Runner 依赖。

## Windows Worker 插件升级代理

在本次源码中，正式 Setup 通过 `deploy --register-manager true` 安装管理器并注册 `CRSUpdateAgent`。代理以独立的 LocalSystem 服务进程托管在已安装的 `CRS.Installer.Windows.exe`，只接受真实 Worker 服务进程通过受限本机管道发起的插件请求。业务 Worker 继续使用 LocalService。自动激活需要代理复核 GitHub 正式发行资产、当前基线、包摘要和插件变更范围，并等待 Worker 确认空闲。

修改 Worker 的命令成功后，管理器把已确认发行写入受保护的 `%ProgramFiles%\CRS\WorkerRecovery`。程序目录和服务都丢失、GitHub 不可用时，修复先使用该缓存。缓存只是额外来源，不能代替独立备份，详见[实现记录](../../docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#worker-upgrade-recovery-slice)。

怀疑安装卡住时，先运行 `status` 查看 `InstallerActivity`。判定为 `TerminationUnsafe` 的阶段禁止结束进程，按事务日志恢复。

用新版管理器的 `status` 分别查看 `ServiceStatus` 和 `UpdateAgentStatus`。若为 `AccessDenied`，需在具备查询权限的会话中核对。若代理为 `NotInstalled`，用包含代理的新版 Setup 修复。旧管理器的 `upgrade` 只更新 Worker 程序。手动维护继续使用原有命令，禁止把服务专用入口当成管理员命令执行。

## Windows Worker 命令

从独立可信渠道取得发行包 SHA-256；不得仅信任与下载包放在同一位置的未认证摘要。

```text
CRS.Installer.Windows.exe status
CRS.Installer.Windows.exe diagnostics
CRS.Installer.Windows.exe verify <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe install <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe deploy <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe upgrade <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe recover-first-install --transaction-id <id> --expected-stage <stage>
CRS.Installer.Windows.exe recover-plugin RetryCandidate --plugin <id> --transaction-id <id> --expected-stage <stage>
CRS.Installer.Windows.exe recover Status
CRS.Installer.Windows.exe recover RetryCandidate
CRS.Installer.Windows.exe recover RestorePrevious
CRS.Installer.Windows.exe recover ResumeConfirmed
CRS.Installer.Windows.exe deploy-archive <Worker ZIP> --archive-sha256 <可信摘要>
CRS.Installer.Windows.exe plugin-archive <插件 ZIP> --archive-sha256 <可信摘要> --plugin crs.national-team
CRS.Installer.Windows.exe cold-enter --manifest-sha256 <已安装发行的可信摘要>
CRS.Installer.Windows.exe cold-resume --manifest-sha256 <已安装发行的可信摘要>
CRS.Installer.Windows.exe uninstall
```

- `install` 仅允许首次安装；已有服务或程序目录时拒绝执行。
- `deploy` 根据 SCM 注册状态和首装日志选择首装、同发行首装续作或升级；带 `--register-manager true` 的首次部署在首装开始前注册独立管理器。重复部署会核验发行指纹和服务健康。
- `upgrade` 执行有界事务升级；`recover` 依据持久维护日志恢复，不覆盖现有数据库。
- `deploy-archive` 和 `plugin-archive` 支持 `--verify-only true`。独立插件升级不得执行数据库 Schema 迁移；需要迁移时发布完整 Worker。
- `cold-enter` / `cold-resume` 管理冷备停写标记和服务状态。卸载保留 ProgramData 数据与密钥，存在未决事务或冷恢复标记时拒绝执行。

写入操作需要管理员权限，使用固定程序/数据路径、受保护 ACL、维护锁和数据占用锁。若候选可能写入新事实，恢复策略拒绝回退到旧程序覆盖现有数据。升级成功后保留最近一份经核验的旧程序版本。

## Desktop 版本保留

机器级 Desktop 安装目录为 `%ProgramFiles%\\CRS\\Desktop\\x.y.z`。桌面启动时的版本维护和 Worker 后台资料清理遵循相同保留目标：保留最新版本及最近一个回滚版本。Worker 后台清理将旧 Desktop 版本作为独立 `DesktopVersion` 项预览，并在执行前重新核对最新两个版本；不会强制终止正在运行或被锁定的目录。

## 统一安装诊断

`CRS.Installer.Windows.exe diagnostics` 是只读聚合入口，汇总 Worker 首装事务、Worker 升级事务、Desktop 安装事务，以及两端结构化安装日志中的 Error/Critical/Fatal 事件。它输出事务阶段、前后版本、失败代码、是否可能已产生新事实和可用恢复动作提示；不会自动执行恢复，也不会把“可尝试恢复”当作已验证恢复。

跨平台诊断工具支持显式指定隔离目录：

```text
CRS.Installer.Cli diagnostics <worker-data-directory> <desktop-install-root>
```

`verify` 仍以 Worker release manifest 为入口；Worker ZIP/插件 ZIP、Desktop ZIP 分别由其专用适配器完成压缩包、清单和发布者校验。所有产品必须以独立可信摘要建立完整性信任链；SHA-256 本身不代表发布者身份认证。


### 统一包完整性接口

`IPackageIntegrityVerifier` 是 Worker、Desktop 和插件共用的 SHA-256 内容校验接口。当前各产品适配如下：

- Worker ZIP 与 Worker release manifest 文件：共享摘要/长度校验，Worker 专用验证器继续核对 release.json schema、路径、完整文件清单和运行要求。
- Desktop ZIP：共享摘要/长度校验，Desktop 安装器继续核对 ZIP 路径、展开大小、入口 EXE 和版本信息。
- 桌面插件：共享逐文件摘要校验，插件宿主继续核对宿主可信索引、plugin.json、权限能力、API/运行时和程序集冲突。

摘要必须来自独立可信来源。共享接口只验证字节完整性，不代替发布者签名、证书链或插件信任索引。

### 临时包与恢复工具

- Worker WPF 更新下载使用 `TemporaryPackageLease`，Desktop 下载及桌面插件下载使用同一个 `OwnedStagingDirectory` 所有权机制：独占标记锁、正常结束释放、下次使用同一所有者目录时只清理超过 7 天的已标记且无锁残留。插件有未完成事务时暂停清扫；旧版未标记目录、安装事务目录、故障证据及其他用户目录不自动删除。清理失败记录 Trace 警告，不覆盖安装结果。
- 后台资料清理在预览及执行时核对 Desktop 安装锁与安装事务；未完成、回滚后未能确认当前版本或无法核验时保留所有版本。正常时保留最新两版及已确认安装的版本，权限不足时不扩大 Worker 权限。
- Desktop 首次安装将自包含的 `CRS.Desktop.Installer.exe` 注册在 `%ProgramFiles%\\CRS\\Desktop\\maintenance`，提供 `recover` 子命令处理未完成的 Desktop 安装事务。
- WPF「任务中心 → 服务状态 → 安装与更新管理」为 Worker 与 Desktop 提供对应的恢复工具入口。恢复命令携带选中事务 ID 及阶段，在维护锁内核验；退出后刷新诊断和 Worker 服务状态。旧管理器不支持这些参数时应先升级相应管理器，不会回退到无绑定恢复。Worker 回滚动作按事务诊断白名单开放；`NewFactsPossible=true` 时禁止回滚并要求重试候选或人工核查。
- Worker 首装中断通过独立 `recover-first-install` 续作同一事务，不调用升级回滚。先校验日志与原发行、冷恢复标记和升级记录，再核对服务注册；完整载荷可直接恢复，未注册服务时可重新运行原可信安装包并保留不完整程序目录作为证据。已有服务但载荷损坏时拒绝自动覆写。恢复不移动或覆盖数据目录；进入启动阶段时记录可能产生新事实。后台插件事务保存独立的插件 ID、前后插件版本及发行摘要（maintenance/plugin-<事务ID>.json），即使旧 Worker 重写通用维护日志也不会丢失身份。使用 recover-plugin 并且必须匹配 ID、阶段和插件；通用 recover 不得操作此类事务。未提供身份的历史未决插件事务仅供查看，不能猜测恢复目标。

## 安装包构建和验收

使用 `New-WorkerWindowsDeployment.ps1 -BuildInstaller -InstallerManagerDirectory <发布目录>` 构建 C# 版向导。该脚本属于构建/打包工具，不在目标机执行安装事务。正式 Worker ZIP、离线部署 ZIP 和向导载荷均不包含 PowerShell 维护脚本。

[Windows 验收工作流](../../.github/workflows/worker-upgrade-recovery-checks.yml)只验证 C# 安装器正式路径。PowerShell 兼容模块及其测试脚本暂时保留在源码仓库，用于旧维护日志/历史发行兼容性回归和构建辅助；它们不是正式部署入口，不会进入正式安装包。独立 C# 测试覆盖事务阶段中断、SCM 恢复、DPAPI 密钥保留、数据迁移和插件更新。

Desktop、Worker 和插件复用 `CRS.Installer.Core` 的清单、事务日志、安装阶段和版本保留基础组件；桌面系统安装程序和 Worker 管理器分别处理各自的访问权限、启动与恢复。两者不是同一个升级状态机：Worker 需要管理 SCM、服务停启、数据快照、插件/存储迁移回执及显式恢复命令；Desktop 是按版本目录部署，通过开始菜单快捷方式切换，并在安装中断后根据安装日志恢复。共享的是底层事务能力，不代表两个产品具有完全相同的运维动作。

## 独立插件恢复

- 桌面插件在「插件管理」重启恢复。只处理该插件及当前 Desktop 构建的选择记录，校验候选与原清单摘要；未被选择的中断候选移至该插件的 `.recovery` 证据目录，保留已有插件和数据。启动确认仍由宿主的实际页面验证完成。
- 后台插件在「任务中心 → 服务状态 → 安装与更新管理」按插件版本识别事务。`recover-plugin` 复用 Worker 停机、完整发行校验与快照保护；当前插件增量会原子切换整份签名/摘要约束的程序代次，但只允许目标插件的文件及索引发生变化，不改变 Worker 版本。若新事实可能已写入，禁止回滚；不得恢复数据库快照覆盖现有数据。

## Desktop 安装、升级与恢复

- Inno Setup 仅负责提权、释放 Desktop ZIP 和自包含 `CRS.Desktop.Installer.exe`，再调用 `desktop-install <archive> --archive-sha256 <trusted-sha256> --version <x.y.z>`。
- C# 安装器核验 ZIP 摘要、版本和载荷，使用安装日志记录 Prepared → Staged → Switched → Healthy → Committed；写入绑定事务、发行 ZIP 摘要及逐文件 SHA-256 的载荷回执，异常中断时重新核对候选目录、回执及真实开始菜单快捷方式；缺少回执、载荷变化或快捷方式无法核实则拒绝自动恢复。未激活候选核验后移至本事务证据目录，不删除不明目录。诊断日志不可写不覆盖已提交事务。
- 安装目录为 `%ProgramFiles%\\CRS\\Desktop\\<version>`，开始菜单快捷方式指向当前激活版本。计划任务保留已提交版本和最近一个已核验的历史版本。受占用、含链接或缺少证据的目录继续保留。
- Desktop 更新由 WPF 更新流程下载并校验发布资产，再调用本机安装程序；安装程序不会自行联网查找版本。

## 统一安装进度

Worker 与 Desktop 的 Inno Setup 安装向导复用 `tools/installer/InstallationProgress.iss`，由 C# `InstallationProgress` 输出实际事务阶段，而不是按照预计耗时模拟百分比。界面显示目标版本、已确认的原版本、当前阶段、管理器运行时间和可折叠的阶段记录；解包期间使用动态进度条。失败时保留最后阶段、退出代码（如已获得）与 Setup 日志路径。

- 向导在 `deploy` 或 `desktop-install` 命令末尾显式附加 `--progress-v1`；Worker 的 `install`、`upgrade` 命令也可选用此协议。默认 CLI 的 JSON 结果不变。
- 两个向导共用后台进程等待器，直接启动 C# 安装管理器，持续响应窗口消息并从私有临时目录读取进度输出，不经过 PowerShell 或命令行中介。事务执行期间可移动窗口、查看阶段记录，但不可取消安装；最终以管理器退出码和原有安装校验为准。
- 阶段事件为 `CRS_PROGRESS_V1|<stage>|<elapsed-seconds>`，版本信息为 `CRS_PROGRESS_V1|Versions|<old-or-none-or-unknown>|<target>`。仅传输固定阶段枚举和规范化版本，不将原始异常、凭据或文件内容作为进度文本。每两秒重报活动阶段以更新时间，终态停止重报。
- Desktop 在提取发行 ZIP、安装管理器、等待安装锁、展开文件及校验展开结果时分别显示阶段。`CRS_PROGRESS_V1|Files|<completed>|<total>` 仅用于实际 ZIP 条目计数，不代表整个安装的完成百分比。
- 首装、升级和已确认发行重装使用对应的实际步骤；Desktop 不虚构服务停启或数据库备份。独立插件以及诊断入口的显式恢复命令仍保留其原有 CLI 输出。
- 进度为展示用途；持久事务日志、完整性校验、健康检查、退出码仍为最终依据。进度输出失败不得中断安装或触发回滚。

## 安装生命周期异常验收

| 场景 | 自动化验证 |
| --- | --- |
| Worker 升级中断 | 独立子进程在准备、停机、快照、暂存、目录切换、健康确认与提交边界直接退出，重新从持久日志恢复 |
| Worker 恢复再次中断 | 回滚的两次程序目录移动后分别退出子进程，核验同一事务续作、旧程序、失败候选、数据库与密钥 |
| 写入失败与并发 | 注入暂存/首次安装复制 IOException，重复恢复并保留不完整现场；占用真实维护锁时拒绝第二次升级 |
| 首装诊断日志不可写 | 保证原始异常、持久日志和数据写入边界不被诊断日志错误覆盖；恢复后核验提交状态 |
| 下载中断与清理 | 强制结束持有真实暂存租约的子进程，验证活跃、未过期、过期残留和非归属文件的处理；WPF 下载取消、损坏及截断校验 |
| Desktop 与插件保护 | 未决 Desktop 事务和有效已确认版本保护；插件未决事务暂停残留清扫，恢复后按通道清理且保留证据 |

上述子进程退出/强制终止验证应用层进程中断，不等同于真实断电或文件系统断电一致性验收；磁盘写入错误为隔离故障注入，不实际填满磁盘。Windows Installer 验收在隔离目录中链接正式 Desktop 安装事务代码并使用真正的 WScript.Shell 快捷方式，覆盖八个进程退出检查点、两种恢复再次中断、候选篡改/缺失/回执缺失、并发锁与日志故障。目录隔离不执行真实 Program Files 安装或提权；实际磁盘耗尽及物理断电测试仍需专用 Windows 环境验收。Worker 的真实 SCM 验收由上述 Windows 工作流负责。

## PowerShell 源码边界

仓库中仍有 PowerShell 文件，但它们不再是正式用户安装/维护入口：

- `tools/background/New-WorkerWindowsDeployment.ps1`、`tools/desktop/New-DesktopSetup.ps1`：发布构建与 Inno Setup 打包工具。
- `tests/*.ps1`：CI、隔离验收、发布与兼容性测试。
- `WorkerMaintenance.psm1`、`WorkerUpgradeTransaction.psm1`：暂留历史事务日志/行为兼容测试及构建辅助，不作为管理员维护入口，也不进入正式 Worker ZIP、部署 ZIP或安装器载荷。

正式 Worker 生产维护入口仅为 `CRS.Installer.Windows.exe`；Desktop 正式安装入口为 `CRS-Desktop-Setup-x64.exe` 内的 C# Desktop Installer。

### Desktop 安装锁冲突

桌面安装、事务恢复与版本清理共享 Desktop/maintenance/installation.lock。
若出现 Windows 共享冲突，安装管理器最多等待 90 秒，锁释放后继续；超时保留原事务及版本，禁止删除锁文件绕过保护。
等待锁时显示单独的计时阶段。超时尝试通过 Windows Restart Manager 查询可能的占用进程及 PID（查询不可用时仅报告锁路径）；不自动终止进程。系统安装版不再在 WPF 启动时参与版本清理，由安装器提交后及 Worker 维护负责。
Desktop 客户端将每次系统安装的 Inno 日志保存在 %LOCALAPPDATA%/CRSTool/DesktopVersions/Logs，失败时展示安装管理器的具体错误及日志路径。
旧客户端仅显示 Inno 退出码 7 时，检查用户临时目录中的 Setup Log，确认实际原因；持续占用时通过 Windows 资源监视器查找 installation.lock 的持有进程，等待该操作完成后重试。

### 共用安装协调与锁竞争

- `InstallationLock` 为 Desktop 和 Windows Worker 共用的独占文件锁入口，默认等待 90 秒；仅重试共享冲突，支持取消、真实等待阶段与尽力识别占用进程。不会删除锁文件或结束进程。
- Worker 在校验可信候选发行后先暂停自动清理，再等待维护锁；持锁后重新校验服务注册、事务状态及候选/基线发行。手动清理或待确认预览仍可拒绝维护。冷备与卸载同样避免持锁等待自动清理。
- Worker 的文件复制、停机快照和校验暂存程序提供实际阶段或完成文件数量；快照文件数不等于总体安装百分比。Inno Setup 分别释放管理器及 Worker 载荷。
- `InstallationFailure` 统一两个管理器的 JSON 失败响应，保持既有字段。占用者识别不可用时仍保留锁路径及超时原因。
- `InstallationMaintenance` 在产品独占锁下核验代次并执行整目录隔离与延迟回收。两个已安装管理器均支持 `maintenance-cleanup --preview`，详见[运行和排查](../../docs/architecture/INSTALLATION_DIRECTORY_CLEANUP_PLAN.md)。原有 `JsonInstallationJournal`、`WorkerUpgradeJournalStore` 和 `InstallationDiagnosticsReader` 保持既有持久格式与恢复边界。

### Shared directory activation / 共享目录激活

Desktop 和 Worker 的程序目录切换与恢复统一使用 `DirectoryActivation`。Windows 同卷移动遇到 Win32 5、32、33 时有界重试（每次移动最多 12 秒），安装界面显示等待目录释放；失败后保留事务恢复依据并记录源目录、目标目录、原生错误码及尝试次数。锁持有者查询仅供诊断，不保证识别所有占用者。不覆盖现有目录、不修改 ACL、不强制结束进程、不跨卷复制或安排重启后移动。

### Worker 安装修复

- 正式安装程序的 `deploy` 会核对 SCM 服务、程序目录、文件清单和安装事务状态。原程序目录缺失、文件损坏、服务注册缺失或同版本服务已停止时，优先进入修复分支而非直接读取旧清单。
- `InstallationStateDetector` 和 `InstallationRepairCoordinator` 将状态检测与修复授权分离。修复只能使用与最后已确认发行版本及 SHA-256 完全一致的正式包（若存在已终结升级记录，以其活动版本为准），不会使用较新版本覆盖缺失基线。
- 修复复用维护锁和普通安装事务日志（`IsRepair: true`），校验残留 SCM 注册、停止服务、独占数据 owner.lock，保留损坏程序至独立事务目录，重新复制校验程序、恢复服务注册与权限，最后启动并健康检查。修复不删除数据、配置、密钥、历史升级记录；中断后使用相同可信包再次 deploy。
- 若新安装包支持从已确认版本升级，安装器优先复制仍完整且已验证的本地旧程序（服务注册缺失时无需联网），否则会从项目 GitHub Releases 自动下载原发行 ZIP，限定版本与大小并校验原已确认摘要及所有文件，修复旧程序并健康检查后，再执行普通升级及快照。若 GitHub 不可达或精确版本（例如独立插件组合）无法取得，可使用支持修复的新安装管理器执行 `deploy <原版本发行目录> --manifest-sha256 <原版可信摘要>`，恢复后再普通升级；不会使用任意相似包，不会绕过冷恢复标记或未完成事务。没有可信历史时拒绝自动修复，保留现场。
- Desktop 已提交版本缺失或损坏可由原始可信发行包修复，要求摘要一致；缺少匹配安装历史的现存目录仍拒绝覆盖。

## Installer 自修复验收

- **Worker**：`deploy` 入口使用 ProgramData 中的已确认安装/升级事务与可信发行摘要判断修复基线；程序目录缺失、文件清单不完整或 SCM 服务注册缺失时，恢复原已确认发行，再按正常升级事务部署目标版本。服务注册缺失但程序文件完整时支持离线重建；不得从当前损坏目录读取 `release.json` 作为唯一信任来源。修复保留 ProgramData 数据、配置、DPAPI 密钥和历史事务。若服务和程序目录同时缺失，必须以持久化的已确认发行记录及独立可信安装包摘要为准；缺少可信基线时失败关闭，不得误判成全新安装。
- **Desktop**：重新运行独立 `CRS-Desktop-Setup-x64.exe`，并提供原版本、原 SHA-256 的发行 ZIP，即可恢复整个版本目录缺失的安装；快捷方式会重新建立。目录仍存在但文件损坏时，仅在已提交安装日志与原发行 ZIP 摘要完全匹配时修复：先将可信 ZIP 暂存、校验并持久化载荷回执与 Staged 事务，再将损坏程序目录移入该事务的 `damaged-installed` 证据目录，激活已校验的候选并恢复快捷方式。修复过程再次中断时可重新运行安装程序：Prepared 阶段保留旧目录并允许原包重试，Staged 及之后根据回执完成激活。不会覆盖未知版本目录，也不会触碰用户数据目录。
- Desktop 自动修复不能只凭文件名/版本号判断。若安装日志缺失且目标目录仍存在、摘要不匹配或目录含链接/异常对象，安装器拒绝自动覆盖并保留现场。整个 Desktop 根目录缺失时由独立安装包重新部署，残留快捷方式不阻止重装；用户数据不随程序目录清理。
- Desktop 隔离验收覆盖损坏文件、整个程序根目录删除（快捷方式保留或丢失）、快捷方式缺失，以及修复过程中八个强制退出检查点。Worker 的 Windows Setup 首装验收在真实 SCM 下分别删除程序目录、清单、服务注册及同时删除程序目录与服务注册，并用同一 Setup EXE 修复，检查事务提交、包摘要、SCM 权限、健康探针和原 DPAPI 服务密钥。
- **发布门禁**：Windows `CRS Installer Validation` 工作流必须通过 Installer Core、Windows Installer、Desktop Installer 隔离事务测试和自包含管理器发布审计。真实 Windows Worker Setup 的首装及修复验收也必须通过；旧版升级验收在隔离 Windows Runner 从固定 Worker 2.0.5 源码提交 `9eb5576e8c021a43177a6a63d73f84b77c74ede6` 及其锁定依赖重建历史测试包，校验版本、发行清单及文件哈希，并记录来源提交、ZIP 与清单 SHA-256。测试不再依赖滚动清理的 GitHub Release 资产；重建包仅供 CI 使用，不代表已删除的原始公开发行 ZIP，也不发布到正式 Release。真实 SCM 升级、旧数据迁移与降级拒绝用例继续作为验收条件。


## Worker 正式发行兼容范围

[Worker 版本定义](../Worker/WorkerVersion.props) 统一声明 `MinimumUpgradeFromVersion`，正式发布无需输入 `upgrade_from`。新 Windows 发行清单写入 `minimumUpgradeFromVersion` 并自动生成等价的旧 `upgradeFromVersions` 列表，供既有安装/维护工具使用。C# 新管理器兼容旧清单精确列表和新范围，双字段冲突时拒绝。范围只允许同一 major.minor 内严格递增的补丁版本，不授权同版本不同摘要覆盖、降级、跨系列或插件通道混用。调整兼容下限必须同步更新历史验收基线；真实 SCM 升级验收覆盖 2.0.5 旧存储迁移及 2.0.9、2.0.10 普通升级，保留数据、密钥、恢复及降级拒绝检查。Linux 独立签名试验包的升级协议不在此变更范围内。
