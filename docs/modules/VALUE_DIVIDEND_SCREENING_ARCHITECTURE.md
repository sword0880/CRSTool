# 价值红利选股架构与工作分解

2026-12-30 北京时间 · v0.1 架构稿 · 对应[选股需求](VALUE_DIVIDEND_SCREENING_REQUIREMENTS.md)

本文定义数据怎么从同花顺进入 CRS、规则在哪里计算、结果怎么到桌面，以及每块工作的接口和验收。§9 列出适合单独交给其他开发者（包括 GPT）的任务说明。

## 1. 约束

以下是现有代码里的硬限制，架构围绕它们设计。

| 约束 | 位置 | 影响 |
|---|---|---|
| 同花顺 API Key 只在 Worker 内，插件和桌面拿不到 | `FinancialDataService`、`WorkerPluginContext` | 所有同花顺请求都由 Worker 代发 |
| 插件运行在独立 Runner 进程，与 Worker 之间单帧最大 128 KiB | `RunnerProtocol.cs:81` | 大数据不能走 Runner 通道 |
| `FinancialDataReply.Response` 是 `byte[]`，JSON 序列化后膨胀约 1/3，Worker 原始回复上限 80,000 字节 | `FinancialDataService.cs:31` | 单次 JSON 回复要控制在 80 KB 内 |
| 同花顺请求共用 `HITHINK` 来源预算：串行、间隔 3 秒、每插件最多排队 8 个 | `SourceBudgetRegistry.cs` | 请求量直接决定耗时 |
| 单次任务执行默认 15 分钟超时 | `BackgroundRuntime.cs:404` | 长任务必须能分段续跑 |
| 同花顺客户端只放行两条固定路径，HTTP 读取上限 4 MiB | `HithinkHttpClient.cs:23`、`:36` | 新接口要逐条加入白名单 |
| 未登记域名不能取得来源预算 | `SourceBudgetRegistry.cs:60` | 全市场文件的下载域名要单独登记 |
| 新增一个插件 ID，仓库里约 40 个文件要登记 | 以 `crs.xueqiu-watch` 为例 `git grep` 的结果 | 插件接入是一项独立工作 |

## 2. 总体结构

```text
同花顺 fuyao.aicubes.cn ──┐
S3 预签名下载（域名待 P0）─┤
                          ▼
Worker（持有密钥）
  FinancialDataService.Datasets   JSON 数据集：校验参数 → 白名单路径 → 80 KB 回复
  FinancialDataService.Dumps      全市场文件：取链接 → 下载到插件目录 → 返回文件名和 SHA-256
  WorkerPluginContext             按插件 ID 授权数据集
          │ Runner 通道（只传小 JSON 和文件引用）
          ▼
插件 crs.equity-research（Runner 进程）
  Jobs   同步任务、Parquet 导入、私有库、筛选运行、查询接口
  Core   纯函数：预筛、R1–R15、ROE 折价排序、年度调仓
          │ QueryPlugin（分页）
          ▼
桌面插件页（WPF）  覆盖率、清单、证据卡、人工检查表、导出 CSV
```

### 2.1 为什么做成独立插件

| 方案 | 结论 |
|---|---|
| 新插件 `crs.equity-research` | **采用。** 拥有自己的数据、调度和验收周期，与[红利低波设计 §6.1](DIVIDEND_LOW_VOLATILITY_DESIGN.md#61-模块边界)一致，后续红利低波主线也放在这里 |
| 并入国家队插件 | 不采用。国家队插件的数据边界是 ETF 和机构持股，加入策略和模拟组合会混淆两种生命周期 |
| 只做桌面功能 | 不可行。桌面拿不到密钥，也没有定时任务 |

代价是插件接入的登记工作较多（§8 W2）。

### 2.2 为什么 Parquet 在插件里解析

全市场日线约 945 万行，无法经 Runner 通道传输。所以 Worker 只负责把文件原样下载到插件的数据目录，并校验大小和哈希；解析放在插件里。

这样 Worker 不引入 Parquet 依赖，也不需要理解行情数据的格式。Worker 往插件目录写文件已有先例：`WorkerDocumentInbox` 写入 `plugins/<id>/document-inbox`。但 `StagedDocumentStore` 的单文件上限是 8 MiB，装不下全市场文件，所以要另设目录。

## 3. Worker 数据网关

### 3.1 契约

新增类型放在 `CRS.FinancialData.Contracts`，现有 `FinancialDataRequest` 和 `IBackgroundFinancialDataContext` 不动。国家队插件和绩效模块继续用原接口。

```csharp
// CRS.FinancialData.Contracts
public sealed record FinancialDatasetRequest(int Version, string Dataset, IReadOnlyList<string> Codes,
    string? Report = null, string? Period = null, int? Limit = null, int? Offset = null, string? Tag = null);
public sealed record FinancialDumpRequest(int Version, string Dump);
public sealed record FinancialDumpReply(string Status, string? FileName = null, string? Sha256 = null,
    long Length = 0, DateTimeOffset? RetrievedAt = null);

// CRS.Worker.Abstractions
public interface IBackgroundFinancialDatasetContext
{
    Task<FinancialDataReply> FetchDatasetAsync(FinancialDatasetRequest request, CancellationToken token);
    Task<FinancialDumpReply> StageDumpAsync(FinancialDumpRequest request, CancellationToken token);
}
```

- `Version` 首版为 1。Worker 不认识的版本返回 `UnsupportedVersion`，不猜测。
- 状态值沿用现有的 `Ok`、`NotConfigured`、`AuthorizationFailed`、`RateLimited`、`Unavailable`、`PayloadTooLarge`、`ConfigurationChanged`。新增的状态值如下，插件必须逐个处理：

  | 状态 | 含义 | 插件的处理 |
  |---|---|---|
  | `Forbidden` | 调用插件未获授权 | 停止，记录配置错误 |
  | `InvalidRequest` | 参数不合法，没有访问网络 | 是代码缺陷，停止并记录 |
  | `UnsupportedVersion` | Worker 不认识请求版本 | 停止，提示升级 Worker |
  | `NotReady` | 同花顺业务码 4040，数据尚未就绪 | 本轮跳过，下次任务再试 |
  | `InvalidResponse` | 下载链接响应缺字段 | 本轮跳过，记录 |
  | `InvalidUrl`、`HostNotAllowed` | 下载链接不是 https/443，带用户信息，或主机不在白名单 | 停止，需要更新白名单 |
  | `Expired` | 下载链接重取一次后仍过期 | 本轮跳过 |
  | `DiskFull` | 剩余空间不足下载上限的两倍 | 停止，提示清理磁盘 |
  | `PayloadTooLarge` | JSON 回复超过 80,000 字节，或下载超过大小上限 | JSON 回复：批次减半重试；下载：停止并记录 |
- 契约程序集由宿主共享给插件（`BackgroundPluginCatalog.cs` 的 `SharedAssemblies`）。新插件在旧 Worker 上会加载失败，所以插件清单的 `minHostVersion` 设为带本功能的 Worker 版本。

### 3.2 数据集白名单

Worker 按 `Dataset` 查表拼接路径，调用方不能传入路径或 URL。

| Dataset | 路径 | 参数校验 |
|---|---|---|
| `tickers` | `/api/meta/tickers/list?asset_type=a-share` | `Limit` 1–1000，`Offset` ≥ 0，`Codes` 为空 |
| `valuations` | `/api/a-share/valuations/snapshot` | `Codes` 1–100 个 |
| `income` / `balance` / `cashflow` | `/api/a-share/financials/{income-statements,balance-sheets,cash-flow-statements}-batch` | `Codes` 1–10 个，`Period` 只能为 `annual`，`Limit` 1–5 |
| `indicators` | `/api/a-share/financials/indicators` | `Codes` 恰好 1 个，`Report` 匹配 `^\d{4}-[1-4]$` |
| `index-catalog` | `/api/a-share-index/catalog/ths-index-list` | `Tag` 只能为 `industry` |
| `index-members` | `/api/a-share-index/constituents/ths-stock-list` | `Codes` 恰好 1 个，格式为 `^\d{6}\.TI$` |

- 证券代码统一校验为 `^\d{6}\.(SH|SZ)$`，去重后计数。
- 参数值一律经 `Uri.EscapeDataString` 编码。
- 回复超过 80,000 字节时返回 `PayloadTooLarge`，由插件把批次减半后重试。各接口实际的单次回复大小在 P0 实测。

### 3.3 全市场文件

| Dump | 下载链接接口 |
|---|---|
| `daily-k` | `/api/dump/market-dumps/daily-k/download-url` |
| `daily-k-10d` | `/api/dump/market-dumps/daily-k-10d/download-url` |
| `adjustment-factors` | `/api/dump/market-dumps/adjustment-factors/download-url` |

流程：

1. 经 `HITHINK` 预算请求下载链接，读取 `data.presigned_url` 和 `data.presigned_url_expires_at`。
2. 校验链接：必须是 `https`，端口 443，主机在固定白名单内（P0 确认后写死），不含用户信息，并且尚未过期。
3. 用独立的 `HttpClient` 下载：禁止重定向，不带 Cookie，**不带 `X-api-key`**。预签名链接自带授权，把同花顺密钥发给 S3 等于泄露密钥。
4. 下载主机登记为单独的来源 `HITHINK-DUMP`，与 API 请求分开冷却。
5. 流式写入 `plugins/<id>/datasets/<guid>.parquet.partial`，边写边算 SHA-256。超过大小上限就中止并删除临时文件（上限在 P0 实测文件大小后定，暂定 2 GiB）。下载前检查剩余空间，不足上限两倍时返回 `DiskFull`。
6. 写完后原子改名为 `<guid>.parquet`，返回文件名、SHA-256 和字节数。整个下载限时 10 分钟。
7. 文件由插件导入后删除。Worker 启动时清理该目录下的 `.partial` 文件，以及超过 48 小时的文件。

链接 403 或过期时最多重新取一次链接，不循环重试。

### 3.4 授权与运行环境

- `WorkerPluginContext` 增加一张按插件 ID 授权的表。`crs.equity-research` 可使用 §3.2 和 §3.3 的全部数据集。未列入的插件调用新接口时返回 `Forbidden`，国家队插件只放行 `holders` 的现有规则不变。
- Runner 端：`SupervisedRunner` 的宿主代理实现新接口，新增通道命令 `FinancialDataset` 和 `FinancialDump`；`IsolatedPluginSession` 增加对应的分派。Runner 协议版本号不变，旧命令照旧。
- Linux Worker 首版不支持，新接口返回 `Unavailable`。
- 管理员诊断命令 `ProbeFinancialDataset`：登记在 `WorkerCommands` 中，只允许管理员在控制通道调用，复用同一套校验。它只返回每个字段的名称、类型、空值数、样本值，以及记录数、回复字节数、HTTP 状态和业务码。P0 用这个命令探测。

## 4. 插件内部

### 4.1 项目划分

沿用雪球插件的三层结构：

| 项目 | 职责 | 依赖 |
|---|---|---|
| `CRS.Plugins.EquityResearch.Core` | 规则计算：输入冻结的数据，输出结论。不联网、不读库、不读当前时间、不用随机数 | 只依赖 BCL |
| `CRS.Plugins.EquityResearch.Jobs` | 后台入口、同步任务、Parquet 导入、私有库、筛选运行、查询接口 | Core、Worker.Abstractions、Parquet 库 |
| `CRS.Plugins.EquityResearch.Wpf` | 桌面页面 | Core 的结果 DTO、宿主 UI 契约 |

### 4.2 存储

插件私有 SQLite 库，打开方式与雪球插件相同（`context.OpenDataKey()`）。数据都是公开行情，加密只是为了与现有插件保持一致；如果 P0 实测加密明显拖慢日线导入，再评估改用不加密的库。

| 表 | 主键 | 内容 |
|---|---|---|
| `source_batch` | `batch_id` | 数据集、请求摘要、取得时间、状态、行数、文件 SHA-256 |
| `security` | `code` | 名称、上市日期、是否金融、行业、来源批次 |
| `industry_member` | `index_code, code` | 同花顺行业指数成分 |
| `daily_bar` | `code, date` | 收盘价、成交额。只保留最近 400 个交易日 |
| `cash_event` | `code, ex_date` | 每股现金、每股送转、配股比例和价格 |
| `valuation` | `code, as_of` | PE TTM、PB MRQ |
| `annual_report` | `code, fiscal_year` | 需求 §4.2 用到的报表字段和披露日期 |
| `indicator` | `code, report` | 扣非加权 ROE |
| `sync_cursor` | `job, dataset` | 断点游标 |
| `screening_run` | `run_id` | 筛选日、规则版本、参数、输入和结果的 SHA-256、压缩后的完整输入 |
| `screening_row` | `run_id, code` | 名次、是否入选、折价、股息率、周期复核标记、各规则结论 |
| `portfolio_change` | `run_id, code` | 保留、新增、替换、剔除及原因 |
| `holding_exit` | `run_id, code` | 建仓批次、证券、首次剔除原因、依据快照和 UTC 时间 |
| `manual_check` | `run_id, code, item` | 人工检查结论、备注、核对时间 |

- **10 年日线不入库。** 首次导入全量文件时只写入最近 400 个交易日，之后每天用 `daily-k-10d` 按 `(code, date)` 更新。现有规则最多只用到近 12 个月的数据。需要更长历史时可以重新下载，这样也解决了需求 §9 里 945 万行的存储问题。
- **复现性。** 每次筛选把完整的 `ScreeningInput` 压缩后存进 `screening_run`，规模估计为几 MB，每年跑一次。事实表采用更新覆盖，旧运行靠存档的输入复现，不依赖事实表保留历史版本。

### 4.3 任务

每个任务都可以中断续跑，单次运行在 12 分钟时主动保存游标并退出，给 15 分钟超时留余量。

| 任务 | 触发 | 内容 | 估算请求量 |
|---|---|---|---|
| `sync-universe` | 交易日 20:30 | 证券表、估值快照；每周一次行业指数成分 | 约 70 次 |
| `sync-dumps` | 交易日 21:00；全量 `daily-k` 只在首次运行或手动触发时下载 | 近 10 日日线、分红送配文件，下载后导入 | 2–3 次 |
| `sync-financials` | 每 30 分钟一次，21:30–07:30，游标走完即停 | 先用 Core 预筛出候选，只拉候选的年报和扣非 ROE。年报每年 5 月后刷新一次 | 首次约 800 次，按 3 秒间隔约 40 分钟，分 4 段跑完 |
| `run-screening` | 手动，或每年 5 月第一个交易日 22:00 | 冻结输入，调用 Core，写入结果。覆盖率不足时只出带原因的预览，不建影子组合 | 0 |

**覆盖率门槛**（暂定，P0 后调整）：99% 的证券有估值和近 20 日日线，候选股的年报和指标齐全率达到 100%。缺数据的股票按规则标“数据缺失”，不跳过。

### 4.4 查询接口

**前后台协议以 [`src/Plugins/EquityResearch/ScreeningProtocol.cs`](../../src/Plugins/EquityResearch/ScreeningProtocol.cs) 为准**，约定见插件 [README](../../src/Plugins/EquityResearch/README.md)。该文件随桌面页面（W6）一起提交，Jobs 通过 `<Compile Include="../ScreeningProtocol.cs" Link=... />` 链接同一份源码。新增可选字段和操作时同步更新 Jobs 和 Wpf。破坏兼容性的改动须递增 `ScreeningProtocol.Version`。

协议里的 `Outcome.NotCollected` 只用于展示：预筛已排除、没有请求年报的股票由 Jobs 标为 NotCollected。Core 不产生这个值，Core 的 `RuleOutcome` 保持五个取值不变。

桌面通过 `QueryPlugin` 调用，每次回复都控制在 120 KiB 内（与雪球插件的 `FitsPrivateFrame` 相同）。下表是概要：

| 查询 | 返回 |
|---|---|
| `GetCoverage` | 各数据集最近成功时间、行数、缺失数、当前游标进度 |
| `GetHongKong` | 返回港股最近尝试、目录规模、已处理代码数和最近批次。首次无行情时可仅返回目录 |
| `GetRun` | 最近一次或指定一次运行的摘要：参数、各规则淘汰数、组合变化 |
| `GetRows` | 分页的筛选结果，可按入选、淘汰规则、周期复核过滤 |
| `GetSecurity` | 单只股票的证据卡：规则原值、分红记录、5 年年报、估值、人工检查 |
| `GetPortfolio` | 取指定建仓批次或最近一次有效组合，含初始成分和持有期剔除记录 |
| `RemoveHolding` | 管理员私有命令。校验建仓批次、在持状态、检查项目及其保存时间，依据过期返回 `ExitConflict` |
| `SaveManualCheck` | 写入人工检查结论，走需要管理员权限的私有数据命令 |

CSV 由桌面分页拉取后在本地生成。

## 5. Core 规则引擎接口

这一节给出接口概要。逐条规则的计算式、原因文字、测试数据和预期值以[Core 任务说明](VALUE_DIVIDEND_CORE_TASK.md)为准。两处有出入时，以任务说明为准。

```csharp
namespace CRS.Plugins.EquityResearch.Core;

public sealed record SecurityFact(string Code, string Name, DateOnly? ListDate, bool IsFinancial, string? Industry);
public sealed record DailyBar(DateOnly Date, decimal Close, decimal Turnover);          // 成交额单位元
public sealed record CashEvent(DateOnly ExDate, decimal DividendPerShare, decimal BonusPerShare);
public sealed record AnnualReport(int FiscalYear, decimal? ParentNetProfit, decimal? BasicEps,
    decimal? OperatingIncome, decimal? AccountsReceivable, decimal? OperatingCashFlow,
    decimal? CapitalExpenditure, decimal? Cash, decimal? TotalDebt, decimal? DeductedRoePercent);
public sealed record ValuationFact(decimal? PeTtm, decimal? PbMrq);
public sealed record SecurityInput(SecurityFact Security, ValuationFact Valuation,
    IReadOnlyList<DailyBar> Bars, IReadOnlyList<CashEvent> Events, IReadOnlyList<AnnualReport> Reports);

public sealed record ScreeningParameters(
    decimal MinMarketCap = 5_000_000_000m, decimal MinTurnover = 30_000_000m,
    decimal MaxPe = 15m, decimal MaxPb = 1.5m, decimal MinYield = 0.04m,
    decimal MinPayout = 0.50m, decimal MinPayoutFinancial = 0.30m, decimal MaxReceivableGap = 0.20m,
    decimal TroughYieldFlag = 0.03m, decimal RoeCap = 0.25m,
    int PortfolioSize = 30, int MinPortfolioSize = 20, int MaxPerIndustry = 6,
    int KeepRank = 45, decimal SwapGap = 0.15m);

public sealed record ScreeningInput(DateOnly AsOf, string RuleVersion, ScreeningParameters Parameters,
    IReadOnlyList<DateOnly> TradingDays, IReadOnlyList<SecurityInput> Securities,
    IReadOnlyList<string> CurrentHoldings);

public enum RuleOutcome { Pass, Fail, Missing, Flag, NotApplicable }
public sealed record RuleResult(string RuleId, RuleOutcome Outcome, decimal? Value, string? Reason);
public sealed record SecurityResult(string Code, IReadOnlyList<RuleResult> Rules, bool Eligible,
    decimal? Discount, decimal? DividendYield, int? Rank, bool CycleReview);
public sealed record PortfolioChange(string Code, string Action, string Reason);   // Keep / Add / Replace / Remove
public sealed record ScreeningResult(DateOnly AsOf, string RuleVersion, string InputSha256,
    IReadOnlyList<SecurityResult> Securities, IReadOnlyList<string> Portfolio,
    IReadOnlyList<PortfolioChange> Changes, bool PortfolioBuilt);

public static class ValueDividendScreen
{
    public const string RuleVersion = "value-dividend-cn-v1";
    // 只用 R1、R2、R4、R5–R8 和已有数据，决定哪些股票需要拉年报和指标。
    public static IReadOnlyList<string> Prefilter(ScreeningInput input);
    public static ScreeningResult Run(ScreeningInput input);
}
```

### 5.1 计算约定

需求文档 §3、§4.2 给出规则和公式。实现时还要遵守以下约定：

- **日期窗口。** 设 `Y = AsOf.Year − 1`，即最近一个完整自然年。“近 12 个月”指除息日落在 `(AsOf − 1 年, AsOf]`。R8、R14 的除息年为 `Y−2…Y`，对应财年为 `Y−3…Y−1`，R10 用同样的错位。
- **交易日。** `TradingDays` 由 Jobs 取全市场日线日期的并集。某只股票上市后在某个交易日没有日线，按停牌处理，成交额记 0；上市前的交易日不计入。“近 20 个交易日”取 `TradingDays` 中不晚于 `AsOf` 的最后 20 天。
- **送转换算。** 把旧的每股金额换算到当前股数时，除以该日之后全部送转事件的 `(1 + BonusPerShare)` 连乘积。`BonusPerShare` 的单位以 P0 实测为准。配股首版不换算，有配股事件的股票在相关规则的 `Reason` 中注明“含配股，未调整”。
- **规则逐条判定。** 每只股票的每条规则都要判定，前面的规则不通过时也照样计算。`Eligible` 等于全部自动规则为 `Pass` 或 `NotApplicable`。R11 只展示，结论固定为 `NotApplicable`，`Value` 填净现金；R13 交给人工检查，固定为 `NotApplicable`；R15 只会给出 `Pass` 或 `Flag`，不影响 `Eligible`。
- **金融股。** `IsFinancial = true` 的股票，R6、R10、R11、R12 结论为 `NotApplicable`。R14 门槛用 `MinPayoutFinancial`。
- **数值。** 全部用 `decimal`。ROE 的 5 次方用连乘计算，不用 `Math.Pow`，确保不同机器上结果一致。比率按小数存储，例如 4% 存为 0.04。
- **排序。** 先按折价从高到低，再按股息率从高到低，最后按代码升序。
- **行业上限。** 按 `Industry` 分组。`Industry` 为空时，金融股归入“金融”组；非金融股不设上限，并在结果中标注“行业未知”。
- **组合构建与调仓。** `CurrentHoldings` 为空时，按名次依次选入，遇到行业已满就跳过，凑满 `PortfolioSize` 为止。最终不足 `MinPortfolioSize` 只时 `PortfolioBuilt = false`，`Portfolio` 为空。`CurrentHoldings` 不为空时：
  1. 仍然入选且名次 ≤ `KeepRank` 的持仓保留，其余剔除。
  2. 按名次补满空位。
  3. 按名次遍历未持有的候选。候选折价减去当前持仓中最低的折价 ≥ `SwapGap` 时，用候选替换那只持仓。每次替换后重新取最低折价，遍历到候选用尽为止。
- **输入摘要。** `InputSha256` 是输入规范化 JSON 的 SHA-256。规范化方式：证券按代码排序，各列表按日期或年份排序，用 `System.Text.Json` 默认选项按声明顺序序列化属性。同一输入多次运行，结果必须逐字节一致。

## 6. 安全与隐私

- 密钥只在 Worker 内，不进入日志、回复、文件和 S3 请求。
- 插件只能把文件写进自己的数据目录。Worker 生成文件名，插件只能拿到文件名，不能指定路径。
- 只处理公开行情和财报数据，不读取个人账户、持仓和雪球数据。
- 诊断命令只返回字段结构和样本值，不返回完整数据。

## 7. 测试

| 层 | 内容 | 入口 |
|---|---|---|
| Worker 网关 | 路径白名单、参数校验、80 KB 超限、401/403/429、配置版本变化、插件授权、下载链接主机校验、S3 请求不带密钥、超限中止和清理、改名原子性 | `CRS.Tests.Background --financial-data` 增加检查，全部使用模拟 HTTP |
| 命令登记表 | 新命令的权限和断开取消属性 | `CRS.Tests.Background --command-table` |
| Core | 需求 §7 的全部用例，以及 §5.1 的边界情况 | 插件测试项目 |
| Parquet 导入 | 用合成 Parquet 文件验证字段映射、单位、空值、只保留 400 个交易日、重复导入幂等 | 插件测试项目 |
| 任务 | 游标续跑、12 分钟主动退出、`PayloadTooLarge` 时批次减半、限流后延期 | 插件测试项目，使用模拟上下文 |
| 端到端 | 合成 Worker 夹具 + 真实 Runner，跑通一次同步和筛选 | P2 结束时补 |

## 8. 工作分解

| 编号 | 内容 | 进展 |
|---|---|---|
| W1、W1-D | Worker 网关、部署与接口探测 | 已部署。主机白名单和样本见 §11、§13 |
| W2 | 插件接入与发行 | 已接入 Worker 整包、独立插件发行和本机桌面开发包 |
| W3 | Core 规则引擎 | 已通过合成回归。行业限额后重新检查最小持仓数，替换时记录双方折价和差额 |
| W4 | Parquet 导入器 | 已用真实全量、增量和公司行动文件验证 |
| W5 | 存储、同步任务、查询接口 | 已通过合成全市场、续跑、筛选和证据卡测试 |
| W6 | 桌面页面 | 已完成页面和查询协议测试 |
| W7 | 部署和首次全市场运行 | 由 Codex 继续执行。以实际批次、预览原因和人工复核记录区分验收进度 |
| W8 | 港股财报规则 H8–H15 | 代码和测试完成，待部署后核对富途字段名，见 §20 |

## 9. 外包任务说明

每份说明都自成一体，可以直接交给其他开发者。

### 9.0 外包工作的通用规则

交给其他开发者（包括 GPT）的任务都要遵守以下规则，每份任务说明里也会重复写明：

- **只改任务说明列出的文件。** 其他文件一律不动，包括构建配置、包版本、文档和流水线。
- **不新增依赖。** 任务说明明确允许的除外。
- **接口照抄。** 公开类型的名称、参数顺序和默认值不能改，辅助类型设为 `internal`。
- **不做额外功能。** 不做重构，不加缓存、日志或配置项，不写任务说明以外的界面。
- **不提交、不部署。** 不运行 `git commit`、`git push`，也不运行发布、安装、升级脚本。
- **遇到歧义就停下来提问。** 说明没有覆盖的情况，列出问题交回，不要自己补规则。
- **交付物固定为三样：** 新文件、验收命令的完整输出、歧义清单。

收到交付后，由 Claude 检查改动范围（`git status` 只能出现说明允许的路径）、运行验收命令，并逐条核对歧义清单，再合入。

**没有任务说明的工作不外包。** 目前有任务说明的只有 §9.1 Core 规则引擎。W4 Parquet 导入器要等 P0 实测后才写说明；W2、W5 由 Claude 做。外部开发者不要自行开始这些工作，也不要修改 `src/Worker/**`、`tests/CRS.Tests.Background/**` 和本目录的设计文档。

### 9.1 任务一：Core 规则引擎（W3）

完整说明见 [Core 任务说明](VALUE_DIVIDEND_CORE_TASK.md)。说明里写死了每条规则的计算式、结论顺序、原因文字，给出了基准样本、23 个单项用例和 8 个组合用例的预期值。可以直接整份交给 GPT。

### 9.2 任务二：Parquet 导入器（已作废）

> 已由 Claude 随 W2 实现，见 §12。以下保留原始说明，供对照，不要再交给外部开发者。

**目标。** 在 Jobs 项目中实现两个读取器，把 `daily-k` 和 `adjustment-factors` 两种 Parquet 文件流式解析为 `DailyBar` 和 `CashEvent` 行。

**字段。** 见需求文档 §4.1 引用的同花顺[全市场文件文档](https://github.com/Hithink-Tech-Org/Financial-API/blob/main/docs/api/market-dumps.md)。`date_ms` 和 `ex_date_ms` 是北京时间零点的毫秒时间戳，要转成 `DateOnly`。

**要求。**

- 选用纯托管、许可证为 MIT 或 Apache-2.0 的 Parquet 库。如果库依赖原生压缩组件，要说明清楚，因为插件的原生依赖需要列入可信清单。具体选哪个库，由 W1-D 实测文件的压缩格式后决定。
- 按行组流式读取，内存占用与文件大小无关。
- 只保留 `AsOf` 前 400 个交易日的日线，日期由调用方传入。
- 遇到未知列直接忽略；缺少必需列时报错并说明缺哪一列。

**测试。** 用测试代码生成合成 Parquet 文件，覆盖字段映射、时区换算、空值、缺列和截取 400 天。

## 10. W1 实现记录

| 内容 | 位置 |
|---|---|
| 契约 | `src/Shared/CRS.FinancialData.Contracts/FinancialDataContracts.cs`、`src/Worker/CRS.Worker.Abstractions/IBackgroundFinancialDatasetContext.cs` |
| 数据集白名单 | `src/Worker/CRS.Worker.Service/Sources/FinancialDataService.Datasets.cs`；HTTP 层路由表在 `HithinkHttpClient.cs` |
| 全市场文件 | `FinancialDataService.Dumps.cs`、`HithinkDumpClient.cs`；来源预算 `HITHINK-DUMP` |
| 授权 | `WorkerPluginContext.cs`，只放行 `crs.equity-research` |
| Runner 通道 | `IsolatedPluginSession.cs` 的 `FinancialDataset`、`FinancialDump`；`SupervisedRunner.cs` 的代理 |
| P0 诊断 | 管理员命令 `ProbeFinancialDataset`（`FinancialDataService.Probe.cs`），命令行入口 `CRS.Tests.Background --financial-dataset-worker` |
| 测试 | `CRS.Tests.Background --financial-dataset`，也包含在 `--financial-data` 中 |

**下载主机白名单 `HithinkDumpClient.Hosts` 目前为空**，所有全市场文件下载都会返回 `HostNotAllowed`。P0 用探测命令取得实际主机名后再写入，不能根据链接内容自动放行。

已通过的回归：`--financial-data`、`--command-table`、`--supervised-plugins`（27 项）、`CRS.Tests.WorkerEtf --source-budget`（86 项）、Linux Worker 构建、`Verify-ProjectGraph`。

## 11. W1-D 实测记录（2026-12-30，已安装 Worker 2.0.49）

用 `CRS.Tests.Background --financial-dataset-worker` 逐项探测，每次一个请求。

| 数据集 | 结论 |
|---|---|
| 证券表 | `data.item[]`。`list_date` 为 `yyyy-MM-dd` 字符串，`end_date`、`last_trade_date` 为 null。300 行约 63 KB，所以分页取 300 行，不能用 1000 |
| 估值快照 | `data.item[]`，另有 `timestamp`、`total`。`pe_ttm`、`pb_mrq` 为数字倍数，样本无空值 |
| 三张报表 | `data.item[].item[]`。`fiscal_year` 为数字，`fiscal_period` 为 `FY`，`period` 为 `annual`，`report_date_ms` 为披露日期。金额单位为元，`basic_eps` 为元/股（格力 2025 年为 5.2） |
| `total_debt` | 格力 2025 年 2,415.8 亿元，约为总资产的 62%，**是负债合计，不是有息负债**。R11 净现金按设计无法使用，保持只展示，页面应注明 |
| 财务指标 | `data.abilities[].indicators[]`，`value` 为百分数字符串，可为 null |
| 行业指数目录 | `tag=industry` 共 320 个，回复 14.8 KB。`881xxx` 为二级行业，`884xxx` 为三级行业 |
| 行业成分 | `data.item[]`，有 `thscode`、`ticker`。881101 种植业与林业 29 只，881155 银行 42 只 |
| 全市场文件 | 三个接口的预签名链接都在 `o.thsi.cn`，已写入白名单。回复另有 `expires_in_seconds` |

**仍待确认。** Parquet 实际的列类型和压缩格式，以及 `per_share_bonus` 的单位，要等第一次真正下载文件后确认。2.0.50 升级失败后，本机 Worker 已恢复到 2.0.49，这个版本没有下载白名单，所以还没下载到真实文件。读取器已按以下方式兼容：数值列接受 double、float、decimal、int、long；字符串列接受 Parquet.Net 6 报告的 `ReadOnlyMemory<char>`；遇到复权价格或非人民币直接报错。

## 12. W2 实现记录

| 内容 | 位置 |
|---|---|
| 后台入口与五个任务 | `CRS.Plugins.EquityResearch.Jobs/EquityResearchBackgroundEntry.cs`。计划默认关闭，需要管理员在任务中心创建；没有本地日线或落后超过 10 个自然日时，日线增量任务自动改取全量文件 |
| 网关状态处理 | `Sources/ResearchGateway.cs`，按 §3.1 的状态表映射成任务结果 |
| JSON 解析 | `Sources/DatasetParser.cs`，字段名来自 §11 实测 |
| Parquet 读取 | `Import/DumpReader.cs`，Parquet.Net 6.1.0（MIT，纯托管） |
| 私有库 | `Storage/ResearchStore.cs`、`ResearchStore.Runs.cs`。日线只保留 60 个自然日 |
| 同步与筛选 | `Sync/ResearchSync.cs`、`Sync/Screening.cs`。每次执行限时 12 分钟，用 `fetch_attempt` 记录续跑进度 |
| 打包 | `tests/Publish-EquityResearchPackage.ps1`，由 `Publish-BackgroundService.ps1` 打进 Worker 整包 |
| 测试 | `CRS.Tests.EquityResearch.Jobs`（合成 3,500 只证券，全流程约 30 秒）；`CRS.Tests.Background --equity-research-runner <发布目录>`（真实 Runner 进程） |

**与设计的差异：**

- **行业分组用同花顺二级行业。** P0 实测 `tag=industry` 共 320 个指数，分两级：`881xxx` 为二级行业（例如 881101 种植业与林业、881155 银行，42 只），`884xxx` 为三级行业（例如 884001 种子生产）。一只股票只属于一个二级行业，所以行业上限和金融股识别都按 881 级。每周一刷新，首次全市场运行查到 90 个二级行业。成分覆盖不到证券总数的 80%，或者没有识别出任何金融行业时，保留原分类不替换。
- **冷恢复快照不包含研究库。** `WindowsSnapshotFormat` 只导出固定的几个库，`plugins/crs.equity-research/research.db` 不在其中。研究库里的数据都来自同花顺公开数据，恢复后重新运行同步任务就能重建；人工检查结论会丢失，需要时先从桌面导出 CSV。
- 插件已登记进 `PluginRegistry`。发行工作流支持 `crs.equity-research`，本机开发安装与正式 GitHub 发布分开。
- 每次筛选完整保存 Core 输入的压缩 JSON，用于复现。

## 13. 真实文件与首次全市场验证（2026-12-30）

- 证券表每页 300 条、估值每批 100 只。证券与估值各 5,229 只，行业覆盖 5,225 只，其中金融股 121 只。含行业目录与成分共 163 次请求，耗时 493 秒。未推算日额度。
- 下载主机为 `o.thsi.cn`，三个文件均为 ZSTD 压缩的 Parquet。近十日文件 1,045,423 字节，解析出 52,159 条沪深日线。公司行动文件 299,865 字节，解析出 55,937 条非零分红送转记录，包含未来除权日，计算时按筛选日截断。
- 十年文件 184,253,768 字节，两组分别为 7,630,100 和 2,857,683 行。独立回放按 2026-10-31 起保留 224,351 条沪深日线。逐列读取后按日期下标提取，超大行组按列回收解压缓冲。本机独立读取实测进程峰值约 685 MiB，Runner 限制仍为 1 GiB。
- 丰原药业（000153.SZ）2024-06-07 的 `per_share_bonus` 为 0.4、`dividend_per_share` 为 0.15。与每 10 股转增 4 股、含税派现 1.5 元一致，两个字段均按每股使用。[丰原药业权益分派实施公告](https://static.cninfo.com.cn/finalpage/2024-05-30/1220197116.PDF)
- 尚需单独核对少数股东权益口径、配股影响和账户日配额。R11 的约束见 §11，负债合计不能充当有息负债。合成用例的 30 只组合不能作为真实清单或年报人工检查的验收记录。

## 14. W7 本机运行记录（2026-12-30）

本机安装桌面 1.0.37（选股页面 1.0.1）、Worker 2.0.54（选股后台 1.0.2）。安装事务已提交，Worker 的发行清单和插件索引与构建回执一致，四个插件均启动。选股同步计划保持暂停，以下任务均为手动执行。未发布 GitHub 正式版。

- 对全量文件执行独立进程回放时发现，Parquet 的动态读取路径会要求加载未列入插件依赖的 Microsoft.CSharp。已切换到强类型读取，保留插件加载限制。Worker 和独立插件的发行流程都加了打包后进程内的合成日线、公司行动导入测试。
- 真实 Worker 导入 224,351 条日线、55,936 条去重后公司行动。预筛候选 103 只。财务同步发出 240 次请求，三张表共 1,545 行，合并为 515 个证券年度，另有 207 条扣非 ROE 记录。剩余请求为零。
- 批次 `20261230T101312-0dc345dc` 为财务数据同步前的预览。正式筛选批次 `20261230T102541-bc8e4e77` 覆盖 5,229 只，26 只通过自动规则，11 只触发周期复核。银行 10 只通过，行业上限保留 6 只，影子组合共 22 只。已核对每只合格股的证据卡均含 15 条规则和 5 期财务数据。已安装桌面组件连接真实 Worker 加载清单、覆盖信息和首张证据卡通过。
- 当前自动结果未完成人工核验。26 只合格股未达到需求中 30 只的人工验收样本量，未放宽门槛或补入淘汰股。本次建仓后续的持有期处理见下一节。

## 15. 影子组合与周期复核（2026-12-30）

本机开发版桌面 1.0.38、Worker 2.0.55 均内置选股 1.0.3。安装事务已提交，发行清单和插件索引比对通过，四个后台插件均已启动。独立进程回放的日线与公司行动行数和 §14 相同。安装后的桌面组件通过真实 IPC 核对原筛选批次，22 只建仓股与升级前逐只一致，无剔除。计划仍暂停。

- 首次满足条件可建仓。以 5 月至次年 4 月为一个调仓年度，默认计划在 5 月首周尝试。新年度首次满足覆盖和组合要求的筛选可以调仓。持有期复筛保存独立批次，不改变持仓。若数据不足或合格数量不足，保留原组合。
- 证券表同步命中 R2 风险名称时自动追加剔除记录。其他原因需要在建仓证据卡保存有依据的“不通过”，再明确确认剔除。取消分红或大幅削减分红仅接受分红项。存疑、缺数据和排名变化不剔除，持有期不补仓。后续编辑检查不覆盖原剔除依据。仅记录模拟组合，不下单。
- R15 标记股在人工检查显示辅助情景。假定最近适用财年的送转调整后 EPS 下降 20%，按 40% 派息，股息下限为零，再除以筛选日收盘价。阈值 3%，不改变 R7、R15 或入选状态。26 张真实证据卡中有 11 只触发复核，其中 6 只情景值低于 3%。核对经营数据和公告仍需单独完成。
- 跨年度判定、复筛、风险警示、私有通道、过期依据、幂等及剔除快照使用隔离数据库验证。未在真实组合制造风险事件或跨年调仓。冷恢复仍受 §12 所述范围限制，持有期剔除记录和人工结论不能靠行情重建。

### 年报与分红复核

以 `20261230T102541-bc8e4e77` 的冻结证据卡为准，2025 年起的 95 条现金分红记录分别在巨潮资讯匹配到 95 份实施公告。按同一证券、实施公告标题、公告日不晚于除息日、原文包含对应日期及每股或每十股现金金额交叉检查。94 笔已除息，[招商银行一笔](https://static.cninfo.com.cn/finalpage/2026-12-29/1225750405.PDF)在筛选日后才除息。按 R7 窗口独立复算，26 只均与冻结股息率一致。该核对只覆盖证据卡已有记录。

26 份年报对应 103 个检查项。核对分红时保留原公告所属期，另列实际除息日。以控股股东自身持股为质押比例分母，另列一致行动人合计，见[九州通公告第 3 页](https://static.cninfo.com.cn/finalpage/2026-12-23/1225739238.PDF#page=3)与[华邦健康公告第 1 页](https://static.cninfo.com.cn/finalpage/2026-08-29/1225524692.PDF#page=1)。披露日后无检索结果不代表筛选日状态未变。对融资分红、非经常性损益构成、压力情景中的经营假设等保留待核状态。初核记录未写入真实人工结论或剔除表。

## 16. 小财牛内的港股筛选与两地复核

桌面在同一页面切换沪深 A 股和港股。A 股“运行 A 股筛选”按已下载数据执行原 `run-screening` 任务。港股“同步并筛选港股”触发 `screen-hk`，计划默认关闭，管理员可在任务中心创建暂停计划。筛选由 Worker 执行，手动提交后等待任务完成再刷新。

- **目录与权限**。由 Worker 访问固定港交所地址，单独使用 HKEX 来源预算。校验 XLSX 表头、代码、市场、类别和港元币种。目录压缩后通过 `hk-tickers` 传输，`hk-snapshots` 仅接收 1 至 80 个互异的 `HK.XXXXX` 代码。两个数据集仅对研究插件开放。富途沿用既有签名、凭据版本检查、来源预算及错误隔离，不向插件返回密钥或供应商原文。
- **有效批次**。采用正常交易且有正价的快照中最常见的香港日期，至少覆盖目录 80%，且不早于请求日期前 7 天。该日有 PE、股息率和正市值的比例也须达 80%。这些是完整性保护参数。股息率从百分点转小数。缺报、停牌、未来和异日的报价均不得入选。PB 和当日成交额缺失显示为空，不做财务判断。
- **持久化**。加密研究库内的 `hk_status` 记录尝试状态。以 `HK-` 开头的批次单独读取，`hk-directory` 只展示未完成初筛的目录，`hk-value-v1` 保存完整批次、压缩输入、行情规则与证据。失败保留之前的结果，既有 A 股查询与影子组合不取港股批次。通过 `GetRows` 的 `search` 按代码或名称跨页查找。
- **人工检查**。清单显示已核数量和存疑或不通过数量。两地均按批次、证券、项目保存依据。A 股“分红送转”按冻结事件复算 R7，排除尚未除息的事件并对送转做股本调整。事件截断影响窗口时提示另核。港股仅显示快照，另有 13 个检查项目。两地“导出复核表”均按整批入选股导出，含待核项、系统参考和已保存结论。导出期间不触发行情请求，不将提示自动写作人工结论。自动核实范围和证据边界见 §17。

### 2026-12-30 本机验收

Worker 2.0.56 事务已提交，发行清单和插件索引指纹与构建证据一致，4 个插件启动成功。桌面端 1.0.39 安装后，用已安装的选股插件 1.0.4 和本机 Worker 验证页面、查询及 CSV 导出。

- A 股沿用上述批次，5,229 只中入选 26 只，103 项人工结论均为待检查。26 只的分红窗口复算与 R7 一致。切换市场后，原组合仍持有相同的 22 只股票。
- 港股计划保持暂停。手动运行获取 2,766 只港元股票，富途返回 `AuthorizationFailed`。目录可导出，查询 `00700` 可查看 7 条规则和 13 项检查。所有行均为待补数据。行情筛选的成功路径仅用隔离数据验证，真实快照验证见下节。

### 2026-12-31 港股真实快照

富途行情权限恢复后，`TestFutuSettings` 返回港股 LV2，`HK.00700` 快照 352.8 港元。Worker 2.0.61 未改动。12-30 授权失败留下的 `RetryDeferred` 待执行项会占住任务键，手动 `RunNow` 返回 `AlreadyRunning`。先用 `CancelRun` 取消该项，再手动运行 `screen-hk`。计划仍暂停，失败计数已归零。

- 08:17:36 至 08:19:24 完成，用时 108 秒。目录 2,765 只，富途快照 2,765 只，报价日 2026-12-30。批次 `HK-20261231T0019238567696-20A9BACF`，规则版本 `hk-value-v1`。
- 初筛 205 只。H1 同日有效报价淘汰 102、缺 1；H2 上市年限淘汰 327、缺 39；H3 市值淘汰 2,073；H4 PE 淘汰 1,775；H5 股息率淘汰 2,114。
- 205 只的 PE、股息率和市值均有值，报价日都是 12-30。永利澳门 PB 为 −1.419，联合集团、法拉帝的当日成交额为 0，PB 大于 3 的有 8 只。股息率 10% 以上的有 16 只，其中 6 只在 15% 以上，最高为华晨中国的 35.97%，可能包含特别股息，需对照公告核实。名称中含银行、保险、人寿或证券的有 27 只，港股不设行业上限，金融股适用性须在人工检查中判断。华晨中国等 4 只的名称只有英文，来自港交所目录。
- 用 `QueryPlugin` 分 5 页读取 205 只，代码不重复，总数一致。腾讯控股的 H1–H4 通过，H5 的 1.51% 未通过，证据卡共 7 条规则。A 股批次和 22 只模拟持仓不变。
- `GetRows` 的 `failedRule` 只接受 `R1`–`R15`，传入港股规则编号返回 `InvalidRequest`。桌面在港股模式下隐藏这个筛选框，未影响页面。

## 17. 年报和分派公告原文核实

**任务与存储**。桌面通过私有通道 `QueueFilings` 按运行编号和股票代码请求核实，省略代码时仅选择该批入选行。SQLCipher 表 `filing_review` 使用这两个字段作为主键，去重并保存等待状态。通过 `RunNow` 启动默认关闭的 `verify-filings`。每次处理一只，下载及解析期间释放库锁。中断后未完成的证券可重跑，失败保留上次结果。普通通道 `GetFilings` 每页最多 12 行，依据同一生成时间拼页。

**来源**。Windows Worker 网关按证券代码和截止日期受理 `filings`。巨潮资讯通过证券表匹配机构编号，分别检索年报、实施公告、质押和关联交易公告。披露易先核对证券代号与发行人编号，再查询中文年报、全年业绩、派息、股东抵押及关连交易公告。限近一年，巨潮专项公告仅查时间倒序首页 30 条，其他目录分页不完整时停止，不将截断结果当完整清单。固定 HTTPS 主机和路径，共用 CNINFO、HKEX 预算，禁重定向和 Cookie。短期一次性下载编号只允许读取匹配目录的 PDF。通过 `filing-pages` 按顺序传输，每块最多 64,000 字节正文，另带整份长度及 SHA-256。Worker 最多持有一份待交付原件，最后一块发送后释放引用。插件在隔离进程重组并校验整份摘要后提取，保留链接、摘要与摘录，不生成 PDF 暂存件。

**提取与核实**。文字按物理页和坐标还原。每份文件最多 40 MiB、700 页，年报读取全文，业绩及专项公告取前 50 页，分派文件取前 5 页。A 股按披露单位的舍入精度比对财务值，按每股或每十股税前金额和除息日匹配冻结事件。港股按年度表头定位目标列，避免引用季度和非国际财务报告准则数据。只比较相同年份、同币种、不同类型且文件摘要不同的原件。年度口径仍需核对财年变更、重述和后续更正。核实计数按证据行统计，同一字段的不同原文分别列示。仅覆盖识别到的文件和字段，原件身份不符、文字层缺失或未能定位时保留待核。

### 2026-12-31 本机验证

本机开发包桌面 1.0.40、Worker 2.0.58、选股插件 1.0.5。使用已安装的 WPF 证据卡和本机 IPC 提交 2026-12-30 批次的宝钢股份、腾讯控股。两只均完成，6 份原件摘要与独立网关下载一致。宝钢年报 4 项、两份分派实施公告各 1 项与冻结记录相符。腾讯年报和全年业绩的收入、归母盈利、末期股息以及股息公告计 7 条一致记录。港股在目录状态下核实成功，无须依赖行情授权。未运行全市场下载或写入人工结论。

2.0.57 试运行中插件进程中断，安装目录发现缺少 Runner 可执行文件，原因未确认。用安装器和同版可信清单恢复后，2.0.58 将原文改为内存分块传输。升级后原队列续跑成功。核对 584 个发行文件、4 个插件状态和选股页面两地结果，原 A 股入选 26 只，模拟持仓 22 只。

## 18. 两地财务排雷

沿用 `verify-filings` 和加密 `filing_review`。质押与关联交易各取截止日前近一年匹配标题的最新一份专项公告。年报正文再匹配证券代码、财年，扫描上限 700 页、200 万字形。单份失败单列原件缺口。单轮处理满十分钟后在证券之间让出任务槽，未处理项保留在队列。超时、限流或中断可从队首恢复。

| 检查项 | 证据及边界 |
|---|---|
| 股东质押 | 对公告表内的累计股数、持股数、百分比交叉验算，区分控股股东自身与合计。自身超过 50% 提醒。资产抵押和解除公告不能直接当作当前质押比例 |
| 商誉减值 | 提取明确金额或当期和上期并列的损失行，单独提及测试留待核实。金额须结合币种、期间及单位阅读 |
| 受限资金 | 优先取明确金额和本表单位，能与同财年人民币货币资金比较时附比例。银行的准备金和一般企业保证金需要分别判断 |
| 审计意见 | 区分财务报表意见、强调事项、持续经营及非无保留意见线索，保留原文，不能据此推断内控意见 |
| 关联交易 | 查找两地关联方、持续关连交易与限额、占款线索。预计金额与实际发生、超限和豁免需要另核 |

桌面按冻结批次分页取全部入选股，每只固定展示五项。按证券检查结果时间和状态，重跑中或失败时不把留存的历史结论计入本轮。仅查阅或导出时不下载原件，不改变人工检查或模拟组合。

### 18.1 验证范围

真实 PDF 样本回归覆盖年末控股股东持股表、控股股东与合计分母不同、受限资产与货币资金的区别、否定占款措辞和跨表单位。原年报字段比对增加年度列定位，排除分季度及母公司表，允许有完整上下文的跨行字段，重述或列次不明时保留待核。桌面兼容运行中已合并的排队请求。

本机桌面 1.0.42（选股前台 1.0.7）、Worker 2.0.61（选股后台 1.0.8），沿用查询协议 v1。安装器事务已提交，4 个后台插件启动，584 个文件与候选包逐项一致。任务分轮续跑。双重上市年报同时核对公司上市自述、交易所与带后缀的股票代码。图片封面可改用正文明确的全年报告期与目录年份互证。港股目录的富途权限测试仍为 `AuthorizationFailed`，未产生港股入选清单。腾讯控股按目录单股核实，结果与 A 股批量统计分列。

2026-12-30 A 股批次 `20261230T102541-bc8e4e77` 覆盖全部 26 只入选股，按股票累计读取 108 份原件，桌面导出 130 项与 Worker 逐行核对。中国平安和沪农商行经补跑后均能定位年报。抽查 A 股及港股共 13 份原件的 39 条页码与摘录，文件摘要匹配。

| 项目 | 重点关注 | 关注 | 已披露或无保留表述 | 待核 |
|---|---:|---:|---:|---:|
| 股东质押 | 1 | 0 | 9 | 16 |
| 商誉减值 | 2 | 0 | 4 | 20 |
| 受限资金 | 0 | 10 | 0 | 16 |
| 审计意见 | 0 | 0 | 26 | 0 |
| 关联交易 | 0 | 0 | 26 | 0 |

13 项提示涉及 11 只股票。华邦健康的控股股东质押与商誉减值、长江证券的商誉减值需优先复核。原年报比对另有浙版传媒基本 EPS 0.5786 元与证据卡 0.58 元的精度差异，按原有规则保留。模拟组合仍为 22 只，未写入人工检查结论。

## 19. 从筛选清单查看雪球作者观点

桌面 1.0.43、选股前台 1.0.8。沿用 Worker 2.0.61 中雪球插件的私有只读查询 `author-directory`、`detail`、`mentions`。桌面按账户与证券连接已采集记录，不读取其他插件的库。打开“雪球观点”时读取本批次全部入选股，也可从清单上按单股读取。港股目录无行情时仍可查看个股。切换市场、日期范围或重新加载批次时清除旧结果。

- 证券以交易市场和交易代码匹配，港股保留五位代码。时间以北京自然日为界，默认从批次日向前 90 天含当天，支持 30、365 天。以原帖发表日回看当前已有记录，缺日期的记录不参与，不能证明当时已采集或已标注。
- 按未归档作者名录读取，逐页取出本人的标注和提及。看多、看空、中性按同股同账号最后一次有效标注展示，旧意见列在历史中。普通提及、转引、持仓及条件措辞均不计入看多人数。推荐措辞由截取片段识别，保留待核，不能推断目标价、操作建议或当前持仓。
- 作者人数按股票内账号去重。同条原帖可涉及多股，导出保留每只股票的关联记录，未见记录也保留一行。仅允许打开账号一致的雪球原帖地址。采集覆盖、作者标签及截取位置会影响可见性。

本机验收使用 2026-12-30 批次与已安装的桌面插件。26 只 A 股中有 9 只匹配 10 位作者，124 条不同原帖对应 131 条股票关联，未发现已标本人方向。港股按腾讯控股单股切换 90 天与 30 天验证。原有 22 只模拟持仓不变。

## 20. 港股财报规则 H8–H15（代码已完成，未部署）

港股初筛只有行情规则时，205 只入选股的财务项目全部要人工核对。本节用富途的年报和分红接口，把可量化的项目改成自动规则。未使用历史 K 线，20 日成交额仍由人工核对，不占用 7 天 300 只的 K 线额度。

**Worker。** 新数据集 `hk-fundamentals`，只授权研究插件。每次请求一只 `HK.xxxxx`，`Tag` 取 `income`、`balance`、`cashflow`、`indicators` 或 `dividends`，分别对应[财务报表](https://open.futunn.com/zh-cn/api/quote/fundamentals/statements)的 `statement_type` 1–4（`financial_type=7` 年报，`limit=6`）和[分红派息](https://open.futunn.com/zh-cn/api/quote/fundamentals/dividends)。查询串参与签名。回复只投影财年、币种、准则、审计意见、报表结构、字段编号、英文名、数值和分红日期。富途返回 `-10 no_data` 或 `-7` 时回复空数组。共用 FUTU 来源预算和凭据版本保护。管理员可用 `CRS.Tests.Background --financial-dataset-worker hk-fundamentals HK.00700 income` 查看字段名和样本值，不回传整份数据。

**插件。** 新任务 `sync-hk-fundamentals`（“同步港股年报与分红并复筛”），默认关闭。它读取最近一次港股行情批次，只对 H1–H5 全部通过的证券取数，每只 5 个请求，30 天内不重复请求。单轮满 10 分钟在证券之间让出任务槽；限流延后 30 分钟，无权限返回 `AccessBlocked`，旧 Worker 返回 `Rejected`。取完后用同一份行情重新生成批次，规则版本 `hk-value-v2`。事实缓存在加密表 `hk_fundamental`，随批次压缩冻结；之后 `screen-hk` 重新同步行情时直接沿用。

| 规则 | 口径 | 结论 |
|---|---|---|
| H8 连续分红 | 近 3 个完整自然年每年至少一次已实施现金除息 | 自动 |
| H9 盈利 | 最近年报 ROE > 0；缺 ROE 时看归母利润 | 自动 |
| H10 现金流覆盖 | 三年经营现金流 − 资本开支 ≥ 已付股息，同币种；金融股不适用 | 自动 |
| H11 现金减有息借款 | 现金 − 借款合计，只展示 | 展示 |
| H12 应收增速 | 应收增速 − 营收增速 ≤ 20 个百分点；金融股不适用 | 自动 |
| H13 商誉与存货 | 商誉 ≤ 归母权益 30%，存货增速差 ≤ 20 个百分点；金融股不适用 | 自动 |
| H14 利润派息率 | Y−2…Y 除息每股现金 ÷ 财年 Y−3…Y−1 基本 EPS ≥ 50%（金融 30%） | 自动 |
| H15 低谷股息率 | 当前股息率 × 五年最低 EPS ÷ 最近 EPS，低于 3% 标记 | 只标记 |

- 只有“不通过”会淘汰证券。缺数据记为 `Missing`，证券保留入选，对应项目继续留在人工检查中，避免字段缺口误删。行情初筛未通过、或财报尚未同步的证券，H8–H15 标为 `NotCollected`。
- 银行、保险按富途报表结构 `BANK_HK`、`INSURANCE_HK` 识别为金融股。
- 不做汇率换算。人民币报表配港币派息时，H14 记为缺失并注明币种不一致；同一财年各张报表币种不一致时，整年记为缺失。
- 已有自动结论的项目通过 `StockRow.Automated` 告诉桌面，不再列入人工检查。质押、一次性收益、流动性、估值口径和分红资金来源仍由人工核对。
- 字段按英文名候选表匹配，在 `HongKongFundamentals.Fields` 中维护。**候选名称还没用真实接口核对**，部署后先用探测命令查看腾讯、汇丰和一只人民币报表股票的字段名，必要时补候选。
- 顺带修复：港股模式可以按 H 规则过滤淘汰股；运行按钮遇到已在执行或等待重试的同名任务时，不再提示“已提交”。

**测试。** `--financial-data` 覆盖新数据集的签名、参数校验、授权、投影和空数据。`CRS.Tests.EquityResearch.Jobs` 覆盖各规则的通过与不通过、金融股门槛、币种不一致、预案和未来除息、30 天缓存、复筛淘汰和 H 规则过滤。`CRS.Tests.EquityResearch.Wpf` 覆盖港股规则过滤、人工检查项的隐藏和重复运行时的提示。`Verify-ProjectGraph` 通过。

**部署由用户自行完成。** 需要发布新版 Worker（含新数据集和选股插件），然后：

1. 用探测命令核对字段名（见上），按需调整候选表。
2. 在任务中心创建“同步港股年报与分红并复筛”计划，可保持暂停，手动运行。205 只约 1,025 个请求，单轮 10 分钟后自动续跑。
3. 刷新港股清单，核对 H14 淘汰和人民币报表股票的缺失提示。
