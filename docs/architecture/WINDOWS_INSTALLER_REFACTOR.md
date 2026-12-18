# CRS Worker Windows Installer 重构方案

状态：实施中（第二阶段只读能力已合并；第三阶段 Windows 原生适配开始实现）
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
8. 旧版 PowerShell 维护脚本在新实现完成并通过兼容性验收前不得删除。

## 5. 现有实现迁移映射

| 现有文件/职责 | C# 目标 |
|---|---|
| Deploy-WorkerWindows.ps1 | Installer.Windows 命令入口 |
| Install-Service.ps1 | WindowsServiceController + 首装用例 |
| Upgrade-Service.ps1 | UpgradeCoordinator |
| WorkerMaintenance.psm1 | 文件系统安全、锁、备份、清单等 Core 服务 |
| WorkerUpgradeTransaction.psm1 | 持久化升级状态机与恢复协调 |
| Recover-Service.ps1 | RecoveryCoordinator |
| WorkerSetup.iss | 只保留 UI、提权、释放文件和启动 C# 安装器 |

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

### Phase 2：只读能力（实现中）
- 已新增 Worker release.json 解析和逐文件 SHA-256 清单校验。
- 已新增旧版 PowerShell upgrade.json（format=1）只读兼容读取器。
- 已新增 Windows 只读 status/verify 命令，以及跨平台 CLI 的 verify/journal 命令。
- 已新增 JSON Lines 结构化日志基础设施。
- 已新增独立测试项目，覆盖有效包、文件篡改、未登记文件和旧版维护日志读取。
- 已通过 GitHub Actions：8 项 Installer Core 安全/兼容性检查全部通过（有效包、篡改、未登记文件、旧日志、错误可信摘要、路径穿越、符号链接、非法事务状态）；跨平台 CLI 构建通过；Windows x64 Host 构建通过。
- 尚待：接入实际发布签名验证；将真实 Worker 2.0.5 包及历史维护日志加入回归样本；与 PowerShell Status/VerifyOnly 做逐项差异测试。
- 注意：当前包验证只有在传入独立可信的 release.json SHA-256 时才建立清单信任链；它不验证发布者签名，也不允许据此执行安装/升级。

### Phase 3：首装（Windows 原生适配开发中）
- 已新增 `WindowsServiceManager`：通过 SCM 原生 API 创建/启动/停止/删除服务；首次注册拒绝覆盖已存在的服务。
- 服务注册策略已编码：LocalService、自动启动、延迟启动、Unrestricted Service SID、失败恢复动作（60 秒/300 秒重启）及非崩溃失败标志。
- 已新增 `WindowsDirectoryAcl`：SYSTEM/Administrators 完全控制；服务 SID 对程序目录只读执行、对数据目录 Modify；关闭 ACL 继承并拒绝重解析点路径。
- 当前仍是独立适配器，不会被 status/verify 命令调用；Windows x64 CI 编译通过，但尚未串接首装事务，也没有在真实 Windows VM 上改动服务或 ACL。
- 下一步：加入 SCM 状态轮询/等待与删除回滚、安装目录允许根校验、首装事务协调器、失败现场保留；然后在 Windows CI/干净 VM 验证离线安装与重复运行幂等性。

### Phase 4：升级与恢复
- 迁移完整事务状态机、快照、崩溃恢复及 NewFactsPossible 语义。
- 对每个持久化边界注入进程终止，验证可恢复行为。
- 旧版 Worker 升级兼容性单独验收。

### Phase 5：发布切换
- Inno Setup 改为调用 C# 安装器。
- Worker/安装器 self-contained。
- 新旧入口并行一个发布周期；验收后才将 PowerShell 标记为 legacy。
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

本轮增加的 Windows 原生类：
- `src/Installer/CRS.Installer.Windows/Services/WindowsServiceManager.cs`
- `src/Installer/CRS.Installer.Windows/Security/WindowsDirectoryAcl.cs`

这些类尚未接入任何生产命令，也未更改现有 PowerShell/Inno Setup 安装入口。SCM 的创建、服务身份与 ACL 策略已编码，但在 Windows CI 构建和隔离 VM 验收前，不应视为可用于生产部署。
