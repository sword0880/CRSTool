# 当前问题与验收缺口

> 本文件是当前待办、优先级、关闭条件和证据入口。架构任务定义仍以[架构整改主计划](architecture/ARCHITECTURE_REMEDIATION_PLAN.md)为准，核心业务详细实施与验收见[核心业务整改计划](implementation/CORE_BUSINESS_REMEDIATION_PLAN.md)。下文历史记录须结合当前源码和对应验收回执，不作为现行版本表。

## 当前开发队列（2026-12-31 确认）

以 main `0e03fe6f` 和当日实际验证为制定依据。已批准先收束核心业务、发布恢复，再扩展投资研究。每个任务以源码、测试、实际目标环境或独立业务复核的适用证据关闭；在旧记录中显示「待办」不代表新代码尚未实现，应先核对最新进展。按阶段交付，不并行重复开发；核心功能优先于全面重构和纯外观变更。

| 顺序 / 编号 | 优先级 | 当前可执行工作及验收条件 |
| --- | --- | --- |
| 0 / DEV-CRS-09 | P0（用户新增，发布阻断） | Desktop 发布在全解决方案 Release Build 失败：`WorkerUpgradeJournal.cs:122` `CS0234 CRS.Update.RunnerRestartGuard`（Linux Service）。已确认 Desktop workflow 执行 `dotnet build CRS.sln -c Release --no-restore -m:1`；Linux csproj 链入 `Deployment/*.cs`，而 Windows Service csproj 专属链接 `RunnerRestartGuard.cs`，该实现只读取 Windows `PendingFileRenameOperations` 注册表路径。正确修复是把 Windows 专属检查保持在 Windows 条件编译或清晰平台边界内（如确认 `WINDOWS` 编译符号适用后用 `#if WINDOWS`），Linux 不能直接调用注册表，也不应添加假的安全检查、放宽门禁或移除 Windows 检查。保持在 Windows 打开存储/标记新事实前失败即阻断、可安全回滚；验证 Windows 与 Linux Worker 独立 Release Build、完整 CRS.sln Release build、升级/回滚及平台专项测试与 CI，核实精确候选提交。优先修复此编译阻断再继续其他开发；不触发额外正式发布。失败[原始注解](https://github.com/sword0880/CRSTool/commit/aa07d1971a6bda1ea0bf1241cf7c9875effcc118#annotation_125647103051)。 |
| 1 / DEV-CRS-01 | P1（原中断项） | 价值红利选股的雪球观点批量汇总与按需原文。只展示有提及的股票，保留作者去重、截止日及异常/零提及区别；验证港股 205 只规模的请求数、筛选和完整导出，不重复已完成代码。 |
| 2 / DEV-CRS-02 | P1（用户新增） | 任务中心 → 服务计划，每页显示 50 个任务。当前初次及续页 `GetJobs` 未指定页大小，协议默认 10，命令上限 10；同步调整 GetJobs 专属上限、桌面请求、分页/游标和兼容旧 Worker 的明确降级（不要放宽所有命令的上限）。区分虚拟维护行与 Worker 计划，使用 50 个实际显示任务的清晰口径；验证 0/49/50/51/100+、首末页、刷新、选择、暂停/恢复/运行按钮以及无重复漏项、旧版响应与帧大小。 |
| 3 / DEV-CRS-03 | P1（用户新增，先诊断） | 排查 `crs.equity-research` 大量暂停项。源码 `EquityResearchBackgroundEntry.DescribeJobs` 将 7 个可排程任务默认关停且 RequiresPlanCreation=true，10 年全量仅手工。区分初始默认禁用、用户暂停、临时退避/权限错误、尚未创建、手动专用和任务不可用；通过正式 Worker 的只读 GetJobs/GetPluginPlanOptions、任务历史与计划修订核实本机实际状态。列出应该自动、依赖/前置条件与继续手工的计划，说明频率、预算和失败恢复；显示暂停原因或提示，保留已有用户选择，不批量启用、不给缺失权限任务自动重试、不擅自运行曾触发安全告警的核验。 |
| 4 / DEV-CRS-04 | P1（用户新增） | 清理不必要的 Markdown 文件及重复、过时内容。先盘点现有文档、链接、构建/发布/测试脚本引用，明确唯一有效入口，合并冗余并删除已确认无用途的文档。保留 README、安装与恢复指南、现行规范、当前待办、重要验收证据、许可证及不可替代的决策记录；必要历史可由 Git 历史追溯，勿删除仍依赖的内容。同步修正索引与内部链接，检查断链和 CI 引用。README 保持版本无关，避免每次发版手工更新。 |
| 5 / DEV-CRS-05 | P1（用户新增） | 插件管理 → GitHub 插件：列表参照同页「已安装」表格的视觉与交互设计。复用现有表格控件、主题资源、列对齐、行高、留白、分隔线、状态标签和操作按钮；合理展示名称、版本、状态及安装/更新动作，保留现有功能、查询和兼容性判断。验证不同 DPI/窗口宽度、滚动、长名称、空/加载/错误、悬停/选中/禁用态，运行 WPF 并以实机截图对比「已安装」，不要仅以编译通过代替视觉验收。 |
| 6 / DEV-CRS-06 | P1（用户新增） | Desktop 每次重新启动，输入密码验证成功后主窗口显示在屏幕中央，修复当前偏移问题。先查启动、登录窗口与主窗口创建/显示时序、尺寸测量和位置还原；以登录窗口所在显示器的可用工作区为准，在主窗口最终正常尺寸确定后居中，考虑多屏、不同 DPI、任务栏和屏幕变更，避免明显跳动或超出可用区域。保持用户登录认证及锁定/解锁生命周期，不把启动居中误扩展到普通运行中解锁、切换页面或自动更新的其他流程；测试关闭重开、不同窗口尺寸及多屏/缩放，实际验证主界面位置。 |
| 7 / DEV-CRS-07 | P1（用户新增，隐私） | 投资账户页面每次进入时，金额可见性默认为关闭（小眼睛闭合）；只在用户主动点击眼睛时显示，再点击立即全部隐藏。复用统一的金额遮罩状态，覆盖账户总资产、净值、现金余额、市值、买入成本、盈亏、费用、金额表格、图表标签及提示等所有实际货币金额，避免加载或切换时瞬间暴露原值；名称、日期等非敏感字段保留正常展示；按现有投资账户规范继续遮罩已有受保护的数量、占比、提示、辅助功能文本和复制内容，不因本需求缩小隐私保护范围。隐藏用统一占位符而非伪造为零。离开再进入默认关闭，不持久化上次显示金额的状态；不改变原始数据、计算、权限或既有导出规则。验收首次进入、主动切换、离开重入、刷新、账户切换与数据异步加载、空值等场景，实际检查界面。 |
| 8 / DEV-CRS-08 | P1（用户新增，概览工作台） | 将 Desktop 概览从报税单模块扩展为 CRS 总览。首版保持轻量：顶部展示数据更新/待处理状态与默认关闭的金额隐私控制；主体将投资账户（可确认净资产、现金、市值/持仓数、账户数、估值截至时间及币种、缺口）与报税（现有年度、资料完整性、待核/计算与导出状态）并列，投资绩效展示可验证的年初至今收益率及正式口径和区间，必要时显示暂无数据。下方紧凑待处理队列汇总账号同步失败/缺失汇率、税务待核、Worker 任务异常，提供跳转原页面；可选研究插件仅在已安装且有现成有效摘要时按需展示（不装插件也能正常运行）。复用已有应用用例/只读投影与缓存，避免重复取数、主动同步或跨账号/数据域重复累计；不同币种/快照时间不可直接合计，部分覆盖明确标记，正式税务/绩效口径彼此独立。金额、已有受保护字段及提示均采用同一安全遮罩策略，默认隐藏。统一 WPF 表格/卡片、主题、栅格和字级，避免堆砌大图表。验证无账户、部分/过期数据、锁定及重入、插件缺席、跳转、缩放并实机截图对比；完整资产走势图等额外功能仅在数据可靠且有价值时再规划。 |
| 9 / DEV-CRS-10 | P1（用户新增，侧栏交互） | 观点追踪 → 标的追踪、组合追踪，两页的左侧列表/筛选面板展开、收起样式统一参照用户提供的 GitHub Files 两态截图：展开态左上角为紧凑的面板收起图标按钮，右侧紧邻标题，下方保留原筛选/搜索/列表，侧栏与右侧正文以细分隔线区分；收起态仅保留可发现的同一面板展开图标（随状态调整方向），隐藏侧栏正文并让主内容真正占用释放的宽度，不留大块空白。采用现有 WPF 图标资源、浅色悬停/选中背景、工具提示、可访问名称、键盘焦点、适量留白和统一间距；如实有通知再使用蓝点，不仿无意义装饰。优先复用 CRS 已有侧栏折叠控件/样式，两个页面共享实现；保留筛选、选中标的/组合及滚动状态，切换不重复加载或改变采集逻辑。验收两态、来回切换、两页切换、窄窗口/不同 DPI、长标题、键盘操作与实际 WPF 截图。 |
| 10 / ARCH-104、P1-03、P1-08 | P0 | 核心业务第 5–7 阶段：复用已通过的独立金额基准及核心 CI，对真实账单、期初成本、公司行动、费用、币种、税款、现金及证券转仓进行逐账户核对；缺独立依据或签认时明确阻断，不将合成测试当实账验收。参见 [核心整改](implementation/CORE_BUSINESS_REMEDIATION_PLAN.md)、[实账核验](validation/REAL_SAMPLE_PROGRESS.md)、[绩效验收](validation/PERFORMANCE_ACCEPTANCE.md)。 |
| 11 / ARCH-101、102、206、207、301、302 | P0 | 收闭发布/修复/灾备：正式 Desktop、Worker、独立插件的精确基线与最终候选验收；旧预装宿主升级保留用户选择、数据和回退；ServiceKey、联合备份、跨机恢复和实际运行诊断。参见[独立打包](architecture/DESKTOP_PLUGIN_PACKAGING_PLAN.md)、[发布验收](validation/RELEASE_ACCEPTANCE.md)、[Runner 复盘](validation/WORKER_RUNNER_RESTART_20261231.md)。 |
| 12 / IAC-01～07 | P1 | 完善投资账户中心：Futu 与 IBKR Flex 只读报告、同区间持仓/现金/成交及费用、独立真实对账、账户身份/转仓去重、净值与来源覆盖；行情授权与账户权限分离。不自动交易。参见[账户中心设计](modules/INVESTMENT_ACCOUNT_CENTER_DESIGN.md)。 |
| 13 / W7～W8 | P1 | 价值红利选股：港股 H8–H15 真实字段及规则核对、年报公告原件证据与人工复核、时点正确与样本外验证。缺数据不能冒充通过。参见[选股架构与工作分解](modules/VALUE_DIVIDEND_SCREENING_ARCHITECTURE.md)。 |
| 14 / ARCH-103、209 | P1 | 雪球观点、组合、国家队与市场研究：大规模采集/增量回补、共享预算、来源覆盖、可追溯的原件、失败状态及日常负载验收。 |
| 15 / 后置路线 | P2 | SQLite/SQLCipher 默认保持，PostgreSQL 真实数据切换和联合备份在隔离验收后决策；Linux/远程 Worker、AI、大规模界面重构不抢占核心验收资源。参见[存储抽象](architecture/DATABASE_PORTABILITY.md)。 |

**更新规则：** 每个完成项补日期、实际代码/测试证据、部署或验收边界；未决数据、权限、实机或人工依据标记为待核，不以重复开发替代证据。不得将同一未完工作在多个任务中重复派发。新增需求在本队列追加，完成后迁到本文件「最近关闭问题」，不另建滚动主计划。

## 历史问题基线（2026-12-17）

> 下列原始问题记录保留当时的版本与证据，仅用作追溯；当前发行版本请核对 GitHub Releases 和目标环境，避免把历史版本信息当作现状。

## P0 — 阻止公开产品放行

| 编号 | 当前问题 | 关闭条件 / 证据入口 |
| --- | --- | --- |
| P0-01 / ARCH-101 | 程序代次、数据代次与 Schema 升级/恢复的完整生产闭环仍需实机验证。 | 覆盖真实 Windows SCM 安装、升级、卸载、重装、各插件 Schema、进程强杀、断电和磁盘满；不得静默回退新事实。见 [Worker 升级与恢复](deployment/WORKER_UPGRADE_AND_RECOVERY.md)。 |
| P0-02 / ARCH-102 | ServiceKey 跨机器/服务身份灾备恢复尚未形成完整生产闭环。 | 完成可信授权导出、目标身份重封装、全库只读验证、显式激活及两台干净 Windows 机器演练。见 [ServiceKey 恢复设计](architecture/WORKER_SERVICE_KEY_RECOVERY.md)。 |
| P0-03 / ARCH-103 | NationalTeam 市场监控数据覆盖与发布就绪仍未达标。 | 重新核验官方日历、ETF 250 日历史、连续 20 日、报告原件/修订、具名持仓和来源许可；2026-10-31 的 11/24、0/24、66 行 NeedsReview、0 行已核验持仓仅是历史快照。 |
| P0-04 / ARCH-104 | 税务金额独立正确性验收未完成。 | 建立独立 Golden Dataset，覆盖公司行动、费用、币种、FIFO、结转和边界案例；完成独立人工金额签认。见 [税务规则规范](specifications/tax/README.md)、[真实样本进展](validation/REAL_SAMPLE_PROGRESS.md)。 |

## P1 — 业务验收与运行可靠性

| 编号 | 当前问题 | 关闭条件 / 证据入口 |
| --- | --- | --- |

| P1-02 | [Windows Worker 2.0.4 无签名发行](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.4)已提供安装程序、一键部署 ZIP、无签名载荷和 SHA-256 清单；本分支准备 2.0.5，尚未发布。[Linux Worker 2.0.1 内部签名发行](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1)继续使用现有签名包。 | 发布并验证 2.0.5 后，补齐目标机升级回执。按平台核对版本、发布包 SHA-256/签名边界、服务健康、插件状态、数据保全与恢复。隔离 Runner 发布成功不替代生产目标机验收。 |
| P1-03 | 投资绩效缺少独立真实金额对账。 | 补齐真实期初净值、价格、现金流/转仓和原币逐项容差，独立核对 TWR/XIRR。见 [绩效验收](validation/PERFORMANCE_ACCEPTANCE.md)。 |
| P1-04 / SEC-09 | 公开版安全发布门槛未关闭。 | 完成生产签名、依赖许可证/NOTICE、隐私告知、发行包敏感扫描、真实跨设备恢复和离线安全验收。见 [安全规范](specifications/security/README.md)。 |
| P1-05 | AI 双入口已进入 main，但远程连接和生产安全边界未验收。 | 完成目标账号/地区策略核验、远程 HTTPS 或 Secure MCP Tunnel、真实 ChatGPT 工具调用、撤权、服务账户/ACL、审计归档与备份恢复；附件 fileParams 必须真实账号端到端通过。见 [AI 架构](architecture/AI_GATEWAY_MCP_ARCHITECTURE.md) 和 [AI 实施记录](implementation/AI_DUAL_ENTRY_POC.md)。 |
| P1-06 | AI 附件首版格式和多用户边界有限。 | 当前只支持 UTF-8 TXT/MD/CSV/JSON；PDF/DOCX/XLSX/OCR 需单独做资源和安全审查；多用户部署前需用户级身份、独立会话所有权和撤权。 |
| P1-07 / ARCH-207 | 每插件 Runner 与结果未知终态闭环已进入 main 并通过自动化 CI；仍未完成正式 Worker 安装、真实 Windows SCM 生命周期和 OS 权限隔离。独立进程不等于安全沙箱。 | 取得新 head 的正式安装回执；完成启动/升级/卸载、SCM 生命周期、服务身份、独立 ACL、密钥边界和网络隔离评审。当前最新 WPF CI [run 45927491641](https://github.com/sword0880/CRSTool/actions/runs/45927491641) 的插件监督步骤通过；旧版专项证据见 [Runner run 43422999954](https://github.com/sword0880/CRSTool/actions/runs/43422999954) 和 [Worker upgrade run 43423000041](https://github.com/sword0880/CRSTool/actions/runs/43423000041)。正式安装和 SCM 生命周期仍须独立验收。见 [插件进程隔离](architecture/WORKER_PLUGIN_PROCESS_ISOLATION.md)。 |
| P1-08 / ARCH-208 | 券商不可变来源事实仍未形成完整、可跨版本复核的税务/绩效事实账本。 | 完成 IBKR/FUTU 原件与解析版本追溯、类型化事实、Tax/Performance 独立投影差异、幂等重导入及独立真实 Golden 样本；不得把版本字段通过等同于金额正确性验收。见 [券商来源事实](architecture/BROKER_SOURCE_FACTS.md)。 |
| P1-09 / ARCH-209 | 宿主共享来源预算已接入并通过有限隔离负载，但跨日负载、真实 Worker 部署/源站恢复和物理故障仍未验收。 | 提供多插件共享限流、429/403 冷却、跨日排队/重试、真实服务重启和源站恢复证据；同时完成查询竞争与维护排空的容量测量。见 [共享来源预算](architecture/SHARED_SOURCE_BUDGETS.md)、[查询性能](implementation/QUERY_PERFORMANCE.md)。 |
| P1-10 | WPF 1.0.4 无签名版已发布，包含 GitHub 自动检查/下载、用户确认安装、版本目录并存和开始菜单切换；本分支准备 WPF 1.0.5，尚未发布。Linux Worker 的应用内更新待实现。 | 发布 1.0.5 后，在目标机跨版本验证下载、SHA-256、安装确认、启动、快捷方式、插件、保险库和旧数据；演练旧版启动。签名发行另核对发布证书。见[发行计划](specifications/RELEASE_PLAN.md#81-github-更新接入)。 |
| P1-11 | 国家队 2.0.2、雪球观察 1.0.1 已有独立 Release；当前 main 相对这两次发行均包含插件代码变更。本分支将候选版本提升至国家队 2.0.3、雪球观察 1.0.2，并准备 WPF 1.0.5 / Worker 2.0.5 配套包，尚未发布。Worker 2.0.5 完整包应包含更新后的后台插件及通用维护脚本。 | 分别构建桌面与 Worker 插件包，核对目标 WPF/Worker 基线、共享程序集、包哈希、启动页验证和失败回退；Worker 2.0.4 存量升级包须在隔离 Windows Worker 上验证 `-VerifyOnly`、维护窗口、恢复与数据不变。若插件存储迁移无法证明兼容，改由 Worker 2.0.5 完整升级承载，不发布独立 Worker 插件增量。不得把插件更新描述为热更新或任意第三方插件商店。 |
| P1-12 / DESKTOP-LIFECYCLE | WPF 锁定、认证、退出和更新重启已由独立状态机管理，专项测试已接入 Windows CI；尚未核验新 head 的实际 CI 成功回执，也未完成真实 Windows 锁屏/注销、RDP 断连重连、休眠恢复及更新重启实机验收。 | 核验 Windows CI 中 `--automatic-lock-checks` 与 `--desktop-lifecycle-checks` 两项结果；在目标 Windows 设备覆盖重复/并发会话事件、锁定中认证、取消认证、RDP 断连重连、休眠恢复、更新失败回退和进程退出清理。见 [桌面生命周期架构](architecture/DESKTOP_LIFECYCLE.md) 与 [架构状态](architecture/ARCHITECTURE_STATUS.md)。 |

## 最近关闭问题

| 编号 | 关闭日期 | 关闭事项 | 证据 |
| --- | --- | --- | --- |
| P1-01 | 2026-11-13 | Runner 崩溃后的结果未知命令此前被通用失败策略退回 Pending/RetryDeferred，导致持久终态测试超时；现已将 `RunnerOutcomeUnknown` 设为不可自动重试的持久 Failed 终态，并保留检查点、原命令回执和失败通知。 | PR #38 已合并；[WPF 完整工作流 79/79 通过](https://github.com/sword0880/CRSTool/actions/runs/43422999898)，其中 step 35、38、42 通过。普通失败三次重试和已知 I/O 失败退避仍通过。 |
| DEV-01 | 2026-11-27 | Worker 更新架构门禁修复：新增 `WorkerUpdateService` 统一 GitHub 更新检查、异常分类、安装环境检查、安装协调和临时包清理；ViewModel 仅保留界面状态、命令与结果展示。 | PR #46 已合并；[Windows CI run 45927491641](https://github.com/sword0880/CRSTool/actions/runs/45927491641) 的 Release Build、Worker 更新专项和 `Verify-Architecture.ps1` 均通过。 |
| TEST-01 | 2026-11-27 | 历史汇率复算测试夹具修正：向显式历史复算注入与旧兼容汇率不同的官方年末快照，验证新结果关联原任务、汇率差异可比较，且不覆盖原历史结果。 | PR #46 已合并；[Windows CI run 45927491641](https://github.com/sword0880/CRSTool/actions/runs/45927491641) 的原子导入与历史复算专项通过。测试快照为合成夹具，不代表实际官方报价。 |

## 反方检查

- 代码已合并 ≠ 已部署。
- 编译通过 ≠ 全部测试通过。
- 单项专项通过 ≠ 完整工作流通过。
- Worker 进程健康 ≠ 金融资料完整。
- ETF 份额变化 ≠ 国家队真实交易。
- AI 能读取公开数据 ≠ AI 可读取个人税务/绩效数据。
- 文件解析成功 ≠ 文件内容可信；附件始终是不可信输入。
- 测试夹具、合成数据和研究副本不能替代正式原件与独立业务签认。

整改任务编号、执行顺序和通用验收要求见 [架构整改计划](architecture/ARCHITECTURE_REMEDIATION_PLAN.md)。发布判断见 [发布验收](validation/RELEASE_ACCEPTANCE.md)。
