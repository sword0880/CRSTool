# 小财牛全局视觉规范

[已确认方案](../architecture/DESKTOP_REDESIGN_PLAN.md) · [真实窗口与插件截图](../validation/DESKTOP_UI_ACCEPTANCE.md)

所有现有及新增 WPF 界面均遵循[方案 02 的评审规则](../architecture/DESKTOP_REDESIGN_PLAN.md#方案-02--财务看板概念稿)，范围见[全界面清单](../architecture/WPF_DESIGN_COVERAGE.md)。先核对内容与操作，再评审信息层级、布局、字号、金额对齐及状态。以 DIP 和共享资源描述布局，保留原生控件模板、系统缩放、键盘操作及高对比度。概览、投资绩效和交易记录通过 UiFinance 系列样式引用 BrandWorkspace 系列画刷。蓝色用于工作区主操作与选中态，组合使用蓝色实线，基准使用灰色虚线。盈亏继续使用独立语义色。

主窗口统一在小财牛右侧的 40 DIP 标题栏显示菜单路径。保留侧栏按钮、拖动区域和系统窗口按钮，过长路径省略显示。折叠导航时仍显示分类和叶子菜单，插件接管顶栏时隐藏路径，离开后恢复。不得把账户名、文件系统路径、检索内容或其他隐私数据拼入路径。独立窗口沿用原生标题区，内容区不重复添加导航行。

## 桌面工作区

- 按内容优先级分配空间。首行交代范围和操作，第二层展示汇总或筛选，余下高度给主表或图表。详情、分页和确认按钮保留在滚动区外。只在需要独立交互边界时使用容器，连续数据优先用 UiDivider 分隔。
- 尺寸按 DIP 计算。UiPageInset 为左右 18、上下 12，分区间距采用 4、8、12、16、24。主标题 21、正文 13 至 14、提示 12。工作台四列摘要采用 19，长金额可换行。中文优先 Microsoft YaHei UI，数值用 UiNumberFont 和等宽数字。
- 工作区标签沿用 UiWorkspaceTab。工具区常规按钮最小高度 32，独立次要图标使用 UiToolbarIconButton 和 17 DIP 线性图标，当前动作可使用 UiPrimaryButton，次要动作使用 UiSecondaryButton。禁用遵循命令和权限，确认或取消在原流程内完成。键盘焦点、悬停、按下和禁用样式由共享模板控制。
- 只读、可筛选、紧凑和编辑表格分别使用 UiReadOnlyDataGrid、UiFilterableDataGrid、UiDenseDataGrid、UiEditableDataGrid。数据行通常 36，密集行 30，交易与 ETF 行 32。保留排序、过滤、复制和虚拟化。UiGridText 垂直居中，UiNumericCell 数值右对齐。未知金额与零严格区分，格式遵循[金额规则](AMOUNT_PRESENTATION.md)。
- 缺少数据时把 UiEmptyHint 的 DataContext 绑定到同一表格或标签控件，按照过滤后的 HasItems 决定是否显示。状态说明和取消入口不覆盖可读数据。失败保留具体错误与恢复入口，不用零替代缺失值。业务盈亏使用 BrandGainBrush 与 BrandLossBrush 并带正负号，净划入、现金流和交易扣款保持中性。趋势组合用 BrandPortfolioBrush 实线，基准用 BrandBenchmarkBrush 虚线。
- 应用末尾的 HighContrastPalette 在系统高对比度下覆盖共享画刷。主操作前景取 BrandOnAccentBrush，工作区根容器直接绑定 BrandCanvasBrush，避免窗口初始化写入固定背景。选中行使用 BrandPressedSurfaceBrush 与 BrandSelectionTextBrush，系统对比度下配对映射到 HighlightBrush 和 HighlightTextBrush。次要信息使用 UiGridSecondaryText，选中时跟随行文字。退出高对比度后清空覆盖。第三方控件、图表缓存和系统模式切换要另做实机复核。

### 二级导航与独立窗口

- 桌面设置和插件设置复用 `UiSettingsNode`。标题行最小高度 32 DIP。当前分类用浅橙底和左侧 3 DIP 标记，悬停只作用于指针所在行，键盘焦点使用单独的轮廓。保留树形展开箭头与键盘操作。
- 固定目录搜索、紧凑页头和底部操作，表单独立滚动。保存范围写在操作附近，切换分类保留未提交的草稿。
- 长标识与链接使用 `UiEllipsisCell` 省略显示，悬停可读全文。任务进度和等待原因允许换行，横向滚动时保留任务名称。主次操作优先使用 `UiPrimaryButton` 和 `UiSecondaryButton`，避免在窗口内重写按钮模板。

- 全局完成通知在工作区与状态栏之间占独立一行，长消息允许换行。不得覆盖筛选器、当前表格或插件操作。未取得最新健康采样时显示“服务状态未确认”和占位数量，明确故障沿用故障文案。
- 历史列表先展示业务名称与中文状态，未知值保留后台原文。图表没有有效点时收起坐标轴，分别解释读取失败、无观测值或选择为空。
- 带访问凭据的订阅地址采用遮蔽输入。用户选择显示后才提供可编辑明文，离开分类恢复遮蔽，锁定时清空两种输入。

### 表格与操作反馈

- 把刷新和视图切换留在列表外，选择行后出现的长提示与确认区放在表格下方。横向滚动时保留识别和勾选列。频繁核对的时间、数量优先于长编号。
- 对仅在进行中有意义的取消操作，使用 UiCancelAction，命令无法取消时收起。长期可用的操作仍显示禁用状态，保持位置稳定。
- 同一区域只显示一条无数据原因。优先说明正在处理或操作失败，有来源行时再区分筛选无匹配。表内提示不遮挡数据和筛选入口，正文使用 UiHintText，异常使用 BrandStatusErrorBrush。
- 窄栏优先保证搜索宽度。排序与计数同排，搜索和清单等宽。日期列使用 yyyy-MM-dd，时间列标明原有时区。见[工作区复核](../validation/DESKTOP_UI_ACCEPTANCE.md#桌面与插件整体复核)。

### 插件顶栏与目的地菜单

分类标题保留当前分类的强调色。展开时加浅橙底和边框，按下时加深底色。菜单项的当前页面、鼠标位置和键盘焦点是三个独立状态。

| 状态 | 子项反馈 |
| --- | --- |
| 默认 | 常规字重，避免继承所选分类的粗体 |
| 当前页 | BrandWorkspaceTagBrush 底色、BrandWorkspaceLabelBrush 半粗文字、右侧勾选。移动指针或焦点不取消勾选 |
| 悬停 | BrandHoverSurfaceBrush 灰底，保留当前页勾选 |
| 键盘焦点 | 指针不在该行时，使用 2 DIP 的 BrandAccentBrush 轮廓，区别于仅悬停 |
| 按住 | BrandAccentBrush 实色底，BrandOnAccentBrush 文字，勾选标记跟随前景色。松开后由原生命令决定后续状态 |
| 禁用 | 降低不透明度，沿用原生禁用行为 |

分类标题与箭头使用同一前景色，当前分类使用 BrandWorkspaceLabelBrush。按住分类时配对使用 BrandWorkspaceSelectionBrush 和 BrandSelectionTextBrush。系统配色下悬停底色可能和面板相同，因此分类和子项都使用 BrandMenuHoverBorderBrush，默认透明，系统对比度映射为 WindowTextBrush。子项键盘焦点仍优先使用强调色轮廓。

读屏接口通过 ItemStatus 分别标记“当前分类”和“当前页面”。悬停、聚焦、展开其他分类不改变当前位置。名称只含功能标题，操作提示和数据说明保留在 HelpText。

行内预留勾选位和边框位置，状态变化不挤动文字。由 PluginNavigation.xaml 统一实现。见[前台实测](../validation/DESKTOP_UI_ACCEPTANCE.md#插件菜单状态实测)。

## 单一来源
- 认证窗口现有暖白底与橘红色是品牌基线，强调色 #C13D24；其他功能页和插件不自行定义蓝色主色。
- 品牌色值只允许在 `src/Desktop/CRS.Desktop.Wpf/Styles/BrandPalette.xaml` 中定义，使用 `{DynamicResource BrandAccentBrush}` 等语义资源。
- `SharedStyles.xaml` 是公共按钮、卡片、页面标题、指标卡和表格的唯一默认样式来源。局部 XAML 可以调整布局、尺寸、业务状态，但不得复制整套按钮模板或单独配置另一套主色。
- `App.xaml` 按顺序加载 WPF-UI Light、Controls、BrandPalette、SharedStyles、HighContrastPalette。启动时用 BrandWorkspaceActionBrush 初始化 WPF-UI 全局操作色，品牌标记仍使用独立资源。
- 插件通过 Application.Resources 使用相同资源；不要在插件程序集放另一份品牌调色板。

## 操作按钮

同一操作区只突出一个首要动作。切换编辑上下文时，原先的主操作可以降为次要操作。动态创建按钮、工具栏、表格和独立弹窗都复用共享样式。错误提示、财经涨跌与品牌导航使用各自的资源。参见[原生按钮和插件实窗](../validation/DESKTOP_UI_ACCEPTANCE.md#按钮语义与市场研究)。

### 工具栏图标与文字（2027-01-02 用户确认）

- 对刷新、搜索、编辑、展开/收起、金额显示/隐藏等高频且语义明确的次要操作，在紧凑表格工具栏或行操作区优先使用统一的线性图标。复用已有 WPF-UI/Fluent 图标与共享按钮样式，统一图标尺寸、间距及命中区域，不为图标化引入另一套资源。
- 保存、确认、导入、立即执行等主要业务操作保留明确文字，可搭配同体系图标；删除及其他危险操作保留文字与原确认流程。容易误解、低频或需解释对象的操作不强制图标化。
- 仅图标按钮必须提供准确的 `ToolTip`、`AutomationProperties.Name` 与适用的禁用原因。开关图标、提示和可访问名称随实际状态变化（如显示/隐藏金额），不得改变原命令、权限、隐私遮罩、确认或键盘行为。复用主蓝、次中性、危险红的语义资源，金融涨跌和状态色保持独立。
- 与按钮语义统一同批验收：检查宿主、已安装插件、动态按钮和弹窗；覆盖常用/最小窗口、DPI、键盘焦点、悬停、按下、禁用、高对比资源、图标可辨识与有效命中。通过实际合成 WPF 窗口检查表格空间、操作可发现性和无障碍名称，记录尚未验证的真实系统条件，不以截图或编译冒充交互验收。

## 语义角色
| 角色 | 资源 | 用途 |
|---|---|---|
| 主要操作 | BrandWorkspaceActionBrush / BrandWorkspacePressedBrush | 蓝底白字，悬停、按下时加深。原生 PrimaryAction、UiPrimaryButton、UiFinanceAction 与 Wpf.Ui 的 Primary 共用 |
| 次要操作 | UiSecondaryButton / UiGhostButton | 中性的刷新、取消、暂停、普通查询和配置操作，沿用原有命令和权限 |
| 不可逆操作 | UiDangerButton | 仅永久删除等危险操作使用红色，仍须走原确认流程 |
| 聚焦与悬停 | BrandWorkspaceLabelBrush / BrandBorderStrongBrush | 键盘焦点、悬停强调 |
| 页面背景 | BrandCanvasBrush | 主窗口、插件承载层、设置及辅助窗口 |
| 内容卡片 | BrandSurfaceBrush / BrandSurfaceAltBrush | 卡片、信息面板和次级表面 |
| 低强调底色 | BrandWorkspaceTagBrush / BrandPressedSurfaceBrush | 摘要、说明、选中背景 |
| 分隔线 | BrandBorderBrush / BrandBorderSubtleBrush | 卡片、表格、列表分隔 |
| 品牌字体 | BrandTextPrimaryBrush / BrandTextSecondaryBrush / BrandTextMutedBrush | 主要、辅助和弱提示文字 |

**状态色不一刀切**：错误、成功、风险、预警等必须保留语义区别，不能将所有绿色或红色业务标记替换成品牌橘红；投资图表的多序列数据色也不强行统一。

## 修改纪律
1. 新增页面优先使用 UiPageTitle、UiSectionTitle、UiHintText、UiToolbar 和语义按钮样式。旧页面可继续使用 PageTitle、Subtitle、ActionButton、PrimaryAction。
2. 禁止再使用旧蓝色主色 #2563EB、#EFF6FF、#DBEAFE、#F0F5FF、#1E3A8A 编写新页面；如确为金融图表序列色，应写明其数据语义。
3. 禁止在业务页面重新创建整套 Style/ControlTemplate 用于主按钮；确需特殊控件请抽出 SharedStyles 中的语义样式。
4. 如修改品牌颜色，仅更新 BrandPalette.xaml。WPF-UI 全局操作色从 BrandWorkspaceActionBrush 读取，不重复定义十六进制色值。

## 主窗口品牌栏

- `MainWindow.xaml` 使用 40 DIP 标题栏，左上角使用独立的 32 DIP 侧栏开关，旁边显示 30 DIP 牛头 Logo 和「小财牛」。主界面不再重复显示口号；认证页口号与交付素材保持不变。
- 品牌区通过 `Navigation.IsPaneOpen` 统一切换宽度，展开 220 DIP、收起 64 DIP。无偏好时默认展开，用户操作后记忆折叠状态。收起保留开关和 Logo，隐藏文字；侧栏主体继续交给 WPF-UI `NavigationView`。
- 隐藏 NavigationView 自带折叠按钮，避免出现两个入口；标题栏按钮只反转同一个 `IsPaneOpen`，已有 `PluginSurface` 偏移、内置页面及插件互斥规则沿用该状态。不要为某插件复制侧栏布局。
- 插件页眉的交互内容放在`TitleBar.Header`，不覆盖原生标题栏拖动区域；点击区域只覆盖真实按钮，`WindowChrome.IsHitTestVisibleInChrome` 确保标题栏按钮能接收点击；点击 Logo 与文字不切换侧栏，拖动使用其右侧的标题空白区。保留系统最小化/最大化/关闭按钮。
- 切换按钮样式唯一来源为 `SharedStyles.xaml` 的 `BrandNavigationToggle`，含鼠标悬停、按下、键盘焦点与禁用态。折叠/展开的动态提示和箭头在 `MainWindow.xaml` 根据 `Navigation.IsPaneOpen` 切换，不引入额外主题色。
- WPF 脱离窗口生命周期的视觉回归：`dotnet run --project tests/CRS.Tests.Wpf -c Release -- --shell-brand-preview artifacts/brand-header-preview`。分别输出 1040、1280、1440 宽度、展开/收起截图，并检查按钮点击、品牌图文、插件偏移及拖拽命中。**该预览不能替代 Windows 实际显示/窗口拖拽、DPI、最大化及插件会话实测。**

## 验收
- 身份认证、工作区侧栏与导航选中、概览指标卡、数据导入、历史、税务、绩效、插件管理、设置、日志窗口、任务编辑窗口视觉一致。
- 按钮默认/悬停/按下/键盘焦点/禁用状态可辨识；主按钮白字与蓝底对比清晰。
- 表格行选中时文字可读，滚动条可拖动，长日志仍可复制；Windows Hello/TOTP/锁定/导入/计算命令不因样式变更而受影响。
- 插件页面在主窗口导航折叠/展开、不同 DPI 与窗口尺寸下保持可用。
- **未完成 Windows WPF 实际运行验证前，不能标记视觉验收通过。**
