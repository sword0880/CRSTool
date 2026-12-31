# 桌面界面、设置与插件导航

<a id="national-team-compact-header"></a>
<a id="plugin-navigation-ui"></a>
<a id="product-brand"></a>
<a id="settings-navigation"></a>
<a id="ui-arch-remediation"></a>

## 品牌与公共组件

产品名称“小财牛”、口号“财富有数，投资有度”由`ProductIdentity`集中定义；图标使用交付素材。工程、服务、协议、数据路径和密钥保护常量继续使用既有技术标识，不因显示名称调整而改变。

色彩、焦点、按钮、表格和状态样式只维护[品牌视觉规范](BRAND_VISUAL_SYSTEM.md)。公共时间和文档机制见[北京时间](BEIJING_TIME.md)及[文档组件](DOCUMENTS.md)，不在各页面复制实现。

## 工作区重设计

[方案与实施计划](../architecture/DESKTOP_REDESIGN_PLAN.md) · [WPF 实际窗口验收](../validation/DESKTOP_UI_ACCEPTANCE.md)

- 主窗口保留年度概览入口。导入、历史和交易仍属“导入与记录”。首次布局前恢复侧栏偏好，宽栏默认展开该组，窄栏收起内联子项并通过浮层访问。折叠首屏中记录和税务两项的间距应与相邻一级项一致。税务与报表、扩展工具和系统管理按原权限与路由组织。底栏保留可核实的后台状态，未取得状态时不用绿色成功或数字零代替。
- PageProvider 为缓存的内置页面统一挂接 NavigationPageLayout。Loaded 时按实际导航视口分配高度，Unloaded 时清理宿主绑定。表格内部滚动，交易明细或历史分页使用独立行。单独创建页面时不依赖导航祖先。
- 绩效工作台固定期间、币种和重算入口。账户选择、组合与回退口径放入展开区。摘要、趋势、分账户结果共用现有模型，指标依据与曲线互切。IsOperating 控制进度和取消，CurveFailed 标记更新异常。网络确认、回放和两类导出沿用既有命令。切换图形只选择已生成的序列。
- 交易页保留全部来源列和筛选，固定证券列，选中项驱动下方来源、账户及净变动。年度概览区分年度与全年度最近导入。导入、历史、税务、报表、任务、设置和助手沿用各自的提交、确认和取消机制。

### 设置与二级窗口

桌面设置和雪球设置共用 `UiSettingsNode`，由 TreeViewItem 负责分组折叠与键盘导航。内容区独立滚动，操作区固定。金融数据源页面通过“保存数据源”提交提供方设置，通用“保存设置”不代替它。密钥输入框的辅助功能名称只描述用途。

VPN 订阅地址默认用 PasswordBox 展示。勾选“显示地址”可以核对或修改，取消勾选、切换分类或保存前恢复遮蔽并清空明文编辑框，锁定时清除草稿。清理完成通知使用主布局独立行，确认命令和通知生命周期不变。底栏未取得健康采样时显示“服务状态未确认”，撤回旧数量并自动重试。[实机复核](../validation/DESKTOP_UI_ACCEPTANCE.md#真实后台窗口复核)。

[设置、任务及插件二级窗口复核](../validation/DESKTOP_UI_ACCEPTANCE.md#设置任务中心与插件二级页)

### 列表操作与状态反馈

- 导入历史保留页首刷新和归档视图切换。列表有内容时显示行命令，归档与恢复随视图互换。固定纳入汇总和任务类型两列，把保存时间、问题数排在长编号之前。原件提示、跨页汇总和分页位于表格下方。没有勾选时收起确认区，跨页仍有选择时保留移除、确认与清空入口。
- 报表导出与历史操作共用 UiCancelAction。命令可取消时显示对应按钮，继续使用原来的取消令牌和权限检查。年度汇率只显示一条 RateStatus，有源数据但筛选无匹配时改为调整筛选提示。
- 聊天历史没有数据源时禁用搜索，正文显示原因。区分读取中、没有记录、搜索无匹配和有历史待选择。晚到的请求不能收起后一次请求的加载提示。
- ETF 监控通过表格 HasItems、Busy 与 OperationFailed 控制无行时的反馈。有行时继续显示现有数据。日期列统一按 yyyy-MM-dd 呈现，时间戳沿用原来的转换器。雪球股票排序与数量同排，搜索独占下一行。主导航、股票清单和右侧原帖仍可独立操作。

[状态与交互验证](../validation/DESKTOP_UI_ACCEPTANCE.md#桌面与插件整体复核)

## 设置与独立窗口

设置使用两级分类、关键词搜索、独立滚动内容及底部固定保存区。分类元数据集中在`SettingsViewModel.Navigation.cs`；搜索只查分类元数据，不扫描用户输入或凭证。零匹配清空当前页；切换分类保留同一控件实例及草稿。

数据管理包含数据库与备份、运行资料清理；安全包含登录与验证、文档加密；通知包含邮件、钉钉和个人微信；运行与诊断提供桌面日志。通用保存不暗中发送测试通知，专项操作使用明确按钮。

设置内的数据库与备份页统一展示当前目录、工作区、加密备份、恢复和 PostgreSQL 隔离测试。备份使用独立模型，关闭设置时清除凭证。登录与验证、一次性二维码和认证恢复保留在其所属流程。详见[数据库与备份](DATABASE_BACKUP_MANAGEMENT.md)、[资料清理](RUNTIME_DATA_CLEANUP.md)和[认证指南](../guides/AUTH_IMPLEMENTATION.md)。

密码控件归各自名称域持有，父窗口统筹锁定、关闭和取消后的清理。表单拆分不改变保存、取消、焦点、授权和业务计算边界；合成截图不能代替实机凭证生命周期审计。

## 主窗口与插件页面

Desktop 和 WPF 验收程序共用 app.manifest 中的 PerMonitorV2 声明，维持 asInvoker 权限。窗口布局仍以 DIP 为准，应用不会修改显示器缩放或系统主题。

开发同步保留原生运行库，将 win-x64 原生 PDB 留在原编译目录。桌面宿主每批最多并行预检三个包，按可信索引顺序合并，加载前再次校验。插件的程序集加载和会话创建保持串行。导航自检用 Stopwatch 输出菜单等待毫秒数。详见[启动复盘及窗口验收](../validation/DESKTOP_UI_ACCEPTANCE.md)。

内置页面、插件页、任务中心及服务状态互斥显示；侧栏折叠后内容偏移实时跟随，返回普通页释放扩展页引用。先完成导航再异步刷新，迟到结果不能覆盖后来选择的页面。

宿主页面与内置导航共用侧栏。WPF UI 在布局中会恢复上次内置选择，宿主在布局后再次核对当前项和内容可见性，展开时显示所属分类，收起时只高亮当前分类。用户已离开或锁定时跳过恢复。

插件管理中的版本来自宿主已核验并选中的包。启用/禁用配置表示下次启动设置，写入成功后才更新待生效显示；不把它伪装为本次运行状态。保留键盘焦点、高对比选中、无障碍名称和有界列表布局。

国家队仅提供一个工作台入口，业务路由由`NationalTeamWorkspaceCatalog`登记、按需创建。菜单通过`IPluginShellHeader`移交同一实例至`TitleBar.Header`，不在正文重复一份；离开插件或锁定后清除顶栏引用。不能用标题栏同级覆盖层替代原生交互Header，否则原生命中可能将菜单当拖动区。

工作台集中“研究说明”按钮及空声明面板已移除；具体页面中的缺失、未核验和口径提示继续保留。ETF 采用紧凑页头、查询栏和可展开说明，监控表限制高度、冻结市场与代码列，表格到达边界后将滚轮交还当前页签。份额与成交额区分别处理缺失数据。读取期间禁用重复刷新，取消只在当前操作可取消时启用。异常与无匹配分开提示。

雪球观点追踪把市场、期间、作者和刷新放在同一工具区，股票与消息列表由分隔条调节。沿用作者选择器、全文与收起、右键菜单和分页行为。官方插件通过宿主动态资源取得文字、按钮与表格样式，不增加桌面程序集引用。

## 桌面程序与插件更新（main 的 WPF 1.0.2）

### 主程序自动更新

- 用户完成保险库解锁后，应用检查官方仓库的 `desktop-v*` 正式 Release；草稿和预发行不会作为正式更新候选。
- `DesktopUpdateService` 在后台下载桌面 ZIP 和 `SHA256SUMS.txt`，核对资产文件名、长度、SHA-256 及 GitHub Release 资产摘要。若发行同时提供 `SHA256SUMS.txt.p7s`，还会要求独立配置发布者指纹并核验 CMS/Authenticode。
- 下载完成不覆盖正在运行的目录。用户在左下角确认「安装更新」后，程序再次检查当前操作状态，安装到当前用户的 `%LOCALAPPDATA%\CRSTool\DesktopVersions\<版本>`，更新开始菜单快捷方式并启动新版本；旧版本目录保留。
- 应用内更新重启时，若新版未能启动或在认证窗口首次渲染前异常退出，旧进程会尝试拉起原版并恢复默认快捷方式。机器级安装通过固定管理器执行，可能提示提权。取消提权或无法核实回退目标时会显示原版位置。正常取消、启动超时和异常回执不会自动切换默认版本。详见[默认入口恢复规则](../architecture/INSTALLATION_DIRECTORY_CLEANUP_PLAN.md)。
- 校验失败、网络/限流异常或磁盘/权限检查失败时停止安装，保留当前可运行版本。无签名发行的信任来源是指定 GitHub 仓库、HTTPS 和 SHA-256，不等同于代码签名。
- 首次安装器由 Inno Setup 6.7.4 构建，采用 per-user 模式，不要求管理员权限，依赖 .NET 10 Desktop Runtime x64。应用内更新直接使用已校验 ZIP，不调用首装 Setup EXE。
- **发行状态：** 以上能力在 main 的 WPF 1.0.2 源码中；已发布桌面 1.0.1 仍是手动 ZIP，没有 Setup EXE，也没有自动更新器。1.0.2 尚未正式发布。

### 桌面插件独立更新

**本机开发安装**使用 [New-LocalDesktopCandidate.ps1](../../tools/desktop/New-LocalDesktopCandidate.ps1)。本机并排安装序号通过 `CrsLocalDesktopVersion` 传入桌面项目，不改写正式的桌面、Worker 或插件版本。开发构建使用当前宿主 DLL 重新编译国家队与观点追踪，随安装包写入插件索引。不同桌面构建的独立插件选择记录仍隔离，原有启停偏好继续生效。

```powershell
# 选用未占用且高于现有安装的本机序号。去掉 -Install 可只做打包验收。
./tools/desktop/New-LocalDesktopCandidate.ps1 -Version 1.0.33 -OutputDirectory ./artifacts/local-desktop-33 -Install
```

本机包先验证纯宿主，再检查两份插件的清单、共享组件和逐文件摘要。安装前后均在隔离工作区打开市场研究、观点追踪和插件管理。输出目录保留管理页截图与 `build-evidence.json`。本机开发包不用于 GitHub 发布。官方发行继续使用 `-HostOnly` 和纯宿主审计。GitHub 的 WPF 版本是精确目标，Worker 版本是最低要求。共享 DLL、协议或插件结构不匹配时，不能直接复用不同版本的官方包。

- 插件管理页为观点追踪 `crs.xueqiu-watch` 和国家队 `crs.national-team` 提供独立更新通道；两个插件有各自的 GitHub Tag 前缀和资产名。
- 插件包绑定目标 WPF 版本/构建、插件 ID、Schema、Worker 协议、入口程序集和共享宿主程序集 SHA-256；插件版本选择按 WPF 版本与构建 MVID 隔离。
- 客户端从官方 GitHub Release 下载并核对资产摘要及包内逐文件哈希。下载后只进入 Pending 暂存状态，不会在运行中覆盖 DLL。
- 重启 WPF 后由 PluginRuntime 选择候选，完成插件会话、路由和 Dispatcher 页面验证后才确认新版本；失败则拒绝候选并恢复上一可用版本选择，必要时再次重启。
- 官方插件目录仅支持已登记的第一方插件。安装前需匹配目标宿主并验证共享组件。

## 验证和限制

静态门禁`tests/Verify-WpfDesignSystem.ps1`检查XAML、资源键、颜色基线和日期格式。实际窗口入口包括WPF的`--settings-ui`、`--database-backup-ui`、`--data-cleanup-progress-ui`、`--compact-navigation`、`--plugin-header-native`及`--plugin-management-preview`，以及SectorUi的`--navigation`。

插件菜单的选中状态由 PluginSectionNavigation.Select 在页面成功打开后更新。PluginNavigation.xaml 通过 IsChecked 表示当前页，IsHighlighted 显示临时高亮，IsKeyboardFocused 和 IsMouseOver 区分焦点框与指针悬停。IsPressed 的前景和背景覆盖其他状态，勾选图形继承当前前景色。菜单项不在悬停时切换业务页面。

Select 同步更新 UI Automation 的 ItemStatus。每次成功导航只保留一个“当前分类”和一个“当前页面”，切换时清空旧项。分类保留 ExpandCollapse，子项保留 Invoke。导航项用 IsChecked 显示勾选，未启用 IsCheckable，避免导航失败时提前切换或再次点击时取消当前页。名称和帮助文本不随焦点移动而改变。

[状态规范](BRAND_VISUAL_SYSTEM.md#插件顶栏与目的地菜单) · [实操截图与可访问性复核](../validation/DESKTOP_UI_ACCEPTANCE.md#插件菜单的当前位置)

标题栏命中、鼠标/键盘焦点及辅助功能需要对应的原生窗口验证。普通Window中调用事件、合成截图或虚拟Invoke不能证明标题栏真实可点击；缺少交互前台时应保留未完成状态。桌面开发包同步不代表当前已运行窗口已经加载新代码，也不代表已安装Worker已更新。

## 状态栏简化（2026-11-06）

按用户确认移除右下角“最近同步”入口及专用历史轮询；状态栏保留服务健康、运行/等待数量和异常入口。同步执行的完成时间仍可在任务中心的执行记录中查看。相关验收记录位于 `artifacts/footer-without-recent-sync-20261106/`。

历史与导入页在 2026-11-06 首次验证导航视口高度绑定。当前挂接点已集中到 PageProvider，见本页工作区重设计和窗口验收记录。


## 桌面自动更新与独立插件更新

### 桌面更新

- 解锁后，`DesktopUpdateService` 从指定 GitHub 仓库的 `desktop-vX.Y.Z` 正式发行中筛选适用版本，过滤草稿、预发行和不完整资产。
- 系统安装版自动下载 Setup EXE 和校验清单，校验长度、SHA-256、GitHub 资产摘要（如有）及适用签名；确认工作区空闲后调用 Windows `runas`，由 Windows UAC 完成必要的管理员授权。Inno Setup 静默执行安装事务并验证目标版本，成功后空闲时自动重启。
- 更新期间左下角仅显示简短状态（不含版本号）；悬停或打开「设置 → 关于」查看版本、真实下载大小及百分比、校验/安装阶段、失败原因和可用的日志路径。取消管理员授权或安装失败时保留可重试的已验证缓存；同一进程内同一版本不重复自动弹出提权提示，用户可手动重试。锁定工作区时取消尚未开始的操作；已启动的事务不强制中断，重新解锁后接续重启。
- 便携 ZIP 安装仍自动下载并校验，但由用户确认安装，不请求管理员权限。系统安装版位于 `%ProgramFiles%/CRS/Desktop/<版本>`，便携更新位于 `%LOCALAPPDATA%/CRSTool/DesktopVersions/<版本>`。
- 无签名发行以指定 GitHub 仓库、HTTPS 及 SHA-256 为信任边界；签名发行须校验独立确认的发布者证书及签名。安装失败保留原版本，诊断日志提供具体错误。

### 桌面插件独立更新

- 当前支持两个固定官方通道：观点追踪 `plugin-xueqiu-watch-vX.Y.Z`、国家队 `plugin-national-team-vX.Y.Z`。插件 ZIP 文件名同时绑定插件版本和目标 WPF 版本。
- `DesktopPluginReleaseService` 检查正式 Release、资产状态/大小和 GitHub SHA-256；下载后校验包内逐文件哈希。插件清单还须匹配 PluginId、插件 Schema、Worker 协议、唯一入口程序集、仅 `navigation` 能力以及当前 WPF 版本。
- `desktop-host.json` 保存 WPF 共享程序集基线；加载前逐一核对当前宿主的 `CRS.Plugin.Wpf.dll`、`CRS.Plugin.Abstractions.dll`、`CRS.Worker.Ipc.dll` 等共享组件，防止把为另一版宿主构建的插件放入当前进程。
- 更新包先暂存并记录 Pending；重启 WPF 后才切换到候选版本。插件会话启动、导航路由和页面验证全部成功后才确认为 Active。若启动中断或校验失败，恢复上一可用版本并提示重启；不做热替换。
- 官方目录仅列已登记通道。本机已有随桌面构建的插件时，目录会展示其安装和运行状态。Worker 插件随后台服务单独维护。

### 自动化验证入口

`tests/CRS.Tests.Wpf` 已增加 `--desktop-release-checks`、`--desktop-plugin-update-checks` 和 `--desktop-plugin-package-checks` 检查，并已写入 WPF UI design workflow。当前功能代码基线 `03aeeb8` 尚无对应 Actions 运行记录；在该 head 的工作流实际通过前，不将这些检查记为已验证。


## WPF 锁定、解锁、退出生命周期（2026-12-17）

桌面进程生命周期已由 `DesktopLifecycle` 统一管理，避免把窗口关闭、保险库锁定和应用退出混为一谈。

- `LockWorkspace` 仅接受 Active → Locking；重复系统事件不会再次开始清理。
- 锁定隐藏并清理旧工作区、取消后台操作、锁定保险库、关闭旧窗口，完成后重新进入独立认证流程。
- 旧工作区关闭事件只在生命周期仍为 Active 时请求进程退出；Locking 阶段关闭旧窗口是预期动作。
- `RequestExit` 负责显式请求退出，`OnExit` 负责幂等释放进程级资源。
- `RestartWithDesktopUpdate` 必须先进入 Updating；只有 Updating 状态允许在 OnExit 启动暂存的新程序。
- 数据库恢复对话框与系统锁定共享同一状态转换，防止重复关闭和重复重建工作区。

Windows Hello 仍是认证提供方；远程桌面断开/重连通过 Windows 会话事件触发锁定/重新认证，不应直接退出进程。完整状态机、状态转换表及测试命令见 [桌面生命周期架构](../architecture/DESKTOP_LIFECYCLE.md)。
