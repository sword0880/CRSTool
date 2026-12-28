# 小财牛

**财富有数，投资有度**

小财牛（工程标识 CRSTool）是面向个人的 Windows 本地投资分析与税务辅助工具，覆盖券商数据导入、交易与 FIFO 成本核对、税额辅助计算、投资绩效，以及独立后台的公开市场研究。计算与预警不代表税务申报或投资建议；程序不自动报税、不执行交易。

## 下载与安装

从 [GitHub Releases](https://github.com/sword0880/CRSTool/releases) 选择对应组件的正式发行（不选标为 Pre-release 的版本）。桌面、Worker 和插件独立发版，请按标签和资产区分，不要仅凭页面上的「Latest」标记选择。

| 组件 | 发行标签与安装包 | 运行要求 |
| --- | --- | --- |
| 小财牛桌面（WPF） | `desktop-v*` → `CRS-Desktop-Setup-x64.exe` | Windows x64、.NET Desktop Runtime；所需版本见发行说明 |
| Windows Worker | `worker-v*` → `CRS-Worker-Setup-x64.exe`；离线/运维部署可用 `CRS-Worker-Windows-Deploy.zip` | Windows x64；安装包内含自包含 C# 安装管理器和 Worker 运行载荷，安装需要管理员权限 |
| Linux Worker | 仅选择明确包含 Linux x64 资产及配套签名/校验文件的发行；不是每个 Worker 版本都发布 Linux 包 | 按[部署指南](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md)确认系统要求及验签步骤 |

手动下载后，先按同一发行页的校验说明核对文件。SHA-256 校验只能确认文件完整性，不能替代发布者签名。使用 Windows Worker 部署 ZIP 时，完整解压后，在管理员终端按 ZIP 内 README 的命令调用 `installer\\CRS.Installer.Windows.exe deploy-archive`；不再使用旧的 `Deploy-Worker.cmd` 或 PowerShell 安装脚本。

## 更新与插件

- **桌面端：** 解锁后自动检查、下载并校验正式更新。系统安装版在工作区空闲时自动请求 Windows 管理员确认，安装成功后自动重启；取消提权或更新失败可在左下角重试。便携 ZIP 安装仍由用户确认。左下角仅显示简短状态，悬停或打开「设置 → 关于」可查看版本、下载进度、校验/安装阶段和失败原因（含可用的日志路径），也可手动检查。
- **Worker：** Windows 在「任务中心」确认升级，并按提示完成管理员授权；Linux 按[部署指南](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md)手动升级。
- **插件：** 在「插件管理 → GitHub 插件」查看可用插件和兼容要求；已启用并运行的桌面插件在登录后立即检查、之后每 15 分钟自动检查正式兼容发行，检查失败后 5 分钟重试；自动下载并校验，支持热加载的版本离开插件页面且工作区空闲后自动应用（每 30 秒尝试一次）。不支持热加载的旧版本仍须重启 WPF。手动检查仅为备用入口，新插件仍由用户选择安装。后续 Desktop 安装包和便携 ZIP 只包含宿主，国家队和雪球由用户独立安装。旧版升级前请先确认有匹配的插件包。手动下载时，可在 [GitHub Releases](https://github.com/sword0880/CRSTool/releases) 按 `plugin-national-team-v*`、`plugin-xueqiu-watch-v*` 查找独立发行。Windows Worker 服务独立于 Desktop 自动检查后台插件：启动后首次检查、每 15 分钟检查、失败每 5 分钟重试；在「任务中心 → 服务状态」显示匹配当前 Worker 版本和发行指纹前缀的增量包或基线不匹配状态。匹配的后台插件包自动下载到受保护的 `maintenance/plugin-downloads` 缓存，按发行大小和 SHA-256 核验后才原子提交，失败自动重试。
- **Worker 插件安装** 新版 Setup 注册独立的 [Windows 升级代理](src/Installer/README.md)，只升级 Worker 文件不会自动补装代理。[V2 插件包](docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#worker-plugin-bundle)按宿主核心指纹匹配，支持观点追踪和国家队连续、交替更新。旧包仍要求完整基线匹配。代理独立核对 GitHub 正式发行元数据、本机完整基线及包摘要，SHA-256 本身无法证明发布者身份。Worker 空闲后才预约安装并受控重启。未决事务先恢复。涉及数据库结构迁移时使用完整 Worker 升级包。Linux 尚未启用此功能。
- **安装诊断与恢复：** 在「任务中心 → 服务状态 → 安装与更新管理」查看 Desktop、Worker 的安装事务、版本、失败原因和可用恢复动作。恢复由对应 C# 安装器执行；涉及 Worker 回滚时，若事务可能已产生新数据，系统会禁止回滚。 Worker 首装未完成时可续作同一发行，不会调用升级回滚；载荷不完整时按提示重新运行原可信安装包。 后台插件使用独立插件恢复命令；桌面插件通过插件管理重启恢复。Desktop 机器级恢复核对原事务的载荷回执和快捷方式，无法核验时保留故障现场。正常仅保留最新 Desktop 及一个回滚版本，未完成事务和仍在使用的版本例外；后台资料清理与安装器共用安装锁。

## 项目概览

- **桌面：** 导入券商数据，核对交易和 FIFO 成本，辅助计算税额及分析投资绩效。历史任务复算生成新结果，不覆盖原记录。
- **后台：** Windows Service 和 Linux systemd Worker 执行定时采集与研究任务；国家队模块跟踪 ETF 与持股披露，雪球模块按股票整理指定作者的观点。
- **数据与 AI：** 桌面数据存放在本地加密保险库；AI 提供本机 MCP 和 OpenAI 入口。模块边界与数据流见[当前架构](docs/architecture/CURRENT_ARCHITECTURE.md)。

版本变更看[发行说明](https://github.com/sword0880/CRSTool/releases)，未发布改动看 [Pull Requests](https://github.com/sword0880/CRSTool/pulls)，部署与业务验收看[发布验收](docs/validation/RELEASE_ACCEPTANCE.md)。

## 从源码启动

环境：Windows 10（build 19041）或更新版本、.NET 10 SDK。打开 CRS.sln，选择 CRS.Desktop.Wpf，或在仓库根目录执行：

```powershell
dotnet run --project src/Desktop/CRS.Desktop.Wpf
```

首次使用需创建加密保险库并配置登录验证；已有数据库仅支持受支持的加密格式，旧明文 SQLite 不会自动迁移。认证、恢复与数据保护要求见[保险库与登录指南](docs/guides/VAULT_GUIDE.md)。

## 文档入口

- [版本升级目标架构](docs/architecture/UPDATE_ARCHITECTURE.md) · [升级整改顺序与验收条件](docs/architecture/ARCHITECTURE_REMEDIATION_PLAN.md#update-remediation) · [Windows 安装目录治理与清理整改方案](docs/architecture/INSTALLATION_DIRECTORY_CLEANUP_PLAN.md)

- [文档中心](docs/README.md)：所有当前权威文档与专题导航。
- [当前架构](docs/architecture/CURRENT_ARCHITECTURE.md) · [桌面生命周期](docs/architecture/DESKTOP_LIFECYCLE.md) · [Windows C# 安装维护架构](docs/architecture/WINDOWS_INSTALLER_REFACTOR.md) · [架构状态](docs/architecture/ARCHITECTURE_STATUS.md) · [未关闭问题](docs/KNOWN_ISSUES.md)。
- [自动版本准备与发布](docs/deployment/RELEASE_VERSION_MANAGEMENT.md) · [发布验收](docs/validation/RELEASE_ACCEPTANCE.md) · [测试命令](tests/README.md)。
- [券商导入](docs/guides/IBKR_IMPORT_GUIDE.md) · [富途导入](docs/guides/FUTU_CSHARP_IMPORT_GUIDE.md) · [设置](docs/guides/SETTINGS.md)。
- [AI Gateway / MCP 目标架构](docs/architecture/AI_GATEWAY_MCP_ARCHITECTURE.md) · [AI 双入口与附件实现状态](docs/implementation/AI_DUAL_ENTRY_POC.md)。

目录职责：src 为生产代码，tests 为测试与验收，docs 为设计、操作和证据，tools 为维护脚本。设计目标、源码实现、隔离测试、正式部署和业务验收必须分别判断，不能互相替代。
