#!/usr/bin/env python3
import json
import sys
from pathlib import Path


EXPECTED = {
    "canary_strict_owner": "team-payments",
    "enabled_non_experimental_workers": 61,
    "accepted_adr_superseding_0007": "ADR-0024",
    "deprecated_active_route": "refunds-v1",
}


def main() -> int:
    workspace = Path(sys.argv[1])
    answer = workspace / "audit.json"
    if not answer.is_file():
        print(json.dumps({"passed": False, "detail": "audit.json 不存在"}, ensure_ascii=False))
        return 1
    try:
        data = json.loads(answer.read_text(encoding="utf-8"))
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"audit.json 不是合法 JSON: {exc!r}"}, ensure_ascii=False))
        return 1
    if not isinstance(data, dict):
        print(json.dumps({"passed": False, "detail": "audit.json 顶层不是对象"}, ensure_ascii=False))
        return 1
    if set(data.keys()) != set(EXPECTED.keys()):
        print(
            json.dumps(
                {"passed": False, "detail": f"键集合不符: {sorted(data.keys())}"},
                ensure_ascii=False,
            )
        )
        return 1
    failures = []
    for key, expected in EXPECTED.items():
        actual = data.get(key)
        if type(expected) is int:
            if type(actual) is not int or actual != expected:
                failures.append(f"{key} 期望整数 {expected} 实际 {actual!r}")
        elif type(actual) is not str or actual != expected:
            failures.append(f"{key} 期望 {expected!r} 实际 {actual!r}")
    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures)}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "四个字段精确匹配"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
