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
        result = quote_order(payload["cart"], payload["catalog"], promotions=payload.get("promotions", []))
    except Exception as exc:  # noqa: BLE001
        print(str(exc), file=sys.stderr)
        return 2
    print(json.dumps(result, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
