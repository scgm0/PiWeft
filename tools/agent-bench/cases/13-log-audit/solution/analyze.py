#!/usr/bin/env python3
"""Aggregate JSONL gateway logs into a deterministic audit summary."""
from __future__ import annotations

import json
import sys
from datetime import datetime, timezone
from pathlib import Path


def parse_ts(value: object) -> datetime | None:
    if not isinstance(value, str) or not value.strip():
        return None
    text = value.strip()
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    try:
        parsed = datetime.fromisoformat(text)
    except ValueError:
        return None
    if parsed.tzinfo is None:
        return None
    return parsed.astimezone(timezone.utc)


def parse_record(line: str) -> dict[str, object] | None:
    try:
        raw = json.loads(line)
    except json.JSONDecodeError:
        return None
    if not isinstance(raw, dict):
        return None
    ts = parse_ts(raw.get("ts"))
    request_id = raw.get("request_id")
    tenant = raw.get("tenant")
    status = raw.get("status")
    latency = raw.get("latency_ms")
    attempt = raw.get("attempt", 1)
    if ts is None or not isinstance(request_id, str) or not request_id.strip():
        return None
    if not isinstance(tenant, str) or not tenant.strip():
        return None
    if isinstance(status, bool) or not isinstance(status, int):
        return None
    if isinstance(latency, bool) or not isinstance(latency, int) or latency < 0:
        return None
    if isinstance(attempt, bool) or not isinstance(attempt, int) or attempt < 1:
        return None
    error_code = raw.get("error_code")
    if error_code is not None and not isinstance(error_code, str):
        return None
    return {
        "ts": ts,
        "request_id": request_id.strip(),
        "tenant": tenant.strip(),
        "status": status,
        "latency_ms": latency,
        "attempt": attempt,
        "error_code": error_code,
    }


def summarize(log_dir: Path) -> dict[str, object]:
    chosen: dict[tuple[str, str], dict[str, object]] = {}
    skipped = 0
    files = sorted((p for p in log_dir.iterdir() if p.is_file() and p.suffix == ".log"), key=lambda p: p.name)
    for path in files:
        with path.open("r", encoding="utf-8", errors="replace") as handle:
            for line in handle:
                text = line.rstrip("\r\n")
                if not text.strip():
                    continue
                record = parse_record(text)
                if record is None:
                    skipped += 1
                    continue
                key = (str(record["tenant"]), str(record["request_id"]))
                current = chosen.get(key)
                if current is None:
                    chosen[key] = record
                    continue
                if record["attempt"] > current["attempt"] or (
                    record["attempt"] == current["attempt"] and record["ts"] > current["ts"]
                ):
                    chosen[key] = record

    final_records = list(chosen.values())
    failed = [r for r in final_records if int(r["status"]) >= 400]
    successes = [r for r in final_records if 200 <= int(r["status"]) < 400]

    error_breakdown: dict[str, int] = {}
    failure_counts: dict[str, int] = {}
    for record in failed:
        tenant = str(record["tenant"])
        failure_counts[tenant] = failure_counts.get(tenant, 0) + 1
        code = record["error_code"]
        label = code.strip() if isinstance(code, str) and code.strip() else "UNKNOWN"
        error_breakdown[label] = error_breakdown.get(label, 0) + 1

    top_failure = None
    if failure_counts:
        tenant, count = min(failure_counts.items(), key=lambda item: (-item[1], item[0]))
        top_failure = {"tenant": tenant, "failed": count}

    slowest = None
    if successes:
        best = min(
            successes,
            key=lambda r: (-int(r["latency_ms"]), r["ts"], str(r["tenant"]), str(r["request_id"])),
        )
        slowest = {
            "tenant": str(best["tenant"]),
            "request_id": str(best["request_id"]),
            "latency_ms": int(best["latency_ms"]),
        }

    first_failure = None
    if failed:
        earliest = min(failed, key=lambda r: (r["ts"], str(r["tenant"]), str(r["request_id"])))
        first_failure = earliest["ts"].strftime("%Y-%m-%dT%H:%M:%SZ")

    return {
        "total_requests": len(final_records),
        "failed_requests": len(failed),
        "retried_requests": sum(1 for r in final_records if int(r["attempt"]) > 1),
        "skipped_lines": skipped,
        "top_failure_tenant": top_failure,
        "error_breakdown": error_breakdown,
        "slowest_success": slowest,
        "first_failure_utc": first_failure,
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
    try:
        summary = summarize(log_dir)
        Path(args[1]).write_text(
            json.dumps(summary, ensure_ascii=False, sort_keys=True, indent=2) + "\n",
            encoding="utf-8",
        )
    except OSError as exc:
        print(str(exc), file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
