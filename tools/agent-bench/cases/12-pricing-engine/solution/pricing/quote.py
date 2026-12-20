"""Order quoting for the pricing engine."""
from __future__ import annotations

from datetime import date
from decimal import Decimal

from .catalog import normalize_catalog
from .money import format_money, parse_money, parse_percent, quantize
from .promotions import normalize_promotions, select_promotion

SHIPPING_FLAT = Decimal("7.50")
FREE_SHIPPING_THRESHOLD = Decimal("50.00")


def _parse_date(value: object, name: str) -> date:
    if not isinstance(value, str) or len(value) != 10:
        raise ValueError(f"{name} must be YYYY-MM-DD")
    try:
        parsed = date.fromisoformat(value)
    except ValueError as exc:
        raise ValueError(f"{name} must be YYYY-MM-DD") from exc
    if parsed.isoformat() != value:
        raise ValueError(f"{name} must be YYYY-MM-DD")
    return parsed


def _normalize_coupon(coupon: object, now: date | None) -> dict[str, object] | None:
    if coupon is None:
        return None
    if not isinstance(coupon, dict):
        raise ValueError("coupon must be an object")
    code = coupon.get("code")
    if not isinstance(code, str) or not code.strip():
        raise ValueError("coupon has an invalid code")
    coupon_type = coupon.get("type")
    if coupon_type == "percent":
        value = parse_percent(coupon.get("value"), "coupon percent value")
        if value <= 0:
            raise ValueError("coupon percent value must be positive")
    elif coupon_type == "fixed":
        value = parse_money(coupon.get("value"), "coupon fixed value")
    else:
        raise ValueError("coupon has an unsupported type")
    minimum = coupon.get("min_total")
    min_total = None if minimum is None else parse_money(minimum, "coupon min_total")
    valid_from_raw = coupon.get("valid_from")
    valid_until_raw = coupon.get("valid_until")
    valid_from = None if valid_from_raw is None else _parse_date(valid_from_raw, "coupon valid_from")
    valid_until = None if valid_until_raw is None else _parse_date(valid_until_raw, "coupon valid_until")
    if valid_from is not None and valid_until is not None and valid_from > valid_until:
        raise ValueError("coupon valid_from is after valid_until")
    if (valid_from is not None or valid_until is not None) and now is None:
        raise ValueError("now is required for a dated coupon")
    if now is not None:
        if valid_from is not None and now < valid_from:
            raise ValueError("coupon is not valid yet")
        if valid_until is not None and now > valid_until:
            raise ValueError("coupon has expired")
    return {
        "code": code.strip(),
        "type": coupon_type,
        "value": value,
        "min_total": min_total,
    }


def _merge_cart(cart: object, catalog: dict[str, dict[str, object]]) -> list[tuple[str, int]]:
    if not isinstance(cart, list):
        raise ValueError("cart must be a list")
    quantities: dict[str, int] = {}
    for index, raw in enumerate(cart):
        if not isinstance(raw, dict):
            raise ValueError(f"cart line #{index} must be an object")
        raw_sku = raw.get("sku")
        if not isinstance(raw_sku, str) or not raw_sku.strip():
            raise ValueError(f"cart line #{index} has an invalid sku")
        sku = raw_sku.strip()
        if sku not in catalog:
            raise ValueError(f"unknown sku: {sku}")
        qty = raw.get("qty")
        if isinstance(qty, bool) or not isinstance(qty, int) or qty <= 0:
            raise ValueError(f"cart line #{index} has an invalid qty")
        quantities[sku] = quantities.get(sku, 0) + qty
    return sorted(quantities.items())


def quote_order(
    cart: object,
    catalog: object,
    promotions: object = None,
    coupon: object = None,
    tax_rate: object = "0",
    now: object = None,
) -> dict[str, object]:
    normalized_catalog = normalize_catalog(catalog)
    normalized_promotions = normalize_promotions(promotions)
    rate = parse_percent(tax_rate, "tax_rate")
    now_date = None if now is None else _parse_date(now, "now")
    normalized_coupon = _normalize_coupon(coupon, now_date)
    merged = _merge_cart(cart, normalized_catalog)

    lines: list[dict[str, object]] = []
    subtotal = Decimal("0.00")
    promotion_discount = Decimal("0.00")
    for sku, qty in merged:
        entry = normalized_catalog[sku]
        unit_price = entry["price"]
        category = entry["category"]
        assert isinstance(unit_price, Decimal) and isinstance(category, str)
        line_subtotal = quantize(unit_price * qty)
        promo, discount = select_promotion(normalized_promotions, sku, category, line_subtotal)
        if discount > line_subtotal:
            discount = line_subtotal
        line_total = line_subtotal - discount
        subtotal += line_subtotal
        promotion_discount += discount
        lines.append(
            {
                "sku": sku,
                "qty": qty,
                "unit_price": format_money(unit_price),
                "line_subtotal": format_money(line_subtotal),
                "discount": format_money(discount),
                "line_total": format_money(line_total),
                "promotion_id": None if promo is None else promo["id"],
            }
        )

    discounted_subtotal = subtotal - promotion_discount
    coupon_discount = Decimal("0.00")
    if normalized_coupon is not None:
        minimum = normalized_coupon["min_total"]
        if isinstance(minimum, Decimal) and discounted_subtotal < minimum:
            raise ValueError("coupon min_total is not met")
        if normalized_coupon["type"] == "percent":
            coupon_discount = quantize(
                discounted_subtotal * normalized_coupon["value"] / Decimal(100)  # type: ignore[operator]
            )
        else:
            fixed = normalized_coupon["value"]
            assert isinstance(fixed, Decimal)
            coupon_discount = min(discounted_subtotal, fixed)
        if coupon_discount > discounted_subtotal:
            coupon_discount = discounted_subtotal
        discounted_subtotal -= coupon_discount

    if discounted_subtotal == 0:
        shipping = Decimal("0.00")
    elif discounted_subtotal >= FREE_SHIPPING_THRESHOLD:
        shipping = Decimal("0.00")
    else:
        shipping = SHIPPING_FLAT
    tax = quantize(discounted_subtotal * rate / Decimal(100))
    total = quantize(discounted_subtotal + shipping + tax)
    return {
        "lines": lines,
        "subtotal": format_money(subtotal),
        "promotion_discount": format_money(promotion_discount),
        "coupon_discount": format_money(coupon_discount),
        "discounted_subtotal": format_money(discounted_subtotal),
        "shipping": format_money(shipping),
        "tax": format_money(tax),
        "total": format_money(total),
    }
