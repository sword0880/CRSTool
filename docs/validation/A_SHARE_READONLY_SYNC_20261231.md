# 国金、长江证券与同花顺投资账本的只读同步调研

2026-12-31 · 公开文档与 CRS 源码核对。未登录实盘账户，未验证个人开通资格，未申请权限或联系服务商。

目标是在手机同花顺照常交易，打开 CRS 投资账户时看到两家券商各自的当前持仓与逐笔买卖成交。即使中间几天未开电脑，也能补齐这段时间的成交。这里的交易流水只含成交，不包括银证转账、委托列表或税务计算。

**结论**　暂未找到可供个人直接开通、同时满足上述条件的公开只读 API。能查持仓或成交的交易终端有多种，仍需确认券商能否从权限上禁止下单、撤单及转账，以及能否把结果按授权提供给本机 CRS。优先询问原普通账户的查询授权或定期报表，不要求改变手机交易方式。

## 已核实的能力与缺口

| 数据源 | 公开证据 | 对当前需求的影响 |
|---|---|---|
| 独立版同花顺投资账本 | [同步协议](https://tzzb.10jqka.com.cn/about/protocal_20220921.html)说明用户可授权账本代为获取持仓与流水。[常见问题](https://tzzb.10jqka.com.cn/faq.html)解释了同步时间 | 手机能免密刷新。未找到让个人授权 CRS 读取账本或触发刷新、按日期下载成交的公开接口。不能根据手机体验推断授权机制或复用登录状态 |
| 同花顺 Financial-API | [产品文档](https://github.com/Hithink-Tech-Org/Financial-API)和 [API 目录](https://github.com/Hithink-Tech-Org/Financial-API/blob/main/docs/api/README.md)列出金融数据能力 | 未发现个人资金账户持仓或成交流水权限。CRS 已有的 [FinancialDataService](../../src/Worker/CRS.Worker.Service/Sources/FinancialDataService.cs) 中 `holders` 查的是基金前十大持有人 |
| 国金证券 | [官方公示第 11、12 项](https://www.gjzq.com.cn/main/gsgk/gsgsxx/pubdwzy/index.html)列出 PTrade 和 QMT，提及个人用户 | 优先核实完整版 QMT 的历史查询和授权导出。产品名不能证明现有账户已开通 Python、MiniQMT、只读角色或自动导出 |
| 长江证券 | [官方下载页](https://www.cjsc.com.cn/main/software/index.shtml)将 PTrade 分为简版与极速版。简版列有普通柜台，极速版列有策略平台和 ATP 极速柜台。CQT 介绍面向私募和机构 | 需确认同一个版本能否查询原普通账户的手机成交并授权向外提供数据。不能把两个版本的能力合并推断，也不能将 CQT 视为已向个人开放的 MiniQMT |

## 个人实盘申请门槛与只读授权

以下金额为人民币，仅用于判断咨询优先级。公开材料中，两家均未明确提供个人实盘账户的独立只读凭证，也未公布仅查询时能否减免资产条件。模拟账号不能验证原证券账户的持仓和成交。

| 终端 | 可核实的申请信息 | 不能据此推断的条件 |
|---|---|---|
| 国金 QMT、PTrade | [财联社 2026-09-29 报道](https://m.cls.cn/detail/2494979)显示两者可通过国金证券 App 申请，账户自有资产达到 10 万元。[从业者申请说明](https://licai.cofool.com/user/guide_view_3333160.html)提及现金和持仓市值 | 未核实统一的验资时点、日均天数、持续保有要求、交易经验及风险等级。达到资产条件也不能证明已获本地程序访问权 |
| 长江 QMT | [个人服务页](https://www.cjsc.com.cn/main/finance/grjtclient/index.shtml)提及面向高净值投资者的 QMT、PTrade，未明确金额。[下载页](https://www.cjsc.com.cn/main/software/index.shtml)注明 CQT 暂不适用于自然人 | [平台问答](https://licai.cofool.com/ask/qa_6573753.html)所称近 20 个交易日日均 50 万元未获官方证实。[迅投社区旧表](https://www.xuntou.net/forum.php?mod=viewthread&page=1&tid=232)的高门槛对应 CQT，不能用于推算个人 QMT 要求 |
| 长江 PTrade | 官网列有简版和极速版，未查到个人统一准入金额 | [2026 年 11 月的从业者文章](https://licai.jiantou8.com/user/guide_view_3540357.html)称 10 万元，[2024 年平台答复](https://licai.cofool.com/ask/vipqa_3964741_30212749.html)称 50 万元。二者适用版本、账户和渠道均未核实 |

先核实能否为本机程序单独签发可撤销的查询凭证，保留手机同花顺正常交易。若只提供带交易权的实盘登录，即使 CRS 只调用查询函数，凭证仍有交易权限。若券商只允许终端内查询，再核实定期报表交付。确认有可用的数据通道后，再向开户营业部核对现有账户的资产口径、验资周期、风险测评和开通流程。

## 为什么要同时核对手机成交和历史查询

| 途径 | 持仓和当日成交 | 隔日补齐与限制 |
|---|---|---|
| 完整版 QMT 内置 Python | [迅投交易函数](https://knowledge.thinktrader.net/docs/python/trading_function.html)有 `get_trade_detail_data`，可按账户读取持仓、成交 | `get_history_trade_detail_data` 接受账号、起止日期和 `DEAL`。这是终端内置函数，待核实国金版本、历史深度、未登录时的手机成交覆盖与本地授权输出能力 |
| MiniQMT / XtQuant | [交易模块](https://dict.thinktrader.net/nativeApi/xttrader.html)有 `query_stock_positions` 和 `query_stock_trades`。[连接说明](https://knowledge.thinktrader.net/docs/xtquant/question_function.html)要求检查本机终端极简模式登录 | 后者仅查当日成交。若周二交易、周三才开电脑，单靠该函数补不到周二记录。文档还提示空持仓和查询失败都可能返回 `None`，不得据此清空账户 |
| 两家券商的 PTrade | [第三方整理的通用 API 说明](https://ptradeapi.com/)列出 `get_all_positions`。其中 `get_trades` 范围为策略内当日成交。允许接收其他交易推送的选项也无法证明会重放离线记录 | 该资料称 `get_deliver` 可查普通股票账户截至上一交易日的交割单，限盘前或盘后回调。实际柜台、是否分笔、时间戳、对外传输权限均待两家分别验证。不能据此承诺开页即时更新 |

## 无交易权限的替代方式

[国金网上开户文本第十八条](https://www.gjzq.com.cn/upload/file/202603/%E7%BD%91%E4%B8%8A%E5%BC%80%E6%88%B7%E5%8D%8F%E8%AE%AE2448084944.pdf#page=11)和[长江开户文件第十九条](https://www.cjsc.com.cn/ueditor/jsp/upload/file/20230612/1686561684316073790.pdf#page=22)均提及对账单的交付方式与时间可另行约定。需确认能否定期交付含期末持仓和逐笔成交的机器可读文件，包括无交易日的持仓。未证实任一券商默认提供每日邮件、自动下载或特定格式。若能自动投递，可在本机自动导入，数据仅更新至文件截止时间。

[同花顺文件操作说明](https://tzzb.10jqka.com.cn/m/datateachinfo.html)展示了从电脑交易系统保存资金股份或资金股票及交割单，再上传到账本的流程。可将前半段作为手动获取文件的备选。具体客户端和格式要核对，这份说明无法证明独立 APP 支持向外导出。

## 向官方核实的最短问题

- [投资账本客服](https://tzzb.10jqka.com.cn/contactUs.html)（jicai@myhexin.com）　个人用户能否单独授权本地程序读取两个已绑定账户的最新持仓、同步时间和按日逐笔成交？是否支持主动刷新、授权到期与撤销？没有接口时能否按账户定期导出两类数据？
- [国金 95310](https://www.gjzq.com.cn/main/company-overview/contact.html)和[长江 95579](https://www.cjsc.com.cn/main/onlineservice/branch/index.shtml)　现有普通账户继续在手机同花顺交易，能否给个人本地程序开通禁止交易的查询权限，读取持仓及含手机成交的按日明细？电脑没开机时的成交能回查多久？必须登录哪个终端、如何续期、能否授权自动输出到本机？如无法提供接口，能否按日投递含这两类数据的电子报表？

## 获权后的最小验证

1. 每家分别检查授权范围及撤权方式。只验证查询，不发送测试订单。沿用已有手机成交，选取电脑未运行期间的历史交易日，再选一个无成交日。
2. 以同一时点的券商持仓、成交查询为准，核对市场、六位代码、持仓总数、可用数、成交时间、方向、股数、价格和成交编号。核对一笔委托分多次成交的情形。若交割单合并多笔，标注汇总粒度。
3. 重复读取同一日期和部分重叠日期，验证不重记、不吞同价同量的不同成交。断线、空值含义不明、撤权或单个账户失败时保留上次可用数据，分别显示持仓时点与成交覆盖日期。
4. 后续开发可复用 [账户快照](../../src/Core/CRS.Application/InvestmentAccounts/AccountSnapshot.cs)、[历史区间规划](../../src/Core/CRS.Application/InvestmentAccounts/TransactionCoverage.cs)和[进页刷新](../../src/Desktop/CRS.Desktop.Wpf/ViewModels/InvestmentAccounts/InvestmentAccountsViewModel.Sync.cs)。新增沪深北代码映射，分券商保留账户身份。持仓只取可信快照，不由持仓变化反推成交。仅能查当天的渠道不推进过去日期的同步进度。
