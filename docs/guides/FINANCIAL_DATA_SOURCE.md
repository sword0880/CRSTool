# 金融数据源配置

在 **设置 → 网络 → 金融数据源** 分别配置同花顺、富途行情、富途账户和 IBKR。每个页签单独保存。Worker 管理操作需要管理员权限，IBKR 使用桌面个人保险库。切换页签会清空未保存的密钥输入。

<a id="investment-accounts"></a>

## 投资账户接入与快照

1. **富途账户**。以管理员身份打开小财牛，在「富途账户」生成并复制独立公钥，去[富途控制台](https://open.futunn.com/zh-cn/dashboard)登记 RSA-SHA256 AppKey。核对授权账户，仅开启 `trade:read`。填入 ID，确认只读权限，勾选启用并保存。「测试账户读取」只核对授权账户数量，不能替代控制台权限核对。密钥按 Windows 用户隔离，已有行情密钥不自动取得账户权限。
2. **盈透 IBKR**。按[报表设置指南](../modules/INVESTMENT_ACCOUNT_CENTER_DESIGN.md#ibkr-flex-setup)创建 Activity Flex XML 查询。在「盈透 IBKR」输入查询 ID、服务令牌和可选到期日，点击「保存到保险库」。令牌和导入页共用，留空保留原值。「测试下载」用当前输入或已保存令牌检查报表，不保存文件。清除配置只删除本机副本。
3. **读取和确认**。从主导航「投资账户」选择「读取富途」或「读取 IBKR」。富途先选账户再读取明细，IBKR 从返回报表选择账户。也可以「打开报表」读取本地富途年度交易 XLSX 或 Activity Flex XML。核对日期、条数及缺项后点击「确认更新」。本机加密保存所选账户最近一次确认的快照，旧报表不能覆盖更新日期。同账户重新确认会替换整个区间，不累计历史。其他账户保持不变。
4. **查看范围**。账户汇总、持仓、成交明细、资金流水及对账说明共用账户筛选。隐藏金额会同时遮住数量。切换到单账户可移除快照，不影响连接、税务、绩效或原件。锁定后取消在途读取并清空界面。

富途 API 资产及现金按券商折合美元列示，持仓保留原币。近 30 天成交按已授权的港股、美股更新区间读取，资金流水的来源时间没有声明时区。当前未补查订单费用。IBKR 请求截至昨天的近 30 天，实际以报表日期为准。交易费用保留来源符号，成交额显示绝对值。不同币种分别显示，缺少净值时不以持仓市值替代。富途文件账户和 API 账户缺乏可核对的统一标识，两者并存时应按来源分别查看。

## 富途港美股行情

1. 打开 **富途 Futu → 生成公钥 → 复制公钥**。本机 Worker 生成 RSA 密钥对，在 SQLCipher 的 `futu_settings` 表中保存。私钥不经过桌面或剪贴板。已有其他 AppKey 的用户需要为这把公钥单独登记。
2. 在[富途控制台](https://open.futunn.com/zh-cn/dashboard)创建 AppKey，按[接入说明](https://open.futunn.com/zh-cn/api/overview/getting-started)选择 **RSA-SHA256**，上传公钥，仅授权 `quote:read`。将 AppKey ID 填回 CRS，勾选启用并保存。留空保留已有 ID。不要把私钥、AppKey 或登录凭据发到聊天中。
3. 点击 **测试连接与权限**。核对港美股证券权限和订阅、历史 K 线总上限。[权限查询](https://open.futunn.com/zh-cn/api/quote/basic-data/permissions)的总上限不代表剩余额度。NONE 表示该市场未获实时授权。即便返回 HTTP 200，若 `open_api_granted=false`，CRS 仍提示未授权。
4. 输入 `HK.00700` 或 `US.AAPL` 查询[行情快照](https://open.futunn.com/zh-cn/api/quote/realtime/market-snapshot)。价格采用交易货币，快照时间换算为本机时间，可能为前收价或延时行情。停牌、空数据、拒绝授权和限流单独提示。遇认证失败请核对公钥、AppKey 和本机时钟。
5. 暂停使用时取消勾选并保存即可。**清除配置** 同时删除本机 AppKey 和私钥，重新启用需重新登记公钥。清除本机记录不会撤销富途侧授权，请按需在控制台撤销。

行情开放两条固定路径，不访问组合成员信息。与券商账单导入和 MCP 登录独立，不自动改变税务、持仓及绩效基准。历史日线、复权和组合调仓复盘按[外部源规划](../architecture/EXTERNAL_DATA_SOURCE_ROADMAP.md)另行验收。

### 交易只读诊断（手动）

用于在设计账户同步前，确认富途交易查询接口实际返回什么。需在富途控制台为 CRS 登记的同一个 AppKey 额外授权 `trade:read`。**不要授权 `trade:write`**：CRS 不包含下单、改单、撤单或二次确认代码，诊断也不会调用这些接口。

仅 Windows Worker 支持。在管理员终端运行，每次只提交一步，不自动重试：

```powershell
# 1. 列出已授权账户（只显示序号、账户类型、券商、已开通市场 ID）
dotnet run --project tests/CRS.Tests.Background -c Release -- --futu-trading-worker accounts
# 2. 指定账户序号：持仓、最近 N 天历史成交、一笔订单的费用明细（市场可选 HK、US、HKCC，默认按账户开通市场）
dotnet run --project tests/CRS.Tests.Background -c Release -- --futu-trading-worker trades 0 HK 30
# 3. 资金流水（最近 N 天）
dotnet run --project tests/CRS.Tests.Background -c Release -- --futu-trading-worker cash 0 90
```

- 只调用 5 条固定 GET 路径：已授权账户、持仓、历史成交、资金流水和订单费用。一次最多 4 个请求，与行情共用 `FUTU` 来源预算（间隔 3 秒）。遇到 401/403、429 或网络故障，立即停止后续请求，并按 Retry-After 冷却；单个接口的业务错误只影响该接口。整次诊断在 16 秒内结束，超时的部分标记为 `NotRun`。
- 响应只在 Worker 内存中解析，不落库，也不写日志。报告只包含字段名、记录数、是否分页完、最早和最晚时间、HTTP 状态和业务码，以及交易方向、费用类型、流水事件名这类分类标签。报告**不含**账户 ID、卡号、证券代码、名称、数量、价格、金额、订单号，也不含上游的错误文本。
- 成交时间按北京时间显示。资金流水时间格式为 `MM/DD/YYYY HH:MM:SS`，但上游没有声明时区，报告保留原钟面时间并注明。
- 诊断结果只用于决定账户同步的数据模型。它不写回交易、成本、分红、税务或绩效记录，账单导入仍是税务和 FIFO 的依据。

## 同花顺 Financial API

在 CRS 桌面客户端的 **系统设置 → 网络 → 金融数据源** 中启用同花顺，输入 API Key 并保存，再点击测试连接。正常配置只显示掩码和最近成功时间；留空保存不会覆盖已有密钥，勾选清除会同步禁用。保存和测试需要以管理员身份运行桌面客户端。禁止将真实 API Key 放到源代码、环境变量、安装包或日志。

Worker 使用已有的 SQLCipher 加密调度数据库（scheduler-config.db），通过新增表 financial_data_settings 持久化。密钥由 Worker 独占，仅通过 HTTPS 请求头传输至固定域名；普通客户端只能读取脱敏状态和受限接口结果，插件运行器只收到持有人数据，不收到密钥。配置修改使用版本校验。Worker 无需重启。

- 国家队 ETF：前十大持有人核对使用同花顺数据作为独立原始证据，不覆盖原有正式披露数据。
- 绩效：上证指数、沪深300在同花顺启用且查询范围处于滚动五年内时，通过 Worker 查询；未启用或超过覆盖范围则使用已有 Yahoo 数据源。启用后同花顺查询失败不会将部分结果保存为完整结果。
- 跨币种基准换汇继续使用现有汇率行情路径。
- Windows 客户端通过既有本地命名管道访问；Linux Worker 仅在 scheduled business 且显式选择 online 网络模式时提供相同能力，仍受 root 控制套接字权限限制。本次没有新增远程传输协议。

旧环境变量 HITHINK_FINANCE_API_KEY 不再读取。升级 Worker 与桌面客户端之后，请在设置页重新录入有效密钥。
