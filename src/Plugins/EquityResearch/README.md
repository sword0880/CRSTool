# 价值红利选股

A 股与港股选股清单每页展示 250 只，末页按剩余数量显示。桌面端按实际返回行数拼接同一筛选批次，Worker 保留单次最多 50 行和超限缩页机制。导出仍读取全部筛选结果。


桌面开发版入口为 **投资研究 → 价值红利选股**，完整路由为 `crs.equity-research:value-dividend`。
桌面只访问本机 Worker。示例数据仅存在于测试项目，后台未接入时页面显示接口不可用。

筛选清单中的“雪球观点”按当前页逐只异步显示“X 人提及”，点击人数可查看原帖和立场依据。人数与详情共用统计逻辑，按北京时间截至筛选日，默认近 90 天，可在雪球观点页切换到近 30 或 365 天。同一追踪作者多次发帖、同时有立场与提及记录均只计一人。只统计本机已收录的内容，0 人表示该范围内未见记录。读取失败显示“暂不可用”，不按零人处理。

翻页、切换市场、改变期限或离开页面会取消旧查询。相同批次和期限下复用已读人数，点击顶部刷新可重新统计。

## 项目分工

- `CRS.Plugins.EquityResearch.Wpf` 提供筛选清单、规则和覆盖统计、影子组合变化、证据卡、人工检查与 CSV 导出。
- `ScreeningProtocol.cs` 是按[架构 §4.4](../../../docs/modules/VALUE_DIVIDEND_SCREENING_ARCHITECTURE.md)拟定的第一版前后台接口，只有 BCL 依赖。Jobs 项目可用 `<Compile Include="../ScreeningProtocol.cs" Link="ScreeningProtocol.cs" />` 链接。Core 和 Jobs 均放在本目录，与 Wpf 平级。
- `plugin.json` 同时声明 WPF 和 Jobs 入口。首次发布需先发行已登记该通道的桌面宿主、含 Jobs 的完整 Worker 和配套安装器。后续在 **Publish CRS Plugin** 中选择 `crs.equity-research`，使用 `plugin-equity-research-vX.Y.Z` 标签，插件版本须高于 Worker 内置版本。

## Jobs 与桌面接口约定

使用 `ScreeningProtocol.Json` 序列化 `ScreeningRequest` 和 `Reply<T>`。属性为 camelCase，枚举为字符串，版本为 1。拒绝未知版本和操作，禁止通过普通查询分派写入。业务失败返回 `error` 代码，如 `RunNotFound`、`UnsupportedVersion`，不回传异常原文。成功时 `data` 按下表返回。

| Worker 命令 | operation | 输入 | data |
|---|---|---|---|
| QueryPlugin | GetRun | 未传 runId 取最近一次 | RunSummary，无记录时为 null |
| QueryPlugin | GetCoverage | 无 | Coverage[]，当前同步情况与冻结运行分开 |
| QueryPlugin | GetRows | runId、filter、offset、limit | RowPage，total 为过滤后的总数 |
| QueryPlugin | GetSecurity | runId、code | Evidence，包括该次运行的年报、分红、逐条证据和已保存检查 |
| QueryPlugin | GetPortfolio | runId 可选，省略则取最近一次 A 股建仓 | ShadowPortfolio，包含建仓成分和已剔除记录 |
| QueryPlugin | GetHongKongPortfolio | runId 可选，省略则取最近一次港股建仓 | ShadowPortfolio，跨市场批次返回 RunNotFound |
| PrivatePluginData | RemoveHolding | runId、code、removal（原因、检查项、保存时间） | HoldingExit，过期或重复操作返回 ExitConflict |
| PrivatePluginData | SaveManualCheck | runId、code、check | SavedCheck，按运行、股票、项目更新单项并返回核对时间 |

```json
{"version":1,"operation":"GetRows","runId":"run-42","filter":{"scope":"Excluded","cycleReviewOnly":false,"failedRule":"R5"},"offset":0,"limit":50}
```

- 所有后续查询、写入和导出固定使用摘要返回的 runId。按名次、代码稳定排序，未排名的放在最后。范围为 Eligible、Excluded 或 All，按需叠加仅周期复核及指定规则淘汰条件。后者包含该自动规则的 Fail 和 Missing。入选、是否有名次、是否建组和 R15 标记相互独立。
- 请求 JSON 最长 4096 字符。回复要按 `JsonEncodedText.Encode(payload).EncodedUtf8Bytes.Length` 检查 120 KiB 限制。允许缩页，offset 从零开始，按本次实际行数前进。未到末尾时不能返回空页。
- `counts` 每条规则分别统计，不合并为去重总数。`missing` 总数按证券去重。预筛已排除且未请求财报的项目建议由 Jobs 按同步事实展示为 NotCollected，与已请求但字段缺失的 Missing 分开。该区分只用于展示，不能改变 Core 判定。
- 货币单位为元。比例用小数传递，R9 和年报 deductedRoePercent 用百分数。null 表示缺失。R15 的 Missing 不代表自动淘汰，Flag 只显示周期复核。金融股跳过 R13 对应的四项检查，周期压力情景只在有标记时出现。
- 人工结论为 Pass、Fail 或 Uncertain。备注须提供依据。写入无自动重试。当前按架构使用普通查询读证据卡，若备注需要仅限管理员查看，联调时应拆出私有读取。
- `previewReason` 非空时表示覆盖不足或持有期复筛，不能同时返回 `portfolioBuilt=true`。当前组合独立查询。持有期内在影子组合打开建仓证据卡，保存“不通过”后才可确认剔除。仅分红项可确认取消或大幅削减分红。

## 分市场影子组合

右上角切换 A 股或港股后，持仓、组合变化和建仓证据均随市场切换。每个市场按自己的建仓批次记录剔除依据。两地均在首次满足条件时建仓，每年 5 月进入新调仓周期，持有期复筛不换仓，剔除后不补仓。

A 股沿用原折价、行业上限和换股规则。港股按现有初筛的 TTM 股息率降序排列，同值按代码排序，至少 20 只通过初筛才等权选取前 30 只。港股不设行业上限，股息可持续性及财务风险仍需复核。只有目录、同步失败或入选不足时保留原组合。首次升级时可用最近一次完整港股初筛补建，保留当时的批次编号、行情和检查记录。两地均为模拟持仓，不下单。

## 验证

```powershell
dotnet run --project tests/Plugin/CRS.Tests.EquityResearch.Wpf -c Release
dotnet build src/Desktop/CRS.Desktop.Wpf -c Release
dotnet src/Desktop/CRS.Desktop.Wpf/bin/Release/net10.0-windows10.0.19041.0/CRS.Desktop.Wpf.dll --smoke-test --navigation-plugins-only
pwsh -NoProfile -File tests/Verify-WpfDesignSystem.ps1
```

测试使用真实 WPF 控件和模拟管道响应。桌面导航检查验证插件加载及显示，不能代替 Jobs 上线后的数据、权限和持久化联调。
