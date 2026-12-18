# CRS Worker Windows Installer 重构方案

状态：实施中（第三阶段首装事务协调器已实现；第四阶段升级/恢复兼容状态机开始迁移）
目标版本：Worker 2.0.6 起采用新安装器；2.0.5 及更早版本继续由旧维护入口管理，直到迁移验收完成。

## 1. 决策

采用 **C# 安装管理器 + Inno Setup**。Inno Setup 只负责安装向导、管理员权限提升、嵌入/释放载荷和启动安装管理器；不承载升级事务、备份、恢复或业务判断。所有安装维护业务由 C# 实现。

目标用户体验：Windows x64 用户只下载并运行一个 `CRS-Worker-Setup-x64.exe`。安装包自包含 Worker、C# 安装管理器及所需运行时，不要求用户预装 PowerShell 7、.NET Runtime 或 SDK。

## 2. 目标项目结构

```
src/Installer/
  CRS.Installer.Core/       # 跨平台核心：清单验证、版本策略、事务状态、备份/恢复协调
  CRS.Installer.Windows/    # Windows 适配与 CLI：SCM、ACL、DPAPI、原子文件操作
  CRS.Installer.Cli/        # 可选独立运维入口；与安装器复用同一 Core/Windows 服务
```

Core 不引用 Windows 专属 API。Windows 项目负责 Windows Service Control Manager、服务身份、文件 ACL、DPAPI 与管理员权限检查。CLI 与 Inno Setup 均调用同一应用服务，避免重复实现。

## 3. 职责边界

| 组件 | 负责 | 不负责 |
|---|---|---|
| Inno Setup | 向导 UI、管理员提权、文件释放、调用安装器、显示退出码 | 版本兼容、备份、升级状态机、恢复策略 |
| Installer.Core | 包/清单校验、版本策略、升级协调、日志模型、恢复决策 | Windows API |
| Installer.Windows | SCM、ACL、DPAPI、Windows 路径和原子切换 | 领域升级策略 |
| Worker | 运行任务、插件、健康探针 | 自我替换/自我卸载 |

## 4. 必须保留的安全不变量

1. 不能卸载或覆盖绕过未解决的升级事务。
2. 维护锁、服务停止、数据独占锁、备份及逐文件 SHA-256 校验顺序必须保持。
3. 候选包必须验证可信发行哈希、release.json、文件清单、版本及 upgradeFromVersions。
4. 必须保留现有数据库、WAL/SHM、原始来源、审核证据及 DPAPI 密钥材料。
5. 只有健康检查通过且显式提交后才能记录 Committed。
6. 一旦可能产生新事实，不允许自动回滚旧数据库；保留现场并进入人工恢复状态。
7. 安装管理器必须是独立进程，不能由正在升级的 Worker 执行自我替换。
8. 正式维护入口迁移到 C# 后，旧 PowerShell 生产入口应删除；仍被历史格式兼容测试引用的模块可暂时保留为测试辅助，不得进入正式安装包。

## 5. 现有实现迁移映射

| 现有文件/职责 | C# 目标 |
|---|---|
| Deploy-WorkerWindows.ps1（已删除） | Installer.Windows deploy / deploy-archive |
| Install-Service.ps1（已删除） | WindowsServiceManager + FirstInstallCoordinator |
| Upgrade-Service.ps1（已删除） | UpgradeCoordinator |
| WorkerMaintenance.psm1（暂留测试辅助） | 文件系统安全、锁、备份、清单等 Core 服务 |
| WorkerUpgradeTransaction.psm1（暂留历史事务兼容测试） | 持久化升级状态机与恢复协调 |
| Recover-Service.ps1（已删除） | UpgradeRecoveryPolicy / RecoveryCoordinator |\n| Enter-WorkerColdRecovery.ps1（已删除） | Installer.Windows cold-enter / cold-resume |
| WorkerSetup.iss（旧 PowerShell 向导，已删除） | WorkerSetup.Managed.iss（仅调用 C# 安装管理器） |

迁移必须逐项对照现有脚本行为和状态格式，不得凭新设计重新发明状态转换。现有维护日志格式需要读兼容；必要时采用显式 schema version 和一次性、可回滚的格式迁移。

## 6. 运行时与发布策略

- Worker、Installer.Windows 和 Installer.Cli 均评估使用 .NET 10 self-contained x64 发布。
- Windows 安装包不再要求目标机器预装 PowerShell 或 .NET Runtime。
- Inno Setup 安装包内嵌自包含安装管理器和已验证 Worker 载荷，离线安装不依赖网络下载运行时。
- 安装器自身体积增加是可接受成本；发布流水线需报告各组件体积并设置合理上限。
- Mihomo 等第三方组件继续保留许可证、来源和 SHA-256 验证。

## 7. 分阶段实施

### Phase 1：架构基线与骨架
- 建立 Core、Windows、CLI 项目边界及契约。
- 固化脚本行为映射、状态机、安全不变量和验收矩阵。
- 不改变现有生产安装路径。

### Phase 2：只读能力（已实现；以下记录为阶段性历史）
- 已新增 Worker release.json 解析和逐文件 SHA-256 清单校验。
- 已新增旧版 PowerShell upgrade.json（format=1）只读兼容读取器。
- 已新增 Windows 只读 status/verify 命令，以及跨平台 CLI 的 verify/journal 命令。
- 已新增 JSON Lines 结构化日志基础设施。
- 已新增独立测试项目，覆盖有效包、文件篡改、未登记文件和旧版维护日志读取。
- 已通过 GitHub Actions：8 项 Installer Core 安全/兼容性检查全部通过（有效包、篡改、未登记文件、旧日志、错误可信摘要、路径穿越、符号链接、非法事务状态）；跨平台 CLI 构建通过；Windows x64 Host 构建通过。
- 后续签名验证与正式包校验已由 C# 安装管理器承接；历史 PowerShell 模块仅保留测试兼容用途。
- 注意：当前包验证只有在传入独立可信的 release.json SHA-256 时才建立清单信任链；它不验证发布者签名，也不允许据此执行安装/升级。

### Phase 3：首装（事务协调器已实现，验收中）
- 已新增 `FirstInstallCoordinator`：包校验、维护锁、拒绝覆盖已有服务/程序目录、复制后复验、服务注册、ACL、服务注册核验、启动、健康检查及持久化提交。
- 已新增 `IFirstInstallPlatform` 与 Windows 实现：`WindowsFirstInstallPlatform` 负责维护锁、路径检查、发行文件复制、ACL、SCM 注册、服务状态等待及 Worker `--health-probe`。
- 已新增 `JsonInstallationJournal`：使用临时文件 + flush-to-disk + 原子替换，记录 Prepared/Staged/Switched/Starting/Healthy/Committed/NeedsManualRepair。
- 安装入口：`CRS.Installer.Windows.exe install <package-directory> --manifest-sha256 <trusted-sha256>`。生产路径固定为 Program Files/CRS/Background 与 ProgramData/CRS/Background。
- 首装仅接受正式包和独立可信 manifest SHA-256；不覆盖既有程序目录/服务，不删除既有数据库；失败时停止并禁用服务，保留程序、数据和日志现场。
- 最新 GitHub Actions：Installer Core 15/15 检查通过；跨平台 CLI 构建通过；Windows x64 Host 构建通过。安装命令在写入事务日志前执行管理员权限预检。
- 当前仍未接入 Inno Setup，且尚未在干净 Windows VM 实际运行。不得用于生产部署，直到 Windows CI、管理员权限、ACL/SCM/健康检查和断电恢复测试通过。

### Phase 4：升级与恢复（C# 兼容基础已建立）
- 已新增 `WorkerUpgradeRecord` / `WorkerUpgradeJournalStore`，使用 Worker 当前 `maintenance/upgrade.json` format=1 字段名与枚举值，Worker 可识别其事务记录。
- 已新增 `WorkerUpgradeStateMachine`，固定 Prepared → BackedUp → Staged → Switched → Starting → Healthy → Committed；Starting 持久化前先将 `NewFactsPossible=true`。
- 已新增 `UpgradeRecoveryPolicy`：Status 只读；RetryCandidate 要求候选与快照均验证；RestorePrevious 要求没有新事实且旧程序/数据快照证据一致；ResumeConfirmed 只允许 Committed/RolledBack 且活动版本指纹匹配。
- 当前仅完成兼容日志、状态迁移与恢复决策门禁；数据快照、目录原子切换、恢复动作执行、启动后的插件/存储迁移回执核验尚未迁移完成。
- 下一步：实现逐文件快照/清单、活动数据与快照一致性证明、同级目录原子切换、冷启动恢复动作，并对每个持久化边界做进程终止注入测试。

### Phase 5：发布切换
- Inno Setup 改为调用 C# 安装器。
- Worker/安装器 self-contained。
- 正式用户路径统一使用 Inno Setup + C# 安装管理器；PowerShell 仅用于构建、打包、CI 和历史兼容测试。
- 最终删除旧脚本须单独审查，不能与首次切换同一个提交。

## 8. 发布门禁

- Windows 10/11 x64 干净虚拟机，无 PowerShell 7、无 .NET 10 Runtime。
- 离线安装成功；重复安装相同版本幂等。
- 从受支持的旧 Worker 版本升级，数据库、WAL/SHM、密钥、插件及审核数据不变。
- 包哈希、manifest、文件清单或版本不匹配时拒绝执行。
- 服务停止失败、备份失败、磁盘空间不足、ACL 错误、服务启动失败均安全终止。
- 在 Prepared、Stopped、BackedUp、Switched、Starting、Healthy、Committed 等关键边界强制终止进程并验证恢复。
- NewFactsPossible=true 时拒绝自动恢复旧数据库。
- 安装器和 CLI 的日志可关联同一个 transaction ID，且不记录密钥/敏感内容。
- Linux 构建不得引用 Windows 专属程序集；Core 单元测试可在 Linux CI 运行。

## 9. 当前范围说明

本阶段只建立架构契约与项目骨架，不切换 2.0.5 的现有安装流程，也不宣称已实现 C# 安装、升级或恢复。后续每个阶段必须通过对应测试后才能推进生产入口。


## 10. 当前只读命令（开发验证）

```powershell
# Windows：读取 Worker 服务和维护事务状态（不修改系统）
CRS.Installer.Windows.exe status

# Windows/跨平台：核验发行包文件清单；摘要必须从独立可信渠道取得
CRS.Installer.Windows.exe verify <package-directory> --manifest-sha256 <trusted-sha256>
CRS.Installer.Cli.exe verify <package-directory> --manifest-sha256 <trusted-sha256>

# 跨平台：读取旧版维护日志
CRS.Installer.Cli.exe journal <data-directory>

# 运行独立核心测试
dotnet run --project tests/CRS.Tests.Installer/CRS.Tests.Installer.csproj --configuration Release
```

所有命令当前均为只读。状态读取不会自动执行 RetryCandidate、RestorePrevious 或 ResumeConfirmed。


## 11. Phase 3 当前实现边界

本轮增加的关键实现：
- `src/Installer/CRS.Installer.Core/Transactions/FirstInstallCoordinator.cs`
- `src/Installer/CRS.Installer.Windows/Installation/WindowsFirstInstallPlatform.cs`
- `src/Installer/CRS.Installer.Windows/Services/WindowsServiceManager.cs`
- `src/Installer/CRS.Installer.Windows/Security/WindowsDirectoryAcl.cs`
- `src/Installer/CRS.Installer.Core/Transactions/WorkerUpgradeJournalStore.cs`
- `src/Installer/CRS.Installer.Core/Transactions/WorkerUpgradeStateMachine.cs`
- `src/Installer/CRS.Installer.Core/Transactions/UpgradeRecoveryPolicy.cs`

以上阶段性记录不代表生产环境全部验收已关闭。当前正式用户维护入口已切换为 Inno Setup + C# 安装管理器；本次清理删除了旧 PowerShell 首装、部署、升级、恢复、卸载、插件更新和冷备入口。WorkerMaintenance.psm1 与 WorkerUpgradeTransaction.psm1 暂留在源码仓库，仅供历史兼容测试和构建辅助；正式 Worker 安装包不包含 PowerShell 文件。Windows VM、断电/磁盘满及跨机恢复等剩余发布门槛仍按发布验收记录单独跟踪。


## 12. Visual Studio 解决方案视图

`CRS.sln` 已定义名为 `Installer` 的 Solution Folder，并通过 `NestedProjects` 将以下项目归组：
- `CRS.Installer.Cli`
- `CRS.Installer.Core`
- `CRS.Installer.Windows`

如果 Visual Studio 当前显示的是 Folder View，请切换到 Solution View 才能看到虚拟解决方案文件夹；磁盘目录仍保持 `src/Installer/`。


## 13. Phase 4 execution implementation (development branch)

- C# `UpgradeCoordinator`, `UpgradeFiles`, `ReleaseUpgradePolicy`, and `WindowsUpgradePlatform` now implement the formal trusted-digest upgrade and recovery path, including plugin-channel compatibility, snapshot inventory and live-data equality, same-volume generation renames, SCM disable/enable, and receipt digest checks. The actual Worker, not the installer, writes Starting and Healthy. The installer checks that journal before committing.
- Fixed first-install SCM identity argument order and Unicode configuration queries; production paths are fixed. No PowerShell/Inno Setup production entry change.
- The C# host intentionally supports independently trusted formal manifest digests, not legacy development or certificate-validation modes. Recovery uses protected recorded hashes. Old scripts remain available.
- Failure-injection fixtures exercise the transaction coordinator with simulated Worker service; they do not replace real SCM/DPAPI/ACL, storage-migration and process-kill acceptance. CI and isolated VM acceptance are mandatory before switching Inno Setup.

## Desktop installer convergence update (2026-12)

The Desktop installation path is now separated from the Worker Windows service installer:

- `CRS.Desktop.Installer` is a minimal self-contained Windows x64 executable and references only `CRS.Installer.Core`.
- `CRS.Installer.Windows` remains the Worker service/SCM/ACL/DPAPI host. The Desktop setup no longer embeds it.
- Desktop first-install transactions use the shared `JsonInstallationJournal`, `InstallationStage` and `InstallerLog` primitives already used by Worker first-install and upgrade logging.
- Desktop plugin package activation uses the same shared journal and log; plugin database-generation migration retains its specialized journal because it tracks a different immutable database-generation pointer.
- The installed WPF application no longer embeds or launches PowerShell for update verification, installation or shortcut handling.
- `Test-DesktopPackage.ps1` audits the Desktop publish directory, archive entries, Inno Setup source declarations, focused installer payload and final Setup PE/hash provenance. The Inno source is restricted to the Desktop ZIP and `CRS.Desktop.Installer.exe`.

This update is implemented in PR #69. It is not a release approval: Windows WPF, Installer and packaging CI must pass before Desktop 1.0.9 is published.
