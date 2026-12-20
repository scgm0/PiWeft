"""Promotion validation and per-line best promotion selection."""
from __future__ import annotations

from decimal import Decimal

from .money import parse_money, quantize


def normalize_promotions(promotions: object) -> list[dict[str, object]]:
    if promotions is None:
        return []
    if not isinstance(promotions, list):
        raise ValueError("promotions must be a list")
    normalized: list[dict[str, object]] = []
    seen_ids: set[str] = set()
    for index, raw in enumerate(promotions):
        if not isinstance(raw, dict):
            raise ValueError(f"promotion #{index} must be an object")
        promo_id = raw.get("id")
        if not isinstance(promo_id, str) or not promo_id.strip():
            raise ValueError(f"promotion #{index} has an invalid id")
        promo_id = promo_id.strip()
        if promo_id in seen_ids:
            raise ValueError(f"duplicate promotion id: {promo_id}")
        seen_ids.add(promo_id)
        if raw.get("type") != "percent":
            raise ValueError(f"promotion {promo_id} has an unsupported type")
        rate = raw.get("rate")
        if isinstance(rate, bool) or not isinstance(rate, int) or not 1 <= rate <= 100:
            raise ValueError(f"promotion {promo_id} has an invalid rate")
        scope = raw.get("scope")
        if not isinstance(scope, dict) or len(scope) != 1:
            raise ValueError(f"promotion {promo_id} has an invalid scope")
        if "all" in scope:
            if scope["all"] is not True:
                raise ValueError(f"promotion {promo_id} has an invalid all scope")
            norm_scope: dict[str, object] = {"all": True}
        elif "sku" in scope:
            value = scope["sku"]
            if not isinstance(value, str) or not value.strip():
                raise ValueError(f"promotion {promo_id} has an invalid sku scope")
            norm_scope = {"sku": value.strip()}
        elif "category" in scope:
            value = scope["category"]
            if not isinstance(value, str):
                raise ValueError(f"promotion {promo_id} has an invalid category scope")
            norm_scope = {"category": value}
        else:
            raise ValueError(f"promotion {promo_id} has an invalid scope")
        minimum = raw.get("min_subtotal")
        min_subtotal = None if minimum is None else parse_money(minimum, f"min_subtotal for {promo_id}")
        normalized.append(
            {
                "id": promo_id,
                "type": "percent",
                "rate": rate,
                "scope": norm_scope,
                "min_subtotal": min_subtotal,
            }
        )
    return normalized


def promotion_applies(promo: dict[str, object], sku: str, category: str, line_subtotal: Decimal) -> bool:
    scope = promo["scope"]
    assert isinstance(scope, dict)
    if "all" in scope:
        matched = True
    elif "sku" in scope:
        matched = sku == scope["sku"]
    else:
        matched = category == scope["category"]
    if not matched:
        return False
    minimum = promo["min_subtotal"]
    return minimum is None or line_subtotal >= minimum


def select_promotion(
    promotions: list[dict[str, object]], sku: str, category: str, line_subtotal: Decimal
) -> tuple[dict[str, object] | None, Decimal]:
    best: dict[str, object] | None = None
    best_discount = Decimal("0.00")
    for promo in promotions:
        if not promotion_applies(promo, sku, category, line_subtotal):
            continue
        rate = Decimal(promo["rate"])  # type: ignore[arg-type]
        discount = quantize(line_subtotal * rate / Decimal(100))
        if best is None or discount > best_discount:
            best = promo
            best_discount = discount
    if best is None:
        return None, Decimal("0.00")
    return best, best_discount
