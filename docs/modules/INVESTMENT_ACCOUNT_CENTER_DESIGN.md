# 投资账户中心设计方案

> 小财牛 CRS · V1 代码实施基线。Windows 已实现双券商只读接入、富途年报与 API 手工关联、跨账户持仓汇总、按资产日统一估值、历史成交合并、自动分段补齐、进页增量更新和富途整单费用按需查询，见[账户接入与快照](../guides/FINANCIAL_DATA_SOURCE.md#investment-accounts)。下文描述目标方案。费用分摊、结算流水自动对账及雪球复盘仍待实现。券商及雪球的可用范围以本机授权和数据覆盖为准。

富途成交保存账户及市场范围内的订单摘要和来源查询区间。用户发起查费后，Worker 只为本次授权已读到的订单调用费用接口，订单原号不离开 Worker。保险库在原快照中按订单保存最新核对的费用，允许既有成交补充订单关系，同一成交关联不同订单时拒绝更新。总费用和分项分别展示，分项与总额不一致时提示核对。单次查费不推进同步区间，不改变成交笔数或现金。A08 仍需单独验证实际结算及数量差异。

2026-12-30 订单费用本机验收。Desktop 1.0.34 的 138 个文件与候选一致，已安装宿主的插件导航通过。Worker 2.0.49 事务已提交，发行清单及插件索引匹配，3 个后台插件已启动，GetJobs 升级前后均返回 10 项。下列三个回归入口均通过。合成账户验证了两页成交共 100 股、数量乘成交价合计 1,000 美元、订单费用 1 美元，以及错单拒绝、金额遮罩与锁定期间回执丢弃。实盘费用和来源覆盖仍需核对。

当前版本在个人保险库内用事务合并同一来源的账户快照。原有 `investment_snapshot_v1` 记录按需升级，`investment_options` 单独保存报告币、按日汇率和年报账户关系。资产按最新截点保留，成交与流水累计并保留逐笔来源。跨来源合并仅在展示时进行。单个账户合并后的序列化内容上限为 32 Mi 字符，超过上限或同编号内容冲突时回滚。当前实现不将汇总结果写入税务或绩效台账。

成交同步进度随账户快照存储，`TransactionCoverage` 按授权修订与市场集合或 Flex 查询 ID 摘要区分查询条件。手工导入不推进进度。分段完整提交后合并相邻日期，失败区间保持未覆盖。历史起点和进页自动更新开关随 `investment_options` 保存。进页自动更新默认关闭，仅处理已有在线进度的账户。

2026-12-30 本机开发版验收。Desktop 1.0.32 和 Worker 2.0.47 已核对安装文件、备份、密钥指纹、12 个计划和 3 个后台插件。设置窗体已验证显示富途两套旧配置的保留选项，未覆盖真实凭据。回归入口为 Infrastructure 的 `--ibkr-flex-only`、Background 的 `--financial-data` 和 WPF 的 `--investment-accounts`。400 天区间规划及双券商中断续传使用合成数据，真实账户的授权范围、最早可查询日期和成交完整性仍需实账核对。

**第一版只读，绝不下单。** 先把富途、盈透证券（IBKR）的同一笔交易算对一次，再把雪球组合和作者当时可见的观点放回交易时间线。每天打开页面，应能回答四个问题。

1. 我实际持有什么，两个账户是否集中在同一家公司？哪些金额还不能确认？
2. 从上次查看到现在，哪些变化来自自己的成交、现金流、价格或者汇率？
3. 我关注的组合或作者是否改变了对持仓的看法？该信息在我交易前是否已经可见？
4. 长期记录中，哪些信息帮助过我的决策？依据是否足以支持这个判断？

**产品与复盘**　[范围](#iac-scope) · [页面流程](#iac-views) · [估值与风险](#iac-valuation) · [雪球与交易](#iac-research) · [每日复盘](#iac-review)

**IBKR 首次设置**　[资料清单、官方 AI 配置提示词及下载核对](#ibkr-flex-setup)

**工程实现**　[来源与接口](#iac-sources) · [安全架构](#iac-architecture) · [同步状态](#iac-sync) · [数据与对账](#iac-schema) · [开发契约](#iac-contracts)

**开始开发**　[开发工单](#iac-delivery) · [验收用例](#iac-acceptance) · [发布回退](#iac-release)。按第 12 节 IAC-01 起步，先跑通双券商合成文件。

<a id="iac-scope"></a>

## 1. 交付边界与设计决定

| 决定 | 首版行为 | 验收底线 |
|---|---|---|
| 只读的含义 | 对券商、雪球只查询。允许写入本机加密缓存、映射、复盘笔记、已读状态和审计 | 无下单、改撤单、解锁交易、确认交易、转账、换汇、跟单或唤起交易页的入口，界面和底层同时限制 |
| 不新增付费依赖 | 优先券商账户快照和已有授权行情。缺行情时显示原币数量、来源和缺口 | 不自动订阅、购买快照或升级权限。报价不可用时其余页面可用 |
| 默认不外发 | 关联计算在已解锁的个人工作区执行，日报由本地规则生成 | 不把账户、持仓、交易、组合映射或笔记送至模型、MCP、邮件、Webhook、公共研究库或第三方分析服务 |
| 首版支持范围 | 同一用户的实盘账户，港美股普通股票、ETF 及现金。支持 HKD、USD、CNY 估值，报告币默认沿用工作区，未设置时首次选择 | 期权、期货、卖空、债券、未识别币种与其他市场保留原始分类和券商估值，标记未覆盖，不套用股票公式；模拟账户单独查看 |
| 首版数据时效 | 打开时读本地最近完整快照。明确授权后在解锁会话同步；IBKR 仅按 Activity Flex 报表更新 | 锁定后停止私人数据更新。没有后台连续在线承诺。雪球原有采集计划独立运行 |
| 正式口径 | 账户中心提供观察值、对账差异和复盘结果。已有税务、绩效模块继续各自认定、冻结与导出 | API 成交和估算成本不能静默改写 FIFO、税务结果或已冻结绩效 |

**版本切分。** P0 先交付可对账的双券商资产与成交视图，即使只有一个账户或只有文件也可使用。P1 接入雪球组合与作者证据、关注变化、每日复盘。P2 再加入 Flex 跨期补漏与更正复核、个人样本统计和压力测试。所有阶段都保留只读限制。完整 ETF 穿透、自动交易、投资建议生成及多用户共享不在本方案范围内。

### 1.1 打开页面时应看到什么

以下为合成示例，数字只用于验收。用户选择人民币为报告币，富途账户净值折合 60,000 元，IBKR 折合 40,000 元。两边分别持有同一上市证券 80、20 股，统一估值为每股 180 元。

- 总览显示净资产 100,000 元、该证券 100 股、市值 18,000 元、净资产占比 18%。展开后保留两行原币持仓、成本定义及各自时点。
- 若该证券下跌 10%，其他价格及汇率不变，估算影响为 −1,800 元，约占净资产 −1.8%。这是局部线性情景，不预测走势。
- 组合甲把目标权重从 12% 降到 8%，显示“目标权重下降 4 个百分点”。作者乙当天只是转发，不计入反向观点。页面提供相应调仓记录和原帖入口。
- 若 IBKR 汇率缺失，只显示已换算小计 60,000 元、IBKR 原币净值及缺失原因；18% 和组合净值冲击比例暂停展示。恢复汇率后生成新估值版本。

<a id="iac-views"></a>

## 2. 信息架构与关键流程

入口放在桌面主导航「投资账户」，与「投资绩效」相邻。账户私密页面由宿主管理，雪球仍是可独立升级的插件。一级页面共用账户范围、报告币、估值时点、金额遮罩和同步状态；历史页另有日期区间。账户范围变化必须同时刷新汇总、列表、图表与抽屉。

右上角眼睛按钮控制汇总及明细的金额、数量和占比，斜线表示已隐藏。提示和辅助功能名称随操作切换，键盘可用空格。管理菜单直达两家券商设置，只有选中单个账户才显示移除入口。

```text
投资账户    账户数 · 持仓数 · 成交数    [报告币 ▾]                  [眼睛]
[全部账户 ▾]  [读取富途] [读取 IBKR] [同步历史] [打开报表] [管理 ▾]
总览   持仓   成交与资金   雪球对照   我的复盘   对账与同步
净资产 / 可确认小计    当日变动及缺口    现金与融资    前五持仓占比
资产与币种分布                         需核对事项   2
持仓变化，展开至账户                   关注变化     3
────────────────────────────────────────────────────────────────────
选中一只证券 → 当前持仓 | 我的成交 | 组合调仓 | 作者观点 | 复盘笔记
```

| 页面 | 展示与排序 | 操作和下钻 |
|---|---|---|
| 总览 | 先展示缺失账户、过期或冲突，再展示当日变化、币种、净敞口、总敞口、集中度 | 点数字看计算式、来源账户、采用的价格和汇率。点缺口直达对账 |
| 持仓 | 证券、市场、持仓量、成本类型、现价及时间、原币与报告币市值、占比、浮动盈亏、关注变化 | 默认按绝对市值降序，双击展开券商明细。切换证券/发行人视图，保留原上市地 |
| 成交与资金 | 成交、费用、股息、预扣税、利息、存取、换汇、转仓分别标识。按成交时间倒序，只有日期的记录单独分组 | 一个订单展开多笔成交。右键查看来源、关联流水、记录决策理由、跳转复盘。IBKR 仅按报表中可用的订单标识对成交分组，不显示未完成委托 |
| 雪球对照 | 左列为当前持仓或历史持仓，中列为调仓与观点时间线，右侧为依据 | 过滤作者、作者组、组合组、时间、方向、仅与我相关。组筛选约束列表、计数和全部历史页。原帖和调仓详情优先复用雪球入口 |
| 我的复盘 | 每日简报、决策记录、持有周期、买后/卖后表现和参考来源统计 | 从任何统计数字回到样本明细、被排除样本及理由。允许本地标注“参考过 / 未参考 / 不确定” |
| 对账与同步 | 每账户、每数据集的覆盖日期、上次尝试、最近完整、缺口数、失败原因和下次可重试时间 | 重试失败范围、导入原件、核对映射、查看更正前后差异。连接管理负责授权和断开 |

### 2.1 首次接入与日常使用

1. **选择数据来源。** 三条起点为已有报表、富途账户、IBKR Flex；IBKR 在线只接入 Flex Web Service。向导列出会获取哪些字段、是否保留本地副本、费用风险与最后验证时间。连接只测试读取能力，默认不选中任何账户。
2. **选择与认领。** 显示券商、账户类型、实盘/模拟、遮蔽账号与币种。列出已有绩效账户候选，要求确认同一关系。账户列表的序号、末四位、别名仅帮助识别。未映射的疑似重复账户在合计前单列。
3. **试读与预览。** 默认先同步当前持仓及近 30 个自然日的可用流水。显示预计查询范围、实际覆盖、币种、缺段、重复、待确认项和要存入的数据类别。用户确认后才发布。可另选年度报表补历史。
4. **每日使用。** 进入页面立即显示上一次完整结果及时间。启用“解锁后更新”才在凭证可用时触发一次过期检查。同步按钮合并重复点击。任一账户失败仍可看其他账户。文件账户和 IBKR 在线账户均标注“截至报表日”。
5. **断开与清除。** 停用连接取消请求、释放订阅并终止续读。分别提供清除本机连接、删除中心缓存、保留或删除本地笔记的选项，列明影响后确认。券商侧撤权引导用户到官方后台完成。不得连带删除共享行情配置、导入原件或冻结历史。

### 2.2 页面状态与可访问性

- 空工作区显示接入向导。持仓经完整确认确实为零才显示“无持仓”。无权限、超时、首次加载、只拿到部分页、来源未同步均有独立状态与下一步。
- 顶部默认一行“2 个账户 · 1 个过期 · 最近完整 HH:mm”，展开显示各市场时区及范围。刷新按钮紧邻筛选区，密集列表底部只留分页。窗口收窄时改为列表或详情单栏，返回保留筛选、页码和选中证券。
- 账户默认掩码；金额隐藏同时遮住图表标签、悬浮提示、无障碍文本和复制内容。锁定时关闭详情和菜单、清空敏感绑定与导航参数。首版不提供明文一键导出。
- 分别验收 1040、1280、1440 宽度和 100% / 150% 缩放，键盘可选账户、打开证据及返回。正负变化同时用文字和符号表示。

<a id="iac-sources"></a>

## 3. 代码现状与接入契约

下表区分已见源码、待开发能力和需要真实账户验证的事项。工作树中的富途交易诊断仍属在研，不能据此判断某台机器已升级或账户已授权。对本项目已有能力的认定以[当前架构](../architecture/CURRENT_ARCHITECTURE.md)、[券商来源事实](../architecture/BROKER_SOURCE_FACTS.md)和实际回执为准。

| 来源 | 可复用入口 | 首版缺口 |
|---|---|---|
| 富途 | [金融数据源配置](../guides/FINANCIAL_DATA_SOURCE.md)、[Worker 来源实现](../../src/Worker/CRS.Worker.Service/Sources/)、[金融 IPC](../../src/Worker/CRS.Worker.Ipc/FinancialDataManagement.cs) | 行情和交易分别授权。`ProbeFutuTrading` 只返回脱敏诊断，不提供生产数据。需增加账户范围绑定、资金接口、全量分页和受保护的数据返回 |
| IBKR Flex | [FlexClient](../../src/Core/CRS.Infrastructure/Brokers/IBKR/FlexClient.cs)、[导入模板](../guides/IBKR_IMPORT_GUIDE.md)、[IbkrSourceReader](../../src/Core/CRS.Infrastructure/Brokers/IBKR/IbkrSourceReader.cs) | 兼容手工输入令牌和支持保险库托管的版本。新增中心投影、对账和模板覆盖检查。沿用 Activity Flex XML，不重写 XML 解析器 |
| 历史文件 | [富途导入](../guides/FUTU_CSHARP_IMPORT_GUIDE.md)、[绩效账户识别](../../src/Core/CRS.Infrastructure/Performance/PerformanceAccountIdentityReader.cs)、[绩效实现](../implementation/PERFORMANCE_ANALYTICS.md) | 已导入且可授权复用的来源优先。缺少原件或版本不兼容时引导重新选文件，不从税额反推成交 |
| 雪球 | [组合设计](XUEQIU_PORTFOLIO_TRACKING_PLAN.md)、[观点设计](XUEQIU_OPINION_TRACKING_DESIGN.md)、[组合模型](../../src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Core/PortfolioModels.cs)、[观点协议](../../src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Core/WatchProtocol.cs) | 新增最小、版本化的只读事件投影和首次可见时间。历史快照缺少首次可见证据时只作回顾 |

### 3.1 富途 REST 接口

在「富途 Futu」统一管理 AppKey、签名密钥对和两项读取开关。按[富途权限说明](https://open.futunn.com/zh-cn/api/qa/common)核对 `trade:read` 及实际授权账户，行情另核 `quote:read`。请勿授予 `trade:write`。一次 GET 成功无法证明没有写权限，用户须在控制台核对。

管理员通过 `GetFutuConnection` 读取状态和公钥，`SaveFutuConnection` 在同一事务中核对两个修订号。旧配置有两套公钥时不自动选取，用户选择并确认后保留一套，另一套从当前配置移除。合并后仅 `futu_settings` 保存签名材料，`futu_private_read` 按 Windows SID 记录开关、共享版本和账户修订号。其他用户不会自动获得账户权限。旧版写入命令不得覆盖已绑定的凭据。单独停用账户读取保留行情，显式清除共用配置才会同时停用两项。

| 业务 | 固定 GET 路径，省略 `/api/v1.0/accounts/` | 处理要点 |
|---|---|---|
| [账户](https://open.futunn.com/zh-cn/api/trading/account/get-accounts) | `authorized_trd_accs` | 使用字符串 ID，区分券商实体、业务账户、市场、实盘环境。诊断中的数组序号和截断结果不得用作永久绑定 |
| [资金](https://open.futunn.com/zh-cn/api/trading/account/get-funds) | `{acc}/funds` | 新增。明确 `currency`，保留 `total_assets`、`market_val`、`cash` 和分币种字段。总计和明细只选一个口径；购买力不计入资产 |
| [持仓](https://open.futunn.com/zh-cn/api/trading/account/get-positions) | `{acc}/positions` | 全账户快照不带证券过滤。读取方向、数量、币种和市值；`cost_price_valid=false` 时成本为空。`open_time` 为秒 |
| [历史成交](https://open.futunn.com/zh-cn/api/trading/deal/get-history-deals) | `{acc}/fills_history` | 以交易市场分区，起止为**更新时间**微秒。每页最多 50，成交发生时间另存。按 `completed` 和 `page_flag` 翻页，保留迟到更正 |
| [资金流水](https://open.futunn.com/zh-cn/api/trading/account/get-cash-logs) | `{acc}/cash_logs` | 查询边界为微秒，每页最多 20。补上诊断未覆盖的续页。返回的无时区钟面值先保存原值，未确定时区前不得参与日内先后分析 |
| [订单费用](https://open.futunn.com/zh-cn/api/trading/order/get-order-fees) | `{acc}/orders/{order}/fees` | 仅针对已取得的订单号按需补查；总额与分项不重复入账。按券商实体及品种标明不支持，缺失不计为零 |

生产适配器采用封闭的查询工厂，禁止传入任意 URL、路径、查询串或方法。正式同步先覆盖真实授权和已验证市场。港股通与直连港股保留独立通道和结算币。订单列表可在后续迭代独立核验只读端点，P0 只能对已知成交按订单分组，无法据此认定没有未成交订单。

### 3.2 IBKR 仅用 Flex 报表

**IBKR 唯一在线入口为 [Flex Web Service](https://www.interactivebrokers.com/docs/web-api/flex-web-service/introduction)。** 不接入 TWS API、IB Gateway 或 Client Portal 交易 Web API，不引入交易 SDK。选择理由：用户在手机端（IBKR Mobile、GlobalTrader）交易。TWS、IB Gateway 和 Client Portal Gateway 都需要本机保持登录的会话，约每日重新认证，还可能与手机端争用同一会话。Flex Web Service 凭长期访问令牌请求预先配置的报表，[官方说明](https://www.ibkrguides.com/clientportal/performanceandstatements/flex-web-service.htm)为“无需登录 Client Portal”，不建立交易会话。代价是时效：Activity Flex 是报表数据，不是盘中数据。复用现有 Query ID、日期范围、生成请求、有限轮询和 XML 安全校验。仅接收 Activity Flex，核对账户、报表日期、基础币及各区段覆盖。区段缺失与明确为空分开。模板不足时生成补充字段清单。

| 区段 | 用途 | 禁止的推断 |
|---|---|---|
| Account Information、报告期间及净值区段 | 校验账户、起止日期、报告币、期末净值 | 缺净值时不能把证券市值当净资产 |
| Trades / EXECUTION | 逐笔成交、方向、价格、佣金、币种、可用的成交标识 | 不混入订单汇总或把同笔买卖重复入账 |
| Open Positions / Summary、Cash Report | 指定日期持仓、现金核验 | 期末快照不能充当期初成本批次 |
| Cash Transactions / DETAIL、Transfers、Corporate Actions | 股息、预扣税、利息、转仓、公司行为 | 未分类现金流和拆合股不能直接算作投资收益 |

**首次使用。** 请先按[资料准备与官方 AI 配置步骤](#ibkr-flex-setup)创建或核对模板。账户中心复用桌面「数据导入 → IBKR → IBKR 自动下载（可选）」的下载能力。已有 Activity Flex XML 可直接选用，无需联网。

1. **请求报告。** 在解锁会话内使用 Query ID、服务令牌与日期范围提交 [SendRequest](https://www.interactivebrokers.com/docs/web-api/flex-web-service/using-flex-web-service/generate-the-report)。合并重复请求，生成请求每秒最多 1 次、每分钟最多 10 次。拿到 ReferenceCode 只代表生成请求已受理。
2. **取得原件。** 使用相同令牌和 ReferenceCode 调用 [GetStatement](https://www.interactivebrokers.com/docs/web-api/api-reference/get-statement)。等待生成时仅对同一引用有限轮询，不重复提交。超出预算标为“报告尚未就绪”，保留上次完整结果。只访问固定官方 HTTPS 地址，禁止记录查询串、凭证、引用码或 XML 正文。
3. **按报表识别账户。** 从 XML 中每个 FlexStatement 读取账户与真实覆盖区间。仅展示遮蔽候选，用户确认所选账户后发布。模板未包含的账户视为未覆盖，不推断已销户或清仓。多账户原件不得向未授权范围展示或导出。
4. **统一入账。** 在线与手工 XML 进入同一来源读取器。相同原件按摘要去重；不同期间重叠、重生成或修订须逐笔核对。早期报表补齐历史时不得覆盖较新的期末持仓。下载成功但缺少必要区段时只发布覆盖充分的指标。
5. **说明时效。** 分开显示“报表截至”“下载时间”“最近核对”。用户刷新请求的是一份报表，不提供实时持仓、未成交订单或成交推送。报表日之后的交易状态未知。用新价格重估旧持仓时单列“按报表持仓估算”，不改写报告净值或持仓日期。

#### 3.2.1 访问令牌托管

目标是日常不需要任何 IBKR 登录或手工输入：令牌录入一次，到期前由解锁会话自动使用。

- **令牌来源。** 用户在 Client Portal「Performance & Reports → Flex Queries → Flex Web Service Configuration」启用服务，并生成令牌。生成时自选有效期，可选填绑定的 IP 地址。重新生成会使旧令牌失效。CRS 不读取、不推断令牌有效期，只记录用户录入时声明的到期日，用于提前提醒。
- **存放位置。** 令牌和 Query ID 一起保存在个人加密工作区（保险库），跟随现有加密备份和恢复。不写入 `ibkr_flex.json`、明文设置、日志、报告或剪贴板。**不托管到 Worker**：Worker 不持有个人保险库密钥，锁定期间不下载。界面只显示“已保存 · 声明到期日 · 最近成功”，不回显令牌，录入框只用于替换。
- **使用时机。** 仅在保险库解锁后，由桌面进程读取令牌并发起请求。请求在内存中组装，完成后不缓存令牌。锁定、退出、切换保险库时，按 4.1 取消在途下载并清除内存副本。下次解锁重新从保险库读取，不需要用户再次输入。
- **失效与撤销。** 收到 1012（令牌过期）或 1015（令牌无效）时，停用自动更新并回到 `AwaitingAuth`，保留已发布数据，提示用户到门户重新生成。收到 1013（IP 限制）时单独提示：家庭宽带的公网 IP 可能变化，绑定 IP 会让下载间歇失败。用户在 CRS 中清除令牌只删除本机副本，不会在 IBKR 侧作废令牌，需要在门户重新生成令牌来作废旧令牌。
- **IP 绑定。** 默认建议不绑定，除非用户有固定公网出口。是否绑定由用户在门户决定，CRS 不判断用户的出口地址。

#### 3.2.2 节流与错误码

依据官方[错误码表](https://www.interactivebrokers.com/docs/web-api/flex-web-service/error-codes)：

| 错误码 | 含义 | 处理 |
|---|---|---|
| 1019、1001、1004～1009 | 报表生成中、数据未就绪或服务端负载高 | 对同一 ReferenceCode 有限轮询或稍后重试，不重复提交 SendRequest。超出预算标为“报告尚未就绪” |
| 1018 | 超出单令牌限额（每秒 1 次、每分钟 10 次） | 进入冷却，SendRequest 与 GetStatement 共用同一令牌预算，手动刷新也不得绕过 |
| 1012、1015 | 令牌过期、无效 | 停用自动更新，回到 `AwaitingAuth` |
| 1013 | IP 限制 | 停用自动更新，单独提示 IP 绑定原因 |
| 1014、1016、1017 | 查询、账户或引用码无效 | 视为配置错误，不重试 |

`FlexClient` 的验收应覆盖上述未就绪类错误码、同一引用的有限轮询和单令牌节流。

没有令牌时仍可导入原件。诊断只显示区段覆盖、条数、耗时及脱敏错误，不自动发布或写入个人账本。

<a id="ibkr-flex-setup"></a>

#### 3.2.3 首次接入清单与 IBKR 官方配置助手

**日常复盘只需一份 Activity Flex Query。** 建议先在门户生成模板，手动下载一份 XML 验证，确认字段齐全后再启用在线下载。已有可用模板可以直接核对复用，无需重新生成令牌。

| 用途 | 在本机准备 | 何时需要 |
|---|---|---|
| 试用文件导入 | 一份真实 Activity Flex XML，建议选最近一个有成交的完整月份 | 无需开启 Web Service，也无需令牌 |
| 在线下载 | 活动模板的数字 Query ID、Flex Web Service 的 Current Token、目标起止日期 | 启用在线下载时。另记令牌到期日和是否设置了 IP 限制 |
| 确认数据范围 | 目标账户、基础币、已知的一笔成交和期末持仓或现金余额 | 仅在本机对照门户。多账户逐个核对，不能用账户总数代替 |
| 年度 FIFO 成本核算 | 年初有仓位时另备上一年 12 月 31 日的 LOT XML，或可用的 CRS 结转 JSON | 只看持仓和流水可跳过。确实空仓才选择无期初持仓 |

**第一步　用官方 AI 生成活动模板**

在 IBKR 网页端登录，打开 **Performance & Reports → Flex Queries → Configure with AI**。在右上角输入下面的英文，点击 **Generate Flex Query**。只粘贴字段要求，账户在门户选择器中选择。不要在提示词里填写账号、密码、验证码、令牌或真实交易。参见 [IBKR 官方图文操作说明](https://www.ibkrguides.com/clientportal/configure-flex-with-ai.htm)。

```text
Create an Activity Flex Query named CRS_Activity for the selected accounts.
Use XML, account-level reporting without model partitions, and Last Month.
Keep each account separate. Do not filter symbols, asset classes or cash types.
Use YYYYMMDD dates, HHMMSS times and a semicolon between date and time.
Include the account ID, statement start and end dates, and base currency.

Include these sections and fields where available.
1. Account Information and Net Asset Value (NAV) in Base by report date.
2. Trades at Executions level only. Include trade ID, transaction ID, order ID,
   date and time, trade date, asset category, symbol, Conid, listing exchange,
   currency, FX rate to base, buy/sell, open/close indicator, quantity,
   trade price, multiplier, proceeds, net cash, IB commission, commission
   currency, taxes, realized P&L, original trade ID, notes and transaction type.
3. Open Positions at Summary level. Include report date, asset category,
   symbol, Conid, listing exchange, currency, FX rate to base, side, quantity,
   multiplier, mark price, position value, cost basis price and cost basis money.
4. Cash Transactions at Detail level for all types. Include transaction ID,
   date and time, type, currency, amount, description, symbol, Conid and FX rate to base.
5. Cash Report by individual currency, with currency, from and to dates,
   starting cash and ending cash on a trade-date basis.
6. Corporate Actions and Transfers with dates, identifiers, quantities and amounts.
Keep the level of detail fields. Do not create a Trade Confirmation Flex Query.
```

**第二步　对照检查后保存**

AI 预览使用占位数据，只能检查模板结构。如有遗漏，点 **Edit Manually** 补齐，再点 **Save Query**。如果页面找不到 AI 入口，按[手动创建活动模板](https://www.ibkrguides.com/clientportal/performanceandstatements/activityflex.htm)操作，在 Activity Flex Query 右上角点 **+**，逐个进入 Sections 勾选字段并保存，在 Delivery Configuration 选账户、XML 和期间，最后点 **Continue → Create**。

- [ ] 类型为 Activity，格式为 XML。逐个选中准备接入的账户，按账户输出，取消不必要的证券、模型和现金类型筛选。预览资料用 Last Month；若上月无交易，改用有历史成交的已结束区间。
- [ ] Trades 包含 **Executions** 和 Trade ID，成交时间精确到秒。推荐格式为 `20250102;153000`。Orders、Symbol Summary 或 Closed Lots 不能代替逐笔成交。
- [ ] Open Positions 选 **Summary**，保留持仓量、方向、报价币、收盘标记价和持仓市值。Cash Report 保留分币种行与期初、期末现金，不能只留基础币合计。
- [ ] Cash Transactions 选 **Detail** 且包含全部类型。现金明细与 Cash Report 同时保留，前者解释变动，后者用于验算余额。
- [ ] 在门户可选范围内保留账户基础币、净资产区段、公司行为和转仓。缺少区段时标记对应指标未覆盖。完整字段及 XML 属性名见 [IBKR 导入说明第 2 节](../guides/IBKR_IMPORT_GUIDE.md)。
- [ ] 生成并下载实际 XML。Activity 数据通常截至上一营业日，以文件的实际起止日期为准。请勿用预览示例、普通对账单 PDF、CSV、税表或 Trade Confirmation 代替。

**第三步　仅在线下载需要 Query ID 与令牌**

1. 返回 Flex Queries 列表，点击 `CRS_Activity` 左侧的 **ⓘ**，记下弹窗顶部数字 **Query ID**。模板名、证券账户号和一次下载的 ReferenceCode 都不能填入此栏。[官方查询 ID 说明](https://www.interactivebrokers.com/docs/web-api/flex-web-service/client-portal-configuration/create-a-flex-query)
2. 在同页找到 **Flex Web Service Configuration**，启用服务并保存，查看 **Current Token**。若有多个关联账户且看不到配置入口，核对当前是否选中了主账户。令牌可能覆盖多个关联账户的报告，按敏感凭证保管。[启用及有效期设置](https://www.interactivebrokers.com/docs/web-api/flex-web-service/client-portal-configuration/enable-and-create-access-token)
3. 记录到期日。重新生成令牌会使原令牌失效，如有其他工具共用要同步更新。IP 绑定可选，启用前核对实际公网出口是否固定。无需给 CRS 提供券商登录密码或交易授权。
4. 在 CRS **数据导入 → IBKR → IBKR 自动下载（可选）** 中，选测算年度，填写查询 ID、服务令牌、报告起止日期，点 **下载并选用报告**。如界面提供“下载成功后保存到保险库”，按需勾选并填写到期日；未提供时按本次会话使用。只在本机输入，不把令牌写入 Markdown、配置文件、命令行或聊天。
5. 选择本机受保护的文件夹保存 XML，避免共享目录和代码仓库。单文件不超过 25 MiB，跨期文件分别命名。只试下载时无需启动税务计算。没有服务令牌时，直接在导入页选择已下载的年度或分月 XML 即可。

**第四步　第一次下载后核对**

| 观察结果 | 怎么处理 |
|---|---|
| 实际 XML 包含 `FlexQueryResponse → FlexStatements → FlexStatement` | 对照门户检查各账户的 `accountId`、`fromDate`、`toDate`。只看到 `FlexStatementResponse` 和引用码时，报告仍需另行取得 |
| 有已知成交的月份 | 挑一笔核对日期、证券、方向、数量、价格、佣金和币种，再核对一只证券的期末数量及各币种期末现金。空仓账户改核对现金和已知流水 |
| 报告有内容但账户、明细或期间不全 | 检查账户选择、日期范围、筛选条件和明细层级，修订后重新下载。暂时没有现金事件不等于导出了完整现金区段 |
| 下载失败 | `1014` 先核对模板 ID，`1012/1015` 检查令牌，`1013` 检查公网 IP，`1018/1019` 等待冷却或报告生成，避免连续重复点下载 |

**可选　另建年度期初成本模板**

例：核算 2025 年，年初有持仓且没有可用结转时，另建 `CRS_OpeningLots`，保留目标账户，选择 **Open Positions → Lots**。如果使用 AI，可单独粘贴下方文字。保存后取得此模板自己的 Query ID，不能覆盖日常活动模板。按[期初导入要求](../guides/IBKR_IMPORT_GUIDE.md)另行取得截止日为 **2024-12-31** 的 LOT XML，放入「选择期初资料」。默认的最近营业日只适合预览，不能直接代替历史年末快照。

```text
Create a separate Activity Flex Query named CRS_OpeningLots in XML format.
Use Open Positions at Lots level for the selected accounts without symbol filters.
Include account ID, statement dates, report date, level of detail, asset category,
side, symbol, Conid, currency, multiplier, quantity, cost basis money,
open date and time, and originating transaction ID. Keep one row per open lot.
Use YYYYMMDD dates and HHMMSS times separated by a semicolon.
```


### 3.3 雪球事件供给

沿用已关注组合、作者组和采集状态。通过现有私密管道增加 `research-events-v1` 只读投影，按订阅范围和日期分页拉取。请求不携带我的持仓或成交列表。桌面在本地匹配，禁止直接读取插件数据库或引用插件 WPF 程序集。

| 来源 | 读取依据 | 需要补足 |
|---|---|---|
| 组合 | `PortfolioHeader.Revision`、`PortfolioEvent.Id/Time/Rows/HasDetail/Draft/Revised`、`PortfolioSnapshot.AsOf/Source`、`History.Complete` | 每次观察到的版本、首次取得该版本详情的时间、成功状态、变更前后目标权重及覆盖区间。快照权重漂移不能当作调仓 |
| 作者 | `Opinion.Id/Account/Security/PublishedAt/RecordedAt/Stance/Attribution/Revision/PostBodyRevision` | 发布、首次采集、人工方向确认及修改分开计时。投影携带原帖引用、作者组和核对状态，保留撤回/修订记录 |
| 来源健康 | 上次成功、限流截止、采集缺口、回填和详情完整性 | 标注“暂停”“补采中”“权限不足”“仅摘要”。缺口期不生成“无人看空”等结论 |

只有用户已授权查看的数据可进入投影。正文仍在原模块展示；本地保存必要的结构化事实、版本和引用。插件缺失或比协议旧时仍能看账户，研究页显示不可用及已保存依据的日期。

<a id="iac-architecture"></a>

## 4. 架构与私密数据边界

```mermaid
flowchart LR
  F[富途只读 REST] --> W[Worker 固定查询与来源预算]
  X[雪球已授权事件] --> W
  W -->|受控本机 IPC| A[解锁会话内的账户中心用例]
  B[Flex XML 与既有账单] --> A
  I[IBKR Flex Web Service] -->|请求并下载报告| B
  A --> D[领域计算与对账]
  D --> V[(个人加密工作区)]
  V --> Q[按版本构建只读视图]
  Q --> UI[WPF 投资账户]
```

**选择宿主内业务模块。** 账户中心依赖个人保险库解锁、账单事实与绩效身份。首版跟随桌面宿主发布，券商适配器通过接口隔离；雪球保持独立版本。不要把整个账户库交给可热更新插件。桌面不增加第二个 Quartz，Worker 不持有个人保险库密钥。

| 层次及拟新增目录 | 职责 | 禁止依赖或写入 |
|---|---|---|
| `src/Core/CRS.Domain/InvestmentAccounts` | 证券身份、单位、估值、对账规则、事件时间、统计 | 无 IPC、数据库、网络、WPF 和券商 SDK |
| `src/Core/CRS.Application/InvestmentAccounts` | `AccountCenterService` 编排连接、拉取、发布、撤销与查询；定义端口和只读 DTO | 不直接引用基础设施、Worker 或插件类型 |
| `src/Core/CRS.Infrastructure/InvestmentAccounts` | 文件与 Flex 投影、加密仓储、迁移和外部适配器 | 不跳过保险库会话；IBKR 在线下载与文件导入共用 XML 解析和身份映射 |
| `src/Desktop/CRS.Desktop.Wpf` | Composition 装配 IPC 适配器，ViewModels 管状态，Views 绑定；注册锁定取消与页面诊断 | 视图不拼 URL、不写 SQL，不直接访问雪球 Jobs |
| `src/Worker/CRS.Worker.Ipc` 与 `CRS.Worker.Service` | 版本化私密命令、调用方核验、富途固定查询、脱敏回执与共享限流 | 不新增公开的私人数据读口，不把持仓交给 AI Gateway 或调度历史 |
| `src/Plugins/XueqiuWatch` Core / Jobs | 提供只读事件分页、版本与覆盖证明 | 不感知用户资产，不依赖账户中心或桌面 |

### 4.1 授权、锁定和恢复

1. 富途服务端私钥保留在 Worker 的受保护存储。个人连接在本机管理管道建立，校验管道调用者身份、管理资格、连接所有者、账户许可集合与凭证修订号。Worker 拒绝来自其他 SID 的引用；不接受请求正文自报身份。不能只靠“管理员”或 UI 已隐藏按钮。
2. 首次连接发放不含真实账户号的受限引用，绑定调用方、服务实例、选中账户、用途及短期限。桌面只在已解锁工作区启用读操作。服务仍须独立验证权限。若实现不能证明跨用户隔离，关闭在线账户返回，只保留文件入口。禁止把连接引用视为保险库解锁证明。
3. `PrivatePluginData` 与当前 `ProbeFutuTrading` 已走受限管理路径。新增命令延用该边界，诊断仍只返回摘要。查询与配置写入的超时语义分离，查询不得因管理通道而误报交易结果未知。普通管道、公开 `QueryPlugin`、日志接口、模型工具完全看不到账户明细。
4. 会话锁定、退出、切换保险库或撤权时递增 `SessionEpoch`，取消在途任务、断开流、清空内存引用和 UI 缓存。提交前在工作区锁内复验 epoch 与授权版本，拒绝迟到结果。解锁不恢复内存中的旧凭证或旧请求，重新读取已发布快照。保险库内保存的 IBKR Flex 令牌（3.2.1）在新会话中重新读取，不需要用户再次输入。
5. 个人数据走工作区现有加密与迁移路径。首版在线功能仅对验收过的加密工作区启用；未适配的提供方显式提示，不落明文旁库。备份继承加密策略，恢复后重做授权和绑定。停用、撤权、删除本地资料为独立动作。

<a id="iac-sync"></a>

## 5. 同步、失败和一致性

### 5.1 同步单位与触发方式

同步分区为 `工作区 × 连接 × 账户 × 数据集 × 市场/币种 × 时间窗`。持仓全量快照、账户资金、成交增量、流水增量、费用补充、研究事件各自维护覆盖和游标。连接测试、读取成功、发布成功和已对账是四种独立事实。

| 触发 | 拟定默认行为 | 冲突或降级 |
|---|---|---|
| 首次预览 / 立即同步 | 先账户、持仓、资金，再分市场成交与流水，最后补费用。优先让用户看到可核对的快照 | 同分区单飞，重复点击返回同一 RunId。低优先级补历史让位于前台 |
| 进入页面 / 解锁 | 默认只读缓存。富途启用自动更新后，距离完整快照超过 15 分钟才检查一次 | 15 分钟是应用新鲜度目标，非行情实时性承诺。报表按覆盖日和市场日历判断 |
| 富途增量与补漏 | 起点默认一年前。预览及后续回看 3 天，其他缺口按最多 30 天分段，按北京时间查询至授权时刻 | 同一分段内，授权港美股市场和流水全部分页成功后才提交。当天不计入完整日。授权引用过期时仅允许相同账户、修订和市场重取一次 |
| IBKR 报表更新 | 起点默认一年前，按本机日期查至昨天，预览及后续回看 3 天，缺口按最多 90 天分段。可选择进页自动更新 | 仅接收所选账户且报表日期完整匹配的 Activity Flex。缺少成交栏目或只有非执行层次数据时不推进。限频后可取消地等待一分钟，重试一次 |
| 雪球与日报 | 原有 Worker 采集计划保持不变。解锁时读取已采集版本；每个市场完成相应交易日后，在下一次可用会话生成简报 | 休市、采集暂停、报表晚到各自显示。缺口补齐后产生修订版，不悄悄改写昨日所见 |

### 5.2 事务步骤

1. `Pending → Fetching`。冻结账户范围、连接修订、数据集、时间上界和版本，分配 `RunId` 与分区租约。每次 IPC 请求有独立 `RequestId`。原始日期、时区和精度保留，时间可确定时另存 UTC。
2. `Fetching → Staged`。逐页校验账户归属、状态、字段、游标、行数和范围。续页参数只能来自同一分区。每页写加密暂存与检查点，不推进正式水位。空载荷、游标循环、`completed=false` 却无可用游标、分页范围变化均中止该分区。
3. `Staged → Validating`。解析固定精度金额，检查自然键、修订、证券映射和截点。持仓只接受有完整性证明的全量替换。增量接口没返回某笔历史成交不能推断它已撤销。
4. `Validating → Published`。事务内复验会话和版本，写不可变事实、选用关系、覆盖区间和新世代指针，一并提交。使用固定版本向量构建聚合视图；刷新中页面仍读旧向量。不同账户可独立发布，不混用同一持仓快照的半新半旧数据。
5. `Published → Reconciled / NeedsReview`。分别记录来源是否完整、是否完成账单核对及差异影响。单笔争议可保留券商净值，暂停依赖该笔成本的收益。更正只重算受影响账户、证券和日期范围。
6. 失败或取消保留上次完整世代。可恢复的历史窗在同授权、参数和有效游标下续读；不具备快照一致性的游标一律重拉该窗。过期暂存下次解锁清理。进程崩溃后先检查原 RunId 的提交回执，再决定是否重跑。

### 5.3 状态机与用户处理

| 状态 | 触发条件 | 处理及界面 |
|---|---|---|
| `NotConfigured / AwaitingAuth` | 缺少配置或模板；IBKR 令牌缺失、过期（1012）、无效（1015）或受 IP 限制（1013） | 保留历史，显示授权入口，不循环弹窗。临近声明到期日时提前提醒 |
| `Forbidden / ScopeChanged` | 401/403、撤权、账户范围改变或身份不符 | 停止该连接，撤销引用并隔离受影响缓存。不得用更高权限自动重试 |
| `CoolingDown` | 429、上游限流或共享预算不足 | 遵守 Retry-After 和现有来源冷却，显示最早重试时间。手工刷新也不得绕过 |
| `TimedOut / Offline` | 请求超时、报表下载中断、Worker 不可用 | 只读请求在预算内最多重试两次并加退避，保留失败原因。凭证和结构错误不重试 |
| `Partial / Gap` | 部分市场、区段、分页或报表生成未完成 | 在数据集层标缺口；不发布半份全量。页面区分“上次完整”和“本次失败” |
| `CompleteEmpty` | 正确账户、完整范围、明确成功且零行 | 可发布空集。前次有非零持仓但缺少清仓或转出依据时先二次核验，再关闭历史仓位 |
| `NeedsReview` | 重复候选、时区不明、账实不符、公司行为缺失 | 显示两侧证据、受影响指标和待确认原因，允许修订本地映射 |
| `Unsupported / UpgradeRequired` | 旧协议、模板或品种不支持 | 降级为只读历史或文件模式，明确不能完成的功能 |
| `Cancelled / Locked` | 用户停止、会话结束或切换账户范围 | 清除临时视图，不推进未完成水位。切换筛选不允许迟到结果覆盖新页面 |

富途沿用 `FUTU` 来源预算和冷却策略。[诊断](../guides/FINANCIAL_DATA_SOURCE.md)中的 4 请求、16 秒是单次探测预算。实际同步需分批并可取消，不能扩大探测返回值来绕开私密边界。首次部署先用低并发，远端分页串行，后台补费用按订单去重。只要预算不足就排队显示进度。

<a id="iac-schema"></a>

## 6. 核心数据模型

以下为逻辑实体，已有表能满足时复用并建立关联，禁止复制整套绩效账本。所有私密实体以工作区为隔离范围，内部 ID 用不含账号的随机标识。账户原号、成交号、密钥和证据内容不得进入调试输出。金额、数量、价格、费率和汇率在领域层使用 `decimal`，持久化用可精确往返的十进制表示，不用浮点数做去重或对账。

| 逻辑实体 | 关键字段或唯一约束 | 说明 |
|---|---|---|
| `Connection / AccountBinding` | Broker、LegalEntity、Environment、Owner、CredentialRef、Revision、ExternalAccountKey、AccountId | 一份外部账户关系在同一时段只关联一个内部账户。密钥独立托管。连接重建不产生重复账户 |
| `AccountAlias / AccountGroup` | AccountId、SourceType、ExternalRef、EffectiveFrom/To、VerifiedBy、GroupId | 富途报表号与 API 业务号可能不同。IBKR 子账户和汇总账户互斥，排除父子双计 |
| `Instrument / InstrumentAlias` | InstrumentId、Venue、SecurityType、Currency、Multiplier、IssuerId、Source、ExternalKey、ValidFrom/To | 记录 IBKR conId、富途市场代码、雪球市场代码及映射版本。时间区间不可重叠 |
| `SyncRun / PartitionCheckpoint` | RunId、PartitionKey、InputRevision、State、Cursor、Watermark、CoverageFrom/To、Count、ErrorCode | 进度、完整性与核对结果分开存。失败不能覆盖 LastComplete |
| `SourceBatch / SourceFact` | SourceId、AccountId、Dataset、ExternalKey、Revision、OccurredAt、UpdatedAt、ObservedAt、PayloadDigest、Locator、ParserVersion | 同一来源键和内容去重，变更追加版本。文件关联不可变原件位置，网络只存必要字段及摘要 |
| `BalanceSnapshot / PositionSnapshot` | Generation、AccountId、AsOf、SourceCurrency、Cash、NetLiquidation、Debt、InstrumentId、Side、Qty、CostType、CostValid、MarketValue | 区分账户总计与币种明细。仓位可有多个子持仓，保留子账户、持仓标识和原方向 |
| `Execution / OrderObservation / Fee` | EconomicId、AccountId、InstrumentId、BrokerExecId、OrderRef、Side、Qty、Price、Currency、TradeTime、SettlementDate、CorrectionOf | 多笔部分成交对应一个订单。佣金和税费可晚到，分别记录层级、币种及是否已计入净额 |
| `CashEvent / TransferLink / CorporateAction` | EventId、Origin、Kind、SignedAmount、Currency、ValueDate、Counterpart、ActionRef | 买卖结算、真实入出金、股息、税、利息、转仓、拆股区分，保留未分类 |
| `FactLink / ReconciliationIssue` | EconomicId、SourceFactId、Role、Reason、Status、Impact、ResolutionRevision | 来源多对一，证明哪笔生效、哪笔仅佐证。人工判定可撤销并保留依据 |
| `PricePoint / FxPoint / ValuationSet` | Instrument/Pair、Source、PriceType、AsOf、ObservedAt、BasePerUnit、InputVersions | 交易原价、现价、复权序列隔离。记录行情延时、换汇链路和估值版本 |
| `ResearchEvent / ResearchVersion` | SourceKind、SubjectId、EventId、InstrumentId、Revision、PublishedAt、FirstSeenAt、ConfirmedAt、KnownAt、EvidenceRef | 区分组合调仓、作者表达与版本修订。变更不覆盖历史可见状态 |
| `DecisionNote / EvidenceLink` | DecisionId、EconomicId、CreatedAt、DecisionAt、Reason、ReferenceStatus、EvidenceVersion、EditedAt | 事前计划、事后回忆和系统自动关联分别标识；只允许本机手工记录 |
| `ReviewSnapshot / AlertReceipt` | Scope、TradeDay、RuleVersion、EventVersion、InputVersions、GeneratedAt、SeenAt | 版本化日报、去重、修订原因和本地已读记录 |

**查询索引。** 优先覆盖 `(AccountId, TradeTime, EconomicId)`、`(InstrumentId, KnownAt, Revision)`、`(AccountId, Dataset, Generation)` 和 `(Status, Impact, UpdatedAt)`。金额和账号不作索引展示文本。历史页使用稳定的时间与 ID 组合游标。大批历史按账户和月份分区处理，禁止整库装入 WPF。

### 6.1 身份、重复与更正

1. **账户先匹配。** 券商实体、实盘环境和强标识一致才自动复用。富途 API 账户号与年结单号不同，须在本地比对后人工确认一次。账户尾号相同不能自动合并。跨券商永远保留不同账户。
2. **证券再匹配。** 优先券商合约 ID 与经过核对的映射；回退使用市场、品种、代码、报价币及生效日。`HK.00700` 和雪球 `港股:00700` 验证后可合并。美股 ADR 与港股正股仅按发行人汇总市值，股数和平均成本分开。禁止用中文简称直接拼接。
3. **同源幂等。** 首选券商稳定成交标识，键含账户、市场及适用业务日。重复下载、重叠窗口、同一文件重复导入只增加来源关联。缺稳定 ID 时保留原件行号与相同内容的出现次数，不把同秒同价同量的两笔真实成交吞掉。
4. **跨源对账。** 明确共享的执行标识优先。没有可比 ID 时，按账户、证券、方向、币种、时间精度、数量、价格、订单及费用生成候选。多对一拆单聚合必须数量金额守恒；模糊或歧义记录进待核对，禁止直接相加或删除。
5. **选择值按字段。** 富途数量和资金选最后完整快照，IBKR 选对应账户最近完整的报表截点；指定结算日交易、费用和现金流优先选经匹配的正式报表。保留 Flex 原件版本及富途 API 和账单来源。仅富途在账单覆盖之外的增量明确标为暂记，不用旧报表倒退覆盖当前持仓。
6. **更正。** 冲销、重报和撤回追加新版本并关联原记录。重新核对原成交日以后的受影响项目。已冻结的税务和绩效只提示有新证据，使用者主动重算产生新版本后再比对。

### 6.2 逐笔验收样例

同一订单先成交 40 股，再成交 60 股，每股 10 美元。订单总费用 1 美元，现金流水出现 −1,001 美元，随后月结单列出同两笔成交。

- 预期为 1 个订单、2 笔经济成交、100 股、成交额 1,000 美元、费用 1 美元。净现金变动 −1,001 美元。现金记录用于核对结算，不能再扣一笔成交款或把它算成外部出金。
- 若需要分笔复盘，优先用实际分笔费；只有订单总费时按成交额比例分摊，按币种最小单位舍入，尾差给最后一笔并标记估算。分摊 0.40、0.60 美元。手续费到账前费用为未知。
- 报表只有 90 股时生成 10 股差异，保留证据并暂停相关已实现收益。两来源已匹配的 90 股不得叠加到 100 股上。若成交后发生 1 拆 2，必须先有公司行为依据再用 200 股对账。

<a id="iac-valuation"></a>

## 7. 资产、风险和个人绩效

### 7.1 估值优先级

**报价来源。** 总览先展示券商给出的完整净值及其时间。持仓复算优先取同截点、同币种且授权可用的券商估值，再查本机已有授权价格。确需单独联网补价时，先说明行情供应商会看到所查询的证券代码，取得用户选择后只发必要的代码及区间，不发送持仓量、成本、账户或组合关系。现有指数接口不能替代个股价格。历史价格、基准或汇率不足时仅关闭依赖它们的指标。

| 指标 | 计算与展示 | 不可计算的条件 |
|---|---|---|
| 账户净资产 | 优先采用券商完整净清算值。独立复算为证券有符号市值 + 现金净额 + 应收 − 应付 − 尚未体现在现金中的负债 | 只有持仓无资金时仅显示证券市值。缺现金分项不能反推融资 |
| 合并净资产 | 同一估值版本内，各独立账户净资产 × 报告币每单位原币汇率，折算后求和 | 账户缺失、父子重叠、必要汇率缺失或截点不可比时仅给可确认小计，列出未计入范围 |
| 证券市值 | 股票及普通 ETF 取有符号数量 × 同时点未复权价格 × 经核对的乘数 × 汇率；保留券商返回值供差异检查 | 缺价格、价格时间或合约乘数时不自行估值。过期价格单独标记，不参与实时风险判断 |
| 权重与集中度 | 单证券净市值 / 正净资产。总敞口为绝对市值和 / 正净资产，净敞口为有符号市值和 / 正净资产。前五按绝对市值排序 | 分母不完整或非正时只显示金额。杠杆下可超过 100%。ETF 未穿透时只计基金本身 |
| 当日净变动 | 同一范围的期末净值 − 上一可比截点净值 − 期间净外部流入。正入金、负出金，按发生时换汇 | 有历史缺口、未分类外部流、在途转仓或截点不可比则不展示完整盈亏 |
| 浮盈与已实现 | 券商浮盈单列；本地成本仅在相同成本定义及完整批次下计算。币种、价格与费用效应分开 | 富途摊薄成本与 IBKR 平均成本不可直接加权。不能把卖出金额当作利润 |
| 压力测试 | 选择证券、行业或币种及假设冲击，展示受影响持仓、覆盖率和估算损益。价格和汇率同时冲击按乘法合成 | 未覆盖衍生品或缺行业映射时标明局部情景。情景不自动生成委托数量 |

**时间与汇率。** 每笔保留交易所时区、UTC 时刻、原始时刻和会计日期。美股按交易所日历处理夏令时和半日市，港股按当地交易日。总览允许“各账户最近值”并显示最早至最晚时点，机构报表和盘中值分栏。跨市场日报使用选定截止时刻前各自最近已完成交易日，不跨越未来收盘。已折算的券商总计只换汇一次；汇率保存方向、日期、来源和精度。无当日汇率时，默认不补齐；历史参考可显式查看最近可用值及间隔，禁止用于正式核对。税务年度汇率、估值汇率和基准对比汇率互不替代。

**绩效边界。** 同一统计范围内，跨券商转入转出在两端均核对成功后抵消。只看其中一个账户时按外部流处理。换汇两腿关联，手续费另列。股息、利息和预扣税反映投资损益。自有资金流按[既有绩效规范](../specifications/PERFORMANCE_ANALYTICS_SPEC.md)调用 TWR、XIRR 及回撤计算。缺估值点、期初证据或资金流时只展示经核实的区段，明确累计与年化差别。

**每日归因。** 先对齐净值变动，再展示持仓价格、交易影响、汇率、股息利息、税费与未解释差额。无交易区段使用期初数量，价格项按期初汇率计，汇率项按期末价格计；有交易则按成交时点切段，缺分段价格只列可确认项。输入不全时保留未解释差额，禁止按比例摊到个股。例：期初 10,000、外部入金 2,000、期末 12,100，净变动 100。若已解释 92，显示待核对 8。

<a id="iac-research"></a>

## 8. 雪球组合和大 V 观点如何进入交易复盘

### 8.1 把四条时间线放在一起

以证券为主键，按可见时间排列“我的操作、组合调仓、作者观点、价格及基准”。今日持仓用于今日筛选，历史复盘从当日持仓和当时已经关注的来源集合重建，不能只保留今天还持有的股票或仍活跃的大 V。

| 证据 | 可用于分析的条件 | 仅作背景 |
|---|---|---|
| 组合调仓 | 成功事件，详情完整，非草稿，版本可追溯，已核实变更前后权重 | 最新持仓快照、失败调仓、缺失前值、后补且无历史版本的修订 |
| 作者观点 | 证券匹配明确，`Attribution=Author`，人工核实方向为 `Bullish` 或 `Bearish`，有原帖依据及确认时刻 | 提及、转发、待定、中性、未确认、失效链接且无可核验证据 |
| 本人交易 | 已匹配的真实成交、证券与时刻明确。多次部分成交聚合为一次决策 | 未成交委托、转仓、拆股、分红再投资等非主动决策 |
| 本人参考 | 事前笔记或本人明确标注某版证据。记录标注发生时间 | 系统仅发现同向、反向、先后，不能自动写成“跟随某人” |

**时间规则。** 以版本为单位记录 `OccurredAt`、`PublishedAt`、`FirstSeenAt`、`ConfirmedAt` 和 `KnownAt`。组合取事件发生、发布（若有）和首次取得完整详情的最晚时刻；作者取发布、首次获得可用证据及方向确认的最晚时刻。版本修改生成新的可见时间。缺少必要时间、原记录只到日期且无法判断先后、时区不确定时，不进入事前样本。

- 决策时间优先采用可核实的事前记录，其次用订单提交时刻，最后以首笔成交作近似并单独标注。严格要求 `KnownAt < DecisionAt`。同一时间精度内并列视为先后不明。分笔成交间出现的新信息不能解释第一笔。
- 历史回填只进入“事后回看”；同日较晚的人工核对不能倒填到发帖时点。作者删除或组合修订保留历史所见版本，当前页标明变化。缺少历史关注起点或退订记录时，样本标为回溯选择。
- 组合目标变化以百分点计算。首次建仓、增加、降低、退出需分别满足前后状态可证。只有时点权重的变化可能来自价格漂移。不同作者引用同一原帖按根内容聚类，同主理人多个组合单列事件但不重复计为独立来源。

**时间线例子（同一时区，合成）。** 09:30 作者发帖，09:45 已采集，10:05 用户确认方向。组合 09:40 调仓，09:48 首次获得完整详情。本人 10:00 首次买入，10:08 再次成交。该订单只匹配 09:48 的组合事件。作者观点在 10:05 才可用，列入事后信息。若用户实际在 09:35 已提交委托，则两者都不属于事前证据。

### 8.2 持仓变化与提醒

默认只看持仓和明确选中的关注范围。规则阈值是可调的产品初值，不是买卖信号。所有提醒留在解锁后的桌面，正文附来源、时间、数据新鲜度、触发公式及反例入口。

| 规则 | 触发条件示例 | 展示与抑制 |
|---|---|---|
| 组合与本人方向相反 | 我净买入，过去 5 个交易日内关注组合下调该证券目标权重至少 2 个百分点 | 分开显示交易前后两段，点开看前后权重。缺变更前值时不触发 |
| 原参考依据变化 | 本人曾关联的作者由已确认看多变为已确认看空，或组合出现可证实的退出 | 同屏展示两版证据，提供“记录复核”。仅停止发帖不代表转向 |
| 多来源分歧 | 同一时间窗同时存在独立来源的正反方向 | 展示来源数、独立主理人数和反方证据，不做简单多数投票 |
| 同一发行人集中 | 持仓合计超过用户自行设置的观察线，或单日权重变化明显 | 无自定义观察线时只展示排名。数据过期或部分覆盖时只提示需刷新 |
| 信息缺口 | 关键来源采集暂停、明细落后、对账异常 | 降级为数据健康提示，并停止基于缺口判断“清仓”“观点消失” |

同一 `RuleVersion + Scope + InstrumentId + EventVersion` 只生成一次，重复刷新不恢复已读。更正后用“已修订”替代旧提示并保留关系，不重复弹窗。默认显示当日汇总，支持静音某来源。静音与取消关注互相独立。

### 8.3 评价“对我有没有帮助”

应分开回答三个问题。禁止合成一个没有解释的“大 V 可信分”。

1. **来源本身表现。** 对当时可见且方向已核实的变更，取下一可交易时点作为观察起点。仅有日线时用下一完整交易日收盘，统计随后 5、20、60 个当地交易日的区间表现。组合本身的净值曲线与单次事件表现分开。
2. **我实际怎么做。** 以同账户同证券的决策记录或同一订单为样本。展示买入后上涨/下跌分布、卖出后的机会变化、加仓前后成本、最大不利变动和持有周期。多笔加仓不是多次独立胜利。卖出后上涨只能说明后续走势，不能推断卖错。
3. **对我的增量信息。** 对比明确参考、仅时间相关、未参考、反向操作四组。按市场、行业、月份、持有方向和风险水平做可比配对，同一证券可优先配对。单列交易前记录与事后自述。没有可比样本就报告缺口，不声称因果改善。

**指标契约**

- `标的区间回报 = 终点可比价格 / 起点可比价格 − 1`。同币种、同区间、相同价格或总回报口径计算基准。`方向超额 = 方向符号 × (标的回报 − 基准回报)`。看多/增加为 +1，看空/降低为 −1。负方向只表示事后相对表现，不假设卖空成交。
- 用户真实成交表现另按成交价、可核对的费用、现金收益和汇率计算。缺成本时不展示净收益。涉及拆分或分红时使用有据可查的调整序列，禁止重复加股息。基准按市场预设并在计算前冻结，例如美股 SPX、港股 HSI。无法获得相同口径的基准时只列绝对表现。
- 同一来源、同证券、同方向的重复表达在同一观察窗内只取首次，反向变更另起事件。重叠样本标记依赖关系，按来源及证券聚类展示。停牌、退市、尚未满期、报价或基准缺失分别计数，禁止只留下有利结果。
- 每张卡显示候选数、有效数、独立证券数、覆盖期、排除原因、方向超额中位数、正值占比、最差样本及成本口径。正值占比分母为全体有效样本，零值单列。默认少于 30 个有效决策或少于 5 只证券只展示明细。该阈值仅控制展示，不表示达到统计显著。
- 新规则先在历史区间探索，锁定规则、关注集合和基准，再看后续未参与选择的数据。保存统计版本，禁止用事后表现最好的一组参数替换已发布结论。

<a id="iac-review"></a>

## 9. 每日复盘与反馈

简报由确定性规则生成，显示每条结论对应的账户范围、证据和时间。当天首次生成后，只有输入版本或规则变化才重算，保留原版。没有新成交时仍可展示持仓和研究变化。

| 区块 | 必答问题 | 无法回答时 |
|---|---|---|
| 覆盖与资产 | 哪个账户更新了？净变化有多少来自资金流？ | 先说缺哪个账户或时段，展示上次完整时刻 |
| 我的操作 | 今天有几次决策、几笔成交、实际支付多少费用？ | 订单未关联时分列已知成交和未核费用 |
| 风险变化 | 哪个发行人、币种、行业的风险贡献变化最大？ | 显示未覆盖证券和归因残差 |
| 研究变化 | 哪些持仓出现新调仓、反方观点或原判断修订？ | 列出暂停或回填中的来源 |
| 需要回看 | 哪些 5/20/60 日观察窗到期，哪些决策理由需要复核？ | 未到期显示预计观察日，缺价不填零 |

**用户操作闭环。** 从提醒进入证券 → 同屏看自己的交易、组合和反方原帖 → 标记是否参考并写一条可以验证的理由 → 到期回看 → 标记“支持 / 不支持 / 资料不足”，保存下一次需要核对的条件。笔记不在券商或雪球产生任何变化。首版不自动推导仓位建议。

**上线后衡量价值。** 先记录四周基线，逐周统计有来源的决策比例、误报/重复提醒比例、账户差异关闭时间、已复核到期事件比例，以及用户主动标为有帮助的证据。首月只优化可用性和误报。投资回报差异必须随样本数、区间与缺口披露，不作为发布承诺。

<a id="iac-contracts"></a>

## 10. 实现接口和诊断

### 10.1 端口与协议草案

以下接口用于划分职责。应用层只见领域 DTO，具体 Worker、Flex 类型在适配器内转换。只为实际能力实现端口，拒绝通用“调用任意券商 API”的透传接口。

```csharp
public interface IBrokerReadSource
{
    Task<ReadCapabilities> GetCapabilitiesAsync(ConnectionRef source, CancellationToken ct);
    Task<AccountPage> ListAccountsAsync(AccountPageQuery query, CancellationToken ct);
    Task<FactPage> ReadPageAsync(BrokerReadQuery query, CancellationToken ct);
}

public interface IResearchEventReader
{
    Task<EventPage> ReadAsync(ResearchWindow window, CancellationToken ct);
}

public interface IAccountCenterQueries
{
    Task<Overview> GetOverviewAsync(ValuationScope scope, CancellationToken ct);
    Task<PositionPage> GetPositionsAsync(PositionQuery query, CancellationToken ct);
    Task<TimelinePage> GetTimelineAsync(TimelineQuery query, CancellationToken ct);
    Task<ReviewReport> GetReviewAsync(ReviewQuery query, CancellationToken ct);
}
```

本地应用命令另设 `PreviewSync`、`PublishSync`、`CancelSync`、`ResolveMatch`、`SaveDecisionNote` 和 `Disconnect`。发布与核对带期望版本，版本冲突返回最新摘要并要求重读。IBKR 通过桌面报表导入用例读取原件，不经过下表的 Worker 账户列表或分页接口；账户候选只能从已下载或已选取的报表中提取。

| 拟新增 Worker 命令或插件操作 | 参数 | 响应与校验 |
|---|---|---|
| `GetAccountReadCapabilities` | 契约版本、连接引用 | 支持的数据集、时间精度、历史范围、权限状态、允许的市场、凭证修订。未实测项返回 Unknown |
| `ListBrokerAccounts` | 受限连接引用、短游标 | 遮蔽账户、归属实体、账户类型、不透明引用、完整性标记。账户顺序改变不能串户 |
| `ReadBrokerFacts` | 账户引用、封闭数据集枚举、市场、币种、时间窗、游标、预期修订 | 事实页、来源、捕获时刻、覆盖、下一游标、结束标记、错误枚举。不可自定义路径、协议或目标账户 |
| `research-events-v1` | 通过 `PrivatePluginData` 发给雪球，传关注范围、日期、事件水位 | 返回版本化事件、历史覆盖与修订，不传账户标识。旧版本回退到“请升级雪球” |

- 外层沿用当前 [WorkerProtocol 与 Framing](../../src/Worker/CRS.Worker.Ipc/Protocol.cs) 和 [管道验证](../../src/Worker/CRS.Worker.Ipc/BackgroundPipeServer.cs)。现有普遍限制为载荷 4096 字符、外层页大小最多 10、游标最多 200 字符、帧 131072 字节。按较严限制分片并对序列化后字节数做最终校验，不能按上游单页行数直接透传。
- 上游 50 行成交页与 IPC 10 行页分离。Worker 仅在绑定会话内短时保留剩余页，设置容量和生存期。服务重启或游标过期时从安全窗口重取。外层 `Complete` 仅在远端结束且缓冲区排空时为真。游标必须绑定调用方、账户、数据集、范围、版本与请求参数。
- `UnknownCommand` 或缺少能力只禁用对应功能。协议不兼容按项目既有规则升级版本和兼容矩阵；不得放宽全局私密命令的权限或帧上限。

### 10.2 分页回执样例

下例仅为应用层合成数据，展示分页边界。传输适配器负责映射为项目既有封装。账户引用、游标和事实页只能在受控通道内使用，日志不能复用回执正文。

```json
{
  "schemaVersion": 1,
  "dataset": "Positions",
  "accountRef": "fixture-account-A",
  "sourceRevision": 3,
  "snapshotRef": "fixture-snapshot-7",
  "asOf": "2026-01-05T08:00:00Z",
  "state": "PageReady",
  "complete": false,
  "nextCursor": "fixture-page-2",
  "items": [
    {
      "instrumentRef": "fixture-stock-HK",
      "side": "Long",
      "quantity": "80",
      "currency": "HKD",
      "costValid": false,
      "unitCost": null
    }
  ]
}
```

此页只能暂存。下一页须沿用相同账户、来源修订和快照引用。最后一页要求 `complete=true` 且 `nextCursor=null`。若来源不提供统一快照，记录读取起止时间及一致性等级，不得用本机批次号伪造券商快照。错误回执只含允许的错误码、可否重试、可选冷却时间和请求引用，禁止将空列表作为错误回执。

### 10.3 日志与故障定位

沿用[桌面诊断约定](../guides/SETTINGS.md)。区分界面导航、来源调用、解析、匹配、核对、发布和渲染。分别记录排队耗时、接口耗时、已读取行数、去重数、冲突数、重试数和最终原因。公共运维日志只记允许的阶段码、耗时、匿名关联号和状态；用户级详细条数在经授权的本机诊断里查看。账户号、股票代码、金额、订单号、方向、原始 URL/参数、上游正文、凭证、笔记均不得写入普通日志。

```text
投资账户 来源=FUTU 阶段=获取成交 RunId=R7 RequestId=Q2 结果=RateLimited 耗时毫秒=802 重试=1
投资账户 来源=FUTU 阶段=发布 RunId=R7 结果=Partial 已保留上次完整=True
投资账户 来源=IBKR 阶段=匹配 RunId=R8 结果=NeedsReview 耗时毫秒=38
```

诊断页可按 RunId 展开每次 IPC 往返。客户端取消、认证到期、缺少响应、协议不支持、上游限流、确实为空必须有不同状态码。隐藏页预检不得访问账户。记录器故障不得中止对账。默认不记录请求体，即使开启 Debug 也必须做敏感标记回归。

<a id="iac-acceptance"></a>

## 11. 可执行验收矩阵

以下均为**待实现的用例**，测试数据使用合成账户。先验证领域规则和隔离端点，再在用户已授权的实际环境中核对，不为测试创建任何实盘委托。

| ID | 输入或操作 | 预期结果 |
|---|---|---|
| A01 | 枚举 UI、IPC、富途请求工厂及 IBKR 出站请求，用隔离代理记录调用 | IBKR 仅调用固定的 SendRequest 与 GetStatement，其他来源限白名单。未知操作在本地拒绝。无交易写入代码路径 |
| A02 | 普通管道、其他 SID、已撤销引用、禁用连接、锁定期间返回旧请求 | 均不能取得或发布账户数据，无敏感日志和迟到 UI 更新 |
| A03 | 富途一个授权账户，账户列表随后重排；另一个同尾号账户加入 | 绑定不迁移。新账户默认未选，不能读未选账户 |
| A04 | 富途成交 51 行、流水 21 行；再模拟中断、重复游标和最后一页失败 | 正常情况下均完整入账，IPC 拆页不漏行。失败不推进正式水位，恢复后无重复 |
| A05 | 持仓返回空对象、空数组、403、超时、明确清仓 | 缺载荷和错误保留旧快照。清仓核实后才发布空持仓，现金仍保留 |
| A06 | 同一 Flex 报告在线下载后再手工导入。另测 Cash Transactions 缺段与明确为空 | 同一原件只入账一次。缺段显示未覆盖，完整空段显示该区间零记录 |
| A07 | 月报、年报包含同一成交，随后报表更正费用。另模拟生成超时、令牌到期、旧报告迟到 | 成交只计一次，保留修订关系。未就绪或旧报告不能覆盖较新持仓。冻结税务与历史绩效不变 |
| A19 | 保存 Flex 令牌后锁定再解锁；替换令牌；模拟 1012、1013、1015、1018、1019；清除令牌；恢复加密备份 | 解锁后无需再次输入即可下载。令牌不出现在配置文件、日志、报告、剪贴板或 Worker。1012/1013/1015 停用自动更新并保留历史；1018 冷却且不被手动刷新绕过；1019 只轮询同一引用。清除后不再请求。备份恢复后令牌随保险库恢复 |
| A08 | 第 6.2 节的拆单、费用、现金流水和数量差异 | 两笔成交，费用合计 1，净现金 −1,001；差异版展示待核对 10 股 |
| A09 | 同一港股跨券商、同发行人 ADR、同代码不同市场、证券改名及拆股 | 相同证券正确汇总。ADR 数量分列，改名沿用有效期，拆股前后价值可核 |
| A10 | 第 1.1 节示例；再移除一个汇率、报价或账户 | 100,000 元、18%、−1,800 元可复算。缺口时停止依赖缺口的合计或情景比例 |
| A11 | 双边内部转账、单边筛选、跨日未达、融资已计入负现金 | 双边抵消，单边保留外部流，未达提示在途，融资不重复扣减 |
| A12 | 第 8.1 节时间线，随后补采旧文、修订调仓、转载同一原文 | 只有当时已知证据进入事前样本。更正可追溯，转发不增加独立作者数 |
| A13 | 已退订作者、退市股、未满 20 日、停牌、跨夏令时及休市 | 保留原观察集合和排除计数，按市场交易日计窗，未完成不计胜负 |
| A14 | 雪球关闭、旧协议、采集暂停、插件热更新与研究查询并发 | 账户页可用。旧查询取消或按版本丢弃，无重复提醒，缺数据不解读为观点转向 |
| A15 | 局部同步失败、发布前崩溃、发布后回执丢失、恢复旧备份 | 只读到完整世代。重复运行不重复入账。恢复后需要重新授权 |
| A16 | 用唯一敏感标记覆盖账号、金额、异常文本、查询串和笔记，再检查日志、剪贴板、异常与 AI 工具 | 无越界泄露。遮罩和锁定后无旧内容，敏感数据不进入公共索引 |
| A17 | 1 万笔成交、500 个持仓、10 万条研究事件，连续切换账户与筛选 20 次 | 仅展示最后一次请求结果，分页稳定。记录冷、热启动及取消耗时，检查内存和订阅释放 |
| A18 | 断网、单独文件导入、仅 IBKR、仅富途、无雪球、无付费行情 | 可浏览有证据的账户与报表，禁用项解释原因，未触发任何新订阅 |

**性能起始目标。** 固定机器与数据集，分别记录首次启动和至少 20 次热操作的中位数与 P95。已解锁且有本地快照时，首屏 P95 ≤ 1.5 秒，切换账户或筛选 P95 ≤ 500 毫秒。远端查询与本地渲染分开报告。断网不阻塞旧快照，锁定优先于取消完成。验收记录环境、版本、口径和实际值；这些是目标，不是已取得的结果。

<a id="iac-delivery"></a>

## 12. 开发顺序、依赖与交付

| 工单 | 依赖 | 交付与完成条件 |
|---|---|---|
| P0 · IAC-01 契约与样本 | 无 | 建账户、证券、金额、覆盖状态、来源事实及测试夹具。逐项登记真实可读、尚未验证和不支持字段；建立只读调用白名单。A01、A03 |
| P0 · IAC-02 保险库与文件 | 01 | 工作区迁移、会话取消、账户映射、IBKR XML 与富途原件投影。最小界面可从文件进入一只证券。A02、A06、A15、A16 |
| P0 · IAC-03 富途在线 | 01、02 | 先走现有诊断核实授权与真实字段，再实现私密 IPC、资金、持仓、成交、流水、费用和分页恢复。A03～A05、A08 |
| P0 · IAC-04 IBKR Flex | 01、02，可与 03 并行 | 保险库令牌托管、错误码与单令牌节流、只读诊断、模板检查、批次去重与缺口提示。与门户同区间报表逐项核对。A01、A06～A08、A19 |
| P0 · IAC-05 双券商总览 | 02～04 | 资产、持仓、成交、资金、连接与对账页面；跨账户去重、多币种、失败保留旧结果。A08～A11、A18 |
| P1 · IAC-06 雪球版本化投影 | 01，独立于在线接入 | 保存首次可见时间、作者方向确认时间和调仓版本。协议兼容与降级。A12～A14 |
| P1 · IAC-07 证据和日报 | 05、06 | 证券时间线、观点和组合对照、本人标注、规则提醒、每日复盘、回看。A12～A17 |
| P2 · IAC-08 Flex 跨期复核 | 04、05 | 按报告日检查遗漏区间，支持跨月、跨年回填和修订前后差异预览。验证锁定取消、恢复及重复回填。A02、A07、A15 |
| P2 · IAC-09 个人统计 | 05、07 | 压力测试、来源评价、买卖后表现及样本覆盖。无足够样本时只提供明细。A10～A13、A17 |
| 每期 · IAC-10 发布验收 | 当期工单 | 架构、脱敏、数据库迁移、版本兼容、安装回退和本机操作证据，全量重跑该期适用用例 |

**建议第一个可合并变更。** 先做 IAC-01 和 IAC-02 的最小闭环。以两份合成券商文件完成账户绑定、持仓合并、原币明细、缺口展示、重复导入和锁定清屏。并行登记真实接口字段，防止前端等全部联网接口齐备才开始验证。文件闭环不等于双券商在线验收通过。

**跨期测试。** A01 在每次新增适配器时重跑。A10 的估值和缺口属于 P0，压力情景属于 P2。A07 在 P0 验证同源去重和基础更正，P2 扩展连续多期补漏与修订预览。同一用例有未交付部分时拆分记录，禁止整项标为通过。

### 12.1 自动化与真实验收分层

- `tests/CRS.Tests.Domain` 覆盖映射、精度、费用守恒、估值、交易日及证据时点。`tests/CRS.Tests.Application` 覆盖授权、状态、取消和版本冲突。
- `tests/CRS.Tests.Infrastructure` 覆盖原件解析、加密工作区迁移、恢复与幂等。`tests/CRS.Tests.Background` 使用隔离管道、假时钟与固定响应覆盖限流及跨用户拒绝。雪球测试覆盖首次观察、后补、修订与分组。`tests/CRS.Tests.Wpf` 验证布局、锁定、只读入口及日志。
- 真实账户验收先由本机授权。分别对照富途 App、IBKR 门户或 Activity Flex 的同账户、同币种、同截点总额、持仓数量、成交笔数和费用。数量按证券最小有效单位核对，金额按来源币种精度核对；舍入差额需有可解释计算链。至少复核一笔多次成交、一笔现金收入和一条研究事件；真实账户没有该案例时标注真实样本缺口，另附合成测试。
- 验收回执只写构建版本、配置类别、匿名样本数量、覆盖时段、差异类型、通过与阻塞项。不得提交真实 XML、账号、持仓截图、令牌或明文金额。代码已合并、隔离通过、本机安装及真实授权通过分别记录。

<a id="iac-release"></a>

## 13. 发布、迁移与回退

- 用 `AccountCenterEnabled`、`FutuAccountReadEnabled`、`IbkrFlexReadEnabled`、`ResearchOverlayEnabled` 独立控制入口，在线源需显式启用。关闭任一源不删除历史。关键故障先停源，再核对事务，不要求整套系统下线。
- 私人库迁移先验证加密备份可恢复，采用新增表和可重建投影。首版不破坏旧导入、绩效和税务表。模拟旧版打开升级后的工作区；不兼容时提示并通过已验证备份恢复，不能盲目覆盖新数据。回退前记录新版本期间产生的笔记、确认和同步世代。
- 涉及 Worker 时先验证发行清单、协议及隔离测试，再按仓库部署规则事务升级本机服务，核对服务、插件、指纹和 IPC。桌面随后升级。宿主功能需桌面版本更新，雪球插件仅在契约兼容时热更新。新桌面配旧 Worker、旧桌面配新 Worker 均须有可解释的降级行为。
- **放行条件**为只读边界验证通过、无未解释的重复计数、真实来源覆盖已标明、缺口不伪造、锁定不泄露、备份可恢复。任一来源未通过时保留关闭状态，可独立交付已验证的文件模式。未取得真实账户授权不得对外宣称完成在线接入。

## 相关文档

[模块目录](README.md) · [当前架构](../architecture/CURRENT_ARCHITECTURE.md) · [桌面生命周期](../architecture/DESKTOP_LIFECYCLE.md) · [工作区与数据库](../architecture/DATABASE_PORTABILITY.md) · [绩效规范](../specifications/PERFORMANCE_ANALYTICS_SPEC.md) · [发布验收](../validation/RELEASE_ACCEPTANCE.md)
