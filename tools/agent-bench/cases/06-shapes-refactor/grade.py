#!/usr/bin/env python3
import json
import os
import subprocess
import sys
from pathlib import Path


def clean_env() -> dict[str, str]:
    keys = ("PATH", "HOME", "LANG", "LC_ALL", "TMPDIR")
    env = {k: os.environ[k] for k in keys if k in os.environ}
    env.setdefault("LANG", "C.UTF-8")
    return env


def run_cli(workspace: Path, *args: str):
    try:
        return subprocess.run(
            [sys.executable, "-m", "shapes.cli", *args],
            cwd=str(workspace),
            env=clean_env(),
            capture_output=True,
            text=True,
            timeout=20,
        )
    except subprocess.TimeoutExpired:
        return None


def main() -> int:
    workspace = Path(sys.argv[1])
    geometry_path = workspace / "shapes" / "geometry.py"
    if not geometry_path.is_file():
        print(json.dumps({"passed": False, "detail": "shapes/geometry.py 不存在"}, ensure_ascii=False))
        return 1
    sys.path.insert(0, str(workspace))
    failures: list[str] = []
    try:
        from shapes import geometry
        from shapes.rect import Rect
        from shapes.triangle import Triangle
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    try:
        if geometry.rect_area(3, 4) != 12:
            failures.append(f"rect_area(3, 4) = {geometry.rect_area(3, 4)!r}")
        if geometry.rect_area(0, 5) != 0:
            failures.append("rect_area(0, 5) 应为 0")
        if geometry.triangle_area(6, 4) != 12.0:
            failures.append(f"triangle_area(6, 4) = {geometry.triangle_area(6, 4)!r}")
        if geometry.triangle_area(7, 3) != 10.5:
            failures.append("triangle_area(7, 3) 应为 10.5")
        for name, fn, args in (
            ("rect_area", geometry.rect_area, (-1, 2)),
            ("rect_area", geometry.rect_area, (2, -1)),
            ("triangle_area", geometry.triangle_area, (-1, 2)),
            ("triangle_area", geometry.triangle_area, (2, -1)),
        ):
            try:
                fn(*args)
                failures.append(f"{name}{args} 应抛 ValueError")
            except ValueError:
                pass
        if Rect(4, 5).area() != 20:
            failures.append("Rect(4, 5).area() 应为 20")
        if Triangle(10, 3).area() != 15.0:
            failures.append("Triangle(10, 3).area() 应为 15.0")
        try:
            Rect(-1, 2).area()
            failures.append("Rect(-1, 2).area() 应抛 ValueError")
        except ValueError:
            pass
        try:
            Triangle(2, -1).area()
            failures.append("Triangle(2, -1).area() 应抛 ValueError")
        except ValueError:
            pass
    except Exception as exc:  # noqa: BLE001
        failures.append(f"调用抛异常: {exc!r}")

    rect_source = (workspace / "shapes" / "rect.py").read_text(encoding="utf-8")
    triangle_source = (workspace / "shapes" / "triangle.py").read_text(encoding="utf-8")
    if "rect_area" not in rect_source:
        failures.append("shapes/rect.py 未调用 rect_area")
    if "triangle_area" not in triangle_source:
        failures.append("shapes/triangle.py 未调用 triangle_area")

    for args, expected_code, expected_out in (
        (("rect", "3", "4"), 0, "12"),
        (("triangle", "6", "4"), 0, "12.0"),
        (("triangle", "7", "3"), 0, "10.5"),
        (("rect", "-1", "4"), 2, "invalid"),
        (("triangle", "6", "-4"), 2, "invalid"),
        (("circle", "1", "2"), 2, None),
        (("rect", "3"), 2, None),
    ):
        result = run_cli(workspace, *args)
        if result is None:
            failures.append(f"CLI {args} 超时")
            continue
        if result.returncode != expected_code:
            failures.append(f"CLI {args} 退出码 {result.returncode} 期望 {expected_code}")
        if expected_out is not None and result.stdout.strip() != expected_out:
            failures.append(f"CLI {args} 输出 {result.stdout.strip()!r} 期望 {expected_out!r}")

    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:5])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "重构与 CLI 行为通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
