#!/usr/bin/env python3
import copy
import importlib.util
import json
import sys
from pathlib import Path


def check(apply_transactions, inventory, transactions, expected_inv, expected_errors, label):
    inv_before = copy.deepcopy(inventory)
    txns_before = copy.deepcopy(transactions)
    try:
        result = apply_transactions(inventory, transactions)
    except Exception as exc:  # noqa: BLE001
        return f"{label}: 抛异常 {exc!r}"
    if not isinstance(result, tuple) or len(result) != 2:
        return f"{label}: 返回值不是 (dict, list)"
    inv, errors = result
    if inv != expected_inv:
        return f"{label}: 库存期望 {expected_inv!r} 实际 {inv!r}"
    if errors != expected_errors:
        return f"{label}: 错误期望 {expected_errors!r} 实际 {errors!r}"
    if inventory != inv_before:
        return f"{label}: 修改了传入的 inventory"
    if transactions != txns_before:
        return f"{label}: 修改了传入的 transactions"
    return None


def main() -> int:
    workspace = Path(sys.argv[1])
    module_path = workspace / "inventory.py"
    if not module_path.is_file():
        print(json.dumps({"passed": False, "detail": "inventory.py 不存在"}, ensure_ascii=False))
        return 1
    try:
        spec = importlib.util.spec_from_file_location("ws_inventory", module_path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        apply_transactions = module.apply_transactions
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    failures = []
    failures.append(
        check(
            apply_transactions,
            {" a ": 2, "A": 3, "b": 1},
            [
                {"type": "sale", "sku": " a ", "qty": 4},
                {"type": "return", "sku": " C ", "qty": 2},
                {"type": "restock", "sku": "b", "qty": 0},
            ],
            {"A": 1, "B": 1, "C": 2},
            ["invalid_qty"],
            "normalize",
        )
    )
    failures.append(
        check(
            apply_transactions,
            {"A": 1},
            [
                {"type": "sale", "sku": "A", "qty": 2},
                {"type": "sale", "sku": "A", "qty": 1},
                {"type": "return", "sku": "A", "qty": 2},
                {"type": "sale", "sku": "B", "qty": 1},
            ],
            {"A": 2},
            ["insufficient:A", "insufficient:B"],
            "insufficient",
        )
    )
    failures.append(
        check(
            apply_transactions,
            {"A": 0},
            [
                {"type": " Sale ", "sku": "", "qty": 2},
                {"type": "sale", "sku": "A", "qty": 0},
                {"type": "sale", "sku": "A", "qty": True},
                {"type": "sale", "sku": "A", "qty": 2.0},
                {"type": "bogus", "sku": "A", "qty": -1},
                {"type": "restock", "sku": " a ", "qty": 3},
                {"type": "SALE", "sku": "A", "qty": 2},
            ],
            {"A": 1},
            [
                "invalid_sku",
                "invalid_qty",
                "invalid_qty",
                "invalid_qty",
                "unknown:bogus",
            ],
            "invalid-and-types",
        )
    )
    failures.append(
        check(
            apply_transactions,
            {},
            [{"type": "sale", "sku": " new ", "qty": 1}],
            {},
            ["insufficient:NEW"],
            "missing-sku-sale",
        )
    )
    failures.append(
        check(
            apply_transactions,
            {},
            [{"type": "restock", "sku": "n", "qty": 5}],
            {"N": 5},
            [],
            "restock-new",
        )
    )
    failures.append(
        check(
            apply_transactions,
            {"A": 2},
            [{"type": "sale", "sku": "A", "qty": 2}],
            {"A": 0},
            [],
            "sell-to-zero",
        )
    )
    failures = [failure for failure in failures if failure]
    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:4])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "全部规格用例通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
