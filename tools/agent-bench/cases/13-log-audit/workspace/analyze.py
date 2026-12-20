#!/usr/bin/env python3
"""Starter script: aggregate JSONL gateway logs."""
from __future__ import annotations

import json
import sys
from pathlib import Path


def summarize(log_dir: Path) -> dict[str, object]:
    records = []
    for path in sorted(log_dir.glob("*.log")):
        for line in path.read_text(encoding="utf-8").splitlines():
            if not line.strip():
                continue
            records.append(json.loads(line))
    failed = [r for r in records if r.get("status", 0) >= 400]
    return {
        "total_requests": len(records),
        "failed_requests": len(failed),
        "retried_requests": 0,
        "skipped_lines": 0,
        "top_failure_tenant": None,
        "error_breakdown": {},
        "slowest_success": None,
        "first_failure_utc": None,
    }


def main(argv: list[str] | None = None) -> int:
    args = sys.argv[1:] if argv is None else argv
    if len(args) != 2:
        print("usage: python3 analyze.py <log_dir> <output.json>", file=sys.stderr)
        return 2
    log_dir = Path(args[0])
    if not log_dir.is_dir():
        print(f"log directory not found: {log_dir}", file=sys.stderr)
        return 2
    summary = summarize(log_dir)
    Path(args[1]).write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
