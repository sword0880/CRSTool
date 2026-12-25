# Windows 安装与维护架构：C# 正式路径

状态：**已完成生产入口切换与旧 PowerShell 维护入口清理**  
最后核对：2026-12-19  
关联变更：[PR #74](https://github.com/sword0880/CRSTool/pull/74)、[PR #79](https://github.com/sword0880/CRSTool/pull/79)、[PR #80](https://github.com/sword0880/CRSTool/pull/80)、[PR #81](https://github.com/sword0880/CRSTool/pull/81)、[PR #82](https://github.com/sword0880/CRSTool/pull/82)

## 1. 当前结论

Windows Worker 的首次安装、部署、升级、恢复、插件包更新、冷备停写/恢复及卸载，正式用户路径统一为 **Inno Setup + C# 安装管理器**。旧 PowerShell 用户维护入口已从仓库删除。

Desktop 也已采用 Inno Setup + 独立 C# Desktop Installer。两者共享 `CRS.Installer.Core` 中的清单校验、事务日志、安装阶段和部分版本管理基础设施，但不强行合并为同一状态机：

- Worker 是常驻 Windows Service，必须协调 SCM、服务停启、数据快照、插件/存储迁移回执和显式恢复操作。
- Desktop 是按版本目录安装的 WPF 客户端，安装后通过开始菜单快捷方式激活版本；安装中断时按安装日志、候选目录和快捷方式状态恢复。
- Desktop 自动更新由 WPF 更新服务检查/下载，安装器负责本地可信摘要校验与安装，不负责联网查找更新。

因此，**共享事务基础设施，不等于 Desktop 与 Worker 的安装、升级和恢复动作完全相同**。

## 2. 生产组件与职责

| 组件 | 当前职责 |
|---|---|
| `CRS.Installer.Core` | 发行清单/文件核验、版本兼容策略、事务日志、安装阶段、升级恢复策略、Desktop 版本保留 |
| `CRS.Installer.Windows` | Worker Windows Service 的安装/升级/恢复、SCM、ACL、DPAPI、冷备维护、插件包维护 |
| `CRS.Desktop.Installer` | 独立、自包含的 Windows x64 Desktop 安装入口；只依赖共享 Core，不携带 Worker SCM/DPAPI/插件 Runner |
| Inno Setup | 安装向导、管理员授权、释放已打包载荷、调用 C# 安装器并呈现结果 |
| WPF Desktop | 检查/下载 Desktop 更新，调用本机 C# 安装入口；管理桌面运行生命周期 |
| Worker Service | 执行业务任务、插件、健康探针；不自行替换或卸载自身 |

## 3. Worker 正式维护命令

使用管理员权限运行 `CRS.Installer.Windows.exe`。写入命令必须使用独立可信渠道取得的摘要；不要把下载包旁边未经认证的摘要当作信任根。

```text
CRS.Installer.Windows.exe status
CRS.Installer.Windows.exe diagnostics
CRS.Installer.Windows.exe recover-first-install --transaction-id <ID> --expected-stage <阶段>
CRS.Installer.Windows.exe recover-plugin RetryCandidate --plugin <插件ID> --transaction-id <ID> --expected-stage <阶段>
CRS.Installer.Windows.exe verify <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe install <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe deploy <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe upgrade <发行包目录> --manifest-sha256 <可信摘要>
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

关键安全边界：

- `install` 只允许首装，已有服务或程序目录时拒绝覆盖。
- `deploy` 根据 SCM 注册状态和未完成首装日志识别首装、同发行续作或升级。
- `upgrade` 在维护锁和数据独占锁保护下停止服务、创建并校验快照、暂存/切换程序代次，再由 Worker 写入 Starting/Healthy 回执；安装器核验回执后提交。
- `recover Status` 只读；RetryCandidate、RestorePrevious、ResumeConfirmed 按持久事务记录和指纹证据执行。
- 可能已写入新事实时禁止自动回退；不以旧数据库快照覆盖现有业务数据。
- 插件独立升级不执行数据库 Schema 迁移；涉及迁移时发布完整 Worker。
- 冷恢复标记跨重启保留；未决事务或冷恢复标记存在时拒绝卸载。
- 卸载保留 ProgramData 数据和密钥。

## 4. Desktop 正式安装路径

发行资产 `CRS-Desktop-Setup-x64.exe` 由 Inno Setup 封装 Desktop ZIP 和自包含 `CRS.Desktop.Installer.exe`。Inno Setup 调用：

```text
CRS.Desktop.Installer.exe desktop-install <Desktop ZIP> --archive-sha256 <可信摘要> --version <x.y.z>
```

C# Desktop Installer：

1. 校验 Windows x64、管理员权限、ZIP 大小与 SHA-256。
2. 检查 Desktop Runtime、ZIP 内容、版本身份及路径安全。
3. 在 `%ProgramFiles%\\CRS\\Maintenance\\Desktop\\<事务ID>\\staged` 暂存并校验，写入绑定事务、原 ZIP 摘要和逐文件 SHA-256 的回执，再移动至正式版本目录。
4. 使用共享安装日志记录 Prepared → Staged → Switched → Healthy → Committed。
5. 更新开始菜单快捷方式指向新版本。
6. 安装成功后，桌面维护任务保留当前已提交版本及最近一个完整历史版本。其余有独立终态证明的旧版本须先核验、整目录隔离，满 24 小时再复核回收。
7. 若安装进程中断，按事务日志、载荷回执和原生 Shell Link 读取的快捷方式指向恢复或完成事务。未激活且核验通过的候选移至同一事务证据目录；未知或损坏的候选、无回执的已激活旧事务拒绝自动修改。

Worker 后台资料清理只展示 Desktop 版本。各自的安装器持有安装锁后才可操作程序代次，执行边界和历史兼容规则见[安装目录维护](INSTALLATION_DIRECTORY_CLEANUP_PLAN.md)。

## 5. PowerShell 清理后的源码边界

以下旧生产入口已删除：

- `Deploy-WorkerWindows.ps1`
- `Install-Service.ps1`
- `Upgrade-Service.ps1`
- `Recover-Service.ps1`
- `Uninstall-Service.ps1`
- `Update-WorkerPlugin.ps1`
- `Update-XueqiuWorkerPlugin.ps1`
- `Enter-WorkerColdRecovery.ps1`
- 旧 PowerShell `WorkerSetup.iss` 向导

仓库仍保留 PowerShell，但只用于构建、打包、CI、验收和历史兼容辅助，不是用户机器上的生产维护执行引擎：

- `tools/background/New-WorkerWindowsDeployment.ps1`：构建 Worker 部署 ZIP 和 Inno Setup 安装包；要求自包含 C# 安装管理器，正式载荷审计拒绝 `.ps1/.psm1/.psd1`。
- `tools/desktop/New-DesktopSetup.ps1`：构建 Desktop 安装包并调用包内容审计。
- `tests/*.ps1`：测试、发布和验收脚本。
- `tools/background/WorkerMaintenance.psm1`：暂留构建/归档辅助。
- `tools/background/WorkerUpgradeTransaction.psm1`：暂留旧事务格式/行为兼容测试。

上述两个兼容模块不会进入正式 Worker ZIP、Windows 部署 ZIP或 Inno Setup 安装器载荷。仓库中仍有 PowerShell 文件，不能误读为生产安装器仍依赖 PowerShell。

## 6. 验收证据与剩余边界

历史 PR #74 的同一最终提交 `d1c1142472f4c829c43e6539cfad3f3271fdb78f` 对应的 GitHub Actions 全部成功：

| 工作流 | 结果 |
|---|---|
| CRS Installer Validation | Success |
| Worker upgrade and recovery checks | Success |
| Worker Linux checks | Success |
| National Team storage maintenance | Success |
| WPF UI design checks | Success |

WPF 工作流包含 ETF 图表加载专项，最终日志通过缺口、快速切换、汇总、回到单只及会话取消检查。

CI 通过证明对应自动化测试和构建门禁通过；不等于所有生产环境的物理断电、磁盘满、真实第三方插件 Schema、跨机器恢复及每种 Windows 安全策略都已在现场完成验收。此类边界仍以[发布验收](../validation/RELEASE_ACCEPTANCE.md)和[Worker 升级恢复指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)为准。

截至本次审计，PR #81 的 Installer、Worker 和 WPF CI 全部通过；PR #82 的 [Installer Validation](https://github.com/sword0880/CRSTool/actions/runs/50490944988) 与 [Worker 升级恢复](https://github.com/sword0880/CRSTool/actions/runs/50490945036) 通过，其中 Desktop 专项使用隔离目录真实快捷方式验证八个进程退出点、两种恢复再次中断和损坏拒绝。PR #82 的 [WPF 架构门禁](https://github.com/sword0880/CRSTool/actions/runs/50490945003) 因新测试项目未登记解决方案而失败，本轮补齐项目及架构清单；最终状态以新 PR 的 CI 为准。当前仅为源码与隔离验收，不等同于正式发布或现场部署。

## 7. 统一运维诊断入口

新增 `InstallationDiagnosticsReader`，从 Worker 的 `maintenance/installation.json`、`maintenance/upgrade.json`、Desktop 的 `maintenance/desktop-installation.json` 及两端 `installer.jsonl` 聚合安装状态。Windows 管理器提供只读 `diagnostics` 命令；跨平台 CLI 可传入 Worker 数据目录和 Desktop 安装根目录。

诊断结果统一呈现产品、事务 ID、前后版本、阶段、NewFactsPossible、失败代码、最近错误事件和建议入口。它不代替各自的恢复协调器，不会自动执行 RetryCandidate/RestorePrevious，也不会在诊断过程中修改安装状态。插件事务若记录在 Worker 的共享安装日志中，也按产品标识一并展示。

包完整性校验仍由各产品专用适配器执行：Worker manifest verifier、Worker ZIP extractor、Desktop ZIP verifier、插件增量包校验。它们遵循相同的独立可信摘要、路径安全和逐文件完整性原则，但不将不同包格式错误地套入同一个 manifest parser。



### WPF 统一安装与更新管理

「任务中心 → 服务状态」增加「安装与更新管理」区域，复用 Core 的 `InstallationDiagnosticsReader` 只读读取 Worker 首装/升级事务、Desktop 安装事务及安装错误日志。页面展示产品、事务阶段、前后版本、NewFactsPossible、失败代码和建议恢复入口，并单独列出最近安装错误。

- Worker 首装续作使用独立 `recover-first-install` 命令，在维护锁内验证事务 ID、阶段、原发行摘要、冷恢复标记和升级日志。已有正确注册的服务先停用并复核配置；未注册且载荷不完整时，仅允许原可信安装包续作并保存不完整程序目录为证据。不会覆盖数据目录或执行升级回滚。

进入服务状态页时自动读取一次；用户可手动刷新。诊断异常会显示明确错误，不把“未读取到记录”误报为“安装正常”。页面根据可用动作启动对应安装器并绑定事务 ID 与阶段；不在 UI 内直接操作目录或服务。刷新失败时清除旧事务列表，不继续使用过时恢复按钮。诊断仅从错误日志末尾读取有界内容，日志较大、截断或不可读时显示告警，不阻断已独立核验的事务。



### 统一完整性验证与临时包生命周期

- 新增 `IPackageIntegrityVerifier` / `Sha256PackageIntegrityVerifier`，统一处理已打开包流的大小上限、SHA-256 格式、固定时间摘要比较及流位置恢复。
- Worker ZIP、Worker 发行清单文件、Desktop ZIP、桌面插件文件都调用同一完整性校验契约；各产品仍保留自己的清单 schema、路径规则、文件清单、兼容性和发布者信任校验。
- 该契约只证明内容与独立可信摘要一致，不等同于代码签名或发布者身份认证。
- 新增 `TemporaryPackageLease`，统一拥有临时下载文件的唯一命名、所有权和幂等释放。Worker 自动更新下载使用该租约；下载失败、取消、安装完成和窗口生命周期结束均走释放路径。Desktop 及桌面插件下载阶段使用同一所有权租约，标记锁保护活动目录，超过 7 天且已解锁的标记残留在下次使用同一所有者目录时清扫；插件未决事务暂停清扫。已校验的可重用缓存与恢复证据不按临时目录年龄删除。

### 可操作的恢复入口

- Worker 事务从 WPF「安装与更新管理」进入已安装的 `CRS.Installer.Windows.exe recover <action>`；只读状态不提权，重试/恢复动作触发 UAC。
- WPF 根据诊断记录中的 `AvailableActions` 生成允许的动作；当 `NewFactsPossible=true` 时不提供恢复上一版本，并在启动前再次拒绝回滚。
- Desktop 首次安装时将自包含的 `CRS.Desktop.Installer.exe` 注册到 `%ProgramFiles%\\CRS\\Desktop\\maintenance`，WPF 可调用其 `recover` 命令续作或回滚未完成的桌面事务。
- 恢复入口只启动对应产品的 C# 安装器，不在 WPF 中直接操作服务、文件目录或事务日志。插件若没有独立、受支持的恢复动作，不会错误调用 Worker/Desktop 回滚流程。

## 8. 主要实现位置

- `src/Installer/CRS.Installer.Core/Transactions/FirstInstallCoordinator.cs`
- `src/Installer/CRS.Installer.Core/Transactions/UpgradeCoordinator.cs`
- `src/Installer/CRS.Installer.Core/Transactions/UpgradeRecoveryPolicy.cs`
- `src/Installer/CRS.Installer.Core/Transactions/InstalledDesktopVersions.cs`
- `src/Installer/CRS.Installer.Windows/Program.cs`
- `src/Installer/CRS.Installer.Windows/Installation/WindowsUpgradePlatform.cs`
- `src/Installer/CRS.Desktop.Installer/Installation/DesktopPackageInstaller.cs`
- `tools/background/windows/WorkerSetup.Managed.iss`
- `tools/desktop/DesktopSetup.iss`


### 插件独立恢复边界

后台插件增量发布保留 Worker 版本，使用独立的事务作用域文件绑定插件及其前后版本、Worker 发行摘要和事务 ID。`recover-plugin` 在维护锁内检查作用域和阶段；未知历史作用域的未决事务只读，禁止猜测插件。后台仍复用 Worker 的程序代次原子切换及新事实保护，不能在运行中的可信索引下直接换 DLL。桌面插件按插件和宿主构建恢复其选择记录，孤立的中断候选保留在 `.recovery` 下，正常启动仍需完整包及页面验证。
