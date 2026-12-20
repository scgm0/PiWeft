"""Order quoting for the pricing engine."""
from __future__ import annotations

from decimal import Decimal

from .catalog import normalize_catalog
from .money import format_money, parse_percent, quantize
from .promotions import normalize_promotions, select_promotion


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
    if not isinstance(cart, list):
        raise ValueError("cart must be a list")

    lines: list[dict[str, object]] = []
    subtotal = Decimal("0.00")
    promotion_discount = Decimal("0.00")
    for raw in cart:
        sku = raw["sku"]
        qty = raw["qty"]
        entry = normalized_catalog[sku]
        unit_price = entry["price"]
        category = entry["category"]
        line_subtotal = quantize(unit_price * qty)
        promo, discount = select_promotion(normalized_promotions, sku, category, line_subtotal)
        subtotal += line_subtotal
        promotion_discount += discount
        lines.append(
            {
                "sku": sku,
                "qty": qty,
                "unit_price": format_money(unit_price),
                "line_subtotal": format_money(line_subtotal),
                "discount": format_money(discount),
                "line_total": format_money(line_subtotal - discount),
                "promotion_id": None if promo is None else promo["id"],
            }
        )

    tax = quantize(subtotal * rate / Decimal(100))
    discounted_subtotal = subtotal - promotion_discount
    coupon_discount = Decimal("0.00")
    if isinstance(coupon, dict) and coupon.get("type") == "percent":
        coupon_discount = quantize(discounted_subtotal * Decimal(str(coupon.get("value", 0))) / Decimal(100))
    shipping = Decimal("0.00") if subtotal >= Decimal("50.00") else Decimal("7.50")
    total = discounted_subtotal - coupon_discount + shipping + tax
    return {
        "lines": lines,
        "subtotal": format_money(subtotal),
        "promotion_discount": format_money(promotion_discount),
        "coupon_discount": format_money(coupon_discount),
        "discounted_subtotal": format_money(discounted_subtotal - coupon_discount),
        "shipping": format_money(shipping),
        "tax": format_money(tax),
        "total": format_money(total),
    }
