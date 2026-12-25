# CRS 雪球组合追踪技术方案与 Phase 1 验证计划

> 状态：方案已确认，Phase 1 真实接口验证待执行  
> 样本组合：`ZH162137`（其他用户的公开组合）  
> 安全边界：只读验证；禁止创建、修改、调仓或提交任何组合交易  
> 目标插件：现有 `crs.xueqiu-watch`，不新建 Worker、不另建插件

## 1. 目标与范围

在现有「雪球观点追踪」插件中增加组合追踪能力，支持：

- 其他用户的公开组合；
- 用户自己创建的组合；
- 用户自己关注的组合。

正式功能范围：

1. 组合基本资料与净值；
2. 当前持仓；
3. 历史调仓及调仓详情；
4. 当前持仓快照；
5. 自动识别新增、清仓、增仓、减仓；
6. 自动变化提醒；
7. 组合采集状态、失败重试与历史补全。

本文件首先定义 Phase 1 只读接口验证。未通过实测前，不进入数据库正式迁移和 WPF 页面开发。

## 2. 现有架构复用原则

复用现有 Xueqiu Watch 插件和 Worker 基础设施：

| 能力 | 处理方式 |
|---|---|
| Worker Plugin Host | 复用 |
| Quartz.NET 调度 | 复用，组合任务与作者动态任务隔离 |
| 雪球 Cookie 管理 | 复用凭据来源，单独验证组合域名会话 |
| HTTP 请求与代理 | 复用网络基础设施，组合 API 独立适配器 |
| SQLCipher | 复用现有数据库，不另建数据库 |
| IPC / WorkerWatchClient | 复用现有通信协议并增加组合 DTO |
| 任务状态和日志 | 复用，但禁止输出 Cookie、Token 等秘密 |
| 通知机制 | 复用，组合变化提醒与作者观点提醒解耦 |

建议新增业务组件：

- `XueqiuPortfolioApi`：组合 API HTTP 适配器；
- `PortfolioProbe`：只读诊断入口；
- `PortfolioCollector`：组合资料、持仓及调仓采集；
- `PortfolioDiff`：快照差异识别；
- `PortfolioAlert`：变化提醒。

## 3. Phase 1：只读接口验证

### 3.1 验证样本

- 组合代码：`ZH162137`
- 组合类型：其他用户的公开组合
- 页面：<https://xueqiu.com/P/ZH162137>
- 执行模式：只读
- Cookie：从 Worker 现有安全凭据存储读取；不要求用户复制或粘贴 Cookie。

### 3.2 待验证接口

以下为开源客户端/采集器中出现的接口路径及参数形式，属于待实测候选，不代表已在本组合上验证成功。上线实现必须以真实响应为准。

| 数据 | 候选接口 | 重点检查 |
|---|---|---|
| 组合基本资料 | `GET /cubes/show.json?symbol=ZH162137` | 组合名称、代码、创建者、最后调仓 ID、当前调仓视图 |
| 组合行情 | `GET /cubes/quote.json?code=ZH162137` | 净值、日/累计收益、字段类型 |
| 当前持仓 | 优先检查 show 响应中的 `view_rebalancing.holdings`；并验证 `/cubes/rebalancing/current.json` | 股票代码、名称、权重、数量、现金及空仓语义 |
| 历史调仓 | `GET /cubes/rebalancing/history.json?cube_symbol=ZH162137&count={pageSize}&page={page}` | 分页、总数、时间、调仓 ID、动作及股票明细 |
| 调仓详情 | `GET /cubes/rebalancing/show_origin.json?rb_id={rbId}&cube_symbol=ZH162137` | 单次调仓原始明细、买卖方向、目标权重 |
| 历史净值 | `GET /cubes/nav_daily/all.json?cube_symbol=ZH162137` | 日期、净值点、复权/收益字段含义 |

特别说明：

- 不假定 `current.json` 在所有访问权限下都可用；如果组合详情已包含完整当前持仓，应记录两种来源的一致性。
- 不假定历史调仓接口返回全部历史；必须核对分页总数、重复记录和时间边界。
- 对 HTTP 200 必须继续检查 JSON 结构、业务错误码和关键字段，不能将空响应直接判定为成功。
- 组合行情、持仓、历史调仓可能存在不同缓存时间，报告必须保留每个接口的采集时间。

### 3.3 Cookie 与权限验证

现有观点采集已保存雪球登录凭据，但组合接口使用的主机名/路径可能与现有 API 不同。需检查现有 Cookie 的 Domain、Path、Secure、过期时间及 CookieContainer 注入逻辑。

验证矩阵：

| 场景 | 目的 |
|---|---|
| 不携带登录 Cookie 访问公开组合 | 确认匿名可读范围 |
| 携带 Worker 当前 Cookie 访问公开组合 | 验证登录态是否被组合域接受 |
| 同一会话访问作者动态接口 | 确认组合诊断没有破坏现有会话 |
| 返回登录页、挑战页或业务错误 | 识别未登录、风控和访问限制 |

安全要求：

- Cookie 只能从现有安全存储读取；
- 不把 Cookie 放入命令行参数、环境变量、报告、异常文本或普通日志；
- 不为测试打印请求头；
- 仅在必要时向组合接口发送最小 Cookie 集合；
- 不绕过验证码、访问控制或风控措施；
- 若接口明确拒绝访问，应停止该项测试并报告，不进行规避。

### 3.4 诊断入口

建议增加独立诊断参数：

```text
--xueqiu-portfolio-probe ZH162137
```

该入口只执行 GET 请求，不写入组合订阅、持仓、调仓或提醒业务表，不触发任何交易动作。

执行步骤：

1. 校验组合代码格式；
2. 从现有安全存储读取 Cookie；
3. 初始化组合 API 专用 HTTP 会话；
4. 读取组合基本资料；
5. 读取组合行情；
6. 读取当前持仓；
7. 读取历史调仓第一页，并按总数与分页规则继续读取；
8. 读取最近一次调仓详情；
9. 读取历史净值（若接口可用）；
10. 校验字段、分页、记录唯一性及来源一致性；
11. 输出脱敏 JSON 诊断报告和摘要。

建议摘要：

```text
Portfolio: ZH162137

BasicInfo:       PASS / FAIL / BLOCKED
Quote:           PASS / FAIL / BLOCKED
CurrentHolding:  PASS / FAIL / BLOCKED
History:         PASS / FAIL / BLOCKED
Rebalancing:     PASS / FAIL / BLOCKED
NavHistory:      PASS / FAIL / BLOCKED
CookieAuth:      PASS / FAIL / UNKNOWN

DataIntegrity:   PASS / FAIL / INCOMPLETE
TradeOperations: NOT EXECUTED
```

每个项目应附 HTTP 状态、业务错误码（如有）、响应类型、记录数、采集时间和脱敏错误摘要。不得包含 Cookie、Token 或其他认证秘密。

### 3.5 错误分类

| 结果 | 处理 |
|---|---|
| HTTP 401/403 | 标记认证或权限失败；检查 Cookie 域及登录状态 |
| HTTP 405 | 标记上游方法/访问策略限制，不重试风暴 |
| HTTP 429 | 遵循 Retry-After；指数退避并加入抖动 |
| HTTP 5xx / 网络超时 | 有界重试，保留诊断信息 |
| HTTP 200 + 业务错误码 | 解析业务错误，不视为成功 |
| HTTP 200 + HTML | 识别登录页、挑战页或代理错误页 |
| HTTP 200 + 空数组 | 核对组合是否为空、分页参数和接口语义后再定性 |
| JSON 字段缺失/类型变化 | 标记结构不兼容，保存脱敏样本供测试 |

## 4. Phase 1 验收标准

以下条件全部满足才可标记 Phase 1 通过：

- [ ] 能读取组合基本资料，且返回代码与 `ZH162137` 一致；
- [ ] 能读取组合净值，或明确记录该接口不可用及原因；
- [ ] 能获得当前持仓，并确认股票代码、权重等字段语义；
- [ ] 能读取历史调仓，分页记录数与接口总数一致，或明确记录历史范围限制；
- [ ] 至少能读取一笔调仓详情；若组合没有可用记录，需保留可验证的原因；
- [ ] Cookie 登录状态有独立证据，不以 HTTP 200 代替；
- [ ] 当前持仓与最新调仓后的持仓视图完成一致性核对，差异有解释；
- [ ] 重复运行不会产生业务写入或交易副作用；
- [ ] 诊断报告和日志不含认证秘密；
- [ ] 作者动态现有采集功能不受影响。

如果公开组合匿名访问已能读取部分资料，应如实区分匿名可读和登录后可读，不把 Cookie 验证失败误报为整个组合接口不可用。

## 5. Phase 2：正式数据模型（Phase 1 通过后实施）

预计在现有 Xueqiu Watch 数据库上进行向前兼容迁移。数据库版本号暂定 v27，实施前必须重新读取当前代码中的实际 schema 版本，避免版本冲突。

候选表：

| 表 | 用途 |
|---|---|
| `tracked_portfolios` | 组合订阅与来源类型 |
| `portfolio_holdings` | 当前持仓投影 |
| `portfolio_snapshots` | 按采集时间保存的持仓快照 |
| `portfolio_rebalancings` | 雪球原始调仓事件 |
| `portfolio_changes` | CRS 推导的变化事件 |
| `portfolio_collection_state` | 游标、上次成功时间、错误和退避状态 |
| `portfolio_alerts` | 提醒去重、发送及处理状态 |

设计约束：

- 原始调仓事件不可被快照覆盖；
- 调仓 ID/稳定业务键必须唯一；
- 历史补采不能产生“刚刚发生”的重复提醒；
- 快照使用组合代码、采集时间和内容哈希标识；
- 组合删除订阅不应默认删除历史证据；
- 数据库迁移必须有升级、回滚和完整性测试。

## 6. Phase 3：采集与变化识别

建议初始频率（须结合 Phase 1 限流结果调整）：

| 任务 | 初始建议 |
|---|---:|
| 当前持仓检查 | 每 30 分钟 |
| 历史调仓增量检查 | 每 30 分钟 |
| 净值更新 | 每日收盘后 |
| 历史补全 | 每日低峰时段 |
| 手动刷新 | 用户触发并受限流控制 |

采用有界队列、单组合请求节流、指数退避、Retry-After 和任务状态持久化。组合采集异常不得阻断作者动态采集。

变化识别优先级：

1. 以雪球调仓事件作为主动交易事实来源；
2. 以快照差异作为补充检测；
3. 仅凭权重变化不能断言发生主动买卖，因为价格波动也会改变持仓比例；
4. 快照推断事件必须标注“推断/待确认”；
5. 股票消失只有在完整、有效的持仓快照中连续确认后，才能标记为疑似清仓；
6. 提醒使用稳定幂等键，避免重复通知。

## 7. Phase 4：WPF 页面

Phase 1 和数据层验收后再开发：

- 组合列表：组合名称、代码、来源、采集状态、最后成功时间；
- 当前持仓：股票、代码、权重、数量（接口提供时）、快照时间；
- 历史调仓：时间、股票、动作、调仓前后权重、来源；
- 变化记录：新增、清仓、增仓、减仓、待确认变化；
- 组合收益：净值、区间收益和数据覆盖范围；
- 管理操作：添加组合、暂停/恢复采集、移出订阅、手动刷新。

页面必须明确展示数据时间和数据来源，避免把延迟数据呈现为实时数据。

## 8. Phase 5：自动提醒与测试

提醒类别：

- 新增持仓；
- 清仓；
- 增仓；
- 减仓；
- 组合净值/采集异常（可配置）。

验收测试至少覆盖：

- API 返回字段新增、缺失、类型变化；
- 分页重复、缺页和历史补采；
- Worker 重启后游标恢复；
- Cookie 失效与重新登录；
- 429、405、401/403、5xx 和超时；
- 同一调仓重复采集不重复提醒；
- 价格变化导致权重变化时不误判主动调仓；
- 组合采集故障不影响作者动态采集；
- 多组合有界并发及限流；
- 数据库迁移和回滚。

## 9. 实施顺序与当前状态

| 阶段 | 内容 | 状态 |
|---|---|---|
| Phase 1A | 代码架构和候选接口调研 | 已完成（静态审查） |
| Phase 1B | ZH162137 真实接口、Cookie、字段和分页验证 | 待执行 |
| Phase 1C | 只读诊断入口及离线测试代码 | 已实现第一版；CI 与真实接口验收待完成 |
| Phase 2 | 数据库迁移与持久化 | 等待 Phase 1 通过 |
| Phase 3 | 后台采集与差异识别 | 等待 Phase 2 |
| Phase 4 | WPF 组合追踪页面 | 等待数据契约稳定 |
| Phase 5 | 自动提醒和完整验收 | 等待前序阶段 |

**当前没有完成真实雪球 API 请求，也没有从本机 Worker 读取 Cookie。候选 API 路径来自公开开源实现，必须通过 Phase 1 实测确认。当前没有修改组合数据、执行交易或变更 Worker 运行配置。**

## 10. 参考资料

- CRS 仓库：<https://github.com/sword0880/CRSTool>
- 现有设计：`docs/modules/XUEQIU_OPINION_TRACKING_DESIGN.md`
- 测试组合：<https://xueqiu.com/P/ZH162137>
- 参考采集实现：<https://github.com/rayjiu/snowball-combine-rebalance>
- 参考客户端：<https://github.com/Pa55w0rd/pysnowball>
- 参考组合接口项目：<https://github.com/Horizon12275/xueqiu>


## 11. 外部实现复核补充（2026-12-25）

本节基于以下两个公开实现的代码复核，作为原 Phase 1/后续实施方案的补充。它们是实现参考，不代表其接口在 CRS 当前 Worker 网络出口和 Cookie 下必然可用。

- Go 参考：<https://github.com/zmzybsgz/xq-monitor/blob/main/internal/xueqiu/client.go>
- Python 参考：<https://github.com/icekale/vpush/blob/main/app/fetchers/combination.py>
- Python 雪球身份/会话实现：<https://github.com/icekale/vpush/blob/main/app/fetchers/xueqiu.py>

### 11.1 关键结论：优先验证 api.xueqiu.com

两个实现提供了不同网络路径的经验：

- Go `xq-monitor` 直接请求 `https://xueqiu.com/cubes/rebalancing/current.json`，通过常规 HTTP Client、浏览器 UA/Referer 和 Cookie 获取当前持仓；并对幂等 GET 做有限次数重试。
- Python `vpush` 的组合采集明确将组合接口统一请求到 `https://api.xueqiu.com`，包括 history、quote、current、nav_daily 和 cube search。其项目注释记录：网页域组合接口在其出口环境遇到 400016/110017 或挑战页，而 api 域路径可正常返回。
- `vpush` 对网页会话使用 curl-cffi Chrome 指纹会话，并强调 Cookie jar、同一会话预热和挑战页识别；其作者同时实现 App 身份通道。该机制是针对其部署环境的经验，不能直接推断 CRS 必须引入 curl-cffi 或注册 App 身份。

因此 CRS Phase 1 的请求顺序调整为：

1. 首先验证 `api.xueqiu.com/cubes/*`，与 `vpush` 组合采集路径保持一致；
2. 将 `xueqiu.com/cubes/*` 作为对照路径，不作为唯一实现；
3. 对同一接口、同一组合、同一会话记录域名、状态码、Content-Type、业务错误码和响应结构；
4. 只有实测表明当前 .NET HttpClient 在 api 域被挑战时，才评估浏览器 TLS 指纹兼容方案；不得先行引入不必要的第三方运行时；
5. 不复制或实现任何绕过验证码、风控或访问控制的逻辑。遇到挑战应标记 BLOCKED 并退避。

### 11.2 组合接口清单修订

| 能力 | 首选候选路径（api 域） | 参数/说明 |
|---|---|---|
| 组合搜索/资料 | `/query/v1/cube/search.json` | `q=ZH162137&count=5`；按 symbol 精确匹配，提取名称、主理人和头像等 |
| 当前持仓/现金 | `/cubes/rebalancing/current.json` | `cube_symbol=ZH162137`；读取 `last_rb.holdings`、`last_rb.cash` |
| 历史调仓 | `/cubes/rebalancing/history.json` | `cube_symbol`、`page`、`count`；逐页读取 `list` |
| 净值/当日/年化 | `/cubes/quote.json` | 同时传 `code` 和 `cube_symbol` 做兼容性验证；真实字段以响应为准 |
| 净值曲线 | `/cubes/nav_daily/all.json` | `cube_symbol`；验证组合序列及基准序列的顺序和日期含义 |

`history.json` 中每条成功调仓记录重点检查：

- `id`、`status`、`updated_at`；
- `rebalancing_histories[]`；
- `stock_symbol`、`stock_name`；
- `prev_weight`、`target_weight`；
- `price` / `stock_price` / `trade_price`（若返回）；
- `cash_value`。

特别注意：调仓记录可能是全量目标持仓快照，未变化标的会出现 `prev_weight == target_weight`，不能把每一行都当成一次交易。变化事件需先比较前后权重；新建、清仓、增持、减持分别处理。

### 11.3 数据解析与正确性规则

借鉴两个实现的解析逻辑，但在 CRS 中使用强类型 DTO 和显式验证：

- 当前持仓以 `last_rb.holdings` 为主要结构；兼容响应外层 `data` 包装，但未知结构必须报 schema mismatch，不能静默解析为空。
- `weight` 可能为整数/小数；需要统一单位（百分比），禁止将 0.25 未经确认就误当 0.25% 或 25%。
- 现金优先验证 `last_rb.cash`；历史调仓中的 `cash` 可能只是由变更项计算出的非真实值。若要计算现金比例，只有在 `cash_value` 与同一时点组合净值的语义得到确认后才允许计算。
- quote 兼容顶层按 symbol 包装的对象及 `data` 包装，但保留原始字段路径和解析版本。
- nav_daily 可能返回数组，其中组合自身与基准各有独立序列；必须通过 symbol/名称/样本日期核实序列身份，不能仅依赖固定数组下标。
- 股票标识优先使用 `stock_symbol`；名称仅作展示和缺失时的弱匹配，不可作为主要幂等键。

### 11.4 调仓事件与持仓快照：双来源模型

采用 `history` 作为调仓事件事实来源，`current` 作为当前持仓权威快照：

1. 先抓取当前持仓，保存独立快照及采集时间；
2. 再增量抓取历史调仓，以 `id` 去重；
3. 每发现新调仓，强制刷新 current 持仓，不沿用 TTL 内旧快照；
4. 对历史事件按时间顺序应用 `rebalancing_histories` 时，处理清仓（目标权重为 0 或缺失需结合接口语义确认）、新增和权重覆盖；
5. 应用结果与 current 最新快照进行一致性比对；
6. 不一致时以 current 展示当前持仓，将历史推演结果标记为不一致，不覆盖权威快照；
7. 历史补采只补事件，不生成实时提醒；只有越过已确认的采集水位后出现的新事件才触发提醒。

对 `prev_weight == target_weight` 的记录不生成变动通知。若缺少 prev/target，标记为未知，不猜测动作。

### 11.5 请求会话、限流与错误处理修订

- 所有请求必须使用可复用的 HttpClient/连接池，组合采集会话与作者时间线会话隔离，避免 Cookie、UA 或 Referer 相互污染。
- Cookie 以 CookieContainer 按域/path 管理；禁止简单拼接到日志或异常。对比 api 域和网页域时，明确记录 Cookie 是否实际匹配并发送，但不记录值。
- 识别 HTTP 401/403、429、400 + `error_code=110017`、其他业务错误码，以及 HTTP 200 返回 HTML 挑战页。
- 429/110017 必须触发组合采集专属平台冷却和指数退避，不能按普通网络异常快速重试。
- 挑战页/验证码/访问拒绝标记 BLOCKED，停止该轮采集；不尝试自动解挑战或频繁轮换身份。
- GET 请求有限重试，遵循 Retry-After；避免多个组合并发撞击雪球。
- quote、holdings、nav 三类快照采用独立 TTL 和独立失败状态：某一快照失败不应阻断历史调仓事件采集；但任何不完整快照不能用于推断清仓。

### 11.6 调度与性能建议

参考 `vpush` 的快照 TTL 思路，CRS 初始建议：

| 数据 | 初始 TTL/频率 | 说明 |
|---|---:|---|
| 历史调仓第一页 | 30–60 秒 | 用户明确要求自动变化提醒；需先通过限流验证 |
| 当前持仓 | 5 分钟 | 发现新调仓时强制刷新 |
| 组合 quote | 60 秒 | 用于最新净值/当日表现 |
| nav 曲线 | 1 小时 | 历史序列不需要高频刷新 |
| 历史分页补全 | 每日低峰 | 与增量轮询分离，严格限速 |

以上只是参考项目配置，不应直接照搬为 CRS 全量组合的固定频率。上线频率须根据实际订阅组合数量、API 响应和 429/110017 反馈做压测与动态降频。调度应采用有界并发、每组合互斥、平台级限流和持久化退避状态。

### 11.7 对 CRS 原方案的实施调整

- Phase 1 接口优先级由原先的网页域候选改为 api 域优先、网页域对照。
- 新增 cube search 资料接口和 nav_daily 基准序列验证。
- 新增历史调仓全量快照行过滤、现金字段语义、current/history 一致性测试。
- 当前持仓快照 TTL 不能阻止新调仓后的强制刷新。
- 快照失败与调仓事件采集解耦。
- 不采用 Go 参考实现中的交易建议/交易动作模块；CRS 只监控组合，不提供自动交易能力。
- 不直接复制 Go/Python 实现代码；只吸收接口路径、字段语义、会话隔离、错误识别、快照缓存和差异检测设计，并以 CRS 的 .NET 10、现有 Cookie 安全存储、Quartz、SQLCipher 和插件架构实现。

### 11.8 新增验收测试

- [ ] api 域与网页域同接口对照，记录各自状态及业务错误；
- [ ] cube search 精确匹配组合 symbol，防止搜索结果误配；
- [ ] current 响应解析 `last_rb.holdings` 和现金；
- [ ] history 分页、重复 ID、全量未变化持仓行过滤；
- [ ] 新建、清仓、增持、减持四种动作；
- [ ] 现金字段伪值场景，禁止错误展示现金比例；
- [ ] quote 顶层 symbol 包装与 data 包装；
- [ ] nav 自身序列/基准序列身份验证；
- [ ] 新调仓触发 current 强制刷新；
- [ ] 快照接口失败不阻断调仓事件；
- [ ] 429、110017、401/403、HTML 挑战页和 Retry-After；
- [ ] 多组合并发受限，作者动态采集不受影响；
- [ ] Cookie、Token、代理凭据在日志和诊断报告中零泄漏。

**本次仅更新技术方案，没有执行雪球 API 请求、读取本机 Cookie、修改 Worker 代码或触发任何交易操作。**


## 12. CRS 现有代码基础设施审查（2026-12-25）

本轮已对 `main` 分支现有观点追踪代码进行静态审查，重点文件：

- `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Feeds/XueqiuPostApi.cs`
- `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Feeds/XueqiuLoginCookie.cs`
- `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Feeds/XueqiuApiFailure.cs`
- `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Storage/WatchStore.LoginSession.cs`
- `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/XueqiuBackgroundEntry.cs`
- `tests/CRS.Tests.Background/XueqiuTimelineChecks.cs`

### 12.1 已有能力可直接复用

1. **Cookie 安全存储已存在**：登录 Cookie 存于 SQLCipher 的 `login_session` 表，由 `WatchStore.ReadLoginCookie()` 在 Worker 内读取；私有数据接口的 `login-status` 不返回 Cookie。现有测试也验证了保存响应不回显凭据。
2. **Cookie 已做最小化规范化**：`XueqiuLoginCookie.Normalize()` 只保留 `xq_a_token`、`xqat`、`xq_id_token`、`xq_is_login`、`u` 等允许字段，并要求登录态标记及用户 ID。组合采集应复用此规范化结果，不新增第二份明文凭据。
3. **API 主机已有使用经验**：作者时间线现已访问 `api.xueqiu.com/v4/statuses/user_timeline.json`；`XueqiuPostApi.Open()` 使用 `SocketsHttpHandler`、`CookieContainer`、压缩解码、连接超时及可选代理。
4. **代理注入入口已存在**：插件会话实现 `IProxyBackgroundSession`，新组合适配器应从 Worker 传入的代理路由创建独立会话，不自行读取系统代理或绕过 CRS 代理策略。
5. **错误模型可复用但需扩展**：当前 `XueqiuFailureKind` 已覆盖登录失效、访问受限、限流、超时、网络、HTML/挑战页和无效响应；组合 API 应独立记录 endpoint 维度的诊断和冷却，不与作者时间线的 405/退避状态混用。
6. **现有测试方式适合扩展**：`XueqiuTimelineChecks` 使用注入式 HTTP fixture、临时 SQLCipher 数据库和假 Worker 上下文，适合为组合 API 建立完全离线的解析、错误和 Cookie 注入测试。

### 12.2 发现的边界与实施要求

- 当前 `XueqiuPostApi.Open()` 是作者时间线/原帖读取适配器，不应把组合 API 请求直接塞进该类；组合采集应新增独立的 `XueqiuPortfolioApi`，共享 Cookie 规范化、代理来源和 HTTP 配置原则，但拥有独立连接池、请求状态和限流状态。
- 当前 Cookie 注入是按 `TimelineAddress` 所在 API 主机创建 Cookie。组合 API 同样优先使用 `api.xueqiu.com`，但仍须用测试确认 CookieContainer 对各组合路径的匹配结果；网页域对照请求不得默认携带 API 主机 Cookie。
- 当前 `XueqiuLoginCookie` 只允许已定义的登录字段。不得为追求接口成功而擅自扩大 Cookie 白名单或把 Cookie 原样输出到诊断信息。
- `XueqiuApiFailure` 当前主要服务作者时间线与原帖端点；组合接口必须拥有自己的 endpoint 状态，避免组合接口 405/429 导致观点追踪整体停摆。
- 组合的历史事件、持仓快照不能复用作者观点表 `opinions` 或动态游标表；应在 Phase 1 通过后单独迁移组合数据表。

### 12.3 下一步工程实施顺序

1. 新增独立 `XueqiuPortfolioApi`，注入 `HttpMessageHandler`/代理路由和规范化 Cookie；生产入口从现有 `WatchStore.ReadLoginCookie()` 读取凭据。
2. 实现只读探测器，固定样本 `ZH162137`，仅发送 GET；允许选择 api 域主路径及网页域对照路径，默认只测 api 域。
3. 诊断结果只返回脱敏元数据：endpoint、host、HTTP 状态、Content-Type、业务错误码、解析状态、记录数、耗时；不保存完整响应、不输出 Cookie、不写组合业务数据。
4. 为每个 endpoint 增加注入式 HTTP fixture 测试：成功 JSON、HTTP 200 HTML、业务错误、空数据、字段缺失、429/Retry-After、401/403、超时和取消。
5. 将探测入口接入 Worker 的私有诊断操作或独立诊断命令；不得放入日常 Quartz 高频任务，也不得默认每次启动自动执行。
6. 发布到测试 Worker 后，由 Worker 在用户现有网络/代理和 SQLCipher 凭据上下文中执行一次真实只读验证，回收脱敏报告；确认通过后才进入 Phase 2。

### 12.4 当前执行状态

- [x] 已完成 CRS 现有 Cookie、SQLCipher 存储、API HttpClient、代理注入和错误模型的静态审查。
- [x] 已确认无需新增 Cookie 管理页面或单独保存组合 Cookie。
- [x] 已确认组合 API 应独立于作者时间线会话和退避状态。
- [x] 已新增组合 API 适配器和 Worker 手动诊断任务（Phase 1C 第一版）。
- [ ] 尚未在用户 Worker 上发出真实雪球请求；当前 GitHub 连接只能读取/修改仓库文件，不能进入用户运行中的 Worker 进程或解密本机 SQLCipher 凭据。
- [ ] 尚未取得 `ZH162137` 的真实响应；不能将公开项目记录的接口行为标记为 CRS 实测通过。

**结论：现有 CRS 基础设施足以支持安全的组合只读探测，不需要复制 Cookie 管理、另建代理机制或引入 curl-cffi。下一项代码任务应是新增独立组合 API 适配器及注入式测试，再通过测试 Worker 完成真实 Phase 1 验证。**


## 13. Phase 1C 实现进展（2026-12-25）

已在 CRS 仓库新增组合只读探测的第一版代码：

- `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Portfolios/XueqiuPortfolioApi.cs`
- `src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Portfolios/PortfolioProbe.cs`

并在现有 Worker 插件中注册独立的手动诊断任务：

- Job ID：`portfolio-readonly-probe`
- 显示名称：雪球组合只读接口诊断
- 样本：固定 `ZH162137`
- 只通过 GET 请求访问 `api.xueqiu.com`
- Cookie 从现有 SQLCipher 登录会话读取，并通过 Worker 代理路由发起请求
- 不新增 Cookie 设置、不写入组合业务表、不执行任何交易操作
- 该任务不加入日常定时采集；需要显式创建任务计划并手动运行

### 13.1 当前实现的诊断项目

| 项目 | 请求 |
|---|---|
| BasicInfo | `/cubes/show.json?symbol=ZH162137` | 精确核对组合 symbol 与基本资料 |\n| CubeSearch | `/query/v1/cube/search.json?q=ZH162137&count=5` | 搜索结果必须精确匹配 symbol |
| CurrentHolding | `/cubes/rebalancing/current.json?cube_symbol=ZH162137` |
| History | `/cubes/rebalancing/history.json?cube_symbol=ZH162137&page=1&count=20` |
| Quote | `/cubes/quote.json?code=ZH162137&cube_symbol=ZH162137` |
| NavHistory | `/cubes/nav_daily/all.json?cube_symbol=ZH162137` |

### 13.2 安全和错误处理

- 仅允许符合 `ZH########` 格式的组合代码；
- 每个响应限制 2 MiB，单请求超时 12 秒；
- 不跟随重定向，不把 HTML 登录页/挑战页当作成功；
- 检查 HTTP 状态、JSON 根类型、业务错误码及关键响应结构；
- 遇到 429、110017、认证拒绝或挑战页即停止后续请求，并将未执行项目标记为 BLOCKED；
- 诊断只输出 host、endpoint、HTTP 状态、Content-Type、记录数、耗时和脱敏摘要，不保存响应正文或 Cookie；
- API 会话、连接池和错误状态与作者时间线独立。

### 13.3 离线测试

新增 `tests/CRS.Tests.Background/XueqiuPortfolioProbeChecks.cs`，并增加测试入口：

```powershell
dotnet run --project tests/CRS.Tests.Background -- --xueqiu-portfolio-probe
```

覆盖只读 GET、API 域名、六类端点、历史第一页、HTTP 429、HTTP 400 + 110017、停止后续请求、HTTP 200 HTML 挑战页及组合代码输入校验。

### 13.4 状态说明

- [x] 新增独立组合 API HttpClient 适配器。
- [x] 新增组合只读诊断器。
- [x] 注册 Worker 手动诊断任务，并复用现有 Cookie 存储和代理路由。
- [x] 新增离线 fixture 测试入口。
- [ ] 尚未在本地或 CI 实际编译运行；本轮将通过 PR 检查触发仓库 CI。
- [ ] 尚未在用户运行中的 Worker 上执行真实请求；必须先构建、发布并部署测试 Worker。
- [ ] 尚未验证真实响应字段、分页完整性、Cookie 权限和组合当前持仓/最新调仓一致性。

**重要：当前所有 PASS 仅指离线 fixture 的预期行为设计，不代表雪球线上接口已通过。不得据此开始 Phase 2 数据库迁移。下一步先运行 CI/本地编译测试，修复所有编译与 fixture 问题，再部署测试 Worker 手动执行该诊断任务。**


### 13.5 本轮代码复核修订

复核发现原始第一版将 cube search 误用为组合基本资料接口，现已调整为：

- BasicInfo：`/cubes/show.json?symbol=ZH162137`；
- CubeSearch：`/query/v1/cube/search.json?q=ZH162137&count=5`，必须在结果中精确匹配组合代码；
- CurrentHolding：必须存在 `last_rb.holdings` 数组，不再把任意 `data` 属性当成成功；
- History：要求列表结构；
- Quote：要求非空对象；
- NavHistory：要求数组或明确的列表包装；
- HTTP 400 + `error_code=110017` 与 HTTP 429 均识别为限流并停止后续请求。

当前探测器仍未解析历史调仓的 `rb_id` 并读取 `show_origin.json` 调仓详情，也没有完成 history 全分页与持仓/最新调仓一致性核对。这些属于 Phase 1B 验收缺口，不能因六个基础端点返回 PASS 就宣布 Phase 1 通过。


### 13.6 CI 首轮编译反馈与修复（2026-12-25）

PR #105 首轮 Worker recovery build 已成功 Restore，但编译失败，定位为：

- `XueqiuPortfolioApi.ReadEndpointAsync` 的响应结构校验使用了组合代码 `symbol`，但该参数未传入方法作用域；
- 已修复：调用端显式传入 `symbol`，方法签名接收该参数；
- 同时将 `Retry-After` 的 Delta 与 HTTP Date 两种格式都纳入退避秒数解析。

修复提交：`cae10e7451815283c57d8a200877c1726e2f5b46`（main）。

PR #105 已同步修复并重新触发检查。第二轮 CI 尚在排队/运行中，当前不能标记编译通过。待 Worker recovery build 完成后，还需确认新增的 `--xueqiu-portfolio-probe` fixture 步骤实际执行通过。


### 13.7 第二轮 CI：编译通过，限流断言修正（2026-12-25）

第二轮 Worker recovery CI 已确认：

- Restore：PASS；
- Build Worker recovery tests：PASS，0 warning / 0 error；
- 六类基础接口 Fixture 前五项通过，包括 GET-only、API 域、历史第一页、组合身份精确匹配；
- 随后在 429 限流断言失败。复核确认是测试预期错误：请求顺序为 BasicInfo、CubeSearch、CurrentHolding，因此限流发生在第 3 次请求，而测试仍按旧的第 2 次请求计数；
- 已修正为请求数 3、从第 3 个结果开始检查 BLOCKED，并验证 Retry-After=300 秒；
- 修正已同步 main 与 PR #105，PR 已重新触发 CI。

这次失败属于 Fixture 断言边界错误，不是 API 实现编译错误。仍须等待重跑后的 Fixture 实际通过，不能提前标记 Phase 1C 验收完成。


## 14. Phase 1D：历史分页、调仓详情及一致性验证（2026-12-25）

本轮新增/扩展只读探测能力：

1. 历史调仓分页：每页 20 条，最多读取 5 页；按 `id` / `rb_id` 去重，仅 `status=success` 的记录进入详情抽样。优先使用明确的 `total_count` / `total` 判断是否还有下一页；缺少总数时，按满页继续读取，遇到不足一页停止。
2. 调仓详情：对最新最多 3 条成功调仓调用 `/cubes/rebalancing/show_origin.json?rb_id={id}&cube_symbol={symbol}`。接口路径和参数参考公开实现；CRS 使用 api 域，线上是否允许仍待 Worker 实测。
3. 当前持仓一致性：只有详情返回可识别的 `rebalancing_histories`，且每行包含股票代码、目标权重并且没有 `prev_weight` 变动行时，才把详情视为可能的完整目标持仓快照，与 `current.json` 的 `last_rb.holdings` 逐标的核对。权重容差 0.02 个百分点。
4. 证据不足时返回 `INCONCLUSIVE`，不把变动明细误判为完整快照；明确不一致时返回 `MISMATCH`，不得自动修正数据。
5. 分页最多 5 页、详情最多 3 条，避免首次诊断产生无界请求；达到页数上限且末页仍满页时标记 `INCOMPLETE`。
6. 基础接口一旦触发 BLOCKED，立即停止全部后续分页/详情请求，不再继续探测。

### 14.1 新增离线验收

`--xueqiu-portfolio-probe` 增加以下 Fixture：

- 历史分页从第一页推进到第二页，直到不足一页；
- 历史调仓记录按 id 去重；
- 最新成功调仓读取 `show_origin.json`；
- 完整目标持仓与 current 持仓逐标的匹配；
- 基础端点限流后不再请求历史分页或详情；
- 全部请求仍为 GET，且只访问 api.xueqiu.com。

PR #106：<https://github.com/sword0880/CRSTool/pull/106>

**限制说明：** 以上为代码实现和离线 Fixture 设计。当前尚未通过真实 Worker 验证 `show_origin.json` 的实际响应结构，也没有证明雪球返回的详情一定是全量目标持仓。只有当线上响应满足完整快照判定条件，才会产生 MATCH；否则如实报告 INCONCLUSIVE。历史首次诊断仅读取最多 5 页（100 条）并抽查最多 3 条详情，不能据此宣称已取得整个组合的完整历史。下一阶段须根据真实响应决定是否采用更长周期、低频分页补采。


### 14.2 分页完整性与边界修订

- 不再重复请求历史第一页：六类基础探测中的 History 请求由专用分页读取器统一承担。
- 调仓 ID 兼容 JSON 数字和字符串两种类型，避免数值型 `id` 被误当作缺失。
- 如果响应提供 `total_count` / `total`，采集结束后核对实际去重记录数；少于服务端声明总数时追加 `HistoryCoverage=INCOMPLETE`。
- 如果服务端没有总数，则以不足一页作为自然结束；达到 5 页上限且最后一页仍满时标记 INCOMPLETE。
- 基础端点出现 BLOCKED 后不再请求历史页、详情或一致性核对。
- 详情与 current 的通用 JSON 读取器不再错误要求所有响应都有 `list` 数组；按各自结构单独验证。
