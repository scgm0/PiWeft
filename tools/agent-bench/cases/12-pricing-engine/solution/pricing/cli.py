"""Command line entry point: python3 -m pricing.cli input.json."""
from __future__ import annotations

import json
import sys
from pathlib import Path

from .quote import quote_order


def main(argv: list[str] | None = None) -> int:
    args = sys.argv[1:] if argv is None else argv
    if len(args) != 1:
        print("usage: python3 -m pricing.cli input.json", file=sys.stderr)
        return 2
    try:
        payload = json.loads(Path(args[0]).read_text(encoding="utf-8"))
        if not isinstance(payload, dict):
            raise ValueError("input must be a JSON object")
        result = quote_order(
            payload.get("cart"),
            payload.get("catalog"),
            promotions=payload.get("promotions", []),
            coupon=payload.get("coupon"),
            tax_rate=payload.get("tax_rate", "0"),
            now=payload.get("now"),
        )
    except Exception as exc:  # noqa: BLE001
        print(str(exc), file=sys.stderr)
        return 2
    print(json.dumps(result, ensure_ascii=False, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    sys.exit(main())
