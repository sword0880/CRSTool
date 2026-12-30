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

| 操作 | 在哪里查看 | 注意事项 |
| --- | --- | --- |
| 桌面升级 | 左下角更新状态或「设置 → 关于」 | 系统安装版在空闲时请求管理员确认，便携版需手动确认 |
| 安装桌面插件 | 「插件管理 → GitHub 插件」 | 宿主与国家队、雪球独立发行。首次使用请自行选择插件，升级前核对兼容性 |
| 检查后台更新 | 「任务中心 → 服务状态」 | Windows Worker 通过独立升级代理处理匹配的插件，Linux 按[部署指南](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md)操作 |
| 安装失败或中断 | 「任务中心 → 服务状态 → 安装与更新管理」 | 查看安装事务和可用恢复动作。保留原目录、回执和备份 |

桌面插件也可按 `plugin-national-team-v*`、`plugin-xueqiu-watch-v*` 查找正式发行。已启用的兼容插件会自动检查更新。参见[桌面插件独立打包方案](docs/architecture/DESKTOP_PLUGIN_PACKAGING_PLAN.md)、[后台插件包与版本匹配](docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#worker-plugin-bundle)和[安装器维护说明](src/Installer/README.md)。

开发机本地升级使用[本机桌面开发包](docs/implementation/DESKTOP_UI.md#桌面插件独立更新)。每次构建会用新宿主重新编译国家队和观点追踪，并在安装前后打开两个插件页面验证，无需等 GitHub 发布对应安装序号的插件。

## 项目概览

- **桌面：** 导入券商数据，核对交易和 FIFO 成本，辅助计算税额及分析投资绩效。历史任务复算生成新结果，不覆盖原记录。
- **后台：** Windows Service 和 Linux systemd Worker 执行定时采集与研究任务；国家队模块跟踪 ETF 与持股披露，雪球模块按股票整理指定作者的观点。
- **数据与 AI**　税务和交易数据使用本地加密保险库。助手聊天与插件偏好默认保存在本机，也可[配置本机 PostgreSQL 试用库](docs/guides/SETTINGS.md#工作区数据)。AI 提供本机 MCP 和 OpenAI 入口。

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
