"""本机私有样本复核。支持已检查表头的 2021–2025 富途和 2025、2026 IBKR 格式。
通过管道接收被测结果。独立解析原件并用十进制数核算，只共享冻结汇率。
"""
from collections import Counter, defaultdict, deque
from dataclasses import dataclass
from datetime import date
from decimal import Decimal as D, ROUND_HALF_UP, getcontext
from hashlib import sha256
from pathlib import Path
import json
import re
import subprocess
import sys
import unicodedata
import xml.etree.ElementTree as ET

import openpyxl
from pypdf import PdfReader

getcontext().prec = 50


def cents(value):
    return D(value).quantize(D(".01"), rounding=ROUND_HALF_UP)


def money(raw):
    return D(str(raw).replace(",", "").strip())


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


@dataclass
class Trade:
    id: str
    key: tuple
    time: str
    row: int
    side: str
    qty: D
    gross: D
    fee: D
    net: D

    @property
    def day(self):
        # 保留原件当地交易日，不能按验收机时区换日。
        return date.fromisoformat(self.time.replace("-", "")[:8]).isoformat()

    def fields(self):
        return self.id, self.day, *self.key, self.side, self.qty, self.gross, self.fee, self.net


def label(text, account=None):
    text = unicodedata.normalize("NFKC", text).upper().translate(str.maketrans("證綜帳戶資", "证综账户资"))
    text = re.sub(r"\s", "", text).replace("孖展", "融资")
    # 只消去交易表账户号码能证实的尾号，收入表上不明的尾号不能忽略。
    if account and re.search(r"[0-9]{4}$", account):
        text = text.replace(f"({account[-4:]})", "", 1)
    if not text:
        raise ValueError("账户名称为空")
    return "A股通融资账户" if text == "A股通账户" else text


def owner_id(value):
    if value is None or not str(value).strip():
        raise ValueError("富途缺少客户标识")
    return str(value).strip()


class Statement:
    def __init__(self, year):
        self.year = year
        self.trades = []
        self.income = []
        self.paid = defaultdict(D)
        self.opening = set()
        self.movements = []
        self.closing = defaultdict(D)
        self.position_values = {}
        self.reported = {}
        self.periods = []
        self.accounts = set()
        self.account_labels = []
        self.income_labels = set()
        self.current_accounts = defaultdict(set)
        self.income_sources = []
        self.begin = defaultdict(Counter)
        self.end = defaultdict(Counter)
        self.fx = []
        self.cash = Counter()
        self.balances = {}
        self.ibkr_prior_year = None
        self.cash_open = {}
        self.cash_close = {}
        self.in_lieu_count = 0

    def ibkr(self, path):
        report = ET.parse(path).findall(".//FlexStatement")
        if len(report) != 1:
            raise ValueError("需要单账户 Flex 报告")
        doc = report[0]
        self.account = doc.attrib["accountId"]
        if not self.account or any(row.get("accountId") != self.account
                                   for tag in ("Trade", "OpenPosition", "CashTransaction", "CashReportCurrency")
                                   for row in doc.iter(tag)):
            raise ValueError("报告账户与明细账户不一致")
        self.periods.append([doc.get("fromDate"), doc.get("toDate")])
        if any(int(date[:4]) != self.year for date in self.periods[0]):
            raise ValueError("正文年度不符")
        for i, row in enumerate(doc.iter("Trade")):
            r = row.attrib
            if r["levelOfDetail"] != "EXECUTION" or r["assetCategory"] not in ("STK", "CASH"):
                raise ValueError("成交类型不支持")
            key = r["accountId"], r["currency"], r["conid"], ""
            qty, fee = abs(D(r["quantity"])), -D(r["ibCommission"])
            gross = abs(D(r["proceeds"]))
            if abs(qty * D(r["tradePrice"]) - gross) > D(".02") or D(r["taxes"]) != 0:
                raise ValueError("成交金额或税款需人工核对")
            trade = Trade(r["tradeID"], key, r["dateTime"], i, r["buySell"], qty, gross, fee, D(r["netCash"]))
            # 兑换只核对现金两腿和佣金，不纳入股票收益或将外币佣金误减在报价币种上。
            self.cash[r["currency"]] += D(r["proceeds"])
            self.cash[r["ibCommissionCurrency"]] -= fee
            if r["assetCategory"] == "CASH":
                base, quote = r["symbol"].split(".")
                if quote != r["currency"]:
                    raise ValueError("换汇币种异常")
                self.cash[base] += D(r["quantity"])
                self.fx.append(trade)
                continue
            self.trades.append(trade)
            if r["buySell"] == "SELL":
                if trade.id in self.reported:
                    raise ValueError("卖出编号重复，不能合并核算收益")
                self.reported[trade.id] = D(r["fifoPnlRealized"])
        for p in doc.iter("OpenPosition"):
            if p.get("levelOfDetail") == "SUMMARY" and p.get("assetCategory") == "STK":
                key = p.get("accountId"), p.get("currency"), p.get("conid"), ""
                if (key in self.position_values or p.get("reportDate") != self.periods[0][1]
                        or D(p.attrib["multiplier"]) != 1 or p.get("side") != "Long"):
                    raise ValueError("期末持仓重复、日期不符或非普通多头，需单独核验")
                self.closing[key] = D(p.attrib["position"])
                self.position_values[key] = tuple(D(p.attrib[k]) for k in
                                                   ("costBasisMoney", "markPrice", "positionValue", "fifoPnlUnrealized"))
        amounts = defaultdict(Counter)
        for row in doc.iter("CashTransaction"):
            self.in_lieu_count += int(row.get("type") == "Payment In Lieu Of Dividends")
            pair = row.get("accountId"), row.get("currency")
            amounts[pair][row.get("type")] += D(row.get("amount"))
            self.cash[pair[1]] += D(row.get("amount"))
        for row in doc.findall(".//CashReport/*"):
            if row.get("levelOfDetail") == "Currency":
                if [row.get("fromDate"), row.get("toDate")] != self.periods[0]:
                    raise ValueError("现金汇总期间与报告不一致")
                currency = row.attrib["currency"]
                if currency in self.balances:
                    raise ValueError("现金余额币种重复")
                self.cash_open[currency] = D(row.attrib["startingCash"])
                self.cash_close[currency] = D(row.attrib["endingCash"])
                self.balances[currency] = self.cash_close[currency] - self.cash_open[currency]
        for pair, cash in amounts.items():
            self.income.append((pair[1], cash["Dividends"], cash["Broker Interest Received"] + cash["Bond Interest Received"]))
            if "Withholding Tax" in cash:
                self.paid[pair] = -cash["Withholding Tax"]

    def prepend_ibkr(self, prior):
        if (self.ibkr_prior_year is not None or not self.account or self.account != prior.account or prior.year + 1 != self.year
                or prior.periods[-1][1] != f"{prior.year}1231" or self.periods[0][0] != f"{self.year}0101"):
            raise ValueError("账户或跨年期间不连续")
        if not prior.cash_close or prior.cash_close != self.cash_open:
            raise ValueError("跨年现金余额不连续")
        # 只引入历史成本链，收入、换汇、预扣和本年现金流不重复汇总。
        self.end[prior.year].update(prior.closing)
        self.ibkr_prior_year = prior.year
        self.trades = prior.trades + self.trades
        self.periods = prior.periods + self.periods

    def futu(self, path):
        book = openpyxl.load_workbook(path, data_only=True)
        def rows(index, label):
            sheet = book.worksheets[index]
            if label not in sheet.title:
                raise ValueError("表头不兼容")
            return list(sheet.values)[1:]

        if next(iter(book.worksheets[0].values))[1:5] != ("牛牛号", "账户号码", "账户名称", "年份"):
            raise ValueError("账户表头变化")
        accounts = rows(0, "账户信息")
        years = {int(r[4]) for r in accounts}
        if len(years) != 1 or years != {int(path.name[:4])}:
            raise ValueError("富途年度不符")
        year = years.pop()
        self.periods.append([f"{year}0101", f"{year}1231"])
        new = {"FUTU:" + str(r[2]) for r in accounts} - self.accounts
        self.accounts.update(new)
        if year == self.year:
            for r in accounts:
                number = owner_id(r[2])
                name = label(r[3], number)
                self.account_labels.append(name)
                self.current_accounts[owner_id(r[1]), name].add("FUTU:" + number)
        for r in rows(1, "持仓总览"):
            key = "FUTU:" + str(r[4]), r[7], str(r[5]).strip().upper(), r[6].strip().upper()
            if r[0] == "期初":
                self.begin[year][key] += money(r[8])
            if r[0] == "期末":
                self.end[year][key] += money(r[8])
            if r[0] == "期初" and key[0] in new and money(r[8]):
                self.opening.add(key)
            if r[0] == "期末" and year == self.year:
                self.closing[key] += money(r[8])
        prefix = digest(path).upper() + ":" + book.worksheets[3].title + ":"
        for i, r in enumerate(rows(3, "交易流水"), 2):
            key = "FUTU:" + str(r[2]), r[8], str(r[4]).strip().upper(), r[5].strip().upper()
            side = {"买入开仓": "BUY", "申购": "BUY", "卖出平仓": "SELL", "赎回": "SELL"}[r[6]]
            quantity, gross = abs(money(r[9])), abs(money(r[11]))
            if abs(cents(quantity * money(r[10])) - gross) > D(".01"):
                raise ValueError("成交价与金额不符")
            self.trades.append(Trade(prefix + str(i), key, str(r[0]), i, side, quantity,
                                     gross, abs(money(r[12])), money(r[13])))
        for r in rows(4, "资产进出"):
            key = "FUTU:" + str(r[2]), r[8], str(r[4]).strip().upper(), r[5].strip().upper()
            self.movements.append((str(r[0]).replace("-", "")[:8], key, r[6], r[7], abs(money(r[9]))))
        if year == self.year:
            for r in rows(5, "资金进出"):
                if "withholding tax" in str(r[7]).lower():
                    self.paid["FUTU:" + str(r[2]), r[5]] -= money(r[6])

    def income_report(self, path):
        if path.suffix.lower() == ".xlsx":
            book = openpyxl.load_workbook(path, data_only=True)
            rows = list(book.worksheets[1].values)
            if rows[0] != ("牛牛号", "年份", "账户名称", "全年股息", "全年利息", "全年其他收入", "币种") or len(rows) < 2:
                raise ValueError("收入表头变化")
            for row in rows[1:]:
                if int(row[1]) != self.year:
                    raise ValueError("收入年度不符")
                name = label(row[2])
                self.income_labels.add(name)
                self.income_sources.append((owner_id(row[0]), name))
                self.income.append((row[6], money(row[3]), money(row[4])))
        else:
            # 2025 PDF 三种语言重复同一表格。按英文列名定位并与其他页核对，年度和账户仍待确认。
            pages = [p.extract_text() for p in PdfReader(path).pages]
            # pypdf 也可能把五列提取在同一行。拒绝缺页、额外金额及不同语言之间的差异。
            tables = [re.findall(r"(?<!\S)(HKD|USD|CNY)\s+(-?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?)(?!\S)", text)
                      for text in pages]
            if len(tables) != 3 or len(tables[-1]) != 5 or any(t != tables[-1] for t in tables) or not re.search(
                    r"Balance.*Dividends.*Interest.*Gross proceeds.*Other income", pages[-1], re.S):
                raise ValueError("收入 PDF 表格不兼容")
            dividend, interest = tables[-1][1:3]
            if dividend[0] != interest[0]:
                raise ValueError("收入币种不一致")
            self.income_sources.append(None)
            self.income.append((dividend[0], money(dividend[1]), money(interest[1])))

    def futu_income_rows(self):
        # 仅核验同年同客户下标签唯一的映射。PDF 缺少归属依据，必须保持独立。
        for source, amounts in zip(self.income_sources, self.income, strict=True):
            if source is None:
                account = None
            else:
                accounts = self.current_accounts.get(source, set())
                if len(accounts) != 1:
                    raise ValueError("富途收入无法唯一对应本年客户与交易账户")
                account, = accounts
            if amounts[1] or amounts[2]:
                yield self.year, account, *amounts


def fifo(raw, rates):
    """逐键维护买入原始数量与累计售出量，按累计差分分配，跨年保留未舍入余差。"""
    blocked = set(raw.opening)
    upgrades = (len(raw.account_labels) == len(raw.income_labels) > 0 and
                set(raw.account_labels) == raw.income_labels)
    # 同日既转仓又买卖时没有可靠的日内顺序，不能靠先执行转仓来认定成本。
    trade_days = {(trade.time.replace("-", "")[:8], trade.key) for trade in raw.trades}
    movement_counts = Counter((day, key) for day, key, *_ in raw.movements)
    groups = defaultdict(list)
    for day, key, direction, kind, qty in raw.movements:
        groups[day, key[1:], qty].append((key, direction, kind))
    transfers = []
    for (day, _, qty), records in groups.items():
        incoming = [k for k, d, t in records if (d, t) == ("In", "账户升级")]
        outgoing = [k for k, d, t in records if (d, t) == ("Out", "资产进出")]
        if (upgrades and len(records) == 2 and len(incoming) == len(outgoing) == 1 and qty > 0
                and incoming[0][0] != outgoing[0][0] and all(incoming[0][2:])
                and all(movement_counts[day, k] == 1 and (day, k) not in trade_days for k, _, _ in records)):
            transfers.append((day, outgoing[0], incoming[0], qty))
        else:
            # 进出记录的币种不明时，同账户同证券全部列为无法证实成本。
            for key, _, _ in records:
                blocked.add(key)
                blocked.update(t.key for t in raw.trades if t.key[0] == key[0] and t.key[2] == key[2]
                               and (key[1] not in {"USD", "HKD", "CNY"} or key[1] == t.key[1]))
    pending = deque(sorted(transfers))
    positions = defaultdict(deque)
    ledger = defaultdict(lambda: [D(0), D(0)])
    matches = []
    missing = 0
    cross = 0

    def move(day):
        while pending and pending[0][0] <= day:
            _, old, new, qty = pending.popleft()
            if old in blocked or new in blocked or positions[new] or new in ledger or sum(
                    buy.qty - used for buy, used in positions[old]) != qty:
                blocked.update([old, new])
            else:
                positions[new] = positions.pop(old)
                if old in ledger:
                    ledger[new] = ledger.pop(old)

    # 独立按交易时间向前滚动，每个年度边界直接与原表库存比较。
    years = [int(start[:4]) for start, _ in raw.periods]
    if not years or years != list(range(years[0], raw.year + 1)):
        raise ValueError("核验年度缺失、重复或顺序异常")
    prior = years[0]
    boundary_gaps = 0

    def reconcile(year):
        move(f"{year}1231")
        bad = set()
        opening = raw.begin.get(year + 1, Counter())
        for key in set(positions) | set(raw.end[year]) | set(opening):
            if key in blocked:
                continue
            balance = sum(buy.qty - used for buy, used in positions[key])
            # IBKR 只有上年期末快照，不能把它复制成独立期初证明。
            if balance != raw.end[year][key] or (year != raw.ibkr_prior_year and balance != opening[key]):
                bad.add(key)
        blocked.update(bad)
        return len(bad)

    for trade in sorted(raw.trades, key=lambda t: (t.time, t.row)):
        current = int(trade.time[:4])
        if not prior <= current <= raw.year:
            raise ValueError("成交年份超出核验范围")
        # 年报有持仓但无成交时，仍要核对该年期末及下一年期初。
        while prior < current:
            boundary_gaps += reconcile(prior)
            prior += 1
        move(trade.time.replace("-", "")[:8])
        key = trade.key
        if key in blocked:
            continue
        queue = positions[key]
        if trade.side == "BUY":
            queue.append((trade, D(0)))
            continue
        if sum(b.qty - used for b, used in queue) < trade.qty:
            blocked.add(key)
            missing += 1
            continue
        sold = D(0)
        accumulated_gain = D(0)
        while sold < trade.qty:
            buy, used = queue.popleft()
            qty = min(trade.qty - sold, buy.qty - used)
            if used + qty < buy.qty:
                queue.appendleft((buy, used + qty))
            costs = []
            for index, total in enumerate((buy.gross + buy.fee, buy.fee)):
                base = ledger[key][index]
                costs.append(cents(base + total * (used + qty) / buy.qty) - cents(base + total * used / buy.qty))
                if used + qty == buy.qty:
                    ledger[key][index] += total
            revenue, fee = (cents(value * (sold + qty) / trade.qty) - cents(value * sold / trade.qty)
                            for value in (trade.gross, trade.fee))
            sold += qty
            if int(trade.time[:4]) != raw.year:
                continue
            gain = revenue - fee - costs[0]
            rate = rates[key[1]]
            cny = cents((accumulated_gain + gain) * rate) - cents(accumulated_gain * rate)
            accumulated_gain += gain
            cross += int(int(buy.time[:4]) < raw.year)
            matches.append((buy.id, trade.id, buy.day, trade.day, *key, qty, *costs, revenue, fee, gain, cny))
    while prior < raw.year:
        boundary_gaps += reconcile(prior)
        prior += 1
    move("99999999")
    lots = []
    for key, queue in positions.items():
        if key in blocked:
            continue
        for buy, used in queue:
            qty = buy.qty - used
            lots.append((buy.id, buy.day, *key, qty, buy.gross * qty / buy.qty, buy.fee * qty / buy.qty))
    # 已清仓证券不在期末表。核对时不能向原件持仓集合补写零数量记录。
    qty_difference = sum(sum(t.qty - u for t, u in positions.get(k, ())) != raw.closing.get(k, 0)
                         for k in set(raw.closing) | set(positions) if k not in blocked)
    return matches, lots, cross, missing, qty_difference, boundary_gaps


def position_differences(raw, lots):
    # 原币逐证券核对，不允许不同证券的成本差额互相抵消。
    quantities, costs = Counter(), Counter()
    for _, _, account, currency, instrument, market, qty, gross, fee in lots:
        key = account, currency, instrument, market
        quantities[key] += qty
        costs[key] += gross + fee
    errors = Counter()
    for key in set(quantities) | set(raw.position_values) | set(raw.closing):
        if key not in raw.position_values or key not in quantities or key not in raw.closing:
            errors["coverage"] += 1
            continue
        qty = raw.closing[key]
        basis, price, value, unrealized = raw.position_values[key]
        if quantities[key] != qty:
            errors["quantity"] += 1
        for label, difference in (("basis", costs[key] - basis), ("value", qty * price - value),
                                  ("unrealized", value - basis - unrealized)):
            if abs(difference) > D(".02"):
                errors[label] += 1
    return dict(errors)


def ibkr_reconciliations(raw, trades, matches):
    # 只比对本期。现金用原件的两腿、佣金和收支重算，不能由期末倒推净变动。
    start, end = (date.fromisoformat(day).isoformat() for day in raw.periods[-1])
    cash = []
    for cur, opening in raw.cash_open.items():
        movement = raw.cash[cur]
        calculated = opening + movement
        reported = raw.cash_close[cur]
        diff = calculated - reported
        cash.append((raw.account, cur, start, end, opening, movement, calculated, reported, diff,
                     "一致" if abs(diff) <= D(".02") else "存在差异"))

    # 按卖出编号汇总原币收益。即使券商报告零损益，缺少匹配数量也不能按零成本通过。
    sold, gains = Counter(), Counter()
    for match in matches:
        sale, qty, gain = match[1], match[-7], match[-2]
        sold[sale] += qty
        gains[sale] += gain
    pnl = []
    for trade in trades:
        if trade.side != "SELL":
            continue
        reported = raw.reported[trade.id]
        complete = sold[trade.id] == trade.qty
        gain = gains[trade.id] if complete else None
        diff = gain - reported if complete else None
        status = "成本不完整" if not complete else ("一致" if abs(diff) <= D(".02") else "存在差异")
        pnl.append((trade.key[0], trade.key[1], trade.id, gain, reported, diff, status))
    return cash, pnl


def compare(raw, actual):
    data = actual["Details"]
    rates = {r["Currency"]: r["Value"] for r in data["Rates"]}
    matches, lots, cross, missing, position_diff, gaps = fifo(raw, rates)
    diffs = {}
    def check(label, expected, observed):
        left, right = Counter(expected), Counter(observed)
        if left != right:
            diffs[label] = [(left-right).total(), (right-left).total()]

    trades = [t for t in raw.trades if int(t.time[:4]) == raw.year]
    check("trades", [t.fields() for t in trades + raw.fx],
          [tuple(row[k] for k in ("Id", "TradeDate", "Account", "Currency", "Instrument", "Market", "Side", "Quantity", "Gross", "Fee", "Net"))
           for row in data["Trades"]])
    if actual["Broker"] == "IBKR" and (not raw.balances or raw.cash.keys() != raw.balances.keys()
            or any(abs(raw.cash[cur] - balance) > D(".02") for cur, balance in raw.balances.items())):
        diffs["cash"] = True
    check("matches", matches, [tuple(row[k] for k in (
        "Buy", "Sell", "BuyDate", "SellDate", "Account", "Currency", "Instrument", "Market", "Quantity", "Cost", "BuyFee", "Revenue", "SellFee", "Gain", "GainCny"))
        for row in data["Matches"]])
    # 期末剩余本金及买费保留至小数点后 12 位比较，分位金额严格相等。
    def lot_key(row):
        return *row[:-2], round(row[-2], 12), round(row[-1], 12)
    check("lots", [lot_key(row) for row in lots], [lot_key(tuple(row[k] for k in (
        "Buy", "BuyDate", "Account", "Currency", "Instrument", "Market", "Quantity", "Cost", "Fee"))) for row in data["Lots"]])
    income = [(cur, div, interest) for cur, div, interest in raw.income if div or interest]
    ibkr = actual["Broker"] == "IBKR"
    expected_income = ([(raw.year, raw.account, *item) for item in income] if ibkr
                       else list(raw.futu_income_rows()))
    pdf = not ibkr and None in raw.income_sources
    if pdf and (not {"INCOME_ACCOUNT_UNCONFIRMED", "INCOME_YEAR_UNCONFIRMED"}.issubset(actual["Issues"])
                or any(not r["Account"].startswith("FUTU:INCOME:") for r in data["Income"])):
        diffs["incomeScope"] = True
    check("income", expected_income,
          [(r["Year"], None if pdf else r["Account"], r["Currency"], r["Dividend"], r["Interest"])
           for r in data["Income"]])
    check("withholding", [(raw.year, *k, v) for k, v in raw.paid.items()],
          [(r["Year"], r["Account"], r["Currency"], r["Amount"]) for r in data["Withholding"]])
    paid = Counter()
    for (_, cur), value in raw.paid.items():
        paid[cur] += value
    dividend = sum(cents(div * rates[cur]) for cur, div, _ in income)
    interest = sum(cents(value * rates[cur]) for cur, _, value in income)
    gain = sum(row[-1] for row in matches)
    income_tax = cents((dividend + interest) / D(5))
    gain_tax = cents(max(gain, 0) / D(5))
    credit = max(0, min(income_tax, sum(cents(v * rates[c]) for c, v in paid.items())))
    expected = (dividend, interest, gain, income_tax, gain_tax, credit, max(0, income_tax - credit) + gain_tax)
    for field, amount in zip(("DividendCny", "InterestCny", "GainCny", "DividendInterestTax", "GainTax",
                              "ForeignCredit", "SupplementTax"), expected):
        if amount != actual["Summary"][field]:
            diffs[field] = True
    if any((actual["Complete"], data["CanCarry"])) or any(v is not None for v in (
            data["Estimated"], actual["EstimatedTopUpCny"], actual["Summary"]["EstimatedTopUpCny"])):
        diffs["eligibility"] = True
    pnl_diff = 0
    if ibkr:
        if errors := position_differences(raw, lots):
            diffs["brokerPositions"] = errors
        cash_rows, pnl_rows = ibkr_reconciliations(raw, trades, matches)
        check("cashRows", cash_rows, [tuple(r[k] for k in ("Account", "Currency", "Start", "End", "Starting",
              "Movement", "CalculatedEnding", "ReportedEnding", "Difference", "Status")) for r in actual["Cash"]])
        check("pnlRows", pnl_rows, [tuple(r[k] for k in ("Account", "Currency", "TradeId", "Calculated",
              "Reported", "Difference", "Status")) for r in actual["Pnl"]])
        pnl_diff = sum(row[-1] != "一致" for row in pnl_rows)
    net_diff = sum(abs(t.net - ((-t.gross if t.side == "BUY" else t.gross) - t.fee)) > D(".02") for t in trades)
    if cross != actual["splitMatches"]:
        diffs["annualSplit"] = True
    if actual["Broker"] == "IBKR" and len(raw.periods) > 1:
        if gaps or missing or position_diff:
            diffs["inventory"] = True
        if "INCOMPLETE_PERIOD" not in actual["Issues"] or "MISSING_COST" in actual["Issues"]:
            diffs["partialPeriod"] = True
        if raw.in_lieu_count and "UNSUPPORTED_CASH" not in actual["Issues"]:
            diffs["unclassifiedCash"] = True
    if pnl_diff or net_diff:
        diffs["brokerAmounts"] = True
    return dict(periods=raw.periods, trades=len(trades), fx=len(raw.fx), cashCurrencies=sorted(raw.balances),
                matches=len(matches), lots=len(lots), crossYear=cross,
                incomeRows=len(income), futuMappedRows=0 if ibkr or pdf else len(expected_income),
                taxGroups=len(raw.paid), inLieuRows=raw.in_lieu_count, currencies=sorted(rates),
                splitMatches=actual["splitMatches"], boundaryGaps=gaps, unconfirmedRates=[r["Currency"] for r in data["Rates"] if not r["SourceConfirmed"]],
                provisionalRates=[r["Currency"] for r in data["Rates"] if r["Provisional"]],
                ratesConfirmed=all(r["SourceConfirmed"] and not r["Provisional"] for r in data["Rates"]),
                brokerPositions=len(raw.position_values), brokerPnlCount=len(raw.reported), brokerPnlDifferences=pnl_diff, netDifferences=net_diff,
                positionDifferences=position_diff, missingInventory=missing, differences=diffs, issues=actual["Issues"])


def futu_files(folder, year):
    files = [f for f in folder.glob(f"{year}*") if f.is_file() and f.suffix.lower() in (".xlsx", ".pdf")]
    activity = [f for f in files if f.name.startswith(f"{year}_") and f.suffix.lower() == ".xlsx"]
    if len(activity) != 1 or len(files) != 2 or files[0].samefile(files[1]):
        raise ValueError("年度活动与收入原件须分别唯一且不能重复")
    return activity[0], next(f for f in files if f != activity[0])


def main(root, dll, output, include_2026=False):
    futu = root / "FUTU"
    activity, incomes = {}, {}
    for year in range(2021, 2026):
        activity[year], incomes[year] = futu_files(futu, year)
    requests, samples, fingerprints = [], [], {}
    for year in range(2021, 2026):
        for broker, start in [("FUTU", year)] + ([("FUTU", 2021)] if year > 2021 else []) + (
                [("IBKR", year)] if year == 2025 else []):
            raw = Statement(year)
            if broker == "IBKR":
                files = [root / "IBKR" / "IBKR_2025.xml"]
            else:
                files = [incomes[year]] + [activity[y] for y in range(start, year + 1)]
            for path in files:
                fingerprints.setdefault(path, digest(path))
            if broker == "IBKR":
                raw.ibkr(files[0])
            else:
                raw.income_report(files[0])
                for path in files[1:]:
                    raw.futu(path)
            requests.append(dict(Broker=broker, Year=year, Files=list(map(str, files))))
            samples.append((f"{broker}-{start}-{year}", raw))
    if include_2026:
        files = [root / "IBKR" / f"IBKR_{year}.xml" for year in (2025, 2026)]
        fingerprints[files[1]] = digest(files[1])
        prior, current = Statement(2025), Statement(2026)
        prior.ibkr(files[0])
        current.ibkr(files[1])
        current.prepend_ibkr(prior)
        requests.append(dict(Broker="IBKR", Year=2026, Files=list(map(str, files))))
        samples.append(("IBKR-2025-2026", current))
    run = subprocess.run(["dotnet", str(dll), "--private-real-pipe"], input=json.dumps(requests).encode(),
                         capture_output=True, timeout=300)
    if run.returncode:
        raise RuntimeError("私有计算进程失败")
    results = {}
    for (label, raw), line in zip(samples, run.stdout.splitlines(), strict=True):
        actual = json.loads(line, parse_float=D)
        if actual["Year"] != raw.year or not label.startswith(actual["Broker"]):
            raise ValueError("年度或来源顺序异常")
        results[label] = compare(raw, actual)
        print(label, results[label]["matches"], results[label]["crossYear"], results[label]["differences"])
    if any(digest(f) != fingerprint for f, fingerprint in fingerprints.items()):
        raise ValueError("验收期间原件发生变化")
    report = dict(originalsUnchanged=True, originals=list(fingerprints.values()), results=results,
                  independentRates=False, ownerApproved=False, releaseApproved=False)
    if output.suffix.lower() != ".json" or output.resolve().is_relative_to(root.resolve()):
        raise ValueError("报告应为样本目录之外的 JSON 文件")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, indent=2), encoding="utf-8")
    return int(any(r["differences"] for r in results.values()))


if __name__ == "__main__":
    if len(sys.argv) < 4 or sys.argv[4:] not in ([], ["--ibkr-2026"]):
        sys.exit("用法: private_amounts.py <Sample目录> <Verification.dll> <私有报告.json> [--ibkr-2026]")
    try:
        status = main(*(Path(p) for p in sys.argv[1:4]), include_2026=len(sys.argv) == 5)
    except Exception as error:
        # 解析异常可能包含原文件名、账号及金额，不回显输入。
        sys.exit(f"真实样本核对中止，未生成有效新报告 ({type(error).__name__})")
    sys.exit(status)
