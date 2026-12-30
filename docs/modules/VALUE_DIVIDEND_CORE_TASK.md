# 任务说明：价值红利选股 Core 规则引擎

2026-12-30 北京时间 · 架构工单 W3 · 交付对象：外部开发者（含 GPT）

这份说明自成一体，按它实现即可，不需要读其他文档。需求背景见[选股需求](VALUE_DIVIDEND_SCREENING_REQUIREMENTS.md)，系统位置见[架构](VALUE_DIVIDEND_SCREENING_ARCHITECTURE.md)。三份文档有冲突时**以本文为准**。遇到本文没有覆盖的情况，停下来列出问题，不要自行发挥。

## 1. 范围

### 1.1 只允许改动这些文件

| 路径 | 操作 |
|---|---|
| `src/Plugins/EquityResearch/CRS.Plugins.EquityResearch.Core/**` | 新建 |
| `tests/Plugin/CRS.Tests.EquityResearch/**` | 新建 |
| `CRS.sln` | 只加入上面两个项目，挂在现有的 `Plugins`、`Plugin` 解决方案文件夹下 |

### 1.2 禁止

- 改动 §1.1 之外的任何文件，包括 `Directory.Build.props`、`Directory.Packages.props`、`docs/`、`.github/`、其他项目。
- 新增 NuGet 包。Core 和测试项目都只用 .NET BCL。
- 引用 Worker、存储、网络、WPF、其他插件的程序集。
- 读取系统时间（`DateTime.Now`、`DateTimeOffset.UtcNow`、`TimeProvider` 等）、随机数、环境变量、文件系统、网络。
- 用 `double`、`float`、`Math.Pow`。所有数值用 `decimal`。
- 修改 §3 定义的公开类型的名称、参数顺序和默认值。需要辅助类型时一律设为 `internal`。
- `git commit`、`git push`，以及运行任何部署、发布、安装脚本。
- 新增本文没有要求的功能：缓存、日志、配置文件、命令行参数、数据库、界面。

## 2. 项目

```xml
<!-- src/Plugins/EquityResearch/CRS.Plugins.EquityResearch.Core/CRS.Plugins.EquityResearch.Core.csproj -->
<Project Sdk="Microsoft.NET.Sdk" />
```

```xml
<!-- tests/Plugin/CRS.Tests.EquityResearch/CRS.Tests.EquityResearch.csproj -->
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup><ProjectReference Include="../../../src/Plugins/EquityResearch/CRS.Plugins.EquityResearch.Core/CRS.Plugins.EquityResearch.Core.csproj" /></ItemGroup>
</Project>
```

- 目标框架、可空引用、警告视为错误都由仓库根目录的 `Directory.Build.props` 统一设置，项目文件里不要重复写。
- 仓库要求锁文件。首次 `dotnet restore` 后生成的两个 `packages.lock.json` 一并交付。
- 测试项目是控制台程序，不用 xUnit 或 NUnit。写法参考 `tests/Plugin/CRS.Tests.SectorResearch/Program.cs`：每项检查失败就抛异常，通过就打印一行 `PASS 价值红利：<检查名>`。
- 验收命令：`dotnet run --project tests/Plugin/CRS.Tests.EquityResearch -c Release`，退出码为 0，并且没有编译警告。

## 3. 公开接口

命名空间 `CRS.Plugins.EquityResearch.Core`。以下类型逐字照抄。

```csharp
public sealed record SecurityFact(string Code, string Name, DateOnly? ListDate, bool IsFinancial, string? Industry);
public sealed record DailyBar(DateOnly Date, decimal Close, decimal Turnover);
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
public sealed record PortfolioChange(string Code, string Action, string Reason);
public sealed record ScreeningResult(DateOnly AsOf, string RuleVersion, string InputSha256,
    IReadOnlyList<SecurityResult> Securities, IReadOnlyList<string> Portfolio,
    IReadOnlyList<PortfolioChange> Changes, bool PortfolioBuilt);

public static class ValueDividendScreen
{
    public const string RuleVersion = "value-dividend-cn-v1";
    public static IReadOnlyList<string> Prefilter(ScreeningInput input);
    public static ScreeningResult Run(ScreeningInput input);
}
```

### 3.1 输入约定

调用方（Jobs）已经做了单位换算和清洗。Core 不再校验单位，只按下列约定解释。

| 字段 | 约定 |
|---|---|
| `Code` | 例如 `600000.SH`。同一输入中不重复 |
| `Close`、`DividendPerShare` | 元，未复权 |
| `Turnover` | 元 |
| `BonusPerShare` | 每 1 股送转的股数。10 送 5 记 0.5，没有送转记 0 |
| `ParentNetProfit`、`OperatingIncome`、`AccountsReceivable`、`OperatingCashFlow`、`CapitalExpenditure`、`Cash`、`TotalDebt` | 元。`CapitalExpenditure` 为正数，表示支出 |
| `BasicEps` | 元/股 |
| `DeductedRoePercent` | 百分数。15% 记 15 |
| `PeTtm`、`PbMrq` | 倍数 |
| `TradingDays` | 全市场交易日，升序，不重复 |
| `Bars`、`Events`、`Reports` | 顺序不保证，Core 自己排序。`Events` 同一日期可能有多行 |
| `CurrentHoldings` | 上一期影子组合的代码，首次建仓为空 |

`null` 表示缺失，绝不当作 0。

## 4. 计算定义

### 4.1 日期

- `Y = AsOf.Year − 1`，最近一个完整自然年。
- `F`：最近一份应已披露的年报年度。`AsOf ≥ 当年 5 月 1 日` 时 `F = AsOf.Year − 1`，否则 `F = AsOf.Year − 2`。
- `Report(n)`：`FiscalYear == n` 的年报。没有该年度就视为整份缺失。
- `Close`：`Bars` 中 `Date == AsOf` 的收盘价。没有这一行时，需要收盘价的规则都记 `Missing`，原因写“筛选日无收盘价”。

### 4.2 送转换算

```text
Adj(d) = Π (1 + e.BonusPerShare)，e 取所有满足 d ≤ e.ExDate ≤ AsOf 的事件
```

- 没有符合条件的事件时，`Adj(d) = 1`。
- 包含与 `d` 同一天的事件。同一行的现金是按送转前的股数派发的。
- 把 `d` 日的每股金额换算到当前股数：`金额 ÷ Adj(d)`。
- 年报每股收益取年末日：`EpsAdj(n) = Report(n).BasicEps ÷ Adj(n 年 12 月 31 日)`。

### 4.3 估算股本

```text
Shares(n) = Report(n).ParentNetProfit ÷ Report(n).BasicEps
```

以下情况记为无法估算：任一字段为空，`|BasicEps| < 0.1`，或结果 ≤ 0。

### 4.4 规则

每只股票的 R1 到 R15 都要逐条判定，并按 R1…R15 的顺序输出。前面的规则不通过，后面的规则照样计算。`Value` 一栏写明每条规则输出什么值；写“—”的输出 `null`。

| 规则 | 计算 | 结论（按顺序判断，先命中先返回） | Value |
|---|---|---|---|
| R1 | — | `ListDate` 为空 → Missing“上市日期为空”；`ListDate.AddYears(3) > AsOf` → Fail“上市未满 3 年”；否则 Pass | — |
| R2 | — | `Name` 以 `ST`、`*ST`、`S*ST`、`SST` 开头，或包含 `退` → Fail“名称含风险警示标记”；否则 Pass | — |
| R3 | `市值 = Close × Shares(F)` | 无 Close → Missing“筛选日无收盘价”；无法估算股本 → Missing“股本无法估算”；`< MinMarketCap` → Fail“市值低于门槛”；否则 Pass | 市值 |
| R4 | 取 `TradingDays` 中 ≤ AsOf 的最后 20 天。每天的成交额取当日 Bar，没有 Bar 记 0。`均值 = 合计 ÷ 20` | `TradingDays` 中 ≤ AsOf 的日期不足 20 天 → Missing“交易日历不足”；`< MinTurnover` → Fail“成交额低于门槛”；否则 Pass | 均值 |
| R5 | — | `PeTtm` 为空 → Missing“PE 为空”；`≤ 0` → Fail“亏损”；`> MaxPe` → Fail“PE 高于上限”；否则 Pass | PeTtm |
| R6 | — | 金融股 → NotApplicable；`PbMrq` 为空 → Missing“PB 为空”；`≤ 0` → Fail“净资产为负”；`> MaxPb` → Fail“PB 高于上限”；否则 Pass | PbMrq |
| R7 | `D12 = Σ DividendPerShare ÷ Adj(ExDate)`，事件取 `AsOf − 1 年 < ExDate ≤ AsOf`。`股息率 = D12 ÷ Close` | 无 Close → Missing“筛选日无收盘价”；`D12 = 0` → Fail“近 12 个月无现金分红”；`< MinYield` → Fail“股息率低于门槛”；否则 Pass | 股息率 |
| R8 | 对 `c = Y−2, Y−1, Y`，检查是否存在 `ExDate.Year == c` 且 `DividendPerShare > 0` 的事件 | 按 c 从小到大，第一个没有分红的年份 → Fail“{c} 年无现金分红”；否则 Pass | — |
| R9 | `Report(F).DeductedRoePercent` | 为空 → Missing“扣非 ROE 为空”；`≤ 0` → Fail“扣非 ROE 不为正”；否则 Pass | 该值 |
| R10 | `自由现金流 = Σ (OperatingCashFlow − CapitalExpenditure)`，取 `n = Y−3…Y−1`。`分红 = Σ_c [(Σ ExDate.Year == c 的 DividendPerShare) × Shares(c − 1)]`，取 `c = Y−2…Y`，不做送转换算 | 金融股 → NotApplicable；任一所需值缺失或无法估算股本 → Missing“现金流或股本缺失”；`自由现金流 < 分红` → Fail“自由现金流不足以覆盖分红”；否则 Pass | 自由现金流 − 分红 |
| R11 | `Report(F).Cash − Report(F).TotalDebt` | 一律 NotApplicable，原因为空 | 该值，任一缺失则为空 |
| R12 | `应收增速 = AR(F) ÷ AR(F−1) − 1`，`营收增速 = OI(F) ÷ OI(F−1) − 1`，`差 = 应收增速 − 营收增速` | 金融股 → NotApplicable；任一值缺失，或 F−1 年的值 ≤ 0 → Missing“应收或营收缺失”；`差 > MaxReceivableGap` → Fail“应收增速明显快于营收”；否则 Pass | 差 |
| R13 | — | 一律 NotApplicable，原因为空 | — |
| R14 | `分子 = Σ DividendPerShare ÷ Adj(ExDate)`，事件取 `ExDate.Year ∈ {Y−2, Y−1, Y}`。`分母 = Σ EpsAdj(n)`，`n = Y−3…Y−1`。`派息率 = 分子 ÷ 分母` | 任一 BasicEps 缺失 → Missing“每股收益缺失”；`分母 ≤ 0` → Fail“利润合计不为正”；低于门槛（金融股用 `MinPayoutFinancial`，否则用 `MinPayout`）→ Fail“派息率低于门槛”；否则 Pass | 派息率 |
| R15 | `最低 EPS = min EpsAdj(n)`，`n = F−4…F`。`p = min(R14 派息率, 1)`。`低谷股息率 = 最低 EPS × p ÷ Close` | 无 Close → Missing“筛选日无收盘价”；任一 BasicEps 缺失，或 R14 没有算出派息率 → Missing“每股收益缺失”；`最低 EPS ≤ 0` → Flag“5 年内有亏损年度”；`< TroughYieldFlag` → Flag“低谷股息率低于门槛”；否则 Pass | 低谷股息率；最低 EPS ≤ 0 时为空 |

“R14 没有算出派息率”包括 R14 为 Missing，或因分母 ≤ 0 而 Fail。R14 因派息率低于门槛而 Fail 时，派息率已经算出，R15 照常计算。

### 4.5 汇总字段

- `Eligible`：R1 到 R14 的结论都是 Pass 或 NotApplicable。R15 不参与判断。
- `DividendYield`：R7 的 Value，算不出时为空。
- `CycleReview`：R15 的结论是 Flag。
- `Discount`：下面两条都满足才计算，否则为空。
  1. `n = F−4…F` 五年的 `DeductedRoePercent` 都不为空。
  2. `PbMrq` 不为空且 > 0。

  计算方法：

  ```text
  r       = min(五年平均 DeductedRoePercent ÷ 100, RoeCap)；r ≤ 0 时 Discount 为空
  参考 PB = ((1 + r)^5 − 1) ÷ (1.1^5 − 1)，乘方用连乘
  Discount = 1 − PbMrq ÷ 参考 PB
  ```

  金融股也计算 Discount。
- `Rank`：只对 `Eligible` 且 `Discount` 不为空的股票排名，从 1 开始。排序依次按 Discount 降序、DividendYield 降序、Code 按序号字符串比较升序。其余股票的 `Rank` 为空。

### 4.6 组合

行业键：`Industry` 不为空时用 `Industry`；为空时，金融股记为 `"金融"`，非金融股没有行业键，不受行业上限限制。一个行业键下最多 `MaxPerIndustry` 只。

可排名的股票少于 `MinPortfolioSize` 只时，`PortfolioBuilt = false`，`Portfolio` 等于 `CurrentHoldings` 按序号字符串排序，`Changes` 为空。

否则 `PortfolioBuilt = true`，按以下步骤处理：

1. **保留。** 把 `CurrentHoldings` 按序号字符串排序后逐只处理：
   - 不在 `Securities` 中 → Remove“不在本次证券范围”。
   - 不满足 `Eligible` → Remove“不再满足规则：{第一条结论为 Fail 或 Missing 的规则 ID}”。
   - 没有 `Rank` → Remove“无法排名”。
   - `Rank > KeepRank` → Remove“排名低于 {KeepRank}”。
   - 其余保留，记 Keep，原因为空字符串。
2. **补位。** 按名次遍历未持有的股票。组合不足 `PortfolioSize` 只、且该股的行业未满时加入，记 Add“补入”。
3. **换股。** 按名次遍历第 2 步之后仍未持有的股票。每只候选只判断一次：
   - 找出组合中 Discount 最低的一只。并列时取名次数字较大的；仍然并列时取 Code 较大的。
   - 候选 Discount − 最低 Discount ≥ `SwapGap`，并且换掉之后候选的行业不超过上限，就执行替换：候选记 Add“替换 {被换出代码}”，被换出的股票记 Replace“被 {候选代码} 替换”。
   - 每次替换后，重新找组合中 Discount 最低的一只。
4. `Portfolio` 按名次升序输出。`Changes` 按发生顺序输出，同一步内按处理顺序。

第 1 步保留下来的持仓即使所在行业已经超过上限，也不强制剔除。

### 4.7 Prefilter

`Prefilter` 返回 R1、R2、R4、R5、R6、R7、R8 都为 Pass 或 NotApplicable 的股票代码，按序号字符串升序排列。调用时 `Reports` 可能为空，这几条规则不需要年报。

### 4.8 输入摘要

`InputSha256` 计算方法：

1. 复制一份输入并规范化：`Securities` 按 Code 排序；每只股票的 `Bars`、`Events` 按日期排序（同日期的 `Events` 再按 `DividendPerShare`、`BonusPerShare` 排序）；`Reports` 按年度排序；`CurrentHoldings` 排序。字符串排序都按序号比较。
2. 用 `JsonSerializer.SerializeToUtf8Bytes` 和默认选项序列化。
3. 计算 SHA-256，输出大写十六进制字符串。

`Run` 的结果中，`Securities` 按 Code 序号字符串升序输出。

## 5. 测试数据

### 5.1 基准样本

基准样本应当通过 R1 到 R15 全部规则。各个用例只改动其中一项。

| 项目 | 值 |
|---|---|
| `AsOf` | 2027-05-06（周四）。因此 `Y = 2026`、`F = 2026` |
| `TradingDays` | 2026-01-01 至 2027-05-06 之间的全部周一至周五 |
| Security | `600001.SH`，名称“测试样本”，上市日期 2010-01-01，非金融，行业“家电” |
| Bars | 每个交易日收盘价 10，成交额 100,000,000 |
| Valuation | PE 8，PB 1.0 |
| Events | 2024-07-01、2025-07-01、2026-07-01 各一行，每股分红 0.6，送转 0 |
| Reports（FY2022–FY2026） | 每年归母净利润 1e9、每股收益 1.0、营业收入 1e10（FY2026 为 1.05e10）、应收账款 1e9（FY2026 为 1.05e9）、经营现金流 1.5e9、资本开支 3e8、现金 3e9、有息负债 1e9、扣非 ROE 15 |
| Parameters | 全部用默认值 |

基准的预期结果（比较时保留 4 位小数）：

| 字段 | 值 |
|---|---|
| R3 | 10,000,000,000 |
| R4 | 100,000,000 |
| R7 | 0.0600 |
| R10 | 1,800,000,000 |
| R11 | 2,000,000,000 |
| R12 | 0.0000 |
| R14 | 0.6000 |
| R15 | 0.0600 |
| Eligible | true |
| Discount | 0.3963 |
| CycleReview | false |

### 5.2 单项用例

| # | 相对基准的改动 | 预期 |
|---|---|---|
| 1 | 名称改为“*ST测试” | R2 Fail“名称含风险警示标记” |
| 2 | 上市日期改为 2025-01-01 | R1 Fail |
| 3 | FY2026 每股收益改为 0.05 | R3 Missing“股本无法估算”；R15 Flag，Value 0.0030 |
| 4 | 每天成交额改为 10,000,000 | R4 Fail，Value 10,000,000 |
| 5 | 删除最后 20 个交易日中除 AsOf 以外最近的 15 天的 Bar | R4 Fail，Value 25,000,000 |
| 6 | 删除 AsOf 当天的 Bar | R3、R7、R15 Missing“筛选日无收盘价” |
| 7a / 7b / 7c | PE 分别改为 null、−3、16 | R5 依次为 Missing“PE 为空”、Fail“亏损”、Fail“PE 高于上限” |
| 8 | PB 改为 1.6 | R6 Fail；Discount 0.0342 |
| 9 | 在用例 8 的基础上设为金融股 | R6、R10、R11、R12 为 NotApplicable；Discount 0.0342 |
| 10 | 2026-07-01 的分红改为 0.3 | R7 Fail，Value 0.0300；R14 Pass，Value 0.5000 |
| 11 | 删除 2025-07-01 的事件 | R8 Fail“2025 年无现金分红”；R7 Pass |
| 12 | 新增 2026-09-01 事件：分红 0，送转 0.5 | R7 Pass，Value 0.0400；R14 Value 0.6000；R15 Value 0.0400 |
| 13 | FY2026 扣非 ROE 改为 null | R9 Missing；Discount 为空；Rank 为空；Eligible false |
| 14 | FY2026 扣非 ROE 改为 −1 | R9 Fail |
| 15 | 每年资本开支改为 1e9 | R10 Fail，Value −300,000,000 |
| 16 | FY2026 应收账款改为 1.3e9 | R12 Fail，Value 0.2500 |
| 17 | 设为金融股，三次分红都改为 0.4 | R7 Pass，Value 0.0400；R14 Pass，Value 0.4000 |
| 18 | 与用例 17 相同，但不是金融股 | R14 Fail“派息率低于门槛” |
| 19 | FY2023 每股收益改为 0.3 | R14 Value 0.7826；R15 Flag“低谷股息率低于门槛”，Value 0.0235；Eligible true；CycleReview true |
| 20 | FY2022 每股收益改为 −0.2 | R15 Flag“5 年内有亏损年度”，Value 为空；Eligible true |
| 21 | 五年扣非 ROE 都改为 32 | Discount 0.7024，即参考 PB 3.3607 |
| 22 | 五年扣非 ROE 都改为 20 | Discount 0.5898，即参考 PB 2.4378 |
| 23 | 把输入顺序打乱，包括证券、Bars、Events、Reports，然后运行两次 | `InputSha256` 相同，结果序列化后逐字节相同 |

### 5.3 组合用例

用基准样本复制出多只股票，代码依次为 `600001.SH`、`600002.SH`……，按用例调整 PB 和行业，其他字段与基准相同。PB 相同时名次按代码排列。PB 和 Discount 的对应关系：PB 1.15 → 0.3058，PB 0.88 → 0.4688，PB 0.92 → 0.4446。

| # | 设置 | 预期 |
|---|---|---|
| P1 | 18 只可排名 | `PortfolioBuilt = false` |
| P2 | 40 只可排名，分属 8 个行业，每个行业 5 只 | 组合 30 只，按名次选入 |
| P3 | 40 只。行业 A 有 10 只，PB 0.88，名次 1–10；其余 30 只 PB 1.0，分属 B–G 六个行业，每个行业 5 只 | 行业 A 只入选名次 1–6 的 6 只；组合共 30 只 |
| P4 | 31 只。30 只持仓 PB 1.15，分属 A–F 六个行业，每个行业 5 只；1 只未持有的候选 PB 0.88，行业 G | 候选名次 1。名次 31 的持仓被换出。`Changes` 依次为 30 条 Keep、1 条 Add“替换 {被换出代码}”、1 条 Replace“被 {候选代码} 替换” |
| P5 | 与 P4 相同，但候选的 PB 是 0.92 | 不替换。`Changes` 为 30 条 Keep |
| P6 | 31 只基准股票，行业各不相同。持仓为其中 29 只，加上 1 个不在 `Securities` 中的代码 | 该代码 Remove“不在本次证券范围”；从另外 2 只中补入名次靠前的 1 只 |
| P7 | 31 只基准股票，行业各不相同。持仓为其中 30 只，其中 1 只的 PE 改为 16 | 该股 Remove“不再满足规则：R5”；补入剩下的 1 只 |
| P8 | 60 只基准股票，行业各不相同。持仓为名次 1–29 和名次 50 的股票 | 名次 50 的股票 Remove“排名低于 45”；补入名次 30 的 1 只 |

`Prefilter`：用例 1、2、4、7、8、10、11 改动后的股票不在 `Prefilter` 结果中；用例 3、13、15、16 的股票在结果中，因为这些规则要看年报。

## 6. 交付

1. §1.1 列出的新文件。
2. 验收命令的完整输出。
3. 一份简短清单，列出实现时发现的本文歧义或者遗漏。没有就写“无”。

不要附带重构建议，也不要修改这份说明。
