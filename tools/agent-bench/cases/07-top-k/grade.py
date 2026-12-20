#!/usr/bin/env python3
import importlib.util
import json
import subprocess
import sys
from pathlib import Path


PERF_SNIPPET = """
import json
import sys
import time

sys.path.insert(0, sys.argv[1])
from topk import top_k_frequent

nums = [f"token_{i:05d}" for i in range(100_000)] * 2
start = time.monotonic()
result = top_k_frequent(nums, 3)
elapsed = time.monotonic() - start
print(json.dumps({"result": result, "elapsed": elapsed}))
"""


def main() -> int:
    workspace = Path(sys.argv[1])
    module_path = workspace / "topk.py"
    if not module_path.is_file():
        print(json.dumps({"passed": False, "detail": "topk.py 不存在"}, ensure_ascii=False))
        return 1
    try:
        spec = importlib.util.spec_from_file_location("ws_topk", module_path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        top_k_frequent = module.top_k_frequent
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    failures: list[str] = []
    for nums, k, expected in (
        (["a", "b", "b", "c", "c"], 1, ["b"]),
        (["z", "y", "x", "x", "y", "y", "z"], 2, ["y", "x"]),
        (["a", "a", "b", "b", "c", "c"], 2, ["a", "b"]),
        (["b", "a", "b"], 10, ["b", "a"]),
        (["b", "a", "b"], 0, []),
        (["b", "a", "b"], -3, []),
        ([], 3, []),
        (["only"], 1, ["only"]),
    ):
        try:
            actual = top_k_frequent(list(nums), k)
        except Exception as exc:  # noqa: BLE001
            failures.append(f"nums={nums!r} k={k} 抛异常 {exc!r}")
            continue
        if actual != expected:
            failures.append(f"nums={nums!r} k={k} 期望 {expected!r} 实际 {actual!r}")

    try:
        proc = subprocess.run(
            [sys.executable, "-I", "-c", PERF_SNIPPET, str(workspace)],
            capture_output=True,
            text=True,
            timeout=8,
        )
    except subprocess.TimeoutExpired:
        failures.append("性能用例超时（>8s）")
    else:
        if proc.returncode != 0:
            failures.append(f"性能用例失败: {(proc.stderr or proc.stdout)[-300:]}")
        else:
            try:
                payload = json.loads(proc.stdout.strip().splitlines()[-1])
            except Exception as exc:  # noqa: BLE001
                failures.append(f"性能用例输出无法解析: {exc!r}")
            else:
                expected = ["token_00000", "token_00001", "token_00002"]
                if payload.get("result") != expected:
                    failures.append(f"性能用例结果 {payload.get('result')!r} 期望 {expected!r}")
                if float(payload.get("elapsed", 99)) > 4.0:
                    failures.append(f"性能用例耗时 {payload.get('elapsed'):.2f}s 超过 4s")

    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:4])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "正确性与性能通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
