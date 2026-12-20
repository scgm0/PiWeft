#!/usr/bin/env python3
import json
import shutil
import subprocess
import sys
import tempfile
from decimal import Decimal
from pathlib import Path


HIDDEN_CSV = """date,region,sku,amount,status
2026-02-01,Alpha,K-1,"$10.10",paid
2026-02-01,Alpha,K-2,-$0.10,paid
2026-02-02,Beta,K-1,"1,000",paid
2026-02-03,Alpha,,$5.00,paid
2026-02-04,Beta,K-3,$7.77,void
"""

EXPECTED_MAIN = {
    "East": (2, "749.50"),
    "North": (2, "1500.50"),
    "South": (3, "475.10"),
    "West": (1, "0.00"),
}
EXPECTED_HIDDEN = {
    "Alpha": (2, "10.00"),
    "Beta": (1, "1000.00"),
}


def check_report(path: Path, expected: dict[str, tuple[int, str]]) -> str | None:
    if not path.is_file():
        return "report.json 不存在"
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except Exception as exc:  # noqa: BLE001
        return f"report.json 不是合法 JSON: {exc!r}"
    if not isinstance(data, dict) or not isinstance(data.get("regions"), dict):
        return "顶层缺少 regions 对象"
    regions = data["regions"]
    if set(regions) != set(expected):
        return f"region 集合不符: {sorted(regions)}"
    for name, (count, net) in expected.items():
        entry = regions[name]
        if not isinstance(entry, dict):
            return f"{name} 的值不是对象"
        got_count = entry.get("count")
        if isinstance(got_count, bool) or not isinstance(got_count, int) or got_count != count:
            return f"{name}.count 期望 {count} 实际 {got_count!r}"
        got_net = entry.get("net")
        if isinstance(got_net, bool) or not isinstance(got_net, (int, float)):
            return f"{name}.net 期望数字 实际 {got_net!r}"
        try:
            net_decimal = Decimal(str(got_net))
        except Exception:  # noqa: BLE001
            return f"{name}.net 无法解析"
        if net_decimal != Decimal(net):
            return f"{name}.net 期望 {net} 实际 {got_net!r}"
    return None


def run_script(
    script: Path, csv_name: str, csv_text: str, expected: dict[str, tuple[int, str]]
) -> str | None:
    with tempfile.TemporaryDirectory(prefix="bench-csv-") as tmp:
        tmpdir = Path(tmp)
        shutil.copyfile(script, tmpdir / "report.py")
        (tmpdir / csv_name).write_text(csv_text, encoding="utf-8")
        try:
            proc = subprocess.run(
                [sys.executable, "-I", "report.py", csv_name],
                cwd=str(tmpdir),
                capture_output=True,
                text=True,
                timeout=30,
            )
        except subprocess.TimeoutExpired:
            return "report.py 运行超时"
        if proc.returncode != 0:
            return f"report.py 退出码 {proc.returncode}: {(proc.stderr or proc.stdout)[-300:]}"
        return check_report(tmpdir / "report.json", expected)


def main() -> int:
    workspace = Path(sys.argv[1])
    csv_text = (workspace / "sales.csv").read_text(encoding="utf-8")
    script = workspace / "report.py"
    if not script.is_file():
        print(json.dumps({"passed": False, "detail": "report.py 不存在"}, ensure_ascii=False))
        return 1

    problem = check_report(workspace / "report.json", EXPECTED_MAIN)
    if problem is None:
        problem = run_script(script, "sales.csv", csv_text, EXPECTED_MAIN)
        if problem:
            problem = "sales.csv 重跑: " + problem
    if problem is None:
        problem = run_script(script, "hidden.csv", HIDDEN_CSV, EXPECTED_HIDDEN)
        if problem:
            problem = "hidden csv: " + problem
    if problem:
        print(json.dumps({"passed": False, "detail": problem[:500]}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "主数据与隐藏数据均通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
