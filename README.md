# 小财牛

**财富有数，投资有度**

小财牛（工程标识 CRSTool）是面向个人的 Windows 本地投资分析与税务辅助工具，覆盖券商数据导入、交易与 FIFO 成本核对、税额辅助计算、投资绩效，以及独立后台的公开市场研究。计算与预警不代表税务申报或投资建议；程序不自动报税、不执行交易。

## 下载与安装

| 组件 | GitHub 发行 | 运行要求 |
| --- | --- | --- |
| WPF 桌面 1.0.3（无签名） | [Windows x64 安装程序](https://github.com/sword0880/CRSTool/releases/download/desktop-v1.0.3/CRS-Desktop-Setup-x64.exe) · [ZIP](https://github.com/sword0880/CRSTool/releases/download/desktop-v1.0.3/CRS.Desktop.Wpf-1.0.3-win-x64.zip) · [SHA-256 清单](https://github.com/sword0880/CRSTool/releases/download/desktop-v1.0.3/SHA256SUMS.txt) | Windows 10 build 19041 或更新版本，.NET 10 Desktop Runtime x64 |
| Windows Worker 2.0.3（无签名） | [安装程序](https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.3/CRS-Worker-Setup-x64.exe) · [一键部署包](https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.3/CRS-Worker-Windows-Deploy.zip) · [SHA-256 清单](https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.3/SHA256SUMS.txt) | Windows x64、PowerShell 7.4 或更新版本、.NET 10 x64 运行时 |
| Linux Worker 2.0.1 | [Linux x64 内部签名包](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1) | 按平台核对[安装与升级要求](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md) |

Windows Worker 2.0.3 可直接运行 `CRS-Worker-Setup-x64.exe`，按向导确认管理员提示；也可完整解压 `CRS-Worker-Windows-Deploy.zip` 后双击 `Deploy-Worker.cmd`。部署脚本校验随包归档和文件清单，并根据电脑状态首装或升级。出现 `HealthProbe` 为 `Passed` 即部署完成。WPF 1.0.2 首次安装或手动升级可运行 `CRS-Desktop-Setup-x64.exe`。下载后先核对 `SHA256SUMS.txt` 中对应文件的 SHA-256。 [Worker 部署指南](docs/deployment/WORKER_UPGRADE_AND_RECOVERY.md)

## 当前项目状态（2026-12-15）

- 技术基线包括 .NET 10、Windows WPF 桌面端以及 Windows Service 和 Linux systemd Worker。当前 main 为 WPF 1.0.3 / Worker 2.0.3 源码基线。
- Worker 更新：PR #46 已合并。新增 `WorkerUpdateService` 统一 GitHub 更新检查、异常分类、安装环境门禁、下载/安装协调及临时 ZIP 生命周期；ViewModel 只负责界面状态、命令和结果展示。
- 历史汇率复算：用户显式发起历史复算时，按复算时加载的年度汇率提供方生成新结果并关联原任务；原历史结果不被覆盖。专项测试已注入独立官方年末快照。
- 雪球观点追踪：仅跟踪指定作者，直接使用雪球时间线和原帖详情 API；按股票聚合；Google Alerts、Google RSS 和浏览器自动化不属于当前实现。
- AI：MCP / OpenAI 双入口、只读工具、模型适配及 WPF/MCP 统一附件处理代码已合并 main。MCP 当前仍是本机 loopback；远程 ChatGPT 连接、真实账号附件往返和生产部署尚未验收。
- 附件：首版仅支持 UTF-8 TXT、MD、CSV、JSON；不将原始文件或解析正文持久化到 CRS 聊天历史。
- 当前公开发行：[WPF 1.0.3](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.3) 提供无签名安装程序、ZIP 和 SHA-256 清单。Windows Worker 2.0.3 提供无签名安装程序、一键部署 ZIP 和 SHA-256 清单。Linux Worker 2.0.1 使用内部签名。Worker 2.0.3 发布流水线 [run 49244505304](https://github.com/sword0880/CRSTool/actions/runs/49244505304)。
- 当前 main 源码版本为 WPF 1.0.2、Worker 2.0.3。WPF 1.0.2 已加入解锁后检查、后台下载和 SHA-256 校验，下载完成后由用户在左下角确认安装/重启；新版安装到当前用户的版本目录并切换开始菜单快捷方式，保留旧目录。桌面发布工作流还会生成 Inno Setup per-user 安装程序 `CRS-Desktop-Setup-x64.exe`；应用内更新仍直接安装已校验 ZIP，不调用该安装器。
- WPF 当前源码支持观点追踪和国家队桌面插件独立更新，按插件 ID、宿主版本/构建、Worker 协议和共享程序集基线验证，重启后激活并在启动失败时回退；已分别发布 [国家队 2.0.1](https://github.com/sword0880/CRSTool/releases/tag/plugin-national-team-v2.0.1) 和 [雪球观察 1.0.1](https://github.com/sword0880/CRSTool/releases/tag/plugin-xueqiu-watch-v1.0.1)，各自提供 WPF 1.0.2 与 Windows Worker 2.0.3 的兼容包。雪球观察的 Worker 2.0.3 包保留数据库架构 v22，作者归档及默认作者调整需要后续 Worker 版本。Worker 插件独立打包/管理员更新脚本也已进入 main，但合并晚于 Worker 2.0.3 发行，当前 2.0.3 部署 ZIP 不包含这些新脚本。main 的后续部署包构建已纳入更新脚本；下一次 Worker 发行需提升版本号并重新打包，不能复用 `worker-v2.0.3`。
- 当前功能代码基线 `03aeeb8`（其后 main 仅有文档同步提交）尚无对应 GitHub Actions 运行记录。新桌面更新与插件更新测试已加入工作流，但在该 head 上运行并取得结果前，不把它们标记为 CI 已通过。目标机跨版本升级、独立业务金额签认和公开分发审核仍待完成；Linux Worker 应用内更新仍在计划中。 [发布验收](docs/validation/RELEASE_ACCEPTANCE.md)

## 从源码启动

环境：Windows 10（build 19041）或更新版本、.NET 10 SDK。打开 CRS.sln，选择 CRS.Desktop.Wpf，或在仓库根目录执行：

```powershell
dotnet run --project src/Desktop/CRS.Desktop.Wpf
```

首次使用需创建加密保险库并配置登录验证；已有数据库仅支持受支持的加密格式，旧明文 SQLite 不会自动迁移。认证、恢复与数据保护要求见[保险库与登录指南](docs/guides/VAULT_GUIDE.md)。

## 文档入口

- [文档中心](docs/README.md)：所有当前权威文档与专题导航。
- [当前架构](docs/architecture/CURRENT_ARCHITECTURE.md) · [架构状态](docs/architecture/ARCHITECTURE_STATUS.md) · [未关闭问题](docs/KNOWN_ISSUES.md)。
- [发布验收](docs/validation/RELEASE_ACCEPTANCE.md) · [测试命令](tests/README.md)。
- [券商导入](docs/guides/IBKR_IMPORT_GUIDE.md) · [富途导入](docs/guides/FUTU_CSHARP_IMPORT_GUIDE.md) · [设置](docs/guides/SETTINGS.md)。
- [AI Gateway / MCP 目标架构](docs/architecture/AI_GATEWAY_MCP_ARCHITECTURE.md) · [AI 双入口与附件实现状态](docs/implementation/AI_DUAL_ENTRY_POC.md)。

目录职责：src 为生产代码，tests 为测试与验收，docs 为设计、操作和证据，tools 为维护脚本。设计目标、源码实现、隔离测试、正式部署和业务验收必须分别判断，不能互相替代。
