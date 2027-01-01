"""Synthetic statements only. Run alongside private_amounts.py with the same dependencies."""
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from private_amounts import Statement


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
