# Desktop 界面验收 · 2026-12-27

[设计计划](../architecture/DESKTOP_REDESIGN_PLAN.md) · [视觉规范](../implementation/BRAND_VISUAL_SYSTEM.md) · [桌面实现](../implementation/DESKTOP_UI.md)

## 实际桌面程序

隔离构建的 Desktop 1.0.23 在 Windows 上执行完整自检，进程退出码为 0。税务、历史、汇率、绩效、任务中心与锁定流程使用原程序入口。绩效用内置合成资料经计算用例得到 14 项指标、2 项敞口，再从历史打开结果。最小窗口日志记录的绑定错误为 0，最终通过全程绑定检查。

[计算结果与双插件入口](desktop-ui/calculated.png) · [净值对比](desktop-ui/comparison.png) · [选中历史任务](desktop-ui/historical.png) · [锁定与验证](desktop-ui/vault.png) · [计划选中](desktop-ui/plans.png) · [执行日志](desktop-ui/log.png) · [后台状态无法确认](desktop-ui/unavailable.png)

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
| 投资绩效 | [改造前](desktop-ui/before-performance.png) → [1040×700](desktop-ui/performance-1040.png) · [最大化](desktop-ui/performance-max.png) | 合成样例四项摘要、趋势和五行分账户明细同时可读。右侧显示指数名称，实线与虚线可区分 |
| 绩效操作 | [净资产](desktop-ui/net-assets.png) · [指标与依据](desktop-ui/metrics.png) | 单一图表切换两组投影，返回对比图恢复两条序列。指标较多时在表内滚动 |
| 绩效状态 | [加载](desktop-ui/curve-loading.png) · [失败](desktop-ui/curve-error.png) · [空数据](desktop-ui/curve-empty.png) | 刷新时阻止重复提交并显示取消，取消后恢复。错误文字与恢复入口同区。错误样例由测试显式设置 |
| 交易 | [改造前](desktop-ui/before-trades.png) → [选中](desktop-ui/trades-1040.png) · [清空](desktop-ui/trades-empty.png) | 固定证券列。屏幕窄时只滚动表格，详情显示来源、账户、券商与净变动。清空数据后旧详情被移除 |
| 年度与原始资料 | [概览](desktop-ui/dashboard-1040.png) · [导入](desktop-ui/import-1040.png) · [历史](desktop-ui/history-1040.png) | 全年度历史和所选年度分开。导入步骤并排，主操作固定。历史分页留在表格外 |
| 结果与辅助窗口 | [税务](desktop-ui/tax-1040.png) · [FIFO 空状态](desktop-ui/fifo-1040.png) · [助手](desktop-ui/ai-history-1040.png) · [设置](desktop-ui/settings.png) | 区分不可确定与零。空表提供提示，助手显示当前不可用原因，设置保留搜索、草稿和底部保存区 |

## 插件同步复核

Desktop 1.0.23 在隔离目录加载国家队持仓与 ETF 观察 2.0.6、插件资源演示 1.0.0、观点追踪 1.0.5。实际打开市场研究和观点追踪，反复展开与收起侧栏，再返回导入历史。插件正文、标题栏与内置页面互斥。插件管理分别展示[待禁用且当前仍运行](desktop-ui/plugin-pending.png)与[恢复启用并收起侧栏](desktop-ui/plugin-fold.png)。自检还模拟保存失败，确认不会误报为待生效。开关仅操作临时目录。待禁用截图在隔离验收副本中额外等待 WPF 调度器进入 ApplicationIdle 后采集，确认系统管理已展开、插件管理可见且选中。主目录保留原导航自检时序，繁忙时早期截图可能仍处于动画中。

最终清单布局复测期间，曾两次在等候插件初始化阶段超过 15 秒。以相同程序和时限、进程优先级 AboveNormal 复测通过，退出码为 0。未改变插件加载策略或放宽超时条件，超时根因尚未确认。

| 场景 | 窗口证据 | 结果 |
| --- | --- | --- |
| 运行状态与启用配置 | [插件管理](desktop-ui/management.png) | 80 行合成清单，核对 1040、1280、1440 宽度。本次运行状态与重启后配置分别呈现 |
| 市场研究 | [ETF 份额](desktop-ui/etf-1040.png) · [等待](desktop-ui/etf-busy-1040.png) · [错误](desktop-ui/etf-error-1040.png) | 冻结市场、代码，份额和变化列靠右。刷新期间禁用重复请求，异常有文字和重试入口。独立慢查询检查覆盖 16 秒等待、失败保留清单和再次刷新 |
| 雪球观点追踪 | [展开导航](desktop-ui/watch-1040.png) · [收起导航](desktop-ui/watch-fold-1040.png) | 作者按钮使用共享样式。核对选中股票、高亮正文、双栏和分隔条。作者筛选、归档、组合与名单分页由专项测试覆盖 |
| 侧栏 | [折叠菜单日志](desktop-ui/compact-navigation.txt) | 35 项通过。修正插件管理页折叠后仍高亮“导入与记录”的问题。新增展开后指向当前插件、再次收起后只选中所属分类两项检查 |
| 标题栏 | [焦点验收日志](desktop-ui/menu-focus.txt) | 真实前台窗口下 1040、1280 两档通过 18 项检查，包括菜单命中、方向键、Esc 返回、快速切换、标题栏拖动区和离开清理。早期无前台句柄的失败已在恢复焦点后重测 |

## 如何复核

1. 在 Windows 使用 .NET 10、Release 和仓库锁文件构建 `tests/CRS.Tests.Wpf`。本次以 `c3c64b5e` 为隔离基线，复核时将界面变更应用到 `e5a143bf` 的 1.0.23 代码。实际执行目录为 `artifacts/desktop-redesign/combined/`。未发布安装包或升级 Worker。
2. 运行 `tests/Verify-WpfDesignSystem.ps1` 和 WPF 默认测试。使用同一测试程序分别执行 `--workspace-ui <目录>`、`--shell-brand-preview <目录>`、`--compact-navigation <目录>`、`--plugin-menu-focus <目录>`、`--plugin-header-native <目录>`、`--settings-ui <目录>` 与 `--plugin-management-preview <目录>`。严格焦点测试需前台桌面。
3. 运行 `tests/Plugin/CRS.Tests.SectorUi` 的 `--navigation`、`tests/CRS.Tests.WorkerEtf` 的 `--startup-ui` 和 WPF 的 `--xueqiu-author-list-checks`。另用本地 `artifacts/desktop-redesign/plugin-check` 临时宿主挂载两个插件的实际控件，注入示例数据，禁用后台读取。插件截图仅证明视图布局，不验证在线行情、真实作者或采集结果。
4. 主窗口测试调用 `Show()` 并检查已连接的窗口，再用 RenderTargetBitmap 记录 WPF 视觉树。11 条内置路由分别运行在 1040×700 与 1280×880，最大化绩效窗口记录 1936×1048（含窗口边界）。实际显示缩放 100%，96 DPI。80 行插件清单、服务状态与 120/144 DPI 标题栏采用组件渲染，单独记录。

## 复测与边界

- 原先整页随表格增长，交易详情和绩效图形可能落到窗口外。统一视口高度后，窗口检查验证了曲线实际可见、序列切换与底部详情的位置，使用清空样例确认不会残留上次选中的文件。
- 参数失效后曲线消失，界面保留可恢复入口。基准使用虚线，解决只凭颜色区分两条走势的问题。独立图表标签与工作台使用同一结果。绩效子视图预览覆盖七个区域。
- 计划编辑与执行日志测试宿主补齐正式资源和清理历史响应，按任务标识选取业务计划。验证空表达式拒绝、授权失败、修订冲突、双击路由、自动刷新、滚动与会话清理。后台状态测试覆盖正常、无法确认、存储故障三态，分别在 760、960、1180 DIP 检查恢复入口。
- 默认 WPF 回归、69 个 XAML 文件静态检查、设置、数据库与备份、自动锁定、折叠菜单、任务操作、后台状态栏、计划编辑、绩效组件与插件专项均使用隔离样例。设置截图的草稿目录来自测试，插件列表的模拟版本与当前安装状态无关。
- Windows 125% 和 150% 的实际窗口、跨屏拖动、系统高对比度开关与读屏器仍待设备验证。现有其余倍率只验证标题栏位图。高对比度已检查系统画刷映射与撤销，尚未逐个检查第三方控件。鼠标悬停、按下和焦点使用共享模板，自动检查覆盖部分控制项，未对所有控件逐一手动操作。
