# Desktop 界面验收

## 雪球作者查名请求合并

在添加作者窗口，输入有效主页后点击“重新查询昵称”，账号框失焦先结束等待并发起查询，按钮随后取消并重发。隔离后台在修复前收到 2 次请求。现在正在查名时按 Enter 或点击重查沿用当前请求，变更账号仍取消旧请求，完成后可主动重试。

Release 构建雪球前端与 WPF 验收项目后，运行 `CRS.Tests.Wpf --watch-nickname <雪球前端程序集>`。3 组通过。无效或重复账号不发请求，失焦紧接点击仅发 1 次。换账号清除旧自动昵称，保留手填，清空可重查。模拟计划不可用后可重试，等待中手填不被迟到结果覆盖，后续新账号独立查询。

使用不激活的 WPF 窗口、路由事件及独立命名管道，只模拟作者动态计划的查名响应。未保存作者、未连接真实服务或访问雪球。在线昵称、实体键盘和读屏仍待核验。

## 成交对账切换遮罩

2027-01-02，隔离应用数据和临时目录，运行 Release `CRS.Tests.Wpf --settlement-mask <输出目录>`。从主窗口进入投资账户，读取仓库合成 IBKR 样例的两笔成交，选中成交对账第二行。修复前通过 UIA 切换金额显示即丢失选择。现在仅在切换遮罩时按源集合位置选回重新格式化的新行，账户或筛选变化不沿用原明细。

[1040×700 实窗](desktop-ui/settlement-mask/settlement-hidden-1040.png)及 1280×800 均为 144 DPI。[记录](desktop-ui/settlement-mask/verification.txt)覆盖冻结两列、禁用表格复制、先显示再隐藏金额和费用、核对依据同步遮罩、入口名称、筛选为空时清除依据和离页重新遮罩。未连接真实券商、导入私人原件或写入保险库。

## 当前任务刷新与等待时间

2027-01-02，Release `CRS.Tests.Wpf --task-activity-window <输出目录>`，以合成命名管道加载正式任务中心，窗口不主动激活。[1040×700](desktop-ui/task-refresh/tasks-1040.png) 和 [1280×800](desktop-ui/task-refresh/tasks-1280.png) 均为 144 DPI。[实窗记录](desktop-ui/task-refresh/verification.txt)核对共享刷新图标、原命令、Tab 可达属性、UIA 名称与调用、32 DIP 命中范围及忙碌禁用提示。失败保留上次快照，通过同一按钮重试，空结果清除旧记录。

刷新与摘要共用一行。窄窗进展列显示来源冷却或访问额度的等待时间，到期未收到新阶段时提示待确认。分开核对业务阶段回报和插件通信，检查 UTC 输入跨北京零点后的宿主采样、重试时刻、表格冻结和行虚拟化。`--task-activity-checks` 20 项、`--task-center-refresh-checks` 3 项、`--task-button-checks` 35 项通过。未触发实际采集、清理或修改计划，真实长任务和辅助功能实测待验。

## 助手入口状态和逻辑焦点

2027-01-02，Release `CRS.Tests.Wpf --assistant-windows <输出目录>`，隔离应用数据和临时目录，测试模型与历史均为合成。修复前从历史继续对话后，入口仍报告“打开或收起小财牛助手”，提示仅为“小财牛助手”。修复后检查 [1040×700 展开](desktop-ui/assistant-toggle/open-1040.png) 和 [收起](desktop-ui/assistant-toggle/closed-1040.png)，另测 1280×800。两档实窗均为 144 DPI。

[测试记录](desktop-ui/assistant-toggle/verification.txt)覆盖从历史恢复、UIA Invoke 开关、图标和可访问名称同步、提示、Tab 可达属性、输入框与入口逻辑焦点、同轮快速开关、锁定隐藏、附件及取消。窗口不主动激活，浮窗沿用手动迁移。尚未验证实体键盘、真实置顶窗关闭回焦、Narrator、系统高对比及物理跨屏。未调用在线模型。

## 顶栏插件菜单前台复验

2027-01-02 晚，基于 `149a25c5` 的 Release 测试宿主，使用独立的应用数据目录、临时目录和合成插件，不连接正式后台。在可取得焦点的 Windows 前台运行一次 `--plugin-menu-focus <输出目录>`，退出码 0，[18 项记录](desktop-ui/plugin-focus-20270102/verification.txt)均通过，`FocusVerification=Verified`。此前同日未保持展开的现象在本次未复现，未修改产品代码或断言。

- [1040 DIP](desktop-ui/plugin-focus-20270102/header-native-1040.png) 和 [1280 DIP](desktop-ui/plugin-focus-20270102/header-native-1280.png) 均检查客户区命中、首次展开、向下键、分类切换、目的地、Esc 回焦及快速切换，另检查拖动区和离开页面后的清理。截图记录收起后的焦点，展开过程见日志。
- 展开走自动化接口，按键走 WPF 路由事件。现场单屏，Narrator 未运行。物理键鼠全流程、读屏、系统高对比度和物理跨屏仍待验。

## 1.0.54 本机预览

2027-01-02，安装前为 1.0.53。以 `003d0ed6` 工作树构建，含本轮已在本机回归的安装器核心日志读取改动。使用 `New-LocalDesktopCandidate.ps1` 重建已有三个前端插件并校验宿主、协议及摘要。未变更源码发行版本、Worker 服务或后台插件。

安装回执 Committed，安装包 SHA-256 为 `F9F3AC8987F343DC152C67A4DDCD92C9A117F97267BCC7E9B1AC607FD4206E2C`。新旧两代各 143 个文件均与对应回执匹配。开始菜单和 1.0.54 桌面入口指向新版，保留 1.0.53 原入口。候选及安装目录的插件导航冒烟检查通过。从新版桌面入口启动，按进程路径和管道属主确认登录窗已渲染。未代用户解锁或核对真实业务页面，未正式发布。

## 概览最新币种快照

2027-01-02，Release 版 CRS.Tests.Wpf 运行 `--dashboard-snapshots <截图目录>`。正式主窗口 1040×700，发送 96、120、144 DPI 消息。七个合成账户中六户有有效金额，四个币种分别显示最近日末，美元只合计同日两户并注明另一户日期较早，未来记录排除。按实际日期显示距今天数，零值与缺失分开。切换税务年度、刷新及离开后重入核对遮罩。未接入真实账户，实账与物理跨屏仍待核。

[默认遮罩](desktop-ui/performance-assistant/dashboard-latest-dpi-96.png) · [合成金额展开](desktop-ui/performance-assistant/dashboard-revealed.png)

## 绩效子页与明细

2027-01-02，Release 版 CRS.Tests.Wpf 运行 `--performance-tabs <截图目录>`。正式 PerformancePage 承载在非激活测试窗口，六个子页依次切换，使用合成资料。852×540 和 1120×680 为测试宿主尺寸。窄窗发送 96、120、144 DPI 消息并核对实际布局，结束时回到初始缩放。已修正 150% 桌面重复检查 144 而遗漏 96 的问题。

- 账户汇总检查最新金额默认遮罩、展开账户明细。绩效页和汇总页的刷新图标保留命令、32 DIP 命中区域、名称及提示。检查[净值对比](desktop-ui/performance-assistant/PerformanceChartsView-dpi-96.png)子页签空态和补录展开后的输入项名称与最后一项。未执行联网更新或补录。
- [原币资产](desktop-ui/performance-assistant/PerformanceExposureView-dpi-96.png)、[资金流与异常](desktop-ui/performance-assistant/PerformanceFlowsView-dpi-96.png)、[绩效历史](desktop-ui/performance-assistant/PerformanceHistoryView-dpi-96.png)各表 100 行。核对只读、虚拟化、冻结身份列、完整提示、末行末列、长负金额右对齐、缺失报告金额和锁定清理。原资金流事件表受修订区挤压，仅剩 48 DIP。表单独立滚动后两张表均至少 75 DIP，核对按钮可滚入视口。
- 复跑 `--performance-component-preview`、`--plugin-management-preview` 和默认 WPF 回归。插件管理实际窗口宽度为 1040、1280、约 1297 DIP，第三档受当前屏幕限制。图表实际数据和键盘全流程另验。

## 助手与动态菜单

2027-01-02 追加同名附件回归。原来五个移除按钮都叫「移除此附件」。现在 32 DIP 按钮使用序号和已展示的文件名作为提示与可访问名称。两份合成文本同名、目录和内容不同。用 WPF 自动化节点读取各按钮名称，按实际 ID 检查命令参数，核对请求中禁用、取消后恢复；重新停靠后经 UIA Invoke 移除第二份，第一份和其他三份保持原顺序，余下按钮重新编号。未使用系统读屏软件。

2027-01-02，运行 `--assistant-windows <截图目录>`。1040×700 主窗检查[聊天历史](desktop-ui/performance-assistant/history-dpi-96.png)、失效会话禁用、无匹配提示、继续对话和停靠。使用内存模拟模型与记录、生成的图片和五份合成文本。未发送网络请求、截取桌面或删除记录。

- 470×650 浮窗和 410×380 最小浮窗。原长草稿叠加图片及附件时发送按钮底部达到 626 DIP，面板只有 341 DIP。现固定输入及操作区，预览单独滚动。最小浮窗和主窗均核对三档 DPI 消息。[草稿](desktop-ui/performance-assistant/draft-dpi-96.png)保留附件数量和截图标记，滚到最后一个附件后，[请求进度与取消](desktop-ui/performance-assistant/pending.png)仍可见。取消恢复编辑，重新停靠保留附件，锁定清空输入、预览和记录。
- 使用正式浮窗工厂，验证默认置顶、所有者和任务栏属性后，在显示前取消置顶与激活。测试手动迁移同一面板。动态创建的[折叠导航菜单行](desktop-ui/performance-assistant/navigation-rows.png)单独挂载，核对当前项与勾选。未模拟系统级前台交互，实际置顶切换、原生菜单捕获与 Esc 回焦、读屏、系统高对比及物理跨屏仍待验。

## 市场研究页面与查询取消

2027-01-02 在 Windows 上使用 Release 构建的 CRS.Tests.Wpf。下列三节均用合成资料、非激活 WPF 窗口和内容区截图。缩放检查向独立窗口发送 120、144、96 DPI 消息并核对实际变换与布局。未更新安装版，未接入生产 Worker。

- 运行 `--research-pages <CRS.Plugins.NationalTeamWatch.dll 路径> <截图目录>`。在 1040×640 加载机构直接持股及方向、南向、行业估值、指数、退出预警、联合退出、板块研究、市场周期、市场宽度和市场活跃度知识共 11 个视图。检查初始或取消后的布局及可见按钮横向边界。使用只读模拟接口，未加载真实明细、提交采集或验证管理权限组合。
- [南向](desktop-ui/research-dialogs/Southbound-dpi-96.png)、行业估值和[指数](desktop-ui/research-dialogs/IndexResearch-dpi-96.png)原先空闲仍能点击取消，南向还会清空图表。取消现在只在忙碌时可用。每页连续两次开始查询、取消等待并检查查询重新可用。南向空态只保留一份取消提示。
- [1280×800 共享分类菜单](desktop-ui/research-dialogs/research-navigation.png)选中分类改用工作区蓝色，展开、按下和焦点使用配套资源。两组模拟路由验证移出和放回顶栏、分类选中、页面创建失败后路径与选中项一致。复跑 `--button-roles` 的共享按钮状态和 ETF 双页签。1040/1280 前台首次展开、方向键和 Esc 仍待验。

## 雪球市场分区与原帖

- 运行 `--watch-surfaces <CRS.Plugins.XueqiuWatch.Wpf.dll 路径> <截图目录>` 和已有 `--watch-panes` 回归。[股票分区](desktop-ui/research-dialogs/stocks-dpi-96.png)实测 460×480，100 个长名称、五位提及计数，检查虚拟化、可访问名称、追加去重、末页和空态。刷新后在隐藏能力撤销或原行已移除时，旧菜单点击不再发出隐藏事件。选中标识改蓝色，加载更多使用次要按钮。
- [原帖窗口](desktop-ui/research-dialogs/cancelled-browser-dpi-96.png)实测 420×300，后退与刷新使用中性样式。会话已取消时显示明确提示并保持操作禁用，初始化过程增加取消检查。追加 [32 DIP 导航图标](desktop-ui/research-dialogs/navigation-dpi-96.png)，核对禁用提示、可访问名称和 96、120、144 DPI 消息。另在未加载 WebView2 的窗口上模拟按钮已启用，从后台线程取消会话，核对浏览器隐藏、操作禁用、过期状态回调无法恢复旧提示。实际导航、加载过程中撤销和重试仍待验。未读取登录资料。

## 导入与工具弹窗

- 运行 `--import-dialogs <截图目录>`。用 8 个长文件名检查[重复报表](desktop-ui/research-dialogs/Identical-dpi-96.png)、部分相同和期间重叠三种默认操作、取消和按钮位置，先按内容测高再固定实测高度检查缩放。历史重算测试常用尺寸与 570×420 的[缺少原件](desktop-ui/research-dialogs/missing-dpi-96.png)和原件就绪状态。两窗均留出滚动条间隙。没有导入、重算或保存。
- [同批对比](desktop-ui/research-dialogs/comparison-dpi-96.png)在 1020×500 和 660×350 打开 100 条合成记录。冻结首列任务编号并保留完整提示，金额前移、右对齐，检查长负数的两位小数、空金额占位、行虚拟化和[末行末列](desktop-ui/research-dialogs/comparison-end.png)的多行差异。
- 运行 `--utility-dialogs <截图目录>`。[运行日志](desktop-ui/research-dialogs/log-dpi-96.png)使用独立测试管道和 90 条进度，720×500 检查只读、滚动、单一主操作、搜索与清空、取消会话自动关闭。关闭按钮支持取消语义。[截图选区](desktop-ui/research-dialogs/selection-dpi-96.png)使用生成色块，在 420×320 注入选区坐标，检查过小选区、反向越界、确认状态和尺寸变化清除选区。未捕获桌面或发送附件。
- 保险库在 480×500 使用内存模拟服务测试首次设置、[日常验证码](desktop-ui/research-dialogs/vault-daily-dpi-96.png)、Windows Hello 和[主密码恢复](desktop-ui/research-dialogs/vault-recovery-dpi-96.png)四个入口。恢复主操作、提示与背景使用共享资源。首次创建前及等待主密码时隐藏未就绪的验证区，模拟创建后验证码入口出现且仍须完成验证。检查每种状态只有一个可用蓝色主操作、日常不显示目录或主密码、锁定清除临时输入。缩放使窗口移至鼠标下方时，复现[日常验证按钮悬停](desktop-ui/research-dialogs/vault-daily-hover.png)被误判为零个主操作。现按交互状态匹配指定色，常态蓝和悬停深蓝合计必须恰好一个。截图在模拟输入前生成。没有访问真实保险库、系统认证或备份。
- 默认 WPF 回归通过。真实多屏、系统高对比度、完整键盘、读屏、真实权限和插件带数据的子状态继续待核。

## 按钮语义与市场研究

2027-01-02 复核本机 1.0.53 之后的源码。原先原生主按钮使用品牌橘红，部分财务按钮使用蓝色，Wpf.Ui 又受启动主题影响。统一到工作区操作色，保留独立风险、涨跌与品牌资源。未替换已安装客户端。

- Release 版 CRS.Tests.Wpf 运行 `--button-roles <CRS.Plugins.NationalTeamWatch.dll 路径> <截图目录>`。原生、财务与 Wpf.Ui 五种主按钮入口检查常态、悬停、按下、焦点、禁用、模拟高对比资源切换，另核对中性和危险样式。用测试注入的控件状态，不代表物理键盘或系统高对比已验。
- [ETF 监控](desktop-ui/actions/etf-dpi-96.png)在 1040×640 独立加载插件并发送 120、144、96 DPI 消息。切到[配置与来源](desktop-ui/actions/etf-configuration.png)后主操作改为保存，返回监控恢复采集主操作。使用离线模拟权限，未加载真实行情、提交任务或保存配置。
- [雪球登录](desktop-ui/actions/login-dpi-96.png)与[观点弹窗](desktop-ui/actions/opinion-dpi-96.png)使用相同蓝色，校验错误继续用红字。组合永久删除使用危险样式。检查插件管理 80 行、1040/1280/1440 宽，重跑雪球设置、编辑器和侧栏、选股、宿主设置、计划窗口和默认 WPF 回归。
- 其他市场研究页、自定义窗口、真实前台菜单焦点、系统高对比、读屏、跨屏和真实权限组合继续待验。未执行任何删除、采集、交易或正式发布。

## 雪球分类设置

2027-01-02 使用 Release 版 CRS.Tests.Wpf 运行 `--watch-settings <CRS.Plugins.XueqiuWatch.Wpf.dll 路径> <截图目录>`。在真实设置窗预置分类缓存、使用已取消的编辑器会话和独立测试文件。780×540，120、144、96 DPI 消息。

- 登录更新时间和接口暂停截止时间统一转换到北京时间。合成 UTC 12 月 31 日 17:20 显示为次年 1 月 1 日 01:20。检查密码框可访问名称与关闭清空，未提交凭据。
- 原帖浏览器保存至测试目录后改选项，不再沿用上次成功提示。采集间隔无效时本地阻止保存，恢复默认再改值后提示待保存。分类切换保留草稿。
- 合成作者 1000 人、港股 50 条检查内嵌清单可见与虚拟化。未更改真实名单、股票、计划或网络配置。真实后台读写与完整键盘待验。

## 选股读取失败与恢复

2027-01-02 用 Release 版 CRS.Tests.Wpf 运行 `--screening-window <CRS.Plugins.EquityResearch.Wpf.dll 路径> <截图目录>`。独立加载正式选股插件，注入只读合成回复。

- [后台维护](desktop-ui/screening/maintenance-dpi-96.png)时原先会误报暂无影子组合。现在提示尚未读取，保留刷新，禁用筛选和导出。1040×640 实窗发送 120、144、96 DPI 消息。
- 恢复后[确认为空](desktop-ui/screening/empty.png)的 A 股筛选记录另行提示。1280×800 保留组合页签切换港股，重测维护和恢复。前段只收到 5 次 QueryPlugin 读取。

同日追加合成批次，继续使用上述入口。模拟回复经实际 ScreeningClient 和分页命令读取，后台每次最多返回 50 行，前台每页最多 250 行。未连接真实后台或提交真实任务。

- 1280×800 [205 只单页](desktop-ui/screening/feedback-single.png)只保留计数。820×540 [A 股多页](desktop-ui/screening/feedback-pages-dpi-96.png)和[港股](desktop-ui/screening/feedback-hk.png)的说明在左，计数及导航在右。两市场覆盖 0、205、501 只，A 股走到第 501 只后返回中间页。核对首尾禁用、按钮 32 DIP、名称、提示、可聚焦属性及表格边界。蓝色文字主操作分别提交原有的 A 股筛选和港股同步筛选任务，市场选择与入选数取消橙红强调。
- [规则与参数](desktop-ui/screening/feedback-rules-dpi-96.png)默认折叠，展开后原单位及阈值仍用原格式化函数。未知参数保留键值。切换市场验证重新折叠、版本和港股说明。窄窗分页和规则表发送 96、120、144 DPI 消息，展开参数后规则表仍至少 84 DIP 高。
- [观点说明与权限拒绝](desktop-ui/screening/feedback-voice-denied.png)同时可见，信息按钮含完整提示和 UIA 帮助文字，点击可收起。[恢复为空](desktop-ui/screening/feedback-voice.png)保留查询区间和未见提及提示。另运行 CRS.Tests.EquityResearch.Wpf 的 68 项检查，含任务路由与权限、旧清单保留、导出和取消。
- 追加[观点表格与 Esc 返回](desktop-ui/screening/voice-return-dpi-96.png)。两只合成港股中先选第一行，从第二行的「查看观点」按钮触发 Enter，原先会误开第一行。现优先按键来源行，表格本身收到 Enter 时仍使用选中项。Esc 返回保留选中项，快速返回取消明细读取。窗口未激活时不主动请求焦点。名称、作者数与操作三个按钮的提示和可访问名称标明证券，人数按钮同时读出人数。
- 120 DPI 下实测原行高 30.4 DIP，按钮从 0.8 DIP 开始，高 32 DIP，底部越界。现自动行高且至少 36 DIP。820×540 窗口发送 96、120、144 DPI 消息，逐项核对三个按钮未越界。复跑选股插件 68 项检查通过。
- 本轮按键使用 WPF 路由事件。真实前台 Tab 顺序与 Esc 回焦、系统读屏、物理跨屏、高对比度、真实后台和证据卡实窗仍待核。

## 雪球编辑器与作者选择

2027-01-02 使用 Release 版 CRS.Tests.Wpf 的 `--watch-editors <CRS.Plugins.XueqiuWatch.Wpf.dll 路径> <截图目录>`。正式编辑器在独立 STA 窗口加载，合成数据、已取消会话，未提交业务写入。较高表单压缩至 420 DIP，发送 120、144、96 DPI 消息。

- [观点](desktop-ui/watch/editor-opinion.png)原本取消按钮位于约 830 DIP，视口仅 389 DIP。现在表单单独滚动，首尾均检查取消及反馈可见。缺少作者、[组合代码为空](desktop-ui/watch/editor-portfolio.png)触发本地校验。核对[作者账号只读](desktop-ui/watch/editor-author.png)、[分组](desktop-ui/watch/editor-group.png)、原帖空状态及[长正文只读](desktop-ui/watch/editor-read.png)。另用 `--watch-panes` 复核归档不可编辑。
- [作者选择](desktop-ui/watch/editor-picker.png)最小 480×380。1000 人虚拟化，筛选至 500 人，无匹配禁选，清空搜索恢复。向分组及取消控件派发 Enter 预览事件，原先会误入提交路径，现仅搜索和名单处理选人快捷键。未使用物理键盘或真实昵称，作者名单主面板、实际保存和外部原帖仍待验。

## 雪球采集状态和最近消息

2027-01-02 用 Release 版 CRS.Tests.Wpf 运行 `--watch-coverage <CRS.Plugins.XueqiuWatch.Wpf.dll 路径> <截图目录>`。独立加载插件，使用已取消的会话和合成快照。实窗不激活，渲染内容区，向本窗口发送 120、144、96 DPI 消息。

- 采集状态窗 1060×690 和 780×480。最小窗口 96 DPI 下[原作者表格](desktop-ui/watch/author-before.png)高度为 0，组合表格仅 4.6 DIP。状态按钮改成等宽单行，长提示和选中详情独立滚动，冻结身份列。相同数据下[作者表格](desktop-ui/watch/author-dpi-96.png)恢复到约 148 DIP，[组合表格](desktop-ui/watch/portfolio-dpi-96.png)恢复到 163 DIP。
- 三档均检查两行完整可见、首列冻结、行列虚拟化及上下页按钮状态。另测超长反馈仍可滚动、滚到第 50 行末列和点击已暂停按钮切换筛选。未验证真实后台刷新、请求翻页和断线恢复。
- [最近消息](desktop-ui/watch/recent-dpi-96.png)在 1040×600 默认今天，手选近7天后缩至 640×600，三档检查日期保留、长片段收起再展开、50 条消息虚拟化。未请求原帖、写入观点或核验真实昵称。
- 作者名单、13 项预读调度和 WPF 默认回归通过。物理跨屏、系统高对比度、完整键盘、读屏和宿主插件菜单焦点待验。

## 雪球组合预览导入断线恢复

Release 构建雪球前端和 WPF 验收项目后，在具有隔离管理管道权限的 Windows 会话运行 `CRS.Tests.Wpf --portfolio-import-recovery <雪球前端程序集>`。使用独立命名管道和内存目录，在“组合管理”已解析的预览表中放入两行合成数据，点击“导入勾选项”。第二行写入后、回包前关停测试管道，原窗口只保留第二行待重试。重建管道后再次点击，第二行已存在。修复前只统计最后一次提交，显示新增 0 条，漏发同步请求。

修复后同一批次跨重试累计已确认结果。取消、换批或权限撤销清空本批状态。四组断管回归通过，提交顺序都是第一行、第二行、第二行。

| 恢复条件 | 验证结果 |
| --- | --- |
| 正常回执 | 新增 1、已有 1，目录共 2 项，隔离后台收到 1 次同步请求 |
| 恢复时同步受限 | 保留两项结果，显示受限，同步 0 次 |
| 撤销权限 | 清空预览与管理列表，提示权限不足，同步 0 次 |
| 同步命令回包前再次断管 | 保留新增、已有计数并提示同步未确认，仅收到 1 次请求 |

只覆盖同一 WPF 窗口内的局部恢复，未启动真实计划、读取 Cookie、保存真实组合或自动开启跟踪。未覆盖真实在线大名单、客户端跨进程重启和真实双插件热更新。

## 雪球组合管理与侧栏

2027-01-02 用 Release 版 CRS.Tests.Wpf 运行 `--watch-panes <CRS.Plugins.XueqiuWatch.Wpf.dll 路径> <截图目录>`。插件独立加载，窗口使用合成数据和已取消会话，不连接真实账户或提交跟踪操作。

- [组合管理多选](desktop-ui/watch/mixed-selection-dpi-96.png)在 780×540 选中暂停与预览各一项。原摘要在 120 DPI 需要约 209 DIP，只有 142 DIP。移至标题行后，在 120、144、96 DPI 消息下均可完整读到已选 2、可跟踪 1。回执更新保留多选，跟踪后不能重复确认，筛选后不再操作隐藏项。
- 10、100、1000 行保留虚拟化，可滚到第 1000 行。780×540、1040×780、1200×900 的表格高度分别为 185、425、545 DIP。标的和组合侧栏在 1100×720 收放后保留筛选、宽度及可访问名称，另生成 640 宽窄版快照。
- `--xueqiu-author-list-checks` 与 `--xueqiu-read-pacer` 通过。其他设置分类、完整键盘、实际读屏、高对比度、跨屏及宿主顶栏焦点仍待验。

## 存储验证日志和模型设置

2027-01-02 复用下方 `--settings-ui`，正式设置窗口使用隔离模型。最小尺寸 860×640，向测试窗口发送 120、144、96 DPI 消息，核对关键操作可滚入视口和缩放后位置。

- [数据库与备份](desktop-ui/settings-tasks/storage-dpi-96.png)原先选择器贴底时切换到 150% 有约 3 DIP 越界。改用共享卡片内边距后按原 BringIntoView 流程通过。未执行数据库备份或恢复。
- [登录与验证](desktop-ui/settings-tasks/security-dpi-96.png)核对主密码和验证码控件名称、密码语义、32 轮模拟切换与锁定清空。未更改实际登录方式。
- [日志](desktop-ui/settings-tasks/logging-dpi-96.png)用内存配置模拟从 14 天保存到 30 天，再输入 365 天，核对未保存提示和当前生效值分开显示。
- [存储维护](desktop-ui/settings-tasks/cleanup-dpi-96.png)展开安装包策略，未预览时执行按钮禁用且保留操作说明。本次未读取实际清理清单、提交清理或回收文件。
- [AI 模型](desktop-ui/settings-tasks/ai-models-dpi-96.png)验证模拟供应商切换、密钥不回填、模型连接与本机工具状态独立呈现。未向提供商发消息。上述证据不覆盖真实跨屏、系统高对比度、完整键盘和读屏。

## 金融数据源和订阅设置

2027-01-02 正式子控件加载在独立 WPF 窗口，通过隔离管道返回合成内容。向本窗口发送 120、144、96 DPI 消息。

- 同花顺 620×520 在[读取不可用](desktop-ui/settings-tasks/source-unavailable-dpi-96.png)时明确启用及密钥状态未知，不能编辑、保存或测试，仍可刷新。[读取恢复](desktop-ui/settings-tasks/source-ready.png)后显示遮罩并恢复操作。再次断开时复位清除选项，离页清空输入。隔离服务只收到配置读取请求。投资账户专项另核对富途和 IBKR 入口，未验证实际券商或行情授权。
- [VPN 735×650](desktop-ui/settings-tasks/vpn-dpi-96.png)验证默认遮罩、主动查看、切页后隐藏并清空明文、合成节点加载、延迟排序和地区筛选。未访问真实订阅。真实跨屏、完整键盘、系统高对比度与读屏待核。

```powershell
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --source-window artifacts/maint-source-window
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --vpn-settings-ui artifacts/maint-source-window/vpn.png
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --investment-accounts artifacts/maint-investment-accounts
```

## 计划窗口

2027-01-02 使用独立 WPF 窗口、合成计划和隔离管道。三个最小窗口均向本进程发送 120、144、96 DPI 消息，未修改系统缩放或真实计划。

- [计划编辑](desktop-ui/plans/schedule-enabled-720.png)覆盖 720×820 和 620×600。在有 VPN 选择的[添加计划窗口](desktop-ui/plans/vpn-invalid-dpi-96.png)，旧布局把无效 Cron 原因放到首屏下方。现在固定显示校验错误和权限提示，修正后移除错误并恢复保存。测试节点来自合成计划，未刷新订阅。
- [插件计划选择](desktop-ui/plans/picker-dpi-96.png)覆盖空目录、可添加、已有计划和待接入。530×360 下待接入项不可提交，操作按钮向自动化接口提供原因。
- [维护详情](desktop-ui/plans/maintenance-dpi-96.png)用静态快照核对 720×600 和 620×500，Cron 只读、关闭按钮固定，下次执行时间可滚入视口。未提交清理。
- `--schedule-editor-checks` 通过 13 项隔离断言。真实多屏、系统高对比度、完整键盘和读屏待验。

```powershell
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --schedule-editor-ui artifacts/maint-schedule-editor-ui
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --schedule-editor-checks
```

## 文档加密设置

2027-01-02 在正式 SettingsWindow 和模拟保险库中复现保存后再次输入仍显示上次成功的问题。修复后手动编辑显示未保存，手动清空说明当前设置不变。保存操作自动清空时保留其结果。原有解锁、校验、存储和导出权限不变。

- [860×640 双输入不一致提示](desktop-ui/settings-tasks/documents-dpi-96.png)使用合成密码。核对拒绝保存、修正后清除旧错误、模拟保存生效、两个输入框清空、再次编辑和放弃草稿。锁定设置时再核对凭据清空。
- 向最小窗口发送 120、144、96 DPI 消息，检查局部反馈仍在视口、保存命令绑定和两个密码框的 UI Automation 密码属性与名称。未操作真实保险库。物理跨屏、系统高对比度、实际读屏和完整键盘流程待验。

```powershell
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --settings-ui artifacts/maint-settings-ui
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build
```

## 通知渠道设置

2027-01-02 在正式 SettingsWindow 加载隔离配置，分别检查常用窗口和最小窗口。使用下方设置测试程序的 `--settings-ui artifacts/maint-settings-ui` 复验，截图只含合成资料。

- [邮件](desktop-ui/settings-tasks/notifications-dpi-96.png)将 SMTP 服务器和端口并排，最小窗口核对五位端口 65535 的完整显示。滚动到[授权码区域](desktop-ui/settings-tasks/smtp-password.png)后可查看保留和清除说明。测试端口只存在于草稿。
- [钉钉](desktop-ui/settings-tasks/dingtalk-dpi-96.png)分别标明 Token 和加签密钥的清除选项。[个人微信](desktop-ui/settings-tasks/wechat-dpi-96.png)保留 PushPlus 转发说明。三页保留原有保存、刷新和测试命令，明确本渠道保存范围。
- 860×640 下向本窗口发送 120、144、96 DPI 消息，检查四个凭据框初始无明文、UI Automation 密码属性与名称、草稿存在时测试按钮禁用、反馈可见和输入区可滚达。锁定后逐项检查输入已清空。没有执行渠道保存或测试发送，不证明真实投递。物理跨屏、系统高对比度、键盘全流程和读屏待核。

## 插件管理实窗

2027-01-02 以 `--plugin-management-preview artifacts/maint-plugin-management-preview` 检查 [1040×700 合成目录](desktop-ui/settings-tasks/catalog-window-1040.png)，同时覆盖 1280、1440 DIP 宽度。80 行合成目录模拟兼容与不兼容的 Worker，检查按钮可用性、禁用原因、包含动作和版本的可访问名称、行虚拟化和末行滚动。单独验证运行状态与恢复提示刷新。未调用真实安装，不涉及插件信任策略和发布流程。此轮目录实窗为 96 DPI，其他缩放和业务插件内部窗口待验。

## 设置和任务中心

2027-01-02 使用隔离配置、模拟服务管道和合成任务。未更新本机软件或插件。

- [设置 860×640](desktop-ui/settings-tasks/settings-dpi-96.png)核对正文滚动条与卡片间距，固定保存按钮在 120、144、96 DPI 消息后均可见。搜索零匹配、切换分类保留草稿、锁定清理凭证和 32 轮登录方式切换通过。子页仍逐项登记。
- [执行记录 1040×700](desktop-ui/settings-tasks/history-dpi-96.png)从异常入口打开，在相同缩放序列检查异常筛选、首列冻结和可见高度。隔离管道模拟服务计划读取失败，确认保留快照提示、独立健康查询和刷新恢复。另测权限拒绝反馈、重新确认及防止自动查询执行历史。服务状态实窗含本机安装诊断，截图只留本机。
- [服务存储故障合成布局](desktop-ui/settings-tasks/worker-status-storage-fault-760.png)来自独立控件渲染。另检查 960、1180 DIP 及运行、不可用状态，核对恢复入口与更新进度。该图不代表真实服务故障。物理跨屏、系统高对比度、完整键盘和实际读屏待核。

```powershell
$test = 'tests/CRS.Tests.Wpf/bin/Release/net10.0-windows10.0.19041.0/CRS.Tests.Wpf.exe'
foreach ($mode in 'settings-ui','task-window','worker-status-preview') {
    & $test "--$mode" "artifacts/maint-$mode"
    if ($LASTEXITCODE) { throw $mode }
}
foreach ($mode in 'task-center-deeplink-checks','task-center-refresh-checks','task-activity-checks','task-button-checks') {
    & $test "--$mode"
    if ($LASTEXITCODE) { throw $mode }
}
```

2027-01-02 插件顶栏复验未通过。独立运行 `--plugin-menu-focus` 返回 2，报告 FocusVerification=Unavailable。`--plugin-header-native` 在 1040 DIP 命中客户区后，第一菜单未保持展开。前台可用时需重验 1040 与 1280 DIP 的展开、分类切换、方向键与 Esc。历史通过记录仅对应当时版本。

## 导入历史和报表

2027-01-02 复用下方 `--workspace-ui` 和 `--workspace-display`，在正式主窗口使用隔离用例。分别检查 1280×880、1040×700 及 120、144、96 DPI 消息。交互在最小窗口进行。

- [数据导入](desktop-ui/import-history/import-1040.png)未选报表时禁止计算。自动下载默认收起，展开后 UI Automation 识别密码控件。输入测试字符串，[切到富途](desktop-ui/import-history/import-futu-1040.png)或离页均清空临时值。未删除已存凭据，未下载报告。
- [导入历史](desktop-ui/import-history/history-group-1040.png)从空列表刷新出八行，保留两列冻结、排序和勾选。选中两条后检查汇总区与分页，清空后收起。切换券商使旧核算失效，再打开历史任务恢复合成结果。
- [报表](desktop-ui/import-history/reports-1040.png)将反馈移到滚动区外。[模拟导出](desktop-ui/import-history/reports-busy-1040.png)期间检查状态文字可见，通过 UI Automation 取消，确认取消按钮收起并恢复空闲。未导出真实底稿。
- 未覆盖系统文件对话框、物理跨屏、系统对比度、完整键盘或读屏。

## 投资账户与税务结果

2027-01-02 在测试进程加载正式 WPF 主窗口。使用合成报表、模拟保险库与用例，未访问个人账户或实际券商。

- [投资账户 1280×800](desktop-ui/accounts-tax/accounts.png)及 [1040×700 历史成交](desktop-ui/accounts-tax/trades.png)和[折叠导航](desktop-ui/accounts-tax/accounts-compact.png)。最小尺寸轮换 9 个页签，检查表格可见高度、只读、禁用剪贴板、默认遮罩和冻结列。成交对账、数量核对冻结两列，其余冻结首列。另测切换账户重新遮罩、历史筛选、局部同步失败回滚和锁定清理。
- [税务核算](desktop-ui/accounts-tax/tax-1040.png)保留冻结结果和资料不全提示，图表按剩余高度分配空间。[核对底稿](desktop-ui/accounts-tax/review-1040.png)和[年度汇率](desktop-ui/accounts-tax/rates-1040.png)检查表格可见性、名称、只读及筛选排序配置。未提交人工依据。
- FIFO 从[空状态](desktop-ui/accounts-tax/fifo-empty.png)异步补入第一张表时，曾出现已有一张表但选中索引仍为 -1 的空白页。共享控件在集合变化后再次确认没有选中项才选择首表。[合成明细](desktop-ui/accounts-tax/fifo-1040.png)按批次降序，筛选后 18 行变为 9 行，重置恢复 18 行。该检查只验证展示，不验证成本算法。
- 工作区另测 1280×880、1040×700。账户历史成交及工作区向测试窗口发送 120、144、96 DPI 消息。其他页签的逐项高 DPI 检查、真实跨屏、系统对比度切换、完整键盘操作与读屏待验。导入、历史、导出和其他独立弹窗仍按清单推进。

```powershell
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --investment-accounts artifacts/maint-investment-accounts
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --workspace-ui artifacts/maint-workspace-ui
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --workspace-display artifacts/maint-workspace-display
```

## 正式客户端三页验收

2027-01-02 使用正式 MainWindow、页面和资源字典，在测试进程内注入合成数据。未打开个人保险库，未连接实际 Worker，未安装或发布。标题栏在小财牛右侧显示当前路径。

| 页面 | 实窗证据与检查 |
| --- | --- |
| [概览](desktop-ui/finance-pages/dashboard-1040.png) | 默认遮罩，主动显示后核对长金额，刷新后恢复遮罩。日期与币种独立成行，账户数跟随对应标签。 |
| [投资绩效](desktop-ui/finance-pages/performance-1280.png) | 查看指标、曲线、图例和账户表。[长负金额](desktop-ui/finance-pages/performance-long.png)保留符号、币种和小数。 |
| [交易记录](desktop-ui/finance-pages/trades-1040.png) | 32 行、12 列，核对冻结列、滚动与选中详情。按 SELL 筛选，等待控件处理后检查旧详情清除，重置后恢复全部行。 |

三页覆盖 1040×700 和 1280×880，向测试窗口发送 120、144、96 DPI 消息。绩效与交易另检查系统画刷覆盖和侧栏 UI Automation。焦点和 Tab 属性检查不能覆盖完整键盘操作。真实跨屏、系统高对比度切换和读屏仍待验证。

```powershell
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --finance-pages artifacts/maint-finance-pages
foreach ($mode in 'workspace-ui','workspace-display','compact-navigation','dashboard-checks','performance-component-preview') {
    dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- "--$mode" "artifacts/maint-$mode"
    if ($LASTEXITCODE) { throw $mode }
}
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build
```

## 原生概念稿与标题栏路径

以下为历史对照。原测试专用字典已经移除，旧参数 `--fintrack-concept` 现调用正式三页验收，复跑请使用上方命令。

2027-01-01 使用真实 WPF 主窗口和合成模型，未连接个人保险库和后台服务。[绩效 1280×880](desktop-ui/wpf-concept/performance-1280.png) · [概览 1040×700](desktop-ui/wpf-concept/dashboard-1040.png) · [交易与当前路径 1040×700](desktop-ui/wpf-concept/trades-1040.png)。

- 默认样式下，11 条工作区路由分别切换两个尺寸，检查标题栏路径、命中和高度。折叠菜单检查覆盖分类路径、顶栏菜单让位、无归属页面清空旧路径、返回内置页面恢复。
- 概念样式只由测试入口加载。三页均在两个尺寸下呈现，并向本进程的窗口发送 120、144、96 DPI 消息，核对坐标变换、图表和详情。绩效与交易还核对系统画刷覆盖和侧栏 UI Automation，交易表验证 32 行 12 列。没有切换全机显示设置。
- 初版最小窗口曾把图表压到验收下限以下。调整指标字号和曲线行最小高度后通过。小窗账户表保留纵向滚动。物理多显示器、实际读屏、所有异常状态与其他页面仍按[清单](../architecture/WPF_DESIGN_COVERAGE.md)复核。

```powershell
dotnet build tests/CRS.Tests.Wpf -c Release
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --workspace-ui artifacts/wpf-priority/workspace-ui
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --compact-navigation artifacts/wpf-priority/compact-navigation
pwsh -NoProfile -File tests/Test-WpfDesignCoverage.ps1
```

## 2026-12-28 验收记录

[设计计划](../architecture/DESKTOP_REDESIGN_PLAN.md) · [视觉规范](../implementation/BRAND_VISUAL_SYSTEM.md) · [桌面实现](../implementation/DESKTOP_UI.md)

本页保留 12 张说明窄窗布局、交互状态或配色的示例图。其他尺寸与中间状态列在验收表中，逐项结果见各节日志。清理前的截图可在 Git 提交 `93e62a9e` 的同名目录查阅。

## 设计计划收尾与插件完整回归

2026-12-28 核对设计计划的 15 个已勾选条目，未发现待关闭的 UI 项。本轮补齐此前中断的市场研究插件默认回归。沿用已完成的真实窗口与长区间验收，没有重复查询、升级已安装组件或修改业务数据。[长区间查询复测](#长区间查询复测)当时记录的 102 个 Q15 受阻日已在后续[行业估值原件复核](#行业估值原件复核)中全部解除。

在两个独立工作树执行 Release 版 `CRS.Tests.NationalTeamWatch.exe`，均不带参数，使用隔离合成数据。下表统计以 `PASS ` 开头的日志行，含分组合计，不按独立用例数计算。

| 基线与改动 | 退出码 | PASS 行 | 耗时 | 本机日志 |
| --- | ---: | ---: | ---: | --- |
| 上轮实际窗口构建，`be5de21c` 加已验收改动 | 0 | 1,418 | 6 分 49 秒 | `full.log` |
| 当前依赖，`63bc46df` 加同一组 5 个未提交的界面与测试文件 | 0 | 1,418 | 5 分 49 秒 | `short-full.log` |

排除两条记录中的临时输出路径后，逐项对照 PASS 文本一致。两次均执行至最后的切换标的与改期回归，覆盖 8 个迁移中断点及 6,000 份原件的句柄释放。当前构建与共享目录的 443 个相关源文件、项目及配置文件内容一致。锁定依赖还原后编译零警告、零错误，单独执行 `--common-time` 的 11 条检查通过。

本机日志目录为 `artifacts/long-query-review/closure/`。当前依赖版初次使用较深的临时目录时，合成迁移在 `sqlcipher_export` 报 `unable to open database file`，原日志为 `current-full.log`。仅缩短测试进程的 TEMP 与 TMP 路径，使用同一可执行文件重新完整运行通过。未单独证明故障仅由路径长度引起。

清理前已检查两份文档当时引用的 126 张 PNG 的格式和尺寸，并抽看窄窗菜单的键盘焦点与按下状态。历史段落中 `artifacts/desktop-redesign/` 下的本机临时目录已不可用，保留原路径供追溯。

## 行业估值原件复核

2026-12-28 在本机 Worker 2.0.36 重新获取国证原件。同区间 102 个受阻日全部与原登记摘要和 11 个行业值匹配。公布日由 119 增至 221，未登记的 46 日仍为空。下方长区间表格与截图保留补采前的状态。

正常优先级运行隔离构建的 Desktop，1280×850 复核曲线和仅有结构化资料提示，1040×700 查看行业样本并横滚至资料状态。没有残留 Q15 提示，末日缺值仍显示未知，未计算分位，绑定错误 0。本机截图位于 `artifacts/q15-recovery/shots/`，详见[根因、任务回执和逐日核验](INDUSTRY_PE_Q15_RECOVERY_20261228.md)。

## 长区间查询复测

2026-12-28 使用隔离构建的 Desktop 和本机已安装的 Worker，经默认 IPC 只读复测。起止日期都包含在查询内。下方旧记录保留修复前现象。

| 页面 | 定位与修复 |
| --- | --- |
| ETF 覆盖率 | 登记交易日查询成功，第二次读取全年采集尝试时，在分页前构造的快照超过 2 MiB。旧端把参数异常映射为 `UnknownQuery`，即使只请求首条也会失败。改用协商压缩分块，保留同日多次采集。 |
| 预警事件 | 旧查询读到第 1,001 条即拒绝并返回 `InvalidRequest`，缩小单页无效。保留原筛选与摘要投影，完整传输符合条件的事件。 |
| 行业估值 | 扩大区间后触及未留存原件的历史修订。2.0.33 已区分关闭留存与原件校验失败，仍因开放的 Q15 返回 `InvalidRequest`。2.0.34 在明确关闭留存且来源登记通过校验时，将受阻日留空，其他日期可读。未修复原始证据，未关闭质量问题，未放开审核。 |

隔离回归运行 `CRS.Tests.WorkerEtf` 的 `--long-range-queries`、`--adaptive-query-pages`、`--market-query-reliability` 和 `--query-cancellation`，分别通过 6、25、6、3 项。覆盖万条尝试、超过千条预警、空匹配、缺块与乱序、取消和异常证据。`CRS.Tests.NationalTeamWatch --coverage-selection` 通过 8 项，检查快速查询、取消、改期与切换标的。

### 本机服务与真实读数

本地开发包 2.0.33 → 2.0.34 通过已安装的 Windows 安装器升级。事务 `9e2ee0bbb96d4029951f514b71435c74` 为 `Committed`，发行清单 SHA-256 为 `DC1AF52D5B68A54989556B3DA4AEA646667496AFB572E06C308F9E80E4C42D57`。校验归档、插件索引、候选与安装目录 536 个文件、备份清单与 28 个备份文件，服务密钥及 12 项计划摘要未变。心跳、市场研究、雪球均为 Started。两次 `--long-range-live` 查询前后 Worker PID 均为 46516，分别读取 41、44 页。没有发布生产包或替换已安装的 Desktop。

| 条件（北京时间，截至 2026-12-28） | IPC 实测 |
| --- | --- |
| 上交所 510050，从 2025-12-28 起 | 242 个登记交易日。两次分别有 9,806、9,808 条采集尝试，已核验标的、日期、尝试编号唯一性。 |
| 预警，从 2026-09-29 起 | 1,281 条事件，概览监控 24 只。核对区间交集与事件编号唯一性。 |
| 行业估值，从 2025-11-23 起 | 11 个行业各 267 个对照日，合计 1,309 个非空加权值。102 个 Q15 受阻日的加权与中位值均为空，相关行业两类分位均不可计算。只使用结构化资料。 |

各次查询分别读取实时快照，后台持续采集时数量可能变化。旧版 Desktop 不会请求压缩块，需配套新版市场研究插件。

### WPF 窗口复核

正常优先级启动隔离构建，临时入口仅驱动实际导航、选中、命令和滚动，用 WPF RenderTargetBitmap 截图。未提交采集、审核或通知。窗口 1280×850，窄窗 1040×700。真实覆盖率为 57.44%，登记 242 日中有效 139 日，缺失 1 日，待审核 102 日。覆盖率仅描述该标的登记交易日，与行业估值的 Q15 统计独立。

快速选择 510050 时，证据和历史读取会占用桌面研究队列。覆盖率命令现在等待本页读取，取消或输入变化后丢弃旧结果。第二次定位发现隐藏预警页已发出概览计算请求。00:57:11 提交后，在等待计算期间，00:57:32 的证据读取与 00:57:34、00:57:42 的覆盖率读取均收到 `PluginBusy`。此时未显示半份报告，未改动服务端等待额度。

改为预警可见时再读取。最终新进程窗口在打开预警前记录 `busy=False events=0`。选中后立即查覆盖率，等待读取时可取消，首次查询直接返回 242 日、9,808 条尝试，未重试。采集原因显示中文，悬停可读原始码。切到预警后自动显示 1,281 条。行业图保留断点，窄窗横滚显示“原件质量异常，分位暂停”。绑定错误为 0。本机验收目录 `artifacts/long-query-review/verified/` 包含 `coverage-pending.png`、`coverage.png`、`attempts.png`、`alerts.png`、`industry.png`、`industry-table.png` 和 `industry-state.png`，截图不进入源码库。

## 真实后台窗口复核

2026-12-27 在 Windows 以正常优先级运行隔离构建的 Desktop 1.0.23，实际进程位于 `artifacts/desktop-redesign/combined/src/Desktop/CRS.Desktop.Wpf/bin/Release/net10.0-windows10.0.19041.0/CRS.Desktop.Wpf.exe`。通过默认 IPC 读取本机已安装的 Worker。第三轮使用 2.0.31，第四轮起使用 2.0.32。桌面插件管理显示 3 个插件运行中，禁用 0、异常 0。下表数量来自各轮窗口的实际快照，会随后台运行变化。

使用临时验收入口驱动真实窗口的导航、选中、查询和弹窗，通过 WPF RenderTargetBitmap 在 96 DPI 采图。主窗口检查 1280×850 与 1040×700，设置检查 860×640。个人资料库与插件偏好隔离，11 个内置页面仅验证布局和初始状态，未读取个人交易或税务明细。未提交计划、采集、证据审核或跟踪变更。清理完成提醒来自已有后台记录。

| 检查区域 | 窗口与结果 |
| --- | --- |
| 任务中心 | 第四轮 2 个执行中、3 个排队，第五轮为空闲。11 项计划均已添加时可直接编辑。501 条执行记录显示中文名称、重试和成功，第四轮另核对进行中与拒绝。核对计划选择、编辑、维护、拒绝日志和服务状态窗口。 |
| 通知和服务 | 清理通知独占一行。第五轮查询期间实测“服务状态未确认”和数量占位符，随后恢复“服务正常”。失去采样不推断停服。 |
| 设置 | 核对存储、清理、安全、资料、日志、关于等分类。实机确认 VPN 默认遮蔽。显示、切页再遮蔽用合成地址回归。涉及订阅、密钥和渠道配置的首轮临时截图已删除。 |
| ETF 监控 | 24 只标的，配置与编辑入口、962 条成交修订、771 条证据。窄窗首先呈现日期、数值与中文审核结果，长来源按列截断，保留原始内容。 |
| 覆盖率 | 一年区间在第二步“采集尝试”返回 `UnknownQuery`，本页显示原因且不展示半份报告。改查近 30 天，20 个登记交易日全部有效，采集尝试 2,339 条。覆盖率只代表该区间，单次采集失败与已有有效份额可同时存在。 |
| 预警 | 默认 90 天返回 `InvalidRequest`，改查 7 天后显示 37 条事件，旧错误消失。查询失败不能视为没有事件。 |
| 其他市场研究 | 直接持股、南向年度、行业估值和行业指数均已打开。行业估值默认跨度及 90、180、270 天读取失败，近 30 天返回 11 个行业，当前口径无可绘制值。失败时隐藏空表和旧图，成功时保留比较表。未验证满足 252 个前置样本的分位曲线。 |
| 雪球 | 核对标的、最近消息、组合和设置。第三轮最近消息显示 976 条，正文与底部分页分开。第六轮无选择时两个批量操作禁用，选择已跟踪组合只启用调整分组。 |

**后续复核**　以上为修复前的窗口记录。根因、修复与默认区间实测结果见[长区间查询复测](#长区间查询复测)。

**常规回归**　移除临时验收入口后重新构建 Release，0 警告、0 错误。69 个 XAML 文件通过设计规范检查。WPF 默认回归、设置、VPN、计划编辑、运行日志、清理通知、任务中心跳转和生产管道窗口均正常退出。常规 Desktop 插件导航检查正常优先级下等待 1,850 毫秒就绪，折叠、展开、切回内置页面和插件管理通过。该时长为本次导航等待时间。补测执行记录先于任务目录返回的场景，生产管道窗口在目录完成后逐行对照已生成的任务名称单元格，原始编号仍位于独立列。

本次用合成数据复测了[订阅地址遮蔽](desktop-ui/live-review/vpn.png) · 任务名称与状态 · 日志。本轮 720×500 展开执行详情后正文高度为 140 DIP，关闭入口可见。下节的 155 DIP 是上轮结果。

**历史记录**　当时 55 张截图的本机索引位于 `artifacts/desktop-redesign/live-review/README.md`。第三至第八轮分别保留界面计数与绑定记录，截图包含真实业务信息，未纳入版本控制，本轮未找到该临时目录。静态示例及合成数据截图见下节。

## 设置任务中心与插件二级页

2026-12-27 在 Windows 上以正常优先级运行隔离 Release 构建。当时记录的 27 张窗口图包含两张调整前的对照图。使用 RenderTargetBitmap 采集实际显示的 WPF 窗口，尺寸以 DIP 计。表格超出可用宽度时保留横向滚动。

| 区域 | 实际窗口 | 检查结果 |
| --- | --- | --- |
| 桌面设置 | [860×640](desktop-ui/secondary/settings.png) · 无匹配 · 恢复备份 | 分类树标记与当前页一致，搜索、切换和清空搜索保留草稿。恢复路径、凭证与关闭入口分开。 |
| 当前任务 | 调整前 · 1040 宽 | 核验进度换行显示扫描量、核验量和时间。空队列收起表头，列筛选后零匹配仍可重置筛选。 |
| 服务计划及状态 | 计划表 · 只读维护详情 · 存储故障 | 计划固定任务名，维护详情保留只读表达式。状态页覆盖运行、故障和无法连接，分别检查 760、960、1180 宽度。 |
| 添加计划 | 可添加 · 已添加 · 待授权 · 空清单 | 530×360 下操作与原因可见，已添加项转到编辑。待授权和空清单禁止提交。 |
| 计划详情与日志 | 禁用计划 · 执行记录 · 日志详情 | 620×600 下计划操作固定。执行记录未选中时禁用日志入口，选中后可打开。720×500 展开执行详情后日志正文高 155 DIP。 |
| ETF 目录和修订 | 只读 · 管理 · 原件审核 | 只读隐藏表单。管理态保存入口移到编辑标题右侧。修订为空时审核不可用。 |
| ETF 证据和预警 | 调整前 · 无记录 · 选中证据 · 服务异常 | 保留 18 列与筛选，冻结市场和代码。选中、取消选择后导出区联动，审核仍受权限约束。预警查询可见重试说明与异常类别。 |
| 雪球设置 | [组合管理](desktop-ui/secondary/portfolio.png) · 滚动到底 · 作者 · 股票 · 无匹配 | 780×540 显示添加预览，滚至底部可访问批量操作。按分类搜索、无匹配再恢复后，选中行和标题一致。 |

[测试参数、运行结果和取证范围](desktop-ui/secondary/verification.txt)。任务中心使用隔离管道与合成响应。数据库窗口使用测试路径，未对实际数据库执行备份、恢复或清理。设置测试使用隔离配置，金融数据源页可能读取本机状态，未提交真实凭证。插件专项使用临时预览程序装载实际页面，以模拟权限、样例记录、取消令牌和故障响应覆盖状态，未进行真实采集、修订审核或通知投递。

复测时纠正了导航断言。展开侧栏时只高亮任务中心，折叠时高亮可见的父分组。另在实际加载时发现 DataGrid.RowHeight 无法解析 Auto，改用 NaN 后复测页面打开与长进度换行。双屏、系统缩放、高对比度切换和讲述人按约定排除。

## 桌面与插件整体复核

2026-12-27 在 Windows 96 DPI 下运行隔离 Release 构建。11 条内置路由分别检查 1040×700、1280×880，绩效另测最大化。工作区、插件、设置专项分别生成 32、16、19 张窗口图。下表汇总其中 17 个状态。截图取自已显示 WPF 窗口的视觉树，数据为隔离样例。

| 区域 | 检查状态 | 实测结果 |
| --- | --- | --- |
| 导入历史 | 空列表 · 8 条任务 · 勾选两条 | 空列表保留刷新和归档入口。保存时间与问题数在首屏。勾选同年度两条任务后，表头位置变化不超过 1 DIP，仍有 7 行完整可见，分页和确认区在视口内。清空勾选后确认区收起 |
| 报表导出 | 空闲 · 加密导出中 | 最小窗口显示四组操作和底部状态。模拟挂起加密 Excel 导出，只出现对应的取消按钮。通过按钮的 Invoke 操作取消，任务结束且按钮收起。未写出报表 |
| 汇率 | 年度无数据 | 仅显示一条包含年度的状态，保留更新入口 |
| 我的助手 | 历史不可用 · 搜索无匹配 · 选中对话 | 无历史数据源时搜索禁用，正文显示原因。无匹配时保留搜索，改用回答中的关键词后命中一条记录，可继续对话 |
| 市场研究 | [ETF 份额](desktop-ui/review/etf-1040.png) · 有数据时刷新 · 初始加载 · 异常 · 空结果 | 日期按年、月、日排列。已有数据时刷新不遮挡表格，无行时按处理状态显示提示，失败可查看说明或重新刷新 |
| 雪球观点追踪 | 常规 · [窄栏](desktop-ui/review/watch-narrow-1040.png) · 主导航折叠 | 启用排序，数量和排序同排。股票栏 280、254 DIP 时搜索框实测 271、245 DIP，保留原帖阅读区和分隔条 |

[构建与逐项记录](desktop-ui/review/verification.txt)包含各进程的优先级和退出结果。沿用下文的隔离目录与 Release 命令，运行 WPF 默认测试、 `--workspace-ui`、`--settings-ui`、`--xueqiu-author-list-checks`，均为 Normal，退出码 0。视觉规范检查覆盖 69 个 XAML。测试断言随 WorkspaceWindowChecks、PasswordReportsInteractionChecks、SettingsViewChecks 保存。

本轮本地临时宿主 artifacts/desktop-redesign/review-windows/ 使用真实插件目录、ETF 页面和 WatchPage，注入合成行情、作者和消息。未读取正式账户、触发后台采集或发布安装包。当时的输出目录为  artifacts/desktop-redesign/a11y/ 下的 deskR3、plugR3、settingsR4。

## 实际桌面程序

隔离构建的 Desktop 1.0.23 在 Windows 上执行完整自检，进程退出码为 0。税务、历史、汇率、绩效、任务中心与锁定流程使用原程序入口。绩效用内置合成资料经计算用例得到 14 项指标、2 项敞口，再从历史打开结果。最小窗口日志记录的绑定错误为 0，最终通过全程绑定检查。

自检覆盖计算结果与双插件入口、净值对比、历史任务选中、锁定与验证、计划选中、执行日志及后台状态无法确认。

在仓库根目录可按以下方式复现。下面的两次启动使用临时保险库和独立插件配置目录。后台状态栏可能显示本机服务当时的状态。凭证、真实账户、联网行情、服务升级与发行安装均不属于这次验收。

```powershell
dotnet build tests/CRS.Tests.Wpf -c Release -p:RestoreLockedMode=true
$desktop = (Resolve-Path 'src/Desktop/CRS.Desktop.Wpf/bin/Release/net10.0-windows10.0.19041.0/CRS.Desktop.Wpf.exe').Path
$dest = New-Item -ItemType Directory -Force -Path 'artifacts/desktop-redesign/recheck'
foreach ($mode in @('full', 'plugins')) {
    $arguments = @('--smoke-test','--image',('"{0}\{1}.png"' -f $dest.FullName,$mode))
    if ($mode -eq 'plugins') { $arguments += '--navigation-plugins-only' }
    $process = Start-Process -FilePath $desktop -ArgumentList $arguments -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "界面自检失败 $mode" }
}
```

## 主窗口与工作区

![绩效工作台](desktop-ui/performance-1280.png)

| 场景 | 对照 | 复核结果 |
| --- | --- | --- |
| 投资绩效 | 改造前 → [1040×700](desktop-ui/performance-1040.png) · 最大化 | 合成样例四项摘要、趋势和五行分账户明细同时可读。右侧显示指数名称，实线与虚线可区分 |
| 绩效操作 | 净资产 · 指标与依据 | 单一图表切换两组投影，返回对比图恢复两条序列。指标较多时在表内滚动 |
| 绩效状态 | 加载 · 失败 · 空数据 | 刷新时阻止重复提交并显示取消，取消后恢复。错误文字与恢复入口同区。错误样例由测试显式设置 |
| 交易 | 改造前 → [选中](desktop-ui/trades-1040.png) · 清空 | 固定证券列。屏幕窄时只滚动表格，详情显示来源、账户、券商与净变动。清空数据后旧详情被移除 |
| 年度与原始资料 | 概览 · 导入 · 历史 | 全年度历史和所选年度分开。导入步骤并排，主操作固定。历史分页留在表格外 |
| 结果与辅助窗口 | 税务 · FIFO 空状态 · 助手 · 设置 | 区分不可确定与零。空表提供提示，助手显示当前不可用原因，设置保留搜索、草稿和底部保存区 |

## 插件同步复核

Desktop 1.0.23 在隔离目录加载国家队持仓与 ETF 观察 2.0.6、插件资源演示 1.0.0、观点追踪 1.0.5。实际打开市场研究和观点追踪，反复展开与收起侧栏，再返回导入历史。插件正文、标题栏与内置页面互斥。插件管理分别展示[待禁用且当前仍运行](desktop-ui/plugin-pending.png)与恢复启用并收起侧栏。自检还模拟保存失败，确认不会误报为待生效。开关仅操作临时目录。截图前等待布局完成，断言展开时选中“插件管理”，收起时只有“系统管理”高亮。

首轮两次初始化超过 15 秒，提高进程优先级只能作为诊断。本文后续复盘使用 Normal 进程与默认构建复测，未放宽等待上限。

| 场景 | 窗口与记录 | 结果 |
| --- | --- | --- |
| 运行状态与启用配置 | 插件管理 | 80 行合成清单，核对 1040、1280、1440 宽度。本次运行状态与重启后配置分别呈现 |
| 市场研究 | ETF 份额 · 等待 · 错误 | 冻结市场、代码，份额和变化列靠右。刷新期间禁用重复请求，异常有文字和重试入口。独立慢查询检查覆盖 16 秒等待、失败保留清单和再次刷新 |
| 雪球观点追踪 | 展开导航 · 收起导航 | 作者按钮使用共享样式。核对选中股票、高亮正文、双栏和分隔条。作者筛选、归档、组合与名单分页由专项测试覆盖 |
| 侧栏 | [折叠菜单日志](desktop-ui/compact-navigation.txt) | 35 项通过。修正插件管理页折叠后仍高亮“导入与记录”的问题。新增展开后指向当前插件、再次收起后只选中所属分类两项检查 |
| 标题栏 | [最新实操](desktop-ui/plugin-menu/verification.txt) · [修改前的解锁复测](desktop-ui/menu-unlocked.txt) · [早期记录](desktop-ui/menu-focus.txt) | 两种宽度均通过真实指针测试和键盘焦点检查，详见下节 |

## 插件菜单状态实测

2026-12-27 在 Windows 前台以正常优先级运行。修改前，鼠标移到第三项时 IsMouseOver 和 IsHighlighted 已为真，行底色却与面板都是白色。修改后用同一组两类五项菜单复测，保持当前页为“ETF份额与市场成交”。前台取证范围为主窗体顶部 222 像素，包含原生弹层。数据为隔离的 ETF 样例。

| 操作 | 1040 和 1280 DIP 验收结果 |
| --- | --- |
| F4 展开，用方向键移到第二项 | 第一项保留勾和浅橙底，第二项灰底加 2 DIP 焦点框 |
| 指针移到第三项 | 第三项出现灰底，第一项仍为当前页，路由不变 |
| 在第一项按住左键 | 深橙底、白字、白勾。松开后按压状态解除、菜单关闭，未重复打开 ETF 页面 |
| 在子项按 Esc | 弹层关闭，焦点回到“资金与持仓”，分类边框可见 |
| 切换至第二个分类 | 只保留行业菜单，未提交新路由，资金与持仓仍标识当前分类 |

[本轮前台记录](desktop-ui/plugin-menu/verification.txt)包含实际指针与窗口检查，以及严格焦点和原生菜单两次回归。三个进程都返回 0。后两次运行相同的 18 项检查，均为 FocusVerification=Verified。两种窗口宽度下，资金与持仓弹层均为 250×152 DIP，行业与估值均为 250×106 DIP。状态切换未改变行高或弹层尺寸。

默认 Release 构建零警告、零错误，69 个 XAML 文件静态检查通过。核对宿主、实操测试和三个开发包中的 CRS.Plugin.Wpf.dll，文件内容一致。随后以 Normal 优先级执行桌面插件导航自检，菜单等待 5,255 ms，读取三个插件版本，折叠、展开、返回历史及启停恢复检查通过，进程退出 0。

### 复核步骤

1. 使用下文两个前台测试入口核对菜单命中、焦点、分类切换、Esc 和离开清理。交互测试期间需保持桌面解锁。
2. 在市场研究工作台选中 ETF，按表中顺序操作。截图时保留主窗口及独立弹层，检查项之间的区别。窗口视觉树单独渲染无法记录弹层。
3. 本轮额外使用本机隔离宿主 `artifacts/desktop-redesign/unlocked-check`，加载实际 NationalTeamWorkspaceCatalog 和 ETF 页面，禁用后台查询。F4、方向键、Esc 使用 WPF 路由键事件。鼠标悬停与按压使用 Windows 指针和左键事件，按下前确认前台窗口、目标弹层句柄和当前项。未操作真实账户。
4. 初测在移动指针后固定等待 240 ms，两次未通过悬停断言。复测增加小幅指针移动并等待控件实际进入悬停状态，保留原断言。只有前台、命中、高亮、勾选与按下的状态检查通过才记录相应截图。最终两种宽度在同一次运行中通过。

## 插件菜单的当前位置

修复前，ETF 已经勾选，Windows UI Automation 读到的 ItemStatus 却为空。共享菜单现在在页面成功打开后同时更新“当前分类”和“当前页面”。分类标题与箭头同色，按下时使用配对的前景和背景。保留原生展开、执行和 Esc 行为。

在实际前台用隔离样例加载市场研究工作台。直接截取窗口顶部 222 像素。操作沿用上文的 WPF 路由键事件和 Windows 鼠标输入，截图前检查前台和独立弹层。两档宽度下均检查标记唯一，按住后释放未重复导航。

1040×700 和 1280×880 均核对键盘下移、悬停、按住、Esc 返回及跨分类展开。窄窗示例见[独立焦点框](desktop-ui/plugin-location/keyboard-1040.png)和[按住时深橙底白勾](desktop-ui/plugin-location/pressed-1040.png)。

[前台操作、独立进程读数和回归日志](desktop-ui/plugin-location/verification.txt)

另从独立进程通过 UIAutomationClient 读取主窗口及原生弹层，仅检查本次测试进程的可见菜单。下移至“机构直接持股”后，该行 HasKeyboardFocus 为真，ItemStatus 为空。“ETF份额与市场成交”的焦点为假，仍标记“当前页面”。切到“行业与估值”并聚焦“全行业公布PE”，未执行导航，“资金与持仓”仍为当前分类。分类提供 ExpandCollapse，目的地提供 Invoke。

复核时运行下文的 `--workspace-display`，其菜单检查依次选择 ETF、同组的南向资金、行业估值、再返回 ETF，逐项确认旧状态已清除，名称、帮助和操作模式保持不变。前台操作可用 Windows 辅助功能检查工具读取上述属性。临时宿主位于本地 artifacts/desktop-redesign/a11y/，前台截图和跨进程读数分别对应 live1 与 external1。

本轮在隔离目录覆盖本次桌面改动并构建，核对共享目录 1958c24a 的相关源文件。Release 零警告零错误，69 个 XAML 静态检查、WPF 默认回归、18 项严格焦点检查、11 页 33 次 DPI 切换均通过。宿主、测试程序、实操宿主和三个插件开发包内的 CRS.Plugin.Wpf.dll 字节一致。正常优先级下运行桌面插件导航自检，等待 4,730 ms，读取三个插件版本，退出码 0。此次单次复核不并入原五轮计时。

## 解锁后的菜单复测

以下为修复高亮前的记录，当前样式以上节的前台截图为准。

2026-12-27 在 Windows 交互桌面以 Normal 优先级运行隔离 Release 版 CRS.Tests.Wpf.exe。启动前核对桌面和插件界面源文件，使用上轮默认构建及 PerMonitorV2 清单。进程独立启动两次，使用合成导航项，无正式凭证、订阅或采集操作。

| 入口 | 窗口宽度 | 结果 |
| --- | --- | --- |
| `--plugin-menu-focus` | 1040、1280 DIP | 18 项通过，FocusVerification=Verified，退出 0 |
| `--plugin-header-native` | 1040、1280 DIP | 同一组 18 项通过，FocusVerification=Verified，退出 0 |

两次执行复用同一组断言，不累计为 36 个不同场景。测试核对前台 HWND 和 WM_NCHITTEST，使用 UI Automation 展开和调用菜单项，以 WPF 路由键事件验证方向键与 Esc。两个宽度都确认首次展开焦点、向下进入子项、两组往返只留一个弹层、选择目的地同步正文、Esc 返回触发项、快速切换只留最后一组。余下栏位可拖动，返回导入历史会释放菜单与焦点引用。解锁后原有断言直接通过，未放宽焦点条件。

[两次前台原始记录](desktop-ui/menu-unlocked.txt) · [锁屏对照](desktop-ui/menu-retest.txt)

| 操作 | 1040 和 1280 DIP 验收结果 |
| --- | --- |
| 资金与持仓 | 3 个条目，250×152 DIP，起点 (222, 41)，当前 ETF 项以强调色显示 |
| 行业与估值 | 2 个条目，250×106 DIP，起点 (338, 41)，两个名称完整 |
| 加载与禁用 | 数据表仍保留 6 行合成数据，刷新禁用，取消可用 |
| 异常与恢复 | 读取失败文字可见，刷新恢复，取消禁用。只验证状态展示，没有触发真实重试 |

**弹层截图的范围**　补拍时 Windows 已再次锁屏。隔离宿主使用 NationalTeamWorkspaceCatalog 的两组五项及实际 ETF 控件，禁止后台查询。将正式模板内的面板挂到独立 WPF Popup，按原控件的下方定位和 5 DIP 间距打开。程序检查弹层有独立 HWND、内容可见且边界在主窗体内，然后按屏幕坐标把两个 WPF 视觉树记录到同一张图。见[弹层布局日志](desktop-ui/menu-layout.txt)。这里的 submenu=False 表示原生菜单交互未启动。此组图片只核对排版，原生交互结论来自前台两轮记录。


在解锁且前台可用的桌面完成默认 Release 构建后，依次执行下列命令。若测试报告 Unavailable，请记录为前台不可用，不能据此判断菜单行为。

```powershell
$test = 'tests/CRS.Tests.Wpf/bin/Release/net10.0-windows10.0.19041.0/CRS.Tests.Wpf.exe'
foreach ($mode in @('plugin-menu-focus', 'plugin-header-native')) {
    $log = & $test "--$mode" "artifacts/desktop-redesign/$mode"
    $exit = $LASTEXITCODE
    $log
    if ($exit -ne 0 -or -not ($log -match 'FocusVerification=Verified')) {
        throw "菜单前台复核未通过 $mode"
    }
}
```

## 插件启动超时复盘

[正常优先级逐轮日志](desktop-ui/plugin-startup.txt) · [插件宿主回归](desktop-ui/plugin-host.txt)

隔离的 Desktop 1.0.23 开发包复现了超时。自检从导入历史页开始等待“插件管理”，宿主在所有插件初始化结束后才添加该入口。这里的 15 秒包含尚未完成的预检、加载前复核、会话创建和 UI 调度。每个插件的 StartAsync 另有独立的 15 秒限制。

- **超时现场**　正常优先级，进程返回 1。北京时间 07:06:57.091 创建了雪球会话锁，07:06:57.530 写入 TimeoutException。前两个插件已创建工作目录，雪球只留下 data 与锁文件。对照 PluginStorageLayout 和 PluginRuntime，已进入最后一个插件的加载前阶段，尚未创建会话所需的 raw、log、backup。证据不支持归因于雪球联网请求或会话启动超时。
- **耗时分解**　临时计时副本的一轮等待为 14.703 秒。三个包各检查两次，六次串行校验合计 13.165 秒，其中内容哈希 5.708 秒，程序集检查 5.465 秒，其他文件和清单处理 1.992 秒。调试符号占哈希耗时 3.211 秒。最后一次复核结束到恢复加载另有约 1.9 秒间隔。预检早于导航计时开始，以上总量不能直接相加作为菜单等待。另一次原版等待 8.391 秒。负载与调度会影响耗时，最初的失败未逐文件计时。
- **修复**　每个开发包都包含一份 84,033,536 字节的 libSkiaSharp.pdb。只在开发打包阶段排除 win-x64 原生 PDB，符号仍留在原构建目录。重新生成可信索引，三个包合计从 429,270,142 字节减至 177,169,534 字节。仅去除符号的计时副本等待 5.407 秒。宿主再按每批最多三个包并发预检，按索引顺序收集结果。保留加载前逐包完整复核、会话串行启动、错误隔离和两处 15 秒门槛。导航自检改用单调时钟输出耗时。逐文件计时只在隔离诊断副本中使用。
- **回归**　插件宿主 30 项检查通过，包含跨两个批次的 3 个禁用包与 2 个损坏包。实际桌面每次确认三个版本、访问两个业务入口、反复折叠和返回、检查管理页启停与恢复。新增检查覆盖展开与收起时的分类高亮，截图前等待布局完成。

| 独立进程 | 菜单等待 ms | 进程总时间 ms | 优先级 | 退出码 |
| --- | ---: | ---: | --- | ---: |
| normal1 | 4061 | 20985 | Normal | 0 |
| normal2 | 2409 | 17782 | Normal | 0 |
| normal3 | 2225 | 14876 | Normal | 0 |
| normal4 | 1557 | 13147 | Normal | 0 |
| normal5 | 2962 | 15310 | Normal | 0 |

菜单等待中位数 2,409 ms，最大值 4,061 ms。每轮使用独立进程和临时目录，未清空操作系统文件缓存。总时间另含主窗口创建、插件切换、截图和清理。不同负载下的样本无法推算固定提速倍数，以上结果限于本机开发包。

## 多倍率窗口与辅助功能

[逐页 DPI、实际尺寸及自动化结果](desktop-ui/dpi-window.txt)

本机只检测到一块 1920×1080、96 DPI 屏幕。桌面和测试应用均嵌入同一 PerMonitorV2 清单。验收程序向本进程已显示的窗口发送 WM_DPICHANGED，逐页切换到 120、144 并恢复至初始 96 DPI。每次验证 WPF 实际 DPI、合成目标变换矩阵和 1040×700 DIP 视口。11 页共 33 次，输出分别为 1300×875、1560×1050 和 1040×700 像素。另测系统配色，见[交易选中行与系统画刷](desktop-ui/trades-system-brushes.png)。当时的输出目录为 `artifacts/desktop-redesign/normal/dpi5/`。

首轮切换发现 FluentWindow 会重设窗口底色，选中行也出现了蓝底黑字。根容器现在直接引用动态背景，选中文字与背景使用配对画刷。复测检查内容背景、交易单元格高亮与文字、退出覆盖后恢复原色。自动化测试调用 WPF AutomationPeer 的 Invoke 模式来回展开侧栏，检查对应的中文名称。Grid 模式读到“交易记录”32 行、12 列。没有更改全局配色、缩放或鼠标位置。

在 Windows 的仓库根目录完成上文构建后执行以下命令，沿用前文的 $desktop 和 $dest。

```powershell
$test = 'tests/CRS.Tests.Wpf/bin/Release/net10.0-windows10.0.19041.0/CRS.Tests.Wpf.exe'
& $test --workspace-display "$($dest.FullName)/display"
if ($LASTEXITCODE -ne 0) { throw '窗口缩放或系统配色检查失败' }
dotnet run --project tests/Plugin/CRS.Tests.PluginHost -c Release
if ($LASTEXITCODE -ne 0) { throw '插件宿主回归失败' }
1..5 | ForEach-Object {
    $file = Join-Path $dest.FullName "normal-$_.png"
    $process = Start-Process -FilePath $desktop -ArgumentList '--smoke-test','--navigation-plugins-only','--image',('"{0}"' -f $file) -PassThru -RedirectStandardError "$file.log"
    $priority = $process.PriorityClass
    $process.WaitForExit()
    if ($priority -ne 'Normal' -or $process.ExitCode -ne 0) { throw "第 $_ 轮未通过" }
    Select-String -LiteralPath "$file.log" -Pattern 'elapsedMs|management rows'
}
```

## 如何复核

1. 在 Windows 使用 .NET 10、Release 和仓库锁文件构建 `tests/CRS.Tests.Wpf`。本次以 `c3c64b5e` 为隔离基线，复核时将界面变更应用到 `e5a143bf` 的 1.0.23 代码。实际执行目录为 `artifacts/desktop-redesign/combined/`。本轮核对共享目录 133db2c2 后，使用相同的桌面源文件和独立输出。无发布安装包或 Worker 升级。
2. 运行 `tests/Verify-WpfDesignSystem.ps1` 和 WPF 默认测试。使用同一测试程序分别执行 `--workspace-ui <目录>`、`--shell-brand-preview <目录>`、`--compact-navigation <目录>`、`--plugin-menu-focus <目录>`、`--plugin-header-native <目录>`、`--settings-ui <目录>` 与 `--plugin-management-preview <目录>`。严格焦点测试需前台桌面。
3. 运行 `tests/Plugin/CRS.Tests.SectorUi` 的 `--navigation`、`tests/CRS.Tests.WorkerEtf` 的 `--startup-ui` 和 WPF 的 `--xueqiu-author-list-checks`。另用本地 `artifacts/desktop-redesign/plugin-check` 临时宿主挂载两个插件的实际控件，注入示例数据，禁用后台读取。插件截图仅证明视图布局，不验证在线行情、真实作者或采集结果。
4. 主窗口测试调用 `Show()` 并检查已连接的窗口，再用 RenderTargetBitmap 记录 WPF 视觉树。11 条内置路由分别运行在 1040×700 与 1280×880，最大化绩效窗口记录 1936×1048（含窗口边界）。实际显示缩放 100%，96 DPI。80 行插件清单、服务状态与 120/144 DPI 标题栏采用组件渲染，单独记录。

## 复测与边界

- 原先整页随表格增长，交易详情和绩效图形可能落到窗口外。统一视口高度后，窗口检查验证了曲线实际可见、序列切换与底部详情的位置，使用清空样例确认不会残留上次选中的文件。
- 参数失效后曲线消失，界面保留可恢复入口。基准使用虚线，解决只凭颜色区分两条走势的问题。独立图表标签与工作台使用同一结果。绩效子视图预览覆盖七个区域。
- 计划编辑与执行日志测试宿主补齐正式资源和清理历史响应，按任务标识选取业务计划。验证空表达式拒绝、授权失败、修订冲突、双击路由、自动刷新、滚动与会话清理。后台状态测试覆盖正常、无法确认、存储故障三态，分别在 760、960、1180 DIP 检查恢复入口。
- 默认 WPF 回归、69 个 XAML 文件静态检查、设置、数据库与备份、自动锁定、折叠菜单、任务操作、后台状态栏、计划编辑、绩效组件与插件专项均使用隔离样例。设置截图的草稿目录来自测试，插件列表的模拟版本与当前安装状态无关。
- 本轮 Release 构建零警告、零错误。完整桌面、WPF 默认回归、69 个 XAML、35 项折叠菜单、插件管理预览和 100% 工作区检查均通过。按默认构建重新同步插件后单独再测一次，进程优先级 Normal，菜单等待 1,629 ms，退出码 0，不纳入上表。
- 已完成原生菜单、真实鼠标悬停与按压、键盘导航和子项焦点可辨性检查。应用内系统画刷与 UI Automation 已单独检查，未更改 Windows 全局设置。按用户要求，双屏拖动、系统缩放、系统对比度主题切换及讲述人播报不列入验收。此前应用内 DPI 和画刷记录保留为历史证据。
