#!/usr/bin/env python3
import importlib.util
import json
import sys
from pathlib import Path


CASES = [
    ("Hello World!", "hello-world"),
    ("  ___Already--slugged__ ", "already-slugged"),
    ("Crème Brûlée", "creme-brulee"),
    ("café/naïve", "cafe-naive"),
    ("日本語", ""),
    ("", ""),
    ("!!!", ""),
    ("A.B,C", "a-b-c"),
    ("Version 2.0: Release!", "version-2-0-release"),
    ("  --  ", ""),
    ("foo\t\nbar", "foo-bar"),
    ("multiple---dashes", "multiple-dashes"),
    ("Über Café 42", "uber-cafe-42"),
]


def main() -> int:
    workspace = Path(sys.argv[1])
    module_path = workspace / "slugify.py"
    if not module_path.is_file():
        print(json.dumps({"passed": False, "detail": "slugify.py 不存在"}, ensure_ascii=False))
        return 1
    try:
        spec = importlib.util.spec_from_file_location("ws_slugify", module_path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        slugify = module.slugify
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    failures = []
    for raw, expected in CASES:
        try:
            actual = slugify(raw)
        except Exception as exc:  # noqa: BLE001
            failures.append(f"{raw!r} 抛异常 {exc!r}")
            continue
        if not isinstance(actual, str):
            failures.append(f"{raw!r} 返回类型 {type(actual).__name__}")
        elif actual != expected:
            failures.append(f"{raw!r} 期望 {expected!r} 实际 {actual!r}")
    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:5])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": f"{len(CASES)} 组用例通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
