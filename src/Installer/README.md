# CRS C# 安装管理器

Windows Worker 的安装和维护正在从 PowerShell 迁移到 C#。Inno Setup 提供安装向导、申请管理员权限、释放载荷并调用 C# 安装管理器。

## 项目

- `CRS.Installer.Core` 负责发行包验证、事务日志、安装和升级状态机及恢复策略。
- `CRS.Installer.Windows` 负责 Windows 服务管理器（SCM）、目录权限（ACL）、文件系统操作和管理员命令。Worker 通过 DPAPI 保护服务密钥。
- `CRS.Installer.Cli` 提供跨平台的只读诊断和发行包核验命令。
- `CRS.Desktop.Installer` 是独立、精简的 Windows x64 桌面安装入口，只引用共享事务核心；不包含 Worker SCM、DPAPI、插件 Runner 或服务升级依赖。

## 命令

### 查看状态和校验发行包

```powershell
CRS.Installer.Windows.exe status
CRS.Installer.Windows.exe verify <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Cli.exe verify <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Cli.exe journal <数据目录>
```

从独立可信渠道取得 `release.json` 的 SHA-256 摘要。`verify` 检查清单和文件的完整性。

### 首次安装和向导入口

```powershell
CRS.Installer.Windows.exe install <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe deploy <发行包目录> --manifest-sha256 <可信摘要>
```

`install` 校验发行包及复制后的文件，注册服务，设置目录权限，再启动 Worker 并等待健康探针通过。已有服务或程序目录时会拒绝首装。安装失败时保留程序和数据现场，事务标记为 `NeedsManualRepair`。

`deploy` 根据 SCM 注册状态选择首装或升级。重复运行已确认的版本时，它校验传入的发行包、已安装文件及服务健康。升级中断后使用 `recover` 处理已有事务。

### 升级和恢复

```powershell
CRS.Installer.Windows.exe upgrade <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe upgrade <发行包目录> --manifest-sha256 <可信摘要> --plugin-update crs.national-team
CRS.Installer.Windows.exe recover Status
CRS.Installer.Windows.exe recover RetryCandidate
CRS.Installer.Windows.exe recover RestorePrevious
CRS.Installer.Windows.exe recover ResumeConfirmed
```

升级接受有独立可信摘要的正式发行包。开发包和发布者证书校验仍由旧脚本处理。恢复依据受保护的维护日志中记录的发行指纹。写入操作需要管理员权限，使用固定的程序和数据路径，并与旧脚本共用维护锁和数据占用锁。

`RestorePrevious` 在已有快照时核对停机数据与快照是否一致。一旦 `NewFactsPossible` 为真，该命令拒绝回退。恢复操作保留现有数据库。Worker 启动时写入 `Starting` 和 `Healthy`，安装管理器核对当前程序版本及 Worker 写入的迁移回执后才提交。旧程序清理保留本次上一代程序，只清理已核验且日志已归档的更早代次。

## Visual Studio## Desktop 版本保留

机器级 Desktop 安装目录为 `%ProgramFiles%\\CRS\\Desktop\\x.y.z`。桌面启动时的版本维护和 Worker 后台资料清理遵循相同保留目标：保留最新版本及最近一个回滚版本，清理更早且可安全核验的版本。

Worker 的后台资料清理会把旧 Desktop 版本作为独立的 `DesktopVersion` 项展示文件数和容量；只有提交清理任务后才删除，并在执行前重新核对最新两个版本。正在运行或被 Windows 锁定的目录不会被强制终止或绕过锁定。



解决方案中的虚拟目录 `Installer` 包含四个安装管理器项目，源码位于 `src/Installer/`。Desktop 安装包只嵌入自包含的 `CRS.Desktop.Installer.exe`，不把 Worker 安装管理器塞进 Desktop 发布目录。

## 安装包和验收

使用 `New-WorkerWindowsDeployment.ps1 -BuildInstaller -InstallerManagerDirectory <发布目录>` 构建 C# 版向导。提供 Windows x64 自包含的安装管理器、Worker 和插件 Runner。向导将载荷解压到临时目录，调用 `deploy` 并传入内嵌的清单摘要，最后显示部署结果。

[Windows 验收工作流](../../.github/workflows/worker-upgrade-recovery-checks.yml) 在独立托管实例上并行检查 PowerShell 和 C# 两个入口。升级基线使用已发布的 2.0.5，候选使用当前提交构建的 2.0.6。C# 升级用例覆盖安装进程中断、SCM 恢复、历史 SQLCipher 执行记录、DPAPI 密钥保留、国家队数据库迁移和旧入口读取 C# 事务。

按 [Windows 安装器重构方案](../../docs/architecture/WINDOWS_INSTALLER_REFACTOR.md) 完成发布验收后，切换发行流程和旧脚本的调用方，再移除旧脚本。Desktop 首次安装和插件更新与 Worker 共用 `JsonInstallationJournal`、`InstallationStage` 和 `InstallerLog` 的持久化事务基础设施；插件数据库 Schema 迁移保留其专用数据代次日志，但统一输出到 InstallerLog。Desktop 安装包由 `Test-DesktopPackage.ps1` 审计发布目录、ZIP、Inno 输入和最终 Setup EXE 的来源与摘要。
