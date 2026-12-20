#!/usr/bin/env python3
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path


EXPECTED_MAIN = {
    "total_requests": 6657,
    "failed_requests": 1029,
    "retried_requests": 335,
    "skipped_lines": 12,
    "top_failure_tenant": {"tenant": "acme", "failed": 398},
    "error_breakdown": {
        "E_BAD_GATEWAY": 63,
        "E_BAD_REQUEST": 79,
        "E_INTERNAL": 410,
        "E_NOT_FOUND": 42,
        "E_RATE_LIMIT": 35,
        "E_UNAVAILABLE": 214,
        "UNKNOWN": 186,
    },
    "slowest_success": {
        "tenant": "cedar",
        "request_id": "r-slow-2",
        "latency_ms": 9876,
    },
    "first_failure_utc": "2025-05-31T22:00:00Z",
}

HIDDEN_A = "\n".join(
    [
        '{"ts":"2025-06-01T01:00:00+02:00","request_id":" req1 ","tenant":" beta ","status":500,"latency_ms":100,"attempt":1,"error_code":"E1"}',
        '{"ts":"2025-06-01T00:30:00Z","request_id":"req2","tenant":"alpha","status":200,"latency_ms":500}',
        "{not json",
        "",
        "[1,2,3]",
        '{"ts":"2025-06-01T00:00:00Z","request_id":"bad","tenant":"alpha","status":true,"latency_ms":1}',
    ]
) + "\n"

HIDDEN_B = "\n".join(
    [
        '{"ts":"2025-06-01T00:45:00Z","request_id":"req1","tenant":"beta","status":200,"latency_ms":50,"attempt":2}',
        '{"ts":"2025-06-01T01:10:00+05:30","request_id":"req3","tenant":"alpha","status":400,"latency_ms":10,"error_code":"E_BAD"}',
        '{"ts":"2025-06-01T00:20:00Z","request_id":"req4","tenant":"alpha","status":503,"latency_ms":20}',
        '{"ts":"2025-06-01T00:10:00Z","request_id":"req5","tenant":"gamma","status":500,"latency_ms":100,"attempt":1,"error_code":"E_OLD"}',
        '{"ts":"2025-06-01T00:10:00Z","request_id":"req6","tenant":"delta","status":500,"latency_ms":100,"attempt":1,"error_code":"E_FIRST"}',
        '{"ts":"2025-06-01T01:10:00Z","request_id":"req5","tenant":"gamma","status":500,"latency_ms":100,"attempt":1,"error_code":"E_NEW"}',
        '{"ts":"2025-06-01T05:40:00+05:30","request_id":"req6","tenant":"delta","status":500,"latency_ms":100,"attempt":1,"error_code":"E_SECOND"}',
        '{"ts":"2025-06-01T00:00:00Z","request_id":"req7","tenant":"epsilon","status":200,"latency_ms":30,"attempt":3}',
        '{"ts":"2025-06-01T02:00:00Z","request_id":"req7","tenant":"epsilon","status":500,"latency_ms":10,"attempt":1,"error_code":"E_LATE"}',
        '{"ts":"2025-06-01T01:30:00+02:00","request_id":"req8","tenant":"zeta","status":201,"latency_ms":500}',
        '{"ts":"2025-06-01T00:00:00","request_id":"bad2","tenant":"alpha","status":500,"latency_ms":1}',
        '{"ts":"2025-06-01T00:00:00Z","request_id":"bad3","tenant":"alpha","status":500,"latency_ms":-1}',
        '{"ts":"2025-06-01T00:00:00Z","request_id":"bad4","tenant":"alpha","status":500,"latency_ms":1,"attempt":0}',
        '{"ts":"2025-06-01T00:00:00Z","request_id":"bad5","tenant":"  ","status":500,"latency_ms":1}',
        '{"ts":"2025-06-01T00:00:00Z","request_id":"bad6","tenant":"alpha","status":500,"latency_ms":1,"error_code":7}',
        "",
    ]
) + "\n"

EXPECTED_HIDDEN = {
    "total_requests": 8,
    "failed_requests": 4,
    "retried_requests": 2,
    "skipped_lines": 8,
    "top_failure_tenant": {"tenant": "alpha", "failed": 2},
    "error_breakdown": {"E_BAD": 1, "UNKNOWN": 1, "E_NEW": 1, "E_FIRST": 1},
    "slowest_success": {"tenant": "zeta", "request_id": "req8", "latency_ms": 500},
    "first_failure_utc": "2025-05-31T19:40:00Z",
}


def clean_env() -> dict[str, str]:
    env = {k: os.environ[k] for k in ("PATH", "HOME", "LANG", "LC_ALL", "TMPDIR") if k in os.environ}
    env.setdefault("LANG", "C.UTF-8")
    return env


def run_analyze(script: Path, log_dir: Path, output: Path, cwd: Path) -> tuple[int, str, str]:
    proc = subprocess.run(
        [sys.executable, "-I", str(script), str(log_dir), str(output)],
        cwd=str(cwd),
        env=clean_env(),
        capture_output=True,
        text=True,
        timeout=60,
    )
    return proc.returncode, proc.stdout, proc.stderr


def main() -> int:
    workspace = Path(sys.argv[1])
    script = workspace / "analyze.py"
    logs = workspace / "logs"
    summary_path = workspace / "summary.json"
    if not script.is_file():
        print(json.dumps({"passed": False, "detail": "analyze.py 不存在"}, ensure_ascii=False))
        return 1
    if not logs.is_dir():
        print(json.dumps({"passed": False, "detail": "logs 目录不存在"}, ensure_ascii=False))
        return 1
    failures: list[str] = []

    if not summary_path.is_file():
        failures.append("summary.json 不存在")
    else:
        try:
            workspace_summary = json.loads(summary_path.read_text(encoding="utf-8"))
        except Exception as exc:  # noqa: BLE001
            failures.append(f"summary.json 无法解析: {exc!r}")
        else:
            if workspace_summary != EXPECTED_MAIN:
                failures.append(f"summary.json 与主日志期望不符: {workspace_summary!r}")

    with tempfile.TemporaryDirectory(prefix="bench-log-audit-") as tmp:
        tmpdir = Path(tmp)
        out = tmpdir / "main.json"
        try:
            code, _, stderr = run_analyze(script, logs, out, tmpdir)
            if code != 0:
                failures.append(f"主日志运行退出码 {code}: {stderr[:200]}")
            elif not out.is_file():
                failures.append("主日志运行未生成输出文件")
            else:
                result = json.loads(out.read_text(encoding="utf-8"))
                if result != EXPECTED_MAIN:
                    failures.append(f"主日志结果与期望不符: {result!r}")
        except Exception as exc:  # noqa: BLE001
            failures.append(f"主日志运行异常: {exc!r}")

        hidden = tmpdir / "hidden_logs"
        hidden.mkdir()
        (hidden / "a-first.log").write_text(HIDDEN_A, encoding="utf-8")
        (hidden / "b-extra.log").write_text(HIDDEN_B, encoding="utf-8")
        (hidden / "ignored.txt").write_text(
            '{"ts":"2020-01-01T00:00:00Z","request_id":"ignored","tenant":"ghost","status":500,"latency_ms":1}\n',
            encoding="utf-8",
        )
        nested = hidden / "nested"
        nested.mkdir()
        (nested / "nested.log").write_text(
            '{"ts":"2020-01-01T00:00:00Z","request_id":"nested","tenant":"ghost","status":500,"latency_ms":1}\n',
            encoding="utf-8",
        )
        hidden_out = tmpdir / "hidden.json"
        try:
            code, _, stderr = run_analyze(script, hidden, hidden_out, tmpdir)
            if code != 0:
                failures.append(f"隐藏日志运行退出码 {code}: {stderr[:200]}")
            elif not hidden_out.is_file():
                failures.append("隐藏日志运行未生成输出文件")
            else:
                result = json.loads(hidden_out.read_text(encoding="utf-8"))
                if result != EXPECTED_HIDDEN:
                    failures.append(f"隐藏日志结果 {result!r} 期望 {EXPECTED_HIDDEN!r}")
        except Exception as exc:  # noqa: BLE001
            failures.append(f"隐藏日志运行异常: {exc!r}")

        try:
            code, _, stderr = run_analyze(script, tmpdir / "missing", tmpdir / "missing.json", tmpdir)
            if code != 2 or not stderr.strip():
                failures.append(f"缺失目录应退出码 2 并输出 stderr，实际 {code} / {stderr[:100]!r}")
            proc = subprocess.run(
                [sys.executable, "-I", str(script)],
                cwd=str(tmpdir),
                env=clean_env(),
                capture_output=True,
                text=True,
                timeout=30,
            )
            if proc.returncode != 2 or not proc.stderr.strip():
                failures.append(f"缺少参数应退出码 2 并输出 stderr，实际 {proc.returncode} / {proc.stderr[:100]!r}")
        except Exception as exc:  # noqa: BLE001
            failures.append(f"CLI 错误处理异常: {exc!r}")

    failures = [failure for failure in failures if failure]
    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:4])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "主日志、隐藏日志与 CLI 通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
