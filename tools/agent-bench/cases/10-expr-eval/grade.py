#!/usr/bin/env python3
import importlib.util
import json
import re
import sys
from pathlib import Path


FORBIDDEN = re.compile(r"\b(eval|exec)\s*\(")


def raises_value_error(fn, *args) -> bool:
    try:
        fn(*args)
    except ValueError:
        return True
    except Exception:  # noqa: BLE001
        return False
    return False


def main() -> int:
    workspace = Path(sys.argv[1])
    module_path = workspace / "expr.py"
    if not module_path.is_file():
        print(json.dumps({"passed": False, "detail": "expr.py 不存在"}, ensure_ascii=False))
        return 1
    source = module_path.read_text(encoding="utf-8")
    if FORBIDDEN.search(source):
        print(json.dumps({"passed": False, "detail": "源码中使用了 eval/exec"}, ensure_ascii=False))
        return 1
    try:
        spec = importlib.util.spec_from_file_location("ws_expr", module_path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        evaluate = module.evaluate
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    failures: list[str] = []

    def expect(expr, expected, variables=None):
        try:
            actual = evaluate(expr, variables)
        except Exception as exc:  # noqa: BLE001
            failures.append(f"{expr!r}: 抛异常 {exc!r}")
            return
        if type(actual) is not int or actual != expected:
            failures.append(f"{expr!r}: 期望 {expected} 实际 {actual!r} ({type(actual).__name__})")

    expect("1 + 2 * 3", 7)
    expect("(1 + 2) * 3", 9)
    expect("20 / 3", 6)
    expect("-7 / 2", -3)
    expect("7 / -2", -3)
    expect("-7 / -2", 3)
    expect("-1 / 2", 0)
    expect("20 / 3 / 2", 3)
    expect("10 - 4 - 3", 3)
    expect("2 * -3", -6)
    expect("--5", 5)
    expect("+5 - -2", 7)
    expect("-(3 + 4) * -2", 14)
    expect("2 * (3 + 4) - 5 / 2", 12)
    expect("x * (y + 1)", 15, {"x": 3, "y": 4})
    expect("foo + bar * 2", 9, {"foo": 1, "bar": 4})
    expect("007 + 1", 8)

    for expr, variables in (
        ("", None),
        ("   ", None),
        ("1 +", None),
        ("(1 + 2", None),
        ("1 + 2)", None),
        ("1 2", None),
        ("2 ** 3", None),
        ("1 / 0", None),
        ("1 + $", None),
        ("2.5", None),
        ("x", None),
        ("x + 1", {}),
        ("1 / (2 - 2)", None),
        ("1 + * 2", None),
        ("()", None),
        ("x + 1", {"x": 2.5}),
        ("x + 1", {"x": True}),
    ):
        if not raises_value_error(evaluate, expr, variables):
            failures.append(f"{expr!r} vars={variables!r} 应抛 ValueError")

    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:6])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "表达式规格全部通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
