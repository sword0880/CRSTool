# 小财牛

**财富有数，投资有度**

小财牛（工程标识 CRSTool）是面向个人的 Windows 本地投资分析与税务辅助工具，覆盖券商数据导入、交易与 FIFO 成本核对、税额辅助计算、投资绩效，以及独立后台的公开市场研究。计算与预警不代表税务申报或投资建议；程序不自动报税、不执行交易。

## 下载与安装

| 组件 | GitHub 发行 | 运行要求 |
| --- | --- | --- |
| WPF 桌面 1.0.4（无签名） | [Windows x64 安装程序](https://github.com/sword0880/CRSTool/releases/download/desktop-v1.0.4/CRS-Desktop-Setup-x64.exe) · [ZIP](https://github.com/sword0880/CRSTool/releases/download/desktop-v1.0.4/CRS.Desktop.Wpf-1.0.4-win-x64.zip) · [SHA-256 清单](https://github.com/sword0880/CRSTool/releases/download/desktop-v1.0.4/SHA256SUMS.txt) | Windows 10 build 19041 或更新版本，.NET 10 Desktop Runtime x64 |
| Windows Worker 2.0.4（无签名） | [安装程序](https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.4/CRS-Worker-Setup-x64.exe) · [一键部署包](https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.4/CRS-Worker-Windows-Deploy.zip) · [SHA-256 清单](https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.4/SHA256SUMS.txt) | Windows x64、PowerShell 7.4 或更新版本、.NET 10 x64 运行时 |
| Linux Worker 2.0.1 | [Linux x64 内部签名包](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1) | 按平台核对[安装与升级要求](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md) |

WPF 首次安装或手动升级使用 `CRS-Desktop-Setup-x64.exe`，Windows Worker 使用 `CRS-Worker-Setup-x64.exe`。手动下载后先核对 `SHA256SUMS.txt` 中对应文件的 SHA-256。使用一键部署包时，完整解压后双击 `Deploy-Worker.cmd`，部署脚本会校验文件并确认服务健康。 [Worker 部署指南](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md)

## 当前项目状态（2026-12-17）

- 技术基线包括 .NET 10、Windows WPF 桌面端以及 Windows Service 和 Linux systemd Worker。当前 main 发行基线为 WPF 1.0.4 / Worker 2.0.4；本次版本准备分支将源码版本提升至 WPF 1.0.5 / Worker 2.0.5，尚未发布。
- Worker 更新：PR #46 已合并。新增 `WorkerUpdateService` 统一 GitHub 更新检查、异常分类、安装环境门禁、下载/安装协调及临时 ZIP 生命周期；ViewModel 只负责界面状态、命令和结果展示。
- 历史汇率复算：用户显式发起历史复算时，按复算时加载的年度汇率提供方生成新结果并关联原任务；原历史结果不被覆盖。专项测试已注入独立官方年末快照。
- 雪球观点追踪：仅跟踪指定作者，直接使用雪球时间线和原帖详情 API；按股票聚合；Google Alerts、Google RSS 和浏览器自动化不属于当前实现。
- AI：MCP / OpenAI 双入口、只读工具、模型适配及 WPF/MCP 统一附件处理代码已合并 main。MCP 当前仍是本机 loopback；远程 ChatGPT 连接、真实账号附件往返和生产部署尚未验收。
- 附件：首版仅支持 UTF-8 TXT、MD、CSV、JSON；不将原始文件或解析正文持久化到 CRS 聊天历史。
- WPF 桌面生命周期重构 PR #57 已合并：锁定、身份验证、进程退出与更新重启由独立状态机管理；重复 Windows 会话/电源事件只允许一次锁定转换。专项测试已接入 Windows CI，仍需核验实际 CI 回执和实机锁屏/RDP 场景。架构说明见 [桌面生命周期](docs/architecture/DESKTOP_LIFECYCLE.md)。
- WPF 1.0.4 解锁后自动检查并下载适用更新。桌面应用在左下角确认安装，Windows Worker 在任务中心确认后通过管理员安装向导升级。
- [国家队 2.0.2](https://github.com/sword0880/CRSTool/releases/tag/plugin-national-team-v2.0.2) 和 [雪球观察 1.0.1](https://github.com/sword0880/CRSTool/releases/tag/plugin-xueqiu-watch-v1.0.1) 是当前已发布插件版本，兼容 WPF 1.0.4 / Worker 2.0.4。本次源码包含两款插件的新功能与修复，候选版本分别为国家队 2.0.3、雪球观察 1.0.2，需随本轮发行独立打包。已启用的桌面插件自动下载，重启 WPF 后激活，启动失败时回退。Worker 整包包含后台插件，独立更新后台插件可使用随包维护脚本。
- 目标机跨版本升级、独立业务金额签认和公开分发审核仍需完成。Linux Worker 应用内更新仍在计划中。 [发布验收](docs/validation/RELEASE_ACCEPTANCE.md)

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
