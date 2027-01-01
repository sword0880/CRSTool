"""Synthetic statements only. Run alongside private_amounts.py with the same dependencies."""
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from private_amounts import D, Statement, Trade, fifo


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
