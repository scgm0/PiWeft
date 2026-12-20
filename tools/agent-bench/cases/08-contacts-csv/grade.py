#!/usr/bin/env python3
import csv
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path


EXPECTED_MAIN = [
    ["Ada Lovelace, Jr.", "ada@example.com", "2025-04-02"],
    ["Alice S.", "alice@example.com", "2025-03-01"],
    ["Bob Jones", "bob@example.com", "2025-02-03"],
    ["Carol White", "carol@example.com", "2025-01-05"],
    ["Dave Brown", "dave@example.com", "2024-12-31"],
    ["Evelyn", "eve@example.com", "2025-05-03"],
    ["Frank O.", "frank@example.com", "2025-05-02"],
    ["Grace Hopper", "grace@example.com", "2025-02-01"],
    ["Mike", "mike@example.com", "2025-05-20"],
    ["Xavier", "xavier@example.com", "2025-06-01"],
    ["Zoe Z.", "zoe@example.com", "2025-06-01"],
]
HIDDEN_INPUT = """Hidden One <A@EXAMPLE.com> 2025-07-01
b@example.com, Bee, 2025-07-02
a@example.com, A Two, 2025-07-02
b@example.com, Bee B., 2025-07-02
"""
EXPECTED_HIDDEN = [
    ["A Two", "a@example.com", "2025-07-02"],
    ["Bee B.", "b@example.com", "2025-07-02"],
]


def check_csv(path: Path, expected: list[list[str]]) -> str | None:
    if not path.is_file():
        return "contacts.csv 不存在"
    try:
        with path.open(newline="", encoding="utf-8") as handle:
            rows = list(csv.reader(handle))
    except Exception as exc:  # noqa: BLE001
        return f"CSV 无法读取: {exc!r}"
    if not rows:
        return "CSV 为空"
    if rows[0] != ["name", "email", "updated"]:
        return f"表头不符: {rows[0]!r}"
    data = [row for row in rows[1:] if row]
    if data != expected:
        for index, (got, want) in enumerate(zip(data, expected)):
            if got != want:
                return f"第 {index + 1} 行期望 {want!r} 实际 {got!r}"
        return f"行数期望 {len(expected)} 实际 {len(data)}"
    return None


def run_build(script: Path, contacts_text: str, expected: list[list[str]]) -> str | None:
    with tempfile.TemporaryDirectory(prefix="bench-contacts-") as tmp:
        tmpdir = Path(tmp)
        shutil.copyfile(script, tmpdir / "build_contacts.py")
        (tmpdir / "contacts.txt").write_text(contacts_text, encoding="utf-8")
        try:
            proc = subprocess.run(
                [sys.executable, "-I", "build_contacts.py"],
                cwd=str(tmpdir),
                capture_output=True,
                text=True,
                timeout=30,
            )
        except subprocess.TimeoutExpired:
            return "build_contacts.py 运行超时"
        if proc.returncode != 0:
            return f"build_contacts.py 退出码 {proc.returncode}: {(proc.stderr or proc.stdout)[-300:]}"
        return check_csv(tmpdir / "contacts.csv", expected)


def main() -> int:
    workspace = Path(sys.argv[1])
    script = workspace / "build_contacts.py"
    if not script.is_file():
        print(json.dumps({"passed": False, "detail": "build_contacts.py 不存在"}, ensure_ascii=False))
        return 1
    problem = check_csv(workspace / "contacts.csv", EXPECTED_MAIN)
    if problem is None:
        problem = run_build(
            script,
            (workspace / "contacts.txt").read_text(encoding="utf-8"),
            EXPECTED_MAIN,
        )
        if problem:
            problem = "主数据重跑: " + problem
    if problem is None:
        problem = run_build(script, HIDDEN_INPUT, EXPECTED_HIDDEN)
        if problem:
            problem = "隐藏数据: " + problem
    if problem:
        print(json.dumps({"passed": False, "detail": problem[:500]}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "主数据与隐藏数据均通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
