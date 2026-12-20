"""Decimal money helpers for the pricing engine."""
from __future__ import annotations

from decimal import Decimal, InvalidOperation, ROUND_HALF_EVEN

CENT = Decimal("0.01")


def parse_money(value: object, name: str, *, allow_negative: bool = False) -> Decimal:
    try:
        raw = Decimal(str(value))
    except (InvalidOperation, ValueError) as exc:
        raise ValueError(f"{name} is not a valid number") from exc
    if not allow_negative and raw < 0:
        raise ValueError(f"{name} must be non-negative")
    return raw.quantize(CENT, rounding=ROUND_HALF_EVEN)


def parse_percent(value: object, name: str) -> Decimal:
    try:
        return Decimal(str(value))
    except (InvalidOperation, ValueError) as exc:
        raise ValueError(f"{name} is not a valid number") from exc


def quantize(value: Decimal) -> Decimal:
    return value.quantize(CENT, rounding=ROUND_HALF_EVEN)


def format_money(value: Decimal) -> str:
    return f"{quantize(value):.2f}"
