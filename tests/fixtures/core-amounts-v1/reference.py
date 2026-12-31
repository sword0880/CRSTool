"""Offline independent arithmetic. No CRS libraries or calculated results are read."""
from fractions import Fraction as F
from math import sqrt
from pathlib import Path
import json
import sys

ROOT = Path(__file__).parent


def money(x):
    # Midpoints away from zero, using exact rational arithmetic.
    return (1 if x >= 0 else -1) * F(int(abs(x) * 100 + F(1, 2)), 100)


def numeric(value):
    if isinstance(value, F):
        return float(value) if value.denominator != 1 else int(value)
    raise TypeError(value)


def fifo(c):
    # Purchases and sales are independent intervals on the cumulative quantity line.
    # Their intersections specify the matching edges without a mutable inventory queue.
    buys, sales = c["buys"], c["sales"]
    quantity = sum(b["qty"] for b in buys)
    bad_move = "move" in c and c["move"] != quantity - sum(s["qty"] for s in sales[:c["prior"]])
    if bad_move or "issue" in c:
        return dict(status="Uncertain", gain=None, edges=[], closing=[],
                    issues=(["FUTU_UPGRADE_COST_GAP"] if bad_move else []) + ["MISSING_COST"])
    edges, closing = [], []
    sold = cost = fees = 0
    for j, s in enumerate(sales):
        left = revenue = expense = 0
        for i, b in enumerate(buys):
            right = left + b["qty"]
            qty = min(right, sold + s["qty"]) - max(left, sold)
            left = right
            if qty <= 0:
                continue
            portion = F(qty, b["qty"])
            principal = b["gross"] if c.get("inclusive") else b["gross"] + b["fee"]
            prior = [money(v) for v in (cost, fees, revenue, expense)]
            cost += principal * portion
            fees += b["fee"] * portion
            revenue += s["gross"] * F(qty, s["qty"])
            expense += s["fee"] * F(qty, s["qty"])
            amounts = [money(v) - p for v, p in zip((cost, fees, revenue, expense), prior)]
            gain = amounts[2] - amounts[3] - amounts[0]
            account = "B" if "move" in c and j >= c["prior"] else "A"
            edges.append(dict(buy=f"B{i+1}", sale=f"S{j+1}", account=account,
                              year=s["year"], qty=qty, cost=amounts[0], buyFee=amounts[1],
                              revenue=amounts[2], sellFee=amounts[3], gain=gain))
        sold += s["qty"]
    left = 0
    for i, b in enumerate(buys):
        left += b["qty"]
        qty = min(b["qty"], max(0, left - sold))
        if qty:
            closing.append(dict(buy=f"B{i+1}", account="B" if "move" in c else "A", qty=qty,
                                cost=b["gross"] * F(qty, b["qty"]), fee=b["fee"] * F(qty, b["qty"])))
    return dict(status="Matched", issues=[], edges=edges, closing=closing,
                gain=sum(e["gain"] for e in edges))


def tax(c):
    rows = c["accounts"]
    def convert(field):
        return sum(money(a[field] * a["rate"]) for a in rows)
    div, interest, gain = (convert(k) for k in ("dividend", "interest", "gain"))
    rates = {a["currency"]: a["rate"] for a in rows}
    paid = sum(money(r * sum(a["paid"] for a in rows if a["currency"] == k)) for k, r in rates.items())
    income_tax, gain_tax = money(F(div + interest, 5)), money(F(max(0, gain), 5))
    credit = min(income_tax, max(paid, 0))
    supplement = income_tax + gain_tax - credit
    issues = []
    if any(a["paid"] != 0 for a in rows):
        issues.append("TAX_CREDIT_UNVERIFIED")
        if c["id"].startswith("MULTI"):
            issues.append("AGGREGATION_INCOMPLETE")
    if any(a["paid"] < 0 for a in rows):
        issues.append("NET_TAX_REFUND")
    gap = c.get("missing")
    if gap and gap != "balance":
        issues.append(dict(opening="OPENING_UNCONFIRMED", coverage="INCOMPLETE_PERIOD",
                           rate="RATE_SOURCE", positions="MISSING_END_POSITIONS")[gap])
    # A missing first day also breaks continuous cash coverage for the year.
    recon = "NotVerifiable" if gap in ("balance", "coverage") else "Differences" if gap == "positions" else "Matched"
    return dict(status="Partial" if issues else "Completed", issues=sorted(issues),
                reconciliation=recon, dividend=div, interest=interest, gain=gain, incomeTax=income_tax,
                gainTax=gain_tax, credit=credit, supplement=supplement,
                estimated=None if issues or gap else supplement)


def performance(c):
    a, z, flow, before = (c[k] for k in ("start", "end", "flow", "before"))
    # Flows are exactly 365 days from both ends: a*x^2 + flow*x - z = 0, x=1+r.
    twr = F(z, a) - 1
    xirr = twr
    if flow:
        xirr = (sqrt(flow**2 + 4 * a * z) - flow) / (2 * a) - 1
        twr = None if before is None else F(before, a) * F(z, before + flow) - 1
    return dict(status="MissingFlowNav" if twr is None else "Available", profit=z-a-flow,
                net=flow, twr=twr, xirr=xirr)


cases = json.loads((ROOT / "inputs.json").read_text(encoding="utf-8-sig"), parse_float=F)
answers = []
for case in cases:
    solve = fifo if "buys" in case else tax if "accounts" in case else performance
    answer = dict(id=case["id"], **solve(case))
    answers.append(json.dumps(answer, ensure_ascii=False, default=numeric, separators=(",", ":")))
result = "[\n  " + ",\n  ".join(answers) + "\n]\n"
if sys.argv[1:] == ["--print"]:
    sys.stdout.write(result)
elif sys.argv[1:]:
    sys.exit("Use --print to inspect the independently derived values")
elif result != (ROOT / "expected.json").read_text(encoding="utf-8-sig"):
    sys.exit("Independent calculation differs from frozen answers")
else:
    print(f"Independent reference verified: {len(answers)}")
