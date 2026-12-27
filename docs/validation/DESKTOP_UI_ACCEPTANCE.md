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

Desktop 1.0.23 在隔离目录加载国家队持仓与 ETF 观察 2.0.6、插件资源演示 1.0.0、观点追踪 1.0.5。实际打开市场研究和观点追踪，反复展开与收起侧栏，再返回导入历史。插件正文、标题栏与内置页面互斥。插件管理分别展示[待禁用且当前仍运行](desktop-ui/plugin-pending.png)与[恢复启用并收起侧栏](desktop-ui/plugin-fold.png)。自检还模拟保存失败，确认不会误报为待生效。开关仅操作临时目录。截图前等待布局完成，断言展开时选中“插件管理”，收起时只有“系统管理”高亮。

首轮两次初始化超过 15 秒，提高进程优先级只能作为诊断。本文后续复盘使用 Normal 进程与默认构建复测，未放宽等待上限。

| 场景 | 窗口证据 | 结果 |
| --- | --- | --- |
| 运行状态与启用配置 | [插件管理](desktop-ui/management.png) | 80 行合成清单，核对 1040、1280、1440 宽度。本次运行状态与重启后配置分别呈现 |
| 市场研究 | [ETF 份额](desktop-ui/etf-1040.png) · [等待](desktop-ui/etf-busy-1040.png) · [错误](desktop-ui/etf-error-1040.png) | 冻结市场、代码，份额和变化列靠右。刷新期间禁用重复请求，异常有文字和重试入口。独立慢查询检查覆盖 16 秒等待、失败保留清单和再次刷新 |
| 雪球观点追踪 | [展开导航](desktop-ui/watch-1040.png) · [收起导航](desktop-ui/watch-fold-1040.png) | 作者按钮使用共享样式。核对选中股票、高亮正文、双栏和分隔条。作者筛选、归档、组合与名单分页由专项测试覆盖 |
| 侧栏 | [折叠菜单日志](desktop-ui/compact-navigation.txt) | 35 项通过。修正插件管理页折叠后仍高亮“导入与记录”的问题。新增展开后指向当前插件、再次收起后只选中所属分类两项检查 |
| 标题栏 | [最新实操](desktop-ui/plugin-menu/verification.txt) · [修改前的解锁复测](desktop-ui/menu-unlocked.txt) · [早期记录](desktop-ui/menu-focus.txt) | 两种宽度均通过真实指针测试和键盘焦点检查，详见下节 |

## 插件菜单状态实测

2026-12-27 在 Windows 前台以正常优先级运行。修改前，鼠标移到第三项时 IsMouseOver 和 IsHighlighted 已为真，行底色却与面板都是白色。修改后用同一组两类五项菜单复测，保持当前页为“ETF份额与市场成交”。下表是实际屏幕中主窗体顶部 222 像素的直接截图，包含原生弹层，未另行合成。数据为隔离的 ETF 样例。

| 操作 | 1040×700 | 1280×880 | 验收结果 |
| --- | --- | --- | --- |
| F4 展开，用方向键移到第二项 | [键盘焦点](desktop-ui/plugin-menu/keyboard-1040.png) | [键盘焦点](desktop-ui/plugin-menu/keyboard-1280.png) | 第一项保留勾和浅橙底，第二项灰底加 2 DIP 焦点框 |
| 指针移到第三项 | [悬停](desktop-ui/plugin-menu/hover-1040.png) | [悬停](desktop-ui/plugin-menu/hover-1280.png) | 第三项出现灰底，第一项仍为当前页，路由不变 |
| 在第一项按住左键 | [按住](desktop-ui/plugin-menu/pressed-1040.png) | [按住](desktop-ui/plugin-menu/pressed-1280.png) | 深橙底、白字、白勾。松开后按压状态解除、菜单关闭，未重复打开 ETF 页面 |
| 在子项按 Esc | [返回](desktop-ui/plugin-menu/escape-1040.png) | [返回](desktop-ui/plugin-menu/escape-1280.png) | 弹层关闭，焦点回到“资金与持仓”，分类边框可见 |
| 切换至第二个分类 | [行业与估值](desktop-ui/plugin-menu/industry-1040.png) | [行业与估值](desktop-ui/plugin-menu/industry-1280.png) | 只保留行业菜单，未提交新路由，资金与持仓仍标识当前分类 |

![选中与键盘焦点同时可见](desktop-ui/plugin-menu/keyboard-1040.png)

[本轮前台记录](desktop-ui/plugin-menu/verification.txt)包含实际指针与窗口检查，以及严格焦点和原生菜单两次回归。三个进程都返回 0。后两次运行相同的 18 项检查，均为 FocusVerification=Verified。两种窗口宽度下，资金与持仓弹层均为 250×152 DIP，行业与估值均为 250×106 DIP。状态切换未改变行高或弹层尺寸。

默认 Release 构建零警告、零错误，69 个 XAML 文件静态检查通过。核对宿主、实操测试和三个开发包中的 CRS.Plugin.Wpf.dll，文件内容一致。随后以 Normal 优先级执行桌面插件导航自检，菜单等待 5,255 ms，读取三个插件版本，折叠、展开、返回历史及启停恢复检查通过，进程退出 0。

### 复核步骤

1. 使用下文两个前台测试入口核对菜单命中、焦点、分类切换、Esc 和离开清理。交互测试期间需保持桌面解锁。
2. 在市场研究工作台选中 ETF，按表中顺序操作。截图时保留主窗口及独立弹层，检查项之间的区别。窗口视觉树单独渲染无法记录弹层。
3. 本轮额外使用本机隔离宿主 `artifacts/desktop-redesign/unlocked-check`，加载实际 NationalTeamWorkspaceCatalog 和 ETF 页面，禁用后台查询。F4、方向键、Esc 使用 WPF 路由键事件。鼠标悬停与按压使用 Windows 指针和左键事件，按下前确认前台窗口、目标弹层句柄和当前项。未操作真实账户。
4. 初测在移动指针后固定等待 240 ms，两次未通过悬停断言。复测增加小幅指针移动并等待控件实际进入悬停状态，保留原断言。只有前台、命中、高亮、勾选与按下的状态检查通过才记录相应截图。最终两种宽度在同一次运行中通过。

## 解锁后的菜单复测

以下为修复高亮前的记录，当前样式以上节的前台截图为准。

2026-12-27 在 Windows 交互桌面以 Normal 优先级运行隔离 Release 版 CRS.Tests.Wpf.exe。启动前核对桌面和插件界面源文件，使用上轮默认构建及 PerMonitorV2 清单。进程独立启动两次，使用合成导航项，无正式凭证、订阅或采集操作。

| 入口 | 窗口宽度 | 结果 |
| --- | --- | --- |
| `--plugin-menu-focus` | 1040、1280 DIP | 18 项通过，FocusVerification=Verified，退出 0 |
| `--plugin-header-native` | 1040、1280 DIP | 同一组 18 项通过，FocusVerification=Verified，退出 0 |

两次执行复用同一组断言，不累计为 36 个不同场景。测试核对前台 HWND 和 WM_NCHITTEST，使用 UI Automation 展开和调用菜单项，以 WPF 路由键事件验证方向键与 Esc。两个宽度都确认首次展开焦点、向下进入子项、两组往返只留一个弹层、选择目的地同步正文、Esc 返回触发项、快速切换只留最后一组。余下栏位可拖动，返回导入历史会释放菜单与焦点引用。解锁后原有断言直接通过，未放宽焦点条件。

[两次前台原始记录](desktop-ui/menu-unlocked.txt) · [1040 顶栏](desktop-ui/menu-return-1040.png) · [1280 顶栏](desktop-ui/menu-return-1280.png) · [锁屏对照](desktop-ui/menu-retest.txt)

上面两张是测试末尾关闭菜单后的窗口，正文为空的测试控件。缩略图不能证明弹层可见。打开状态和业务页布局另行检查如下。

| 状态 | 窄窗 | 标准窗 | 观察 |
| --- | --- | --- | --- |
| 资金与持仓 | [1040](desktop-ui/menu-holdings-1040.png) | [1280](desktop-ui/menu-holdings-1280.png) | 3 个条目，250×152 DIP，起点 (222, 41)，当前 ETF 项以强调色显示 |
| 行业与估值 | [1040](desktop-ui/menu-industry-1040.png) | [1280](desktop-ui/menu-industry-1280.png) | 2 个条目，250×106 DIP，起点 (338, 41)，两个名称完整 |
| 加载与禁用 | [1040](desktop-ui/menu-busy-1040.png) | [1280](desktop-ui/menu-busy-1280.png) | 数据表仍保留 6 行合成数据，刷新禁用，取消可用 |
| 异常与恢复 | [1040](desktop-ui/menu-error-1040.png) | [1280](desktop-ui/menu-error-1280.png) | 读取失败文字可见，刷新恢复，取消禁用。只验证状态展示，没有触发真实重试 |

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

本机只检测到一块 1920×1080、96 DPI 屏幕。桌面和测试应用均嵌入同一 PerMonitorV2 清单。验收程序向本进程已显示的窗口发送 WM_DPICHANGED，逐页切换到 120、144 并恢复至初始 96 DPI。每次验证 WPF 实际 DPI、合成目标变换矩阵和 1040×700 DIP 视口。11 页共 33 次，输出分别为 1300×875、1560×1050 和 1040×700 像素。另有两张系统配色截图。全套结果保存在本地 artifacts/desktop-redesign/normal/dpi5/，以下选取关键页面。

| 检查 | 125% | 150% | 系统画刷映射 |
| --- | --- | --- | --- |
| 绩效摘要、曲线及五行账户 | [窗口](desktop-ui/performance-dpi-120.png) | [窗口](desktop-ui/performance-dpi-144.png) | [绩效](desktop-ui/performance-system-brushes.png) |
| 交易当前行、冻结列和底部详情 | [窗口](desktop-ui/trades-dpi-120.png) | [窗口](desktop-ui/trades-dpi-144.png) | [交易](desktop-ui/trades-system-brushes.png) |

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
- 已完成原生菜单、真实鼠标悬停与按压、键盘导航和子项焦点可辨性检查。读屏器播报仍待验证。当前窗口 DPI 和系统画刷测试未切换 Windows 全局设置。实际 125%／150% 系统缩放、双屏拖动、对比度主题切换及第三方图表在此主题下的显示仍需设备验证。
