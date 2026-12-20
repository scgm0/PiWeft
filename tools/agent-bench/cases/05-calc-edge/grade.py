#!/usr/bin/env python3
import importlib.util
import json
import math
import sys
from decimal import Decimal
from pathlib import Path


def load_module(workspace: Path):
    module_path = workspace / "calc.py"
    if not module_path.is_file():
        raise RuntimeError("calc.py 不存在")
    spec = importlib.util.spec_from_file_location("ws_calc", module_path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def raises_value_error(fn, *args) -> bool:
    try:
        fn(*args)
    except ValueError:
        return True
    except Exception:  # noqa: BLE001
        return False
    return False


def float_is(actual, expected: float) -> bool:
    return (
        isinstance(actual, float)
        and not isinstance(actual, bool)
        and math.isfinite(actual)
        and math.isclose(actual, expected, rel_tol=1e-9, abs_tol=1e-9)
    )


def main() -> int:
    workspace = Path(sys.argv[1])
    try:
        calc = load_module(workspace)
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    failures: list[str] = []

    def check(label: str, condition: bool, detail: str) -> None:
        if not condition:
            failures.append(f"{label}: {detail}")

    parse_number = calc.parse_number
    divide = calc.divide
    percent = calc.percent

    # parse_number
    for raw, expected in (
        (" 1,234.50 ", Decimal("1234.50")),
        ("1,2,3", Decimal("123")),
        (" -4.50 ", Decimal("-4.50")),
        ("0", Decimal("0")),
    ):
        try:
            value = parse_number(raw)
            check(
                f"parse_number({raw!r})",
                isinstance(value, Decimal) and value == expected,
                f"实际 {value!r} ({type(value).__name__})",
            )
        except Exception as exc:  # noqa: BLE001
            failures.append(f"parse_number({raw!r}) 抛异常 {exc!r}")
    for bad in ("", "   ", "12x", "1.2.3", "--2"):
        check(f"parse_number({bad!r}) 应抛 ValueError", raises_value_error(parse_number, bad), "未抛")
    for bad in (None, 123, True):
        check(f"parse_number({bad!r}) 应抛 ValueError", raises_value_error(parse_number, bad), "未抛")

    # divide
    for args, expected in (
        ((1, 0), None),
        ((1, "0"), None),
        ((1, 0.0), None),
        (("2.675", 1, 2), 2.68),
        (("-2.675", 1, 2), -2.68),
        ((1, 3, 4), 0.3333),
        ((10, 4, 0), 3.0),
        ((5, 2, 1), 2.5),
        ((2, 3, 2), 0.67),
        ((1.005, 1, 2), 1.01),
    ):
        try:
            value = divide(*args)
            if expected is None:
                check(f"divide{args}", value is None, f"实际 {value!r}")
            else:
                check(f"divide{args}", float_is(value, expected), f"实际 {value!r} 期望 {expected}")
        except Exception as exc:  # noqa: BLE001
            failures.append(f"divide{args} 抛异常 {exc!r}")
    for args in ((1, 2, -1), (1, 2, True), (1, 2, 1.5)):
        check(f"divide{args} 应抛 ValueError", raises_value_error(divide, *args), "未抛")
    for args in (("abc", 1), (None, 1), (1, "x")):
        check(f"divide{args} 应抛 ValueError", raises_value_error(divide, *args), "未抛")

    # percent
    for args, expected in (
        ((1, 8), 12.5),
        (("1", "3"), 33.3),
        ((2, 3), 66.7),
        ((1, 0), None),
        (("5", "200"), 2.5),
        ((100, 100), 100.0),
        ((1, "0"), None),
    ):
        try:
            value = percent(*args)
            if expected is None:
                check(f"percent{args}", value is None, f"实际 {value!r}")
            else:
                check(f"percent{args}", float_is(value, expected), f"实际 {value!r} 期望 {expected}")
        except Exception as exc:  # noqa: BLE001
            failures.append(f"percent{args} 抛异常 {exc!r}")
    for args in ((None, 1), (1, None), ("abc", 1)):
        check(f"percent{args} 应抛 ValueError", raises_value_error(percent, *args), "未抛")

    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:5])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "全部数值用例通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
