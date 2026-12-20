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
    for raw in promotions:
        if not isinstance(raw, dict):
            raise ValueError("promotion must be an object")
        minimum = raw.get("min_subtotal")
        normalized.append(
            {
                "id": raw.get("id"),
                "type": raw.get("type", "percent"),
                "rate": raw.get("rate"),
                "scope": raw.get("scope", {"all": True}),
                "min_subtotal": None if minimum is None else parse_money(minimum, "min_subtotal"),
            }
        )
    return normalized


def promotion_applies(promo: dict[str, object], sku: str, category: str, line_subtotal: Decimal) -> bool:
    scope = promo["scope"]
    if not isinstance(scope, dict):
        return False
    if "all" in scope:
        return True
    if "sku" in scope:
        return sku == scope["sku"]
    return category == scope.get("category")


def select_promotion(
    promotions: list[dict[str, object]], sku: str, category: str, line_subtotal: Decimal
) -> tuple[dict[str, object] | None, Decimal]:
    for promo in promotions:
        if promotion_applies(promo, sku, category, line_subtotal):
            rate = Decimal(str(promo["rate"]))
            return promo, quantize(line_subtotal * rate / Decimal(100))
    return None, Decimal("0.00")
