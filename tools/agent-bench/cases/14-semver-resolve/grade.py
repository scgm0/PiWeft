#!/usr/bin/env python3
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path


REGISTRY = {
    "A": [
        {"version": "1.2.0", "requires": {"C": "^2.0.0"}},
        {"version": "1.1.0", "requires": {"C": "^1.0.0"}},
        {"version": "1.0.0", "requires": {}},
    ],
    "B": [
        {"version": "1.0.0", "requires": {"C": "^2.0.0"}},
    ],
    "C": [
        {"version": "2.1.0"},
        {"version": "2.0.0"},
        {"version": "1.5.0"},
        {"version": "1.0.0"},
    ],
    "D": [
        {"version": "0.3.0", "requires": {"B": ">=1.0.0"}},
        {"version": "0.2.0", "requires": {}},
    ],
    "E": [
        {"version": "1.0.0", "requires": {"F": "^1.0.0"}},
    ],
    "F": [
        {"version": "1.0.0", "requires": {"E": "^1.0.0"}},
    ],
}


def clean_env() -> dict[str, str]:
    env = {k: os.environ[k] for k in ("PATH", "HOME", "LANG", "LC_ALL", "TMPDIR") if k in os.environ}
    env.setdefault("LANG", "C.UTF-8")
    return env


def run_cli(workspace: Path, registry: object, requirements: object) -> tuple[int, str, str]:
    with tempfile.TemporaryDirectory(prefix="bench-semver-") as tmp:
        tmpdir = Path(tmp)
        reg_path = tmpdir / "registry.json"
        req_path = tmpdir / "requirements.json"
        reg_path.write_text(json.dumps(registry), encoding="utf-8")
        req_path.write_text(json.dumps(requirements), encoding="utf-8")
        proc = subprocess.run(
            [sys.executable, "-m", "semver.cli", str(reg_path), str(req_path)],
            cwd=str(workspace),
            env=clean_env(),
            capture_output=True,
            text=True,
            timeout=30,
        )
        return proc.returncode, proc.stdout, proc.stderr


def main() -> int:
    workspace = Path(sys.argv[1])
    if not (workspace / "semver" / "resolver.py").is_file():
        print(json.dumps({"passed": False, "detail": "semver/resolver.py 不存在"}, ensure_ascii=False))
        return 1
    sys.path.insert(0, str(workspace))
    failures: list[str] = []
    try:
        from semver.range import satisfies
        from semver.resolver import resolve
        from semver.version import parse_version
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    try:
        order = [
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0",
            "1.0.1",
            "1.1.0",
            "2.0.0-alpha",
            "2.0.0",
        ]
        parsed = [parse_version(text) for text in order]
        for index in range(len(parsed) - 1):
            if not parsed[index] < parsed[index + 1]:
                failures.append(f"版本顺序错误: {order[index]} 应小于 {order[index + 1]}")
        if sorted(reversed(parsed)) != parsed:
            failures.append("Version 排序/相等性不一致")
        if parse_version("1.0.0-2") >= parse_version("1.0.0-10"):
            failures.append("数字预发布标识符应按数值比较")
        if parse_version("1.0.0-1") >= parse_version("1.0.0-a"):
            failures.append("数字预发布标识符应低于字母标识符")
        if str(parse_version(" 1.2.3-alpha.1 ")) != "1.2.3-alpha.1":
            failures.append("str(parse_version) 未规范化空白")
        if parse_version("1.2.3") != parse_version("1.2.3"):
            failures.append("相同版本不相等")
    except Exception as exc:  # noqa: BLE001
        failures.append(f"版本测试异常: {exc!r}")

    for bad in (
        "1.0",
        "1.0.0.0",
        "01.0.0",
        "1.02.0",
        "1.0.0-01",
        "1.0.0-",
        "1.0.0+build",
        "1.0.0-alpha..1",
        "",
        "v1.0.0",
        "1.0.0-alpha!",
        "a.0.0",
    ):
        try:
            parse_version(bad)
            failures.append(f"非法版本 {bad!r} 应抛 ValueError")
        except ValueError:
            pass
        except Exception as exc:  # noqa: BLE001
            failures.append(f"非法版本 {bad!r} 抛了 {exc!r}")
    try:
        parse_version(123)
        failures.append("非字符串版本应抛 ValueError")
    except ValueError:
        pass

    range_cases = [
        ("1.2.3", "1.2.3", True),
        ("1.2.3", "=1.2.3", True),
        ("1.2.4", "1.2.3", False),
        ("1.9.9", ">=1.2.3 <2.0.0", True),
        ("2.0.0", ">=1.2.3 <2.0.0", False),
        ("1.2.2", ">=1.2.3 <2.0.0", False),
        ("1.2.3", "^1.2.3", True),
        ("1.9.0", "^1.2.3", True),
        ("2.0.0", "^1.2.3", False),
        ("1.2.2", "^1.2.3", False),
        ("1.3.0-beta", "^1.2.3", True),
        ("0.2.9", "^0.2.3", True),
        ("0.3.0", "^0.2.3", False),
        ("0.0.3", "^0.0.3", True),
        ("0.0.4", "^0.0.3", False),
        ("0.0.0", "^0.0.0", True),
        ("0.0.1", "^0.0.0", False),
        ("1.2.9", "~1.2.3", True),
        ("1.3.0", "~1.2.3", False),
        ("1.2.2", "~1.2.3", False),
        ("0.2.9", "~0.2.3", True),
        ("0.3.0", "~0.2.3", False),
        ("0.0.0-alpha", "*", True),
        ("1.9.9", "1.*", True),
        ("2.0.0", "1.*", False),
        ("0.9.9", "1.*", False),
        ("1.2.9", "1.2.*", True),
        ("1.3.0", "1.2.*", False),
        ("1.2.0", "1.2.*", True),
        ("1.5.0-rc.1", ">=1.0.0 <2.0.0", True),
        ("2.0.0-alpha", ">=2.0.0", False),
    ]
    try:
        for version, constraint, expected in range_cases:
            actual = satisfies(version, constraint)
            if actual != expected:
                failures.append(f"satisfies({version!r}, {constraint!r}) = {actual} 期望 {expected}")
    except Exception as exc:  # noqa: BLE001
        failures.append(f"约束测试异常: {exc!r}")

    for bad_range in ("", "   ", "1.0", "invalid", "^", "~", ">= 1.0.0", "1.*.0", "01.*", ">=1.0.0 || <2.0.0", "1.2.3.4"):
        try:
            satisfies("1.0.0", bad_range)
            failures.append(f"非法约束 {bad_range!r} 应抛 ValueError")
        except ValueError:
            pass
        except Exception as exc:  # noqa: BLE001
            failures.append(f"非法约束 {bad_range!r} 抛了 {exc!r}")
    try:
        satisfies("bad", "1.0.0")
        failures.append("非法版本传给 satisfies 应抛 ValueError")
    except ValueError:
        pass

    resolver_cases = [
        ({"A": "^1.0.0"}, {"A": "1.2.0", "C": "2.1.0"}, "transitive"),
        ({"D": "^0.2.0"}, {"D": "0.2.0"}, "caret-zero"),
        ({"A": "^1.0.0", "B": "^1.0.0"}, {"A": "1.2.0", "B": "1.0.0", "C": "2.1.0"}, "merged-constraints"),
        ({"E": "^1.0.0"}, {"E": "1.0.0", "F": "1.0.0"}, "cycle"),
        ({"C": "1.*"}, {"C": "1.5.0"}, "wildcard"),
        ({}, {}, "empty"),
    ]
    try:
        for requirements, expected, label in resolver_cases:
            try:
                actual = resolve(requirements, REGISTRY)
            except Exception as exc:  # noqa: BLE001
                failures.append(f"解析 {label} 抛异常 {exc!r}")
                continue
            if actual != expected:
                failures.append(f"解析 {label} 期望 {expected!r} 实际 {actual!r}")
    except Exception as exc:  # noqa: BLE001
        failures.append(f"解析测试异常: {exc!r}")

    conflict_cases = [
        ("conflict", {"A": "1.1.0", "B": "^1.0.0"}, REGISTRY, "C"),
        ("missing", {"X": "^1.0.0"}, REGISTRY, "X"),
        ("no-match", {"C": "^9.0.0"}, REGISTRY, "C"),
        ("missing-transitive", {"A": "^1.0.0"}, {"A": [{"version": "1.2.0", "requires": {"Z": "^1.0.0"}}]}, "Z"),
        ("bad-version", {"A": "^1.0.0"}, {"A": [{"version": "1.0"}]}, None),
        ("duplicate", {"A": "^1.0.0"}, {"A": [{"version": "1.0.0"}, {"version": "1.0.0"}]}, None),
    ]
    for label, req, reg, needle in conflict_cases:
        try:
            resolve(req, reg)
            failures.append(f"{label} 应抛 ValueError")
        except ValueError as exc:
            if needle is not None and needle not in str(exc):
                failures.append(f"{label} 错误消息 {str(exc)!r} 未包含 {needle}")
        except Exception as exc:  # noqa: BLE001
            failures.append(f"{label} 抛了 {exc!r}")

    try:
        code, stdout, stderr = run_cli(workspace, REGISTRY, {"A": "^1.0.0"})
        if code != 0:
            failures.append(f"CLI 合法输入退出码 {code}: {stderr[:200]}")
        else:
            try:
                output = json.loads(stdout)
            except json.JSONDecodeError as exc:
                failures.append(f"CLI 输出不是 JSON: {exc!r}")
            else:
                if output != {"A": "1.2.0", "C": "2.1.0"}:
                    failures.append(f"CLI 输出不符: {output!r}")
        code, _, stderr = run_cli(workspace, REGISTRY, {"A": "1.1.0", "B": "^1.0.0"})
        if code != 2 or not stderr.strip():
            failures.append(f"CLI 冲突应退出码 2 且输出 stderr，实际 {code} / {stderr[:100]!r}")
        proc = subprocess.run(
            [sys.executable, "-m", "semver.cli"],
            cwd=str(workspace),
            env=clean_env(),
            capture_output=True,
            text=True,
            timeout=30,
        )
        if proc.returncode != 2 or not proc.stderr.strip():
            failures.append(f"CLI 缺参数应退出码 2，实际 {proc.returncode}")
    except Exception as exc:  # noqa: BLE001
        failures.append(f"CLI 测试异常: {exc!r}")

    failures = [failure for failure in failures if failure]
    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:5])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "版本、约束、解析与 CLI 全部通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
