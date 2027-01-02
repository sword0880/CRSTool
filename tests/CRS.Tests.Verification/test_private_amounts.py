"""Synthetic statements only. Run alongside private_amounts.py with the same dependencies."""
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from tempfile import TemporaryDirectory

from private_amounts import D, Statement, Trade, fifo, futu_files, compare, ibkr_reconciliations, position_differences


class FutuIncomeScope(unittest.TestCase):
    def setUp(self):
        self.raw = Statement(2024)
        self.raw.periods = [["20240101", "20241231"]]
        self.raw.income = [("USD", D(5), D(0))]
        self.raw.income_sources = [("1", "证券")]
        self.raw.current_accounts["1", "证券"].add("FUTU:12345")
        self.row = dict(Account="FUTU:12345", Year=2024, Currency="USD", Dividend=5, Interest=0)
        self.actual = dict(Broker="FUTU", Issues=[], Complete=False, splitMatches=0, EstimatedTopUpCny=None,
                           Details=dict(Trades=[], Matches=[], Lots=[], Income=[self.row], Withholding=[],
                                        Rates=[dict(Currency="USD", Value=1, SourceConfirmed=True, Provisional=False)],
                                        Estimated=None, CanCarry=False),
                           Summary=dict(DividendCny=5, InterestCny=0, GainCny=0, DividendInterestTax=1,
                                        GainTax=0, ForeignCredit=0, SupplementTax=1, EstimatedTopUpCny=None))

    def differences(self):
        return compare(self.raw, self.actual)["differences"]

    def test_equal_amount_wrong_account(self):
        self.assertEqual(self.differences(), {})
        self.row["Account"] = "FUTU:54321"
        self.assertIn("income", self.differences())

    def test_missing_different_owner_or_ambiguous(self):
        self.raw.accounts.add("FUTU:12345")  # 历史账户集合不能代替本年证据
        for source in [("2", "证券"), ("1", "其他")]:
            with patch.object(self.raw, "income_sources", [source]), self.assertRaises(ValueError):
                self.differences()
        self.raw.current_accounts["1", "证券"].add("FUTU:54321")
        with self.assertRaises(ValueError):
            self.differences()

    def test_workbook_owner_and_embedded_suffix(self):
        raw = Statement(2024)
        income = Mock()
        income.worksheets = [None, Mock(values=[
            ("牛牛号", "年份", "账户名称", "全年股息", "全年利息", "全年其他收入", "币种"),
            ("1", 2024, "證券", 5, 0, 0, "USD")])]
        with patch("private_amounts.openpyxl.load_workbook", return_value=income):
            raw.income_report(Path("income.xlsx"))
        for owner, suffix, valid in [(1, "2345", True), (2, "2345", False), (1, "9876", False)]:
            book = Mock()
            book.worksheets = [Mock(title=name, values=[()]) for name in
                               ("账户信息", "持仓总览", "", "交易流水", "资产进出", "资金进出")]
            book.worksheets[0].values = [("姓名", "牛牛号", "账户号码", "账户名称", "年份"),
                                         ("示例", owner, "12345", f"证（{suffix}）券", 2024)]
            sample = Statement(2024)
            sample.income, sample.income_sources = raw.income, raw.income_sources
            with patch("private_amounts.openpyxl.load_workbook", return_value=book), patch(
                    "private_amounts.digest", return_value="synthetic"):
                sample.futu(Path("2024.xlsx"))
            if valid:
                self.assertEqual(list(sample.futu_income_rows()), [(2024, "FUTU:12345", "USD", 5, 0)])
            else:
                with self.assertRaises(ValueError):
                    list(sample.futu_income_rows())

    def test_pdf_requires_both_warnings_and_separate_account(self):
        self.raw.income_sources = [None]
        warnings = ["INCOME_ACCOUNT_UNCONFIRMED", "INCOME_YEAR_UNCONFIRMED"]
        self.actual["Issues"] = warnings
        self.assertIn("incomeScope", self.differences())
        self.row["Account"] = "FUTU:INCOME:1:DEMO"
        self.assertEqual(self.differences(), {})
        for warning in warnings:
            self.actual["Issues"] = [warning]
            self.assertIn("incomeScope", self.differences())


class AnnualBoundary(unittest.TestCase):
    def setUp(self):
        self.old, self.current = Statement(2025), Statement(2026)
        self.old.account = self.current.account = "DEMO"
        self.old.periods = [["20250617", "20251231"]]
        self.current.periods = [["20260101", "20261009"]]
        self.old.cash_close = {"USD": D(7)}
        self.current.cash_open = {"USD": D(7)}
        self.key = ("DEMO", "USD", "1", "")
        self.old.trades = [Trade("1", self.key, "20251101", 0, "BUY", D(1), D(9), D(1), D(-10))]
        self.old.closing[self.key] = D(1)
        self.current.trades = [Trade("2", self.key, "20260102", 0, "SELL", D(1), D(15), D(1), D(14))]

    def test_history_without_duplicate_cash_or_income(self):
        self.old.income.append(("USD", D(1), D(0)))
        self.old.cash["USD"] = D(7)
        self.current.prepend_ibkr(self.old)
        matches, lots, cross, missing, positions, gaps = fifo(self.current, {"USD": D(7)})
        self.assertEqual((matches[0][-2], lots, cross, missing, positions, gaps), (4, [], 1, 0, 0, 0))
        self.assertFalse(self.current.income or self.current.cash or self.current.begin)
        with self.assertRaises(ValueError):
            self.current.prepend_ibkr(self.old)

    def test_wrong_closing_quantity_blocks_cross_year_cost(self):
        self.old.closing[self.key] = D(2)
        self.current.prepend_ibkr(self.old)
        matches, _, cross, _, _, gaps = fifo(self.current, {"USD": D(7)})
        self.assertEqual((matches, cross, gaps), ([], 0, 1))

    def test_mismatched_sources(self):
        for field, value in (("account", "OTHER"), ("periods", [["20260102", "20261009"]]),
                             ("cash_open", {"USD": D(8)}), ("cash_open", {})):
            with patch.object(self.current, field, value), self.assertRaises(ValueError):
                self.current.prepend_ibkr(self.old)


class FutuInventory(unittest.TestCase):
    def setUp(self):
        self.raw = Statement(2025)
        self.raw.periods = [[f"{year}0101", f"{year}1231"] for year in range(2023, 2026)]
        self.old = ("FUTU:A", "USD", "ABC", "US")
        self.new = ("FUTU:B", "USD", "ABC", "US")
        self.raw.trades = [Trade("A", self.old, "20231201", 1, "BUY", D(1), D(9), D(1), D(-10))]
        for year in (2023, 2024):
            self.raw.end[year][self.old] = self.raw.begin[year + 1][self.old] = D(1)

    def test_quiet_year_mismatch_blocks_future_sale(self):
        self.raw.trades.append(Trade("B", self.old, "20250103", 2, "SELL", D(1), D(15), D(1), D(14)))
        result = fifo(self.raw, {"USD": D(7)})
        self.assertEqual((len(result[0]), result[2], result[-1]), (1, 1, 0))
        self.raw.end[2024][self.old] = D(2)
        matches, _, cross, _, _, gaps = fifo(self.raw, {"USD": D(7)})
        self.assertEqual((matches, cross, gaps), ([], 0, 1))

    def test_no_trade_after_last_boundary(self):
        self.raw.begin[2025][self.old] = D(2)
        _, lots, _, _, _, gaps = fifo(self.raw, {})
        self.assertEqual((lots, gaps), ([], 1))

    def test_missing_year_is_not_a_zero_balance(self):
        del self.raw.periods[1]
        with self.assertRaises(ValueError):
            fifo(self.raw, {})

    def test_upgrade_and_same_day_trade(self):
        self.raw.account_labels = ["A", "B"]
        self.raw.income_labels = {"A", "B"}
        self.raw.movements = [("20250102", self.old, "Out", "资产进出", D(1)),
                              ("20250102", self.new, "In", "账户升级", D(1))]
        sell = Trade("B", self.new, "20250103", 2, "SELL", D(1), D(15), D(1), D(14))
        self.raw.trades.append(sell)
        matches = fifo(self.raw, {"USD": D(7)})[0]
        self.assertEqual(matches, [("A", "B", "2023-12-01", "2025-01-03", *self.new, 1, 10, 1, 15, 1, 4, 28)])
        with patch.object(sell, "time", "20250102"):
            self.assertEqual(fifo(self.raw, {"USD": D(7)})[0], [])


class EvidenceScope(unittest.TestCase):
    def test_ambiguous_year(self):
        with TemporaryDirectory() as temp:
            folder = Path(temp)
            activity, income = folder / "2025_activity.xlsx", folder / "2025-income.pdf"
            activity.touch()
            with self.assertRaises(ValueError):
                futu_files(folder, 2025)
            income.touch()
            self.assertEqual(futu_files(folder, 2025), (activity, income))
            for extra in ("2025_copy.xlsx", "2025-income-copy.pdf"):
                (folder / extra).touch()
                with self.assertRaises(ValueError):
                    futu_files(folder, 2025)
                (folder / extra).unlink()

    def test_wrong_dates_or_income_scope_with_identical_amounts(self):
        raw = Statement(2025)
        raw.account = "DEMO"
        raw.periods = [["20250101", "20251231"]]
        key = (raw.account, "USD", "1", "")
        raw.trades = [Trade("A", key, "2025-01-01 23:52:00", 1, "BUY", D(1), D(9), D(1), D(-10))]
        raw.closing[key] = D(1)
        raw.position_values[key] = (D(10), D(12), D(12), D(2))
        raw.income = [("USD", D(5), D(0))]
        raw.paid[raw.account, "USD"] = D(1)
        raw.cash["USD"] = raw.balances["USD"] = D(-6)
        raw.cash_open["USD"], raw.cash_close["USD"] = D(10), D(4)
        cash = dict(Account="DEMO", Currency="USD", Start="2025-01-01", End="2025-12-31", Starting=10,
                    Movement=-6, CalculatedEnding=4, ReportedEnding=4, Difference=0, Status="一致")
        detail = dict(Trades=[dict(Id="A", TradeDate="2025-01-01", Account="DEMO", Currency="USD", Instrument="1",
                                   Market="", Side="BUY", Quantity=1, Gross=9, Fee=1, Net=-10)],
                      Matches=[], Lots=[dict(Buy="A", BuyDate="2025-01-01", Account="DEMO", Currency="USD",
                                             Instrument="1", Market="", Quantity=1, Cost=9, Fee=1)],
                      Income=[dict(Account="DEMO", Year=2025, Currency="USD", Dividend=5, Interest=0)],
                      Withholding=[dict(Account="DEMO", Year=2025, Currency="USD", Amount=1)],
                      Rates=[dict(Currency="USD", Value=7, SourceConfirmed=True, Provisional=False)],
                      Estimated=None, CanCarry=False)
        actual = dict(Broker="IBKR", Details=detail, Cash=[cash], Pnl=[], Issues=[],
                      splitMatches=0, Complete=False, EstimatedTopUpCny=None,
                      Summary=dict(DividendCny=35, InterestCny=0, GainCny=0, DividendInterestTax=7, GainTax=0,
                                   ForeignCredit=7, SupplementTax=0, EstimatedTopUpCny=None))
        self.assertEqual(compare(raw, actual)["differences"], {})
        for rows in ([], [cash, cash], [dict(cash, Starting=11, CalculatedEnding=5, ReportedEnding=5)],
                     [dict(cash, Start="2025-01-02")], [dict(cash, Currency="HKD")], [dict(cash, Status="无法核对")]):
            with patch.dict(actual, Cash=rows):
                self.assertIn("cashRows", compare(raw, actual)["differences"])
        for group, field, value in (("Trades", "TradeDate", "2025-01-02"), ("Lots", "BuyDate", "2024-12-31"),
                                    ("Income", "Year", 2024), ("Income", "Account", "OTHER"), ("Withholding", "Year", 2024)):
            with self.subTest(group=group, field=field), patch.dict(detail[group][0], {field: value}):
                self.assertIn(group.lower(), compare(raw, actual)["differences"])


    def test_cost_by_instrument_includes_fees_and_disallows_offsetting_differences(self):
        raw = Statement(2025)
        keys = [("DEMO", "USD", symbol, "") for symbol in ("1", "2")]
        lots = []
        for key in keys:
            raw.closing[key] = D(2)
            raw.position_values[key] = (D(20), D(11), D(22), D(2))
            lots.extend((str(i), "2024-12-31", *key, D(1), D(9), D(1)) for i in range(2))
        self.assertEqual(position_differences(raw, lots), {})
        self.assertEqual(position_differences(raw, lots[:2]), {"coverage": 1})
        for key, delta in zip(keys, (D(".03"), D("-.03"))):
            raw.position_values[key] = (D(20) + delta, D(11), D(22), D(2) - delta)
        self.assertEqual(position_differences(raw, lots), {"basis": 2})
        del raw.position_values[keys[1]]
        raw.position_values[keys[0]] = (D("20.02"), D(11), D(23), D(1))
        self.assertEqual(position_differences(raw, lots), {"coverage": 1, "value": 1, "unrealized": 1})

    def test_pnl_requires_complete_quantity_even_for_zero_profit(self):
        raw = Statement(2025)
        raw.periods = [["20250101", "20251231"]]
        raw.account = "DEMO"
        key = (raw.account, "USD", "1", "")
        sell = Trade("S", key, "20250103", 3, "SELL", D(2), D(20), D(0), D(20))
        raw.trades = [Trade(str(i), key, f"2025010{i}", i, "BUY", D(1), D(10), D(0), D(-10))
                      for i in (1, 2)] + [sell]
        raw.reported["S"] = D(0)
        matches = fifo(raw, {"USD": D(7)})[0]
        self.assertEqual(len(matches), 2)
        self.assertFalse(raw.closing)
        self.assertEqual(position_differences(raw, []), {})
        def rows(subset):
            return ibkr_reconciliations(raw, raw.trades, subset)[1]
        self.assertEqual(rows(matches), [("DEMO", "USD", "S", 0, 0, 0, "一致")])
        for incomplete in ([], matches[:1]):
            self.assertEqual(rows(incomplete), [("DEMO", "USD", "S", None, 0, None, "成本不完整")])
        raw.reported["S"] = D(".02")
        self.assertEqual(rows(matches)[0][-1], "一致")
        raw.reported["S"] = D(".03")
        self.assertEqual(rows(matches)[0][-1], "存在差异")


class IncomeLayout(unittest.TestCase):
    def parse(self, rows):
        with patch("private_amounts.PdfReader") as reader:
            reader.return_value.pages = [Mock(extract_text=Mock(return_value=row)) for row in rows]
            statement = Statement(2025)
            statement.income_report(Path("synthetic.pdf"))
            return statement.income

    def test_columns(self):
        header = "Balance Dividends Interest Gross proceeds Other income\n"
        row = "HKD 1,000.00 HKD 2.00 HKD 3.00 HKD 4.00 HKD 5.00"
        pages = [row, row.replace(" HKD", "\nHKD"), header + row]
        self.assertEqual(self.parse(pages), [("HKD", 2, 3)])
        for changed in (pages[1:], [row + " USD 1", *pages[1:]], [row.replace("2.00", "1.00"), *pages[1:]],
                        [row] * 3, [p.replace("HKD 3", "USD 3") for p in pages]):
            with self.assertRaises(ValueError):
                self.parse(changed)


if __name__ == "__main__":
    unittest.main()
