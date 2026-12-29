# 金融数据源配置

在 **系统设置 → 网络 → 金融数据源** 切换同花顺与富途。两家分别启用、分别保存、独立限流。保存、清除和联网测试请使用管理员身份。管理操作在本机 Worker 生效，切换页签清空未保存的密钥输入。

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
