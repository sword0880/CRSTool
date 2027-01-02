# 小财牛 WPF 全界面调整清单

[优先级和交付顺序](../KNOWN_ISSUES.md#wpf-界面调整待办) · [桌面设计方案](DESKTOP_REDESIGN_PLAN.md) · [全局规范](../implementation/BRAND_VISUAL_SYSTEM.md)

现有和新增界面统一执行方案 02。每个源文件可以包含多种状态和子页，清单计数不等于已验收页面数。未改动的界面若已符合规范，也要给出实窗复核证据。按主框架和核心三页、账户与税务、设置与服务、助手及各插件的次序交付。

- 同一内容区只突出一个主要操作，保留键盘操作、焦点顺序、权限、取消和错误恢复。标题栏在品牌右侧使用当前菜单路径，插件有顶栏时让位。侧栏折叠、缩放和热切换均不能留下旧路径。
- 横向空间优先给金额、口径和重要列。汇总突出核心数，数据表保留冻结、筛选和虚拟化。长金额不裁掉负号、小数或币种。未知、零、遮罩明确区分。业务盈亏、买卖、任务状态和风险提示分别表达。
- 对话框、维护向导、编辑器、导入预览、助手浮窗和二级页沿用共享资源。只读、加载、空、部分可用、失败、禁用、离线及锁定状态按适用性覆盖。系统文件选择器等原生窗口保留系统行为，验收调用入口、取消和返回焦点。
- 改造时登记主窗口或独立窗口、所有页签和弹层，检查最小与常用尺寸、100%/125%/150% 缩放、系统高对比度、键盘及 UI Automation。截图只使用合成资料，记录可复现命令和遗留事项。网页或某个共享组件通过不代表各个窗口通过。
- 执行 `pwsh -NoProfile -File tests/Test-WpfDesignCoverage.ps1` 对照源码。加 `-List` 列出扫描结果。扫描范围包括 src 中的 XAML 和可识别的 C# 窗口、控件及编辑器声明。代码拼装、运行时插件、未被语法匹配的派生类和子状态还需沿实际导航手工核对。每轮复验后更新下表和[桌面验收记录](../validation/DESKTOP_UI_ACCEPTANCE.md)。

| 范围 | 状态 | 源文件 |
| --- | --- | --- |
| 主框架与资源 | 待改或复核 | `src/Desktop/CRS.Desktop.Wpf/App.xaml` |
| 主框架与资源 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#投资账户与税务结果)  | `src/Desktop/CRS.Desktop.Wpf/Controls/ResultTabs.xaml` |
| 主框架与资源 | 三页已用，其他待复核 | `src/Desktop/CRS.Desktop.Wpf/Styles/BrandPalette.xaml` |
| 主框架与资源 | 三页已用，其他待复核 | `src/Desktop/CRS.Desktop.Wpf/Styles/SharedStyles.xaml` |
| 助手 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#助手与动态菜单) | `src/Desktop/CRS.Desktop.Wpf/Views/AI/AiAssistantPanel.xaml` |
| 助手 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#助手与动态菜单) | `src/Desktop/CRS.Desktop.Wpf/Views/AI/AiChatTranscript.xaml` |
| 助手 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#导入与工具弹窗) | `src/Desktop/CRS.Desktop.Wpf/Views/AI/ScreenshotCropWindow.xaml` |
| 设置、安全与服务 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#导入与工具弹窗) | `src/Desktop/CRS.Desktop.Wpf/Views/ExecutionLogWindow.xaml` |
| 资料与税务 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#导入与工具弹窗) | `src/Desktop/CRS.Desktop.Wpf/Views/HistoricalRecalculationWindow.xaml` |
| 资料与税务 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#导入与工具弹窗) | `src/Desktop/CRS.Desktop.Wpf/Views/ImportHistoryComparisonWindow.xaml` |
| 资料与税务 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#导入与工具弹窗) | `src/Desktop/CRS.Desktop.Wpf/Views/ImportReviewWindow.xaml` |
| 助手 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#助手入口状态和逻辑焦点) | `src/Desktop/CRS.Desktop.Wpf/Views/MainWindow.AI.cs` |
| 主框架与资源 | 路径已实现，[助手入口](../validation/DESKTOP_UI_ACCEPTANCE.md#助手入口状态和逻辑焦点)局部复核 | `src/Desktop/CRS.Desktop.Wpf/Views/MainWindow.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#计划窗口)  | `src/Desktop/CRS.Desktop.Wpf/Views/MaintenancePlanWindow.xaml` |
| 助手 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#助手与动态菜单) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/AI/AiChatHistoryPage.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#设置和任务中心) · [当前任务](../validation/DESKTOP_UI_ACCEPTANCE.md#当前任务刷新与等待时间) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/BackgroundServicePage.xaml` |
| 账户与绩效 | 正式实现，合成实窗已验 | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/DashboardPage.xaml` |
| 资料与税务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#投资账户与税务结果)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/ExchangeRatesPage.xaml` |
| 资料与税务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#投资账户与税务结果)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/FifoPage.xaml` |
| 资料与税务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#导入历史和报表)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/HistoryPage.xaml` |
| 资料与税务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#导入历史和报表)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/ImportPage.xaml` |
| 账户与绩效 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#投资账户与税务结果) · [成交对账遮罩](../validation/DESKTOP_UI_ACCEPTANCE.md#成交对账切换遮罩) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/InvestmentAccountsPage.xaml` |
| 账户与绩效 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#绩效子页与明细) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/Performance/PerformanceAccountsView.xaml` |
| 账户与绩效 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#绩效子页与明细) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/Performance/PerformanceChartsView.xaml` |
| 账户与绩效 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#绩效子页与明细) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/Performance/PerformanceExposureView.xaml` |
| 账户与绩效 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#绩效子页与明细) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/Performance/PerformanceFlowsView.xaml` |
| 账户与绩效 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#绩效子页与明细) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/Performance/PerformanceHistoryView.xaml` |
| 账户与绩效 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#绩效子页与明细) | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/Performance/PerformanceManualEntryView.xaml` |
| 账户与绩效 | 正式实现，合成实窗已验 | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/Performance/PerformanceWorkbenchView.xaml` |
| 账户与绩效 | 正式实现，合成实窗已验 | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/PerformancePage.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#插件管理实窗)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/PluginManagementPage.xaml` |
| 资料与税务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#投资账户与税务结果)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/ReconciliationPage.xaml` |
| 资料与税务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#导入历史和报表)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/ReportsPage.xaml` |
| 资料与税务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#投资账户与税务结果)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/TaxCalculationPage.xaml` |
| 账户与绩效 | 正式实现，合成实窗已验 | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/TradesPage.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#设置和任务中心)  | `src/Desktop/CRS.Desktop.Wpf/Views/Pages/WorkerStatusPage.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#计划窗口)  | `src/Desktop/CRS.Desktop.Wpf/Views/PluginPlanPickerWindow.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#计划窗口)  | `src/Desktop/CRS.Desktop.Wpf/Views/ScheduleEditWindow.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#存储验证日志和模型设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/AI/AiModelSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#存储验证日志和模型设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/DataCleanupSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#通知渠道设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/DingTalkSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#文档加密设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/DocumentSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#通知渠道设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/EmailSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#金融数据源和订阅设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/FinancialDataSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#存储验证日志和模型设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/LoggingSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#存储验证日志和模型设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/SecuritySettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#存储验证日志和模型设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/StorageSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#金融数据源和订阅设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/VpnSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#通知渠道设置)  | `src/Desktop/CRS.Desktop.Wpf/Views/Settings/WeChatSettingsView.xaml` |
| 设置、安全与服务 | [合成实窗首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#设置和任务中心)  | `src/Desktop/CRS.Desktop.Wpf/Views/SettingsWindow.xaml` |
| 设置、安全与服务 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#导入与工具弹窗) | `src/Desktop/CRS.Desktop.Wpf/Views/VaultWindow.xaml` |
| 插件公共组件与示例 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/PluginHost/CRS.Plugin.Wpf/PluginSectionNavigation.cs` |
| 插件公共组件与示例 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/PluginHost/CRS.Plugin.Wpf/Themes/PluginNavigation.xaml` |
| 插件公共组件与示例 | 待改或复核 | `src/Plugins/CRS.Plugins.Demo/DemoPage.xaml` |
| 选股 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#选股读取失败与恢复) | `src/Plugins/EquityResearch/CRS.Plugins.EquityResearch.Wpf/ScreeningPage.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/Equity/EquityDirectionView.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/Equity/EquityPage.xaml` |
| 市场研究 | [监控与配置操作首轮](../validation/DESKTOP_UI_ACCEPTANCE.md#按钮语义与市场研究) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/Etf/EtfPage.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/ExitAlerts/ExitAlertPage.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/ExitAlerts/JointExitStudyPage.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/IndustryValuation/IndustryResearchPage.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/IndustryValuation/SectorResearchPage.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/MarketCycle/IndexResearchPage.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/MarketCycle/MarketActivityKnowledgeView.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/MarketCycle/MarketBreadthView.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/MarketCycle/MarketCycleStudyPage.xaml` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/Navigation/NationalTeamWorkspacePage.cs` |
| 市场研究 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#市场研究页面与查询取消) | `src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation/Southbound/SouthboundPage.xaml` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球编辑器与作者选择) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/AuthorSelector.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球编辑器与作者选择) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/AuthorDetailsEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球编辑器与作者选择) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/AuthorEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球分类设置) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/BrowserSettingsEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球分类设置) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/CollectionFrequencyEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球分类设置) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/DirectoryPanel.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球采集状态和最近消息) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/LeadCoverageDetails.xaml` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球分类设置) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/LoginSessionEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球编辑器与作者选择) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/OpinionEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球编辑器与作者选择) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/PortfolioSettingsEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球编辑器与作者选择) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/PostBodyViewer.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球分类设置) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/StockVisibilityEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球编辑器与作者选择) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/Editors/WatchEditor.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球采集状态和最近消息) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/LeadPanel.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球市场分区与原帖) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/MarketStockSection.xaml` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球市场分区与原帖) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/PostBrowser.cs` |
| 雪球 | [合成实窗局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球采集状态和最近消息) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/PostList.xaml` |
| 雪球 | [侧栏或组合管理局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球组合管理与侧栏) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/WatchPage.xaml` |
| 雪球 | [侧栏或组合管理局部复核](../validation/DESKTOP_UI_ACCEPTANCE.md#雪球组合管理与侧栏) | `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/Presentation/WatchSettingsWindow.xaml` |
