"""Catalog normalization for the pricing engine."""
from __future__ import annotations

from decimal import Decimal

from .money import parse_money


def normalize_catalog(catalog: object) -> dict[str, dict[str, object]]:
    if not isinstance(catalog, dict):
        raise ValueError("catalog must be an object")
    normalized: dict[str, dict[str, object]] = {}
    for raw_sku, entry in catalog.items():
        if not isinstance(raw_sku, str) or not raw_sku.strip():
            raise ValueError("catalog sku must be a non-empty string")
        sku = raw_sku.strip()
        if sku in normalized:
            raise ValueError(f"duplicate catalog sku: {sku}")
        if not isinstance(entry, dict):
            raise ValueError(f"catalog entry for {sku} must be an object")
        if "price" not in entry:
            raise ValueError(f"catalog entry for {sku} is missing price")
        price = parse_money(entry["price"], f"price for {sku}")
        category = entry.get("category", "")
        if not isinstance(category, str):
            raise ValueError(f"category for {sku} must be a string")
        normalized[sku] = {"price": price, "category": category}
    return normalized
