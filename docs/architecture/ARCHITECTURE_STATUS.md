# 当前架构状态

> 状态快照：2026-12-15。当前功能代码基线为 `03aeeb8fa8d1f06ccabb747edaf96747162395d4`；其后 main 的提交仅同步文档，不改变该代码基线。历史证据保留在 Git 提交和专项验证文档中。

## 1. 仓库与近期合并

- 当前分支为 main。最新公开发行基线为 WPF 1.0.1（提交 `f129825`，无签名 ZIP）、Windows Worker 2.0.3（提交 `43b0ce8`，无签名安装程序/部署 ZIP）和 Linux Worker 2.0.1（提交 `7b91ff0`，内部签名）。[桌面发行](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.1) · [Windows Worker 发行](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.3) · [Linux Worker 发行](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1)。当前 main 的 WPF 项目版本为 1.0.2，尚未发布。
- WPF 1.0.2 源码的 `DesktopUpdateService` 在解锁后检查 `desktop-v*` 正式发行、后台下载并核验 `SHA256SUMS.txt`、GitHub 资产摘要和包长度；下载完成后由用户在左下角确认安装/重启。新版并存安装到 `%LOCALAPPDATA%\CRSTool\DesktopVersions\<版本>`，切换开始菜单快捷方式并保留旧程序目录。无签名发行依赖指定 GitHub 仓库的 HTTPS 与 SHA-256；签名发行还需独立核验发布者证书。已发布的 1.0.1 仍是手动下载 ZIP，1.0.2 尚未发布。目标机跨版本验收见[问题清单](../KNOWN_ISSUES.md)。
- Windows Worker 2.0.3 已发行 Inno Setup 安装程序和一键部署 ZIP；安装向导仍调用现有部署脚本，首装、升级、数据快照、恢复和健康检查沿用 Worker 维护流程。[部署指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)
- WPF 桌面插件支持独立官方发行通道：`DesktopPluginReleaseService` 负责发现/下载，`DesktopPluginUpdateStore` 按宿主版本与构建保存候选和版本选择，`PackageVerifier` 与 `PluginRuntime` 在下次启动时核验包、共享程序集和页面；确认启动成功后才提交新版本，失败时回到上一可用版本。当前通道为 `plugin-xueqiu-watch-v*` 和 `plugin-national-team-v*`；尚未核实这两个通道已有独立 Release 资产。
- Worker 插件独立发行有 `New-WorkerPluginRelease.ps1`、`New-XueqiuWorkerPluginRelease.ps1` 和管理员更新脚本，当前 main 固定支持雪球/国家队两个插件 ID；它是 Worker 维护窗口内的独立升级，不是 WPF 客户端自动更新，也不是热更新。当前 Worker 2.0.3 部署包早于这组通用脚本，未包含 `Update-WorkerPlugin.ps1` / `Update-XueqiuWorkerPlugin.ps1`；main 的 `New-WorkerWindowsDeployment.ps1` 已把它们纳入后续部署包构建。
- 雪球原帖的内置浏览器由观点追踪 WPF 插件提供。WebView2 SDK 随桌面插件打包，网页会话使用当前 Windows 用户的 CRS 浏览器资料目录。桌面插件在原帖文档开始加载时注入隐藏站点导航的样式。[雪球观点追踪设计](../modules/XUEQIU_OPINION_TRACKING_DESIGN.md#3-页面交互)
- PR #34：助手截图、输入区和导航体验优化，已合并。
- PR #35：WPF/MCP 统一附件支持，已合并。
- PR #36：同步 AI Gateway、MCP 和附件文档状态，已合并；该 PR 仅修改 Markdown。
- PR #37：项目文档合并与精简，已合并；保留兼容入口和历史追溯。
- PR #38：修复 Runner 结果未知自动重试风险，已合并；普通失败三次重试策略保持不变。
- PR #46：Worker 更新职责收敛及历史复算测试修正，已合并。新增 `WorkerUpdateService`，并在 `Verify-Architecture.ps1` 中建立 ViewModel 不得直接访问网络、安装器和临时包的架构门禁。
- 2026-12-15 main 新增 WPF 自动下载/确认安装、官方桌面插件独立更新及对应测试入口；桌面项目版本为 1.0.2。当前功能代码基线 `03aeeb8` 没有对应 Actions 运行记录，工作流已加入的 `--desktop-release-checks`、`--desktop-plugin-update-checks` 和包加载检查仍须在该 head 实际运行后才能标记为 CI 通过。
- PR #46 head `1088ae428312ac9f5601f7a6e4cb9c35d7633069` 与 main 合并提交 `3497e22fbc3f660af73d2a02b4d3eb377d2095c4` 的 Git Tree SHA 均为 `b9197d5a0877e53e73e30c1c73187afda7e63c2b`。
- AI 只读查询与 Gateway 基础分别经 PR #31、#32、#33 合并。当前代码结构见 [当前架构](CURRENT_ARCHITECTURE.md)。

## 2. AI 当前实现状态

| 能力 | 已进入 main | 尚未验收/限制 |
| --- | --- | --- |
| 双入口只读工具 | MCP 与 OpenAI 适配器共享工具契约、查询、授权和审计；当前公开研究工具为 ETF overview、coverage | 不代表所有目标工具均已开放；当前 Worker 部署是否包含对应 AI 专用管道须单独核验 |
| Gateway | 本机 Windows 身份、授权/撤销、受限 Worker 管道、两阶段审计和本地审计文件实现 | 正式生产安装、审计留存/备份恢复、跨用户身份体系及长期负载未完整验收 |
| MCP | Streamable HTTP、Bearer 认证；当前监听 127.0.0.1:8765/mcp | ChatGPT 不支持直接连接 loopback；远程 HTTPS/Tunnel、真实账号连通和撤权演练未验收 |
| 模型适配 | WPF 助手、Responses API 入口及已接入的供应商适配代码 | 真实供应商账号、地区/数据跨境合规、费用预算和生产密钥管理须按部署环境验收 |
| 附件 | WPF/MCP 共用解析器、文件限制、内存会话和 MCP openai/fileParams 适配 | 真实 ChatGPT 上传/下载端到端未验收；只支持 UTF-8 TXT/MD/CSV/JSON |
| 隐私 | 原始附件和解析正文不写入 CRS 聊天历史、临时文件或日志 | ChatGPT 侧文件保留由 ChatGPT 自身数据控制管理，CRS 无法删除其云端原件 |

附件具体规则、命令和测试见 [AI 双入口与附件实现](../implementation/AI_DUAL_ENTRY_POC.md#ai-附件处理)。

### 最近 CI 证据

PR #46 已于 2026-11-27 合并。最新 Windows 工作流针对 PR head `1088ae428312ac9f5601f7a6e4cb9c35d7633069` 运行；该 head 与 main 合并提交的 Git Tree SHA 相同。

- WPF UI 完整工作流 [run 45927491641](https://github.com/sword0880/CRSTool/actions/runs/45927491641)：**79/79 步骤通过**，包含 Release Build、Worker 更新发现与下载完整性、税务/绩效原子导入、雪球 API/回补/原帖/迁移、官方年度汇率读取与旧 JSON 迁移、AI/MCP 附件、架构依赖及 Worker 插件监督等检查。
- Worker 更新专项覆盖统一状态、发行跨页排序、403/429 Atom 信息回退但不授予安装权限、SHA-256 校验、环境门禁、取消、超时、安装失败分类和临时 ZIP 清理。
- 历史复算专项通过独立注入的 2025 年官方年末快照，验证显式复算创建关联原任务的新结果，并能识别汇率条件差异；注入值属于测试夹具，不是实际官方汇率。
- `Verify-Architecture.ps1` 已增加 Worker 更新边界检查：ViewModel 不得直接访问网络、HTTP 状态、安装器或临时安装包；相应职责必须由 `WorkerUpdateService` 承担。
- 旧工作流 [WPF run 43422999898](https://github.com/sword0880/CRSTool/actions/runs/43422999898)、[Worker PluginRunner run 43422999954](https://github.com/sword0880/CRSTool/actions/runs/43422999954)、[Worker upgrade run 43423000041](https://github.com/sword0880/CRSTool/actions/runs/43423000041) 是 2026-11-13 代码基线的历史专项证据，不替代最新代码树验证或正式服务安装回执。
- `RunnerOutcomeUnknown` 仍作为持久 `Failed` 终态处理，不自动重放；普通可重试失败仍保留最多三次重试。自动化通过不等于真实 SCM 安装、OS 权限隔离或灾备验收完成。

以上证明的是 PR #46 对应源码树的自动化验证；不证明正式 Worker 服务已升级或生产业务验收已完成。

## 3. Worker 与 NationalTeam 最近可确认状态

**重要：以下正式运行数据最后确认于 2026-10-31，不是 2026-11-27 的实时检查。** main 在其后继续合并代码，但没有在本次文档核对中取得新的正式 Worker 安装回执。

- main 已将每插件 `CRS.Worker.PluginRunner` 接入 Worker Service 组合根，通过 `IsolatedPluginSession` 运行受信插件；这是源码状态，不代表已安装服务已更新。最后记录的正式 Worker 代次为 c84d1bf74522495fa91a4cf4ce3a272b，2026-10-31 19:58:15 Committed；当时 PID 42984 / Running / Auto / LocalService。此信息只能作为最后已知基线。
- 当时完成新旧程序、6051 份快照、原密钥摘要、7 项计划、24 只 ETF 配置、29 条股票投影和 10 条旧执行的保全核对。
- ETF 资料完整性仍不满足发布：最近记录 24 只中 11 只达到 250 个有效交易日，连续 20 日通过为 0/24；报告原件和修订审核仍有缺口。
- 具名 ETF 披露：当时已登记原件中存在 66 行 NeedsReview；已核验具名持仓为 0 行，实际持仓未知。NotDisclosed 不等于零持仓或清仓。
- 510050 的 2025 年报原请求仍为 Pending/RetryDeferred；研究副本解析不能替代正式原件登记和审核。
- 行业 PE、NAV、市场周期、广度和联合退出研究均有独立功能，但真实历史覆盖、时间点一致性、样本外有效性和完整金融验收未关闭。

详细机制与证据分别见 [NationalTeam 模块架构](../implementation/NATIONAL_TEAM_ARCHITECTURE.md)、[ETF 证据](../implementation/NATIONAL_TEAM_EVIDENCE.md)、[股票持仓](../implementation/NATIONAL_TEAM_EQUITY.md)、[市场研究](../implementation/NATIONAL_TEAM_MARKET_RESEARCH.md)。

## 4. 发布与主要风险

- Windows Worker 2.0.2 已发行无签名一键部署包。WPF 1.0.0 和 Linux Worker 2.0.1 已发行内部签名包。公开产品放行为 `ReleaseApproved=false`。 [发布验收](../validation/RELEASE_ACCEPTANCE.md)
- 税务计算独立 Golden Dataset、独立人工金额签认和完整真实案例复核仍未完成。
- 投资绩效的真实期初净值、价格、现金流/转仓完整性及独立金额对账仍未通过。
- Worker 程序代次/Schema 升级、ServiceKey 跨机器/服务身份恢复、生产签名、断电/磁盘满和真实安装生命周期仍有未关闭门槛。
- Linux x64 试运行候选已在隔离 Ubuntu 验证首装、事务升级、合成冷备恢复与测试通知。Worker 2.0.1 已具备正式内部签名资产，真实来源与通知、跨机接管及计划互斥仍待目标环境验证。 [Linux Worker 验证](../validation/WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#共用-linux-x64-试运行候选)
- PR #46 的 WPF CI 已通过插件监督与持久执行专项。Windows Worker 2.0.2 仍需目标机的 SCM 生命周期、OS 权限隔离和灾备演练的实机回执。
- NationalTeam 的真实来源覆盖、ETF 披露审核、具名持仓、市场周期样本外验证和正式通知仍未完成。
- AI 外部连接、ChatGPT 真实 fileParams、生产 Gateway/Worker 配套部署、用户级身份和数据外发审查仍未完成。

当前可执行事项和关闭条件见 [问题清单](../KNOWN_ISSUES.md)；发布门槛见 [发布验收](../validation/RELEASE_ACCEPTANCE.md)。


## 2026-12-17 — WPF 桌面生命周期重构

- PR #57 已合并：新增 `DesktopLifecycle` 状态机，将 Starting、Locked、Authenticating、Active、Locking、Exiting、Updating 明确区分。
- 锁定与退出分离：锁定只销毁工作区和业务会话；进程级组合根、系统事件订阅和更新服务保留到进程退出。
- 认证与窗口关闭分离：认证取消回到 Locked；工作区在 Locking 阶段关闭不再隐式结束进程。
- 更新重启单独进入 Updating；仅该状态可在 OnExit 启动已暂存桌面程序。
- 数据库恢复与 Windows 会话锁定共用状态门禁，避免模态窗口重复关闭及工作区重复创建。
- PR #58 已合并生命周期架构基准文档；本轮文档同步补齐当前架构、项目结构、保险库指南、认证、Windows Hello、锁定中断、桌面 UI 和导航入口。

**验证边界：** `DesktopLifecycleChecks` 与既有 `AutomaticLockChecks` 已加入 Windows WPF CI 工作流入口；当前尚未取得并核验该新 head 对应的实际 CI 成功回执。真实 Windows 锁屏/注销、RDP 断连重连、休眠恢复、Hello 设备与桌面更新重启仍需实机验收。不能将代码合并或测试入口存在描述为发布验收通过。
