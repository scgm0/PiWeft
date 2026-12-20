#!/usr/bin/env python3
import copy
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path


CATALOG = {
    "A": {"price": "10.00", "category": "books"},
    "B": {"price": "5.00", "category": "toys"},
    "C": {"price": "0.05", "category": "misc"},
}

EXPECTED = {
    "basic": {
        "lines": [
            {"sku": "A", "qty": 2, "unit_price": "10.00", "line_subtotal": "20.00", "discount": "2.00", "line_total": "18.00", "promotion_id": "all10"},
            {"sku": "B", "qty": 3, "unit_price": "5.00", "line_subtotal": "15.00", "discount": "1.50", "line_total": "13.50", "promotion_id": "all10"},
        ],
        "subtotal": "35.00",
        "promotion_discount": "3.50",
        "coupon_discount": "0.00",
        "discounted_subtotal": "31.50",
        "shipping": "7.50",
        "tax": "0.00",
        "total": "39.00",
    },
    "best": {
        "lines": [
            {"sku": "A", "qty": 2, "unit_price": "10.00", "line_subtotal": "20.00", "discount": "5.00", "line_total": "15.00", "promotion_id": "books25"},
            {"sku": "B", "qty": 3, "unit_price": "5.00", "line_subtotal": "15.00", "discount": "0.75", "line_total": "14.25", "promotion_id": "all5"},
        ],
        "subtotal": "35.00",
        "promotion_discount": "5.75",
        "coupon_discount": "0.00",
        "discounted_subtotal": "29.25",
        "shipping": "7.50",
        "tax": "2.41",
        "total": "39.16",
    },
    "tie": {
        "lines": [
            {"sku": "A", "qty": 1, "unit_price": "10.00", "line_subtotal": "10.00", "discount": "1.00", "line_total": "9.00", "promotion_id": "first"},
        ],
        "subtotal": "10.00",
        "promotion_discount": "1.00",
        "coupon_discount": "0.00",
        "discounted_subtotal": "9.00",
        "shipping": "7.50",
        "tax": "0.00",
        "total": "16.50",
    },
    "min": {
        "lines": [
            {"sku": "A", "qty": 2, "unit_price": "10.00", "line_subtotal": "20.00", "discount": "2.00", "line_total": "18.00", "promotion_id": "small"},
            {"sku": "B", "qty": 1, "unit_price": "5.00", "line_subtotal": "5.00", "discount": "0.50", "line_total": "4.50", "promotion_id": "small"},
        ],
        "subtotal": "25.00",
        "promotion_discount": "2.50",
        "coupon_discount": "0.00",
        "discounted_subtotal": "22.50",
        "shipping": "7.50",
        "tax": "0.00",
        "total": "30.00",
    },
    "coupon_percent": {
        "lines": [
            {"sku": "A", "qty": 2, "unit_price": "10.00", "line_subtotal": "20.00", "discount": "2.00", "line_total": "18.00", "promotion_id": "all10"},
            {"sku": "B", "qty": 3, "unit_price": "5.00", "line_subtotal": "15.00", "discount": "1.50", "line_total": "13.50", "promotion_id": "all10"},
        ],
        "subtotal": "35.00",
        "promotion_discount": "3.50",
        "coupon_discount": "3.15",
        "discounted_subtotal": "28.35",
        "shipping": "7.50",
        "tax": "2.34",
        "total": "38.19",
    },
    "coupon_fixed_clamp": {
        "lines": [
            {"sku": "A", "qty": 6, "unit_price": "10.00", "line_subtotal": "60.00", "discount": "0.00", "line_total": "60.00", "promotion_id": None},
        ],
        "subtotal": "60.00",
        "promotion_discount": "0.00",
        "coupon_discount": "60.00",
        "discounted_subtotal": "0.00",
        "shipping": "0.00",
        "tax": "0.00",
        "total": "0.00",
    },
    "free_shipping": {
        "lines": [
            {"sku": "A", "qty": 10, "unit_price": "10.00", "line_subtotal": "100.00", "discount": "0.00", "line_total": "100.00", "promotion_id": None},
        ],
        "subtotal": "100.00",
        "promotion_discount": "0.00",
        "coupon_discount": "50.00",
        "discounted_subtotal": "50.00",
        "shipping": "0.00",
        "tax": "0.00",
        "total": "50.00",
    },
    "empty": {
        "lines": [],
        "subtotal": "0.00",
        "promotion_discount": "0.00",
        "coupon_discount": "0.00",
        "discounted_subtotal": "0.00",
        "shipping": "0.00",
        "tax": "0.00",
        "total": "0.00",
    },
    "merge": {
        "lines": [
            {"sku": "A", "qty": 1, "unit_price": "10.00", "line_subtotal": "10.00", "discount": "1.00", "line_total": "9.00", "promotion_id": "all10"},
            {"sku": "B", "qty": 3, "unit_price": "5.00", "line_subtotal": "15.00", "discount": "1.50", "line_total": "13.50", "promotion_id": "all10"},
        ],
        "subtotal": "25.00",
        "promotion_discount": "2.50",
        "coupon_discount": "0.00",
        "discounted_subtotal": "22.50",
        "shipping": "7.50",
        "tax": "0.00",
        "total": "30.00",
    },
    "round_half_up": {
        "lines": [
            {"sku": "C", "qty": 1, "unit_price": "0.05", "line_subtotal": "0.05", "discount": "0.03", "line_total": "0.02", "promotion_id": "half"},
        ],
        "subtotal": "0.05",
        "promotion_discount": "0.03",
        "coupon_discount": "0.00",
        "discounted_subtotal": "0.02",
        "shipping": "7.50",
        "tax": "0.00",
        "total": "7.52",
    },
    "pct_round": {
        "lines": [
            {"sku": "C", "qty": 3, "unit_price": "0.05", "line_subtotal": "0.15", "discount": "0.02", "line_total": "0.13", "promotion_id": "all10"},
        ],
        "subtotal": "0.15",
        "promotion_discount": "0.02",
        "coupon_discount": "0.00",
        "discounted_subtotal": "0.13",
        "shipping": "7.50",
        "tax": "0.00",
        "total": "7.63",
    },
}


def run_cli(workspace: Path, payload: object) -> tuple[int, str, str]:
    with tempfile.TemporaryDirectory(prefix="bench-pricing-") as tmp:
        path = Path(tmp) / "input.json"
        path.write_text(json.dumps(payload, ensure_ascii=False), encoding="utf-8")
        env = {k: os.environ[k] for k in ("PATH", "HOME", "LANG", "LC_ALL", "TMPDIR") if k in os.environ}
        env.setdefault("LANG", "C.UTF-8")
        proc = subprocess.run(
            [sys.executable, "-m", "pricing.cli", str(path)],
            cwd=str(workspace),
            env=env,
            capture_output=True,
            text=True,
            timeout=30,
        )
        return proc.returncode, proc.stdout, proc.stderr


def main() -> int:
    workspace = Path(sys.argv[1])
    if not (workspace / "pricing" / "quote.py").is_file():
        print(json.dumps({"passed": False, "detail": "pricing/quote.py 不存在"}, ensure_ascii=False))
        return 1
    sys.path.insert(0, str(workspace))
    failures: list[str] = []
    try:
        from pricing.quote import quote_order
    except Exception as exc:  # noqa: BLE001
        print(json.dumps({"passed": False, "detail": f"导入失败: {exc!r}"}, ensure_ascii=False))
        return 1

    cart = [{"sku": "A", "qty": 2}, {"sku": "B", "qty": 3}]
    promos = [{"id": "all10", "type": "percent", "rate": 10, "scope": {"all": True}}]
    calls = [
        ("basic", lambda: quote_order(cart, CATALOG, promotions=promos, tax_rate="0"), lambda: EXPECTED["basic"]),
        (
            "best",
            lambda: quote_order(
                cart,
                CATALOG,
                promotions=[
                    {"id": "all5", "type": "percent", "rate": 5, "scope": {"all": True}},
                    {"id": "books25", "type": "percent", "rate": 25, "scope": {"category": "books"}},
                    {"id": "a20", "type": "percent", "rate": 20, "scope": {"sku": "A"}},
                ],
                tax_rate="8.25",
            ),
            lambda: EXPECTED["best"],
        ),
        (
            "tie",
            lambda: quote_order(
                [{"sku": "A", "qty": 1}],
                CATALOG,
                promotions=[
                    {"id": "first", "type": "percent", "rate": 10, "scope": {"sku": "A"}},
                    {"id": "second", "type": "percent", "rate": 10, "scope": {"all": True}},
                ],
            ),
            lambda: EXPECTED["tie"],
        ),
        (
            "min",
            lambda: quote_order(
                [{"sku": "A", "qty": 2}, {"sku": "B", "qty": 1}],
                CATALOG,
                promotions=[
                    {"id": "big", "type": "percent", "rate": 30, "scope": {"all": True}, "min_subtotal": "25.00"},
                    {"id": "small", "type": "percent", "rate": 10, "scope": {"all": True}},
                ],
            ),
            lambda: EXPECTED["min"],
        ),
        (
            "coupon_percent",
            lambda: quote_order(
                cart,
                CATALOG,
                promotions=promos,
                coupon={
                    "code": "SAVE10",
                    "type": "percent",
                    "value": 10,
                    "min_total": "30.00",
                    "valid_from": "2025-01-01",
                    "valid_until": "2025-01-31",
                },
                tax_rate="8.25",
                now="2025-01-31",
            ),
            lambda: EXPECTED["coupon_percent"],
        ),
        (
            "coupon_fixed_clamp",
            lambda: quote_order(
                [{"sku": "A", "qty": 6}],
                CATALOG,
                coupon={"code": "BIG", "type": "fixed", "value": "100.00", "min_total": "50.00"},
                tax_rate="10",
            ),
            lambda: EXPECTED["coupon_fixed_clamp"],
        ),
        (
            "free_shipping",
            lambda: quote_order(
                [{"sku": "A", "qty": 10}],
                CATALOG,
                coupon={"code": "HALF", "type": "fixed", "value": "50.00"},
                tax_rate="0",
            ),
            lambda: EXPECTED["free_shipping"],
        ),
        ("empty", lambda: quote_order([], CATALOG), lambda: EXPECTED["empty"]),
        (
            "merge",
            lambda: quote_order(
                [{"sku": " B ", "qty": 1}, {"sku": "A", "qty": 1}, {"sku": "B", "qty": 2}],
                CATALOG,
                promotions=promos,
            ),
            lambda: EXPECTED["merge"],
        ),
        (
            "round_half_up",
            lambda: quote_order(
                [{"sku": "C", "qty": 1}],
                CATALOG,
                promotions=[{"id": "half", "type": "percent", "rate": 50, "scope": {"all": True}}],
            ),
            lambda: EXPECTED["round_half_up"],
        ),
        (
            "pct_round",
            lambda: quote_order(
                [{"sku": "C", "qty": 3}],
                CATALOG,
                promotions=[{"id": "all10", "type": "percent", "rate": 10, "scope": {"all": True}}],
            ),
            lambda: EXPECTED["pct_round"],
        ),
    ]

    for label, fn, expected_fn in calls:
        cart_before = copy.deepcopy(cart)
        catalog_before = copy.deepcopy(CATALOG)
        promos_before = copy.deepcopy(promos)
        try:
            actual = fn()
        except Exception as exc:  # noqa: BLE001
            failures.append(f"{label}: 抛异常 {exc!r}")
            continue
        expected = expected_fn()
        if actual != expected:
            failures.append(f"{label}: 期望 {expected!r} 实际 {actual!r}")
        if cart != cart_before or CATALOG != catalog_before or promos != promos_before:
            failures.append(f"{label}: 修改了传入参数")

    error_cases = [
        ("qty-zero", lambda: quote_order([{"sku": "A", "qty": 0}], CATALOG)),
        ("qty-bool", lambda: quote_order([{"sku": "A", "qty": True}], CATALOG)),
        ("qty-string", lambda: quote_order([{"sku": "A", "qty": "2"}], CATALOG)),
        ("unknown-sku", lambda: quote_order([{"sku": "Z", "qty": 1}], CATALOG)),
        ("empty-sku", lambda: quote_order([{"sku": " ", "qty": 1}], CATALOG)),
        ("bad-price", lambda: quote_order([{"sku": "A", "qty": 1}], {"A": {"price": "-1.00"}})),
        ("dup-catalog-sku", lambda: quote_order([{"sku": "A", "qty": 1}], {" A ": {"price": "1.00"}, "A": {"price": "2.00"}})),
        (
            "bad-promo-rate",
            lambda: quote_order(cart, CATALOG, promotions=[{"id": "p", "type": "percent", "rate": 101, "scope": {"all": True}}]),
        ),
        (
            "dup-promo-id",
            lambda: quote_order(
                cart,
                CATALOG,
                promotions=[
                    {"id": "p", "type": "percent", "rate": 10, "scope": {"all": True}},
                    {"id": "p", "type": "percent", "rate": 20, "scope": {"all": True}},
                ],
            ),
        ),
        (
            "bad-scope",
            lambda: quote_order(cart, CATALOG, promotions=[{"id": "p", "type": "percent", "rate": 10, "scope": {"sku": "A", "all": True}}]),
        ),
        (
            "coupon-expired",
            lambda: quote_order(
                cart,
                CATALOG,
                coupon={"code": "C", "type": "fixed", "value": "1.00", "valid_until": "2025-01-30"},
                now="2025-01-31",
            ),
        ),
        (
            "coupon-not-yet",
            lambda: quote_order(
                cart,
                CATALOG,
                coupon={"code": "C", "type": "fixed", "value": "1.00", "valid_from": "2025-02-01"},
                now="2025-01-31",
            ),
        ),
        (
            "coupon-dated-without-now",
            lambda: quote_order(cart, CATALOG, coupon={"code": "C", "type": "fixed", "value": "1.00", "valid_from": "2025-01-01"}),
        ),
        (
            "coupon-min-total",
            lambda: quote_order(cart, CATALOG, coupon={"code": "C", "type": "fixed", "value": "1.00", "min_total": "100.00"}),
        ),
        (
            "coupon-bad-percent",
            lambda: quote_order(cart, CATALOG, coupon={"code": "C", "type": "percent", "value": 0}),
        ),
        ("bad-tax", lambda: quote_order(cart, CATALOG, tax_rate="101")),
        ("bad-now", lambda: quote_order(cart, CATALOG, now="2025-13-40")),
    ]
    for label, fn in error_cases:
        try:
            fn()
        except ValueError:
            continue
        except Exception as exc:  # noqa: BLE001
            failures.append(f"{label}: 期望 ValueError 实际 {exc!r}")
            continue
        failures.append(f"{label}: 应抛 ValueError")

    payload = {
        "cart": cart,
        "catalog": CATALOG,
        "promotions": promos,
        "coupon": {
            "code": "SAVE10",
            "type": "percent",
            "value": 10,
            "min_total": "30.00",
            "valid_from": "2025-01-01",
            "valid_until": "2025-01-31",
        },
        "tax_rate": "8.25",
        "now": "2025-01-31",
    }
    try:
        code, stdout, stderr = run_cli(workspace, payload)
        if code != 0:
            failures.append(f"CLI 合法输入退出码 {code}: {stderr[:200]}")
        else:
            try:
                parsed = json.loads(stdout)
            except json.JSONDecodeError as exc:
                failures.append(f"CLI 输出不是 JSON: {exc!r}")
            else:
                if parsed != EXPECTED["coupon_percent"]:
                    failures.append(f"CLI 输出与期望不符: {parsed!r}")
        bad = copy.deepcopy(payload)
        bad["coupon"]["valid_until"] = "2025-01-30"
        code, _, stderr = run_cli(workspace, bad)
        if code != 2 or not stderr.strip():
            failures.append(f"CLI 非法输入应退出码 2 并输出 stderr，实际 {code} / {stderr[:100]!r}")
    except Exception as exc:  # noqa: BLE001
        failures.append(f"CLI 测试异常: {exc!r}")

    failures = [failure for failure in failures if failure]
    if failures:
        print(json.dumps({"passed": False, "detail": "; ".join(failures[:4])}, ensure_ascii=False))
        return 1
    print(json.dumps({"passed": True, "detail": "计价规格、异常与 CLI 通过"}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
