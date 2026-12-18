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

正式 Windows Worker 构建选择自包含发行和 C# 向导。完整 Worker ZIP、离线部署 ZIP 和向导载荷都排除 PowerShell 文件。构建脚本仍用于打包、验收和历史发行兼容。Desktop、Worker 和插件复用 `CRS.Installer.Core` 的清单、事务或日志组件；桌面系统安装程序和 Worker 管理器各自处理访问权限、启动与恢复。

## Windows 维护入口

管理版 Inno 安装完成后，C# 管理器位于 `%ProgramFiles%\CRS\WorkerInstaller`。桌面检查到签名 Worker ZIP 时，会请求管理员授权，由该管理器校验 ZIP、机器发布者策略、分离签名、版本和桌面协议，再执行服务升级。通过向导分发的 Worker 更新直接启动对应的向导。

```powershell
CRS.Installer.Windows.exe deploy-archive <Worker ZIP> --archive-sha256 <可信摘要>
CRS.Installer.Windows.exe plugin-archive <插件 ZIP> --archive-sha256 <可信摘要> --plugin crs.national-team
CRS.Installer.Windows.exe cold-enter --manifest-sha256 <已安装发行的可信摘要>
CRS.Installer.Windows.exe cold-resume --manifest-sha256 <已安装发行的可信摘要>
CRS.Installer.Windows.exe uninstall
```

`deploy-archive` 和 `plugin-archive` 支持 `--verify-only true`。管理员直接从部署 ZIP 运行完整部署时，可加 `--register-manager true`，注册与向导相同的系统管理器。冷恢复沿用受保护的停写标记。卸载保留 `ProgramData\CRS\Background` 中的数据与密钥，仍有未决维护事务或冷恢复标记时拒绝执行。

## 安装目录和事务目录

| 路径（相对于 `%ProgramFiles%\CRS`） | 用途 |
| --- | --- |
| `Desktop\<版本>` | 已验证的桌面版本；开始菜单指向当前版本 |
| `Background` | Worker 活动程序；SCM 固定指向该目录 |
| `WorkerInstaller` | 供向导、桌面签名更新和 Worker 插件维护使用的管理器 |
| `Maintenance\Desktop\<事务 ID>\staged` | 桌面系统安装的候选程序 |
| `Maintenance\Background\<事务 ID>\staged、previous、failed` | Worker 候选、上一代和失败程序 |
| `Maintenance\WorkerInstaller\<事务 ID>` | 管理器自身替换时的暂存和上一代 |

支持 `programLayoutProtocol=1` 的 Worker 发行会在日志中记录新布局。旧候选和已有日志继续识别原来的 `Background.stage-*`、`Background.previous-*` 和 `Background.failed-*`。快照仍在受保护的 `%ProgramData%\CRS\Background\maintenance`。Desktop 和 Worker 分别按快捷方式和健康探针确认提交。

离线测试步骤和证据要求见 [Windows 11 离线验收](../../docs/validation/WINDOWS_11_OFFLINE_INSTALLER.md)。
