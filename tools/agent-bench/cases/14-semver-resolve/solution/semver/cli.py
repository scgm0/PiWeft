"""Command line entry point: python3 -m semver.cli registry.json requirements.json."""
from __future__ import annotations

import json
import sys
from pathlib import Path

from .resolver import resolve


def main(argv: list[str] | None = None) -> int:
    args = sys.argv[1:] if argv is None else argv
    if len(args) != 2:
        print("usage: python3 -m semver.cli registry.json requirements.json", file=sys.stderr)
        return 2
    try:
        registry = json.loads(Path(args[0]).read_text(encoding="utf-8"))
        requirements = json.loads(Path(args[1]).read_text(encoding="utf-8"))
        result = resolve(requirements, registry)
    except Exception as exc:  # noqa: BLE001
        print(str(exc), file=sys.stderr)
        return 2
    print(json.dumps(result, ensure_ascii=False, sort_keys=True, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    sys.exit(main())
