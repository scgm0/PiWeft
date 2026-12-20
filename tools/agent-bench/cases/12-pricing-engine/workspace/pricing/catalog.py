"""Catalog normalization for the pricing engine."""
from __future__ import annotations

from .money import parse_money


def normalize_catalog(catalog: object) -> dict[str, dict[str, object]]:
    if not isinstance(catalog, dict):
        raise ValueError("catalog must be an object")
    normalized: dict[str, dict[str, object]] = {}
    for sku, entry in catalog.items():
        if not isinstance(entry, dict):
            raise ValueError(f"catalog entry for {sku} must be an object")
        normalized[sku] = {
            "price": parse_money(entry.get("price"), f"price for {sku}"),
            "category": entry.get("category", ""),
        }
    return normalized
