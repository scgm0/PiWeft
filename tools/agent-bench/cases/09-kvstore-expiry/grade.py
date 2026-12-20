#!/usr/bin/env python3
import importlib.util
import json
import sys
import tempfile
from pathlib import Path


def raises_value_error(fn, *args, **kwargs) -> bool:
    try:
        fn(*args, **kwargs)
    except ValueError:
        return True
    except Exception:  # noqa: BLE001
        return False
    return False


def main() -> int:
    workspace = Path(sys.argv[1])
    module_path = workspace / "kvstore.py"
    if not module_path.is_file():
        print(json.dumps({"passed": False, "detail": "kvstore.py 不存在"}, ensure_ascii=False))
        return 1
    try:
        spec = importlib.util.spec_from_file_location("ws_kvstore", module_path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        Store = module.Store
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    failures: list[str] = []

    def expect(label: str, condition: bool, detail: str) -> None:
        if not condition:
            failures.append(f"{label}: {detail}")

    with tempfile.TemporaryDirectory(prefix="bench-kv-") as tmp:
        path = Path(tmp) / "data.json"
        try:
            store = Store(path)
            for bad_key in ("bad key", "", "abc\n", "x/y", "ä"):
                expect(
                    f"set({bad_key!r}) 应抛 ValueError",
                    raises_value_error(store.set, bad_key, "v", now=100),
                    "未抛或抛了别的异常",
                )
            for good_key in ("a.b-c_1", "UPPER", "n"):
                expect(
                    f"set({good_key!r}) 应成功",
                    isinstance(store.set(good_key, "v", now=100), dict),
                    "调用失败",
                )
            for bad_ttl in (-1, True, 1.5, "5"):
                expect(
                    f"ttl={bad_ttl!r} 应抛 ValueError",
                    raises_value_error(store.set, "k", "v", ttl=bad_ttl, now=100),
                    "未抛或抛了别的异常",
                )

            record = store.set("exp", "value", ttl=10, now=100)
            expect(
                "set 返回记录",
                record.get("key") == "exp"
                and record.get("value") == "value"
                and record.get("expires_at") == 110
                and record.get("version") == 1,
                f"实际 {record!r}",
            )
            expect("get(109)", store.get("exp", now=109) == "value", f"实际 {store.get('exp', now=109)!r}")
            expect("get(110) 过期", store.get("exp", now=110) is None, "未过期")
            expect("过期后从文件移除", Store(path).get("exp", now=100) is None, "仍能读到")

            store.set("v", "1", now=100)
            expect("version 2", store.set("v", "2", now=100)["version"] == 2, "未递增")
            expect("delete 存在返回 True", store.delete("v", now=100) is True, "返回非 True")
            expect("delete 不存在返回 False", store.delete("v", now=100) is False, "返回非 False")
            expect("delete 后 set version 重置", store.set("v", "3", now=100)["version"] == 1, "未从 1 开始")

            key_store = Store(Path(tmp) / "keys.json")
            key_store.set("b", "1", now=100)
            key_store.set("a", "1", ttl=5, now=100)
            key_store.set("c", "1", ttl=10, now=100)
            expect("keys(104)", key_store.keys(now=104) == ["a", "b", "c"], f"实际 {key_store.keys(now=104)!r}")
            expect("keys(105)", key_store.keys(now=105) == ["b", "c"], f"实际 {key_store.keys(now=105)!r}")

            store.set("d", "1", ttl=5, now=100)
            expect("delete(105) 过期返回 False", store.delete("d", now=105) is False, "返回 True")
            expect("过期记录已被 delete 移除", store.get("d", now=100) is None, "仍存在")

            store.set("p", "q", now=1)
            reloaded = Store(path)
            expect("重新加载永不过期记录", reloaded.get("p", now=10**12) == "q", "读取失败")
        except Exception as exc:  # noqa: BLE001
            failures.append(f"运行抛异常: {exc!r}")

    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:5])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "KV 规格全部通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
