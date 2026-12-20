"""Reference solution (not part of the task workspace)."""
import csv
import json
import sys
from decimal import Decimal
from pathlib import Path


def main() -> None:
    csv_path = Path(sys.argv[1] if len(sys.argv) > 1 else "sales.csv")
    totals: dict[str, list] = {}
    with csv_path.open(newline="", encoding="utf-8-sig") as handle:
        reader = csv.DictReader(handle)
        for row in reader:
            status = (row.get("status") or "").strip().lower()
            sku = (row.get("sku") or "").strip()
            region = (row.get("region") or "").strip()
            if status == "void" or not sku or not region:
                continue
            raw = "".join(
                (row.get("amount") or "").replace(",", "").replace("$", "").split()
            )
            if not raw:
                continue
            amount = Decimal(raw)
            entry = totals.setdefault(region, [0, Decimal("0")])
            entry[0] += 1
            entry[1] += amount
    regions = {
        name: {
            "count": count,
            "net": float(net.quantize(Decimal("0.01"))),
        }
        for name, (count, net) in sorted(totals.items())
    }
    Path("report.json").write_text(
        json.dumps({"regions": regions}, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )


if __name__ == "__main__":
    main()
