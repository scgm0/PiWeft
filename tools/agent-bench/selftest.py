#!/usr/bin/env python3
"""不调用模型的题目自检：初始工作区应失败，叠加参考解后应通过。"""
from __future__ import annotations

import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
CASES_DIR = HERE / "cases"


def run_grade(case_dir: Path, workspace: Path) -> tuple[bool, str]:
    proc = subprocess.run(
        [sys.executable, "-I", str(case_dir / "grade.py"), str(workspace)],
        cwd=str(case_dir),
        capture_output=True,
        text=True,
        timeout=120,
    )
    detail = (proc.stdout + proc.stderr).strip().splitlines()
    return proc.returncode == 0, detail[-1] if detail else ""


def overlay(source: Path, destination: Path) -> None:
    for item in source.rglob("*"):
        if item.is_dir():
            continue
        target = destination / item.relative_to(source)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(item, target)


def main() -> int:
    failures: list[str] = []
    for case_dir in sorted(p for p in CASES_DIR.iterdir() if (p / "meta.json").is_file()):
        with tempfile.TemporaryDirectory(prefix="bench-selftest-") as tmp:
            initial = Path(tmp) / "initial"
            shutil.copytree(case_dir / "workspace", initial)
            init_passed, init_detail = run_grade(case_dir, initial)

            solved = Path(tmp) / "solved"
            shutil.copytree(case_dir / "workspace", solved)
            overlay(case_dir / "solution", solved)
            for runner in ("report.py", "build_contacts.py"):
                if (solved / runner).is_file():
                    arg = ["sales.csv"] if runner == "report.py" else []
                    subprocess.run(
                        [sys.executable, "-I", runner, *arg],
                        cwd=str(solved),
                        check=False,
                        capture_output=True,
                        text=True,
                        timeout=30,
                    )
            solved_passed, solved_detail = run_grade(case_dir, solved)
        status = "OK"
        if init_passed or not solved_passed:
            status = "BAD"
            failures.append(case_dir.name)
        print(
            f"{status} {case_dir.name}: initial={'PASS' if init_passed else 'FAIL'} "
            f"solved={'PASS' if solved_passed else 'FAIL'}"
        )
        print(f"    initial detail: {init_detail[:200]}")
        print(f"    solved detail:  {solved_detail[:200]}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
