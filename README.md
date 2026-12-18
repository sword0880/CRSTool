# 小财牛

**财富有数，投资有度**

小财牛（工程标识 CRSTool）是面向个人的 Windows 本地投资分析与税务辅助工具，覆盖券商数据导入、交易与 FIFO 成本核对、税额辅助计算、投资绩效，以及独立后台的公开市场研究。计算与预警不代表税务申报或投资建议；程序不自动报税、不执行交易。

## 下载与安装

| 组件 | GitHub 发行 | 运行要求 |
| --- | --- | --- |
| 小财牛桌面（WPF）1.0.8，无签名 | [Windows x64 发行页](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.8)：`CRS-Desktop-Setup-x64.exe` | Windows 10 build 19041 或更新版本、.NET 10 Desktop Runtime x64 |
| Windows Worker 2.0.5，无签名 | [Windows x64 发行页](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.5)：`CRS-Worker-Setup-x64.exe` 或 `CRS-Worker-Windows-Deploy.zip` | Windows x64、系统级 PowerShell 7.4 或更新版本、.NET 10 x64 运行时 |
| Linux Worker 2.0.1，内部签名 | [Linux x64 发行页](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1) | 按[部署指南](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md)核对平台要求、证书链和发布者指纹 |

Windows 首装优先使用各自的 EXE 安装向导。桌面默认安装到 `C:\Program Files\CRS\Desktop`；Worker 安装需要管理员权限。手动下载请核对同一发行页 `SHA256SUMS.txt` 中对应文件的哈希；对无签名包，这只能校验完整性，不能证明发布者身份。使用 Worker 一键部署 ZIP 时，请完整解压后运行 `Deploy-Worker.cmd`。 [全部发行](https://github.com/sword0880/CRSTool/releases) · [Worker 部署指南](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md)

## 更新与插件

- 桌面解锁后检查并下载适用更新，在左下角确认安装；也可在「设置 → 关于」手动检查。Windows Worker 在「任务中心」确认升级，并按提示完成管理员授权。
- [桌面 1.0.8 发行页](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.8)附有与该桌面版本匹配的国家队和雪球独立插件包。也可在「插件管理 → GitHub 插件」查看兼容要求；安装桌面插件后重启生效。后台功能使用配套的 Windows Worker 2.0.5。
- 独立插件发行：[国家队 2.0.3](https://github.com/sword0880/CRSTool/releases/tag/plugin-national-team-v2.0.3) · [雪球观察 1.0.2](https://github.com/sword0880/CRSTool/releases/tag/plugin-xueqiu-watch-v1.0.2)。单独更新后台插件须匹配已安装 Worker 的发行基线；涉及数据库结构迁移时应升级完整 Worker。

## 当前项目状态（2026-12-18）

- **已发布与源码分开看：** 上方下载对应已发布版本。main 的桌面源码版本已到 1.0.9；[PR #70](https://github.com/sword0880/CRSTool/pull/70) 已将桌面版本清理纳入后台资料清理，保留最新版本和前一版。该改动不属于上方的 1.0.8 下载包；清理本地安装目录不等于删除 GitHub 发行。
- **桌面与后台：** 采用 .NET 10。WPF 独立管理锁定、身份验证、进程退出和更新重启；后台分别运行于 Windows Service 和 Linux systemd。Linux Worker 按部署指南手动安装与升级。 [桌面生命周期](docs/architecture/DESKTOP_LIFECYCLE.md)
- **雪球观点追踪：** 跟踪指定作者并按股票聚合；1.0.8 支持预览并批量导入 Excel 作者名单，内置原帖浏览器可隐藏导航和左右栏。数据采集直接使用雪球时间线和原帖详情，不依赖 Google Alerts、RSS 或浏览器自动化。
- **历史复算与 AI：** 历史任务显式复算会生成新结果，不覆盖原记录。AI 支持本机 MCP / OpenAI 双入口和只读工具；附件支持 UTF-8 TXT、MD、CSV、JSON，不把原件或解析正文写入聊天历史。远程 MCP 与生产部署未完成验收。
- **验收边界：** GitHub 上有可下载的发行包，不代表目标机升级恢复、独立业务金额签认或公开分发审核已通过。 [发布验收](docs/validation/RELEASE_ACCEPTANCE.md)

## 从源码启动

环境：Windows 10（build 19041）或更新版本、.NET 10 SDK。打开 CRS.sln，选择 CRS.Desktop.Wpf，或在仓库根目录执行：

```powershell
dotnet run --project src/Desktop/CRS.Desktop.Wpf
```

首次使用需创建加密保险库并配置登录验证；已有数据库仅支持受支持的加密格式，旧明文 SQLite 不会自动迁移。认证、恢复与数据保护要求见[保险库与登录指南](docs/guides/VAULT_GUIDE.md)。

## 文档入口

- [文档中心](docs/README.md)：所有当前权威文档与专题导航。
- [当前架构](docs/architecture/CURRENT_ARCHITECTURE.md) · [桌面生命周期](docs/architecture/DESKTOP_LIFECYCLE.md) · [架构状态](docs/architecture/ARCHITECTURE_STATUS.md) · [未关闭问题](docs/KNOWN_ISSUES.md)。
- [发布验收](docs/validation/RELEASE_ACCEPTANCE.md) · [测试命令](tests/README.md)。
- [券商导入](docs/guides/IBKR_IMPORT_GUIDE.md) · [富途导入](docs/guides/FUTU_CSHARP_IMPORT_GUIDE.md) · [设置](docs/guides/SETTINGS.md)。
- [AI Gateway / MCP 目标架构](docs/architecture/AI_GATEWAY_MCP_ARCHITECTURE.md) · [AI 双入口与附件实现状态](docs/implementation/AI_DUAL_ENTRY_POC.md)。

目录职责：src 为生产代码，tests 为测试与验收，docs 为设计、操作和证据，tools 为维护脚本。设计目标、源码实现、隔离测试、正式部署和业务验收必须分别判断，不能互相替代。
