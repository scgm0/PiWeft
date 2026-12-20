"""Decimal money helpers for the pricing engine."""
from __future__ import annotations

from decimal import Decimal, InvalidOperation, ROUND_HALF_UP

CENT = Decimal("0.01")


def parse_money(value: object, name: str, *, allow_negative: bool = False) -> Decimal:
    if isinstance(value, bool) or isinstance(value, float) or value is None:
        raise ValueError(f"{name} must be a decimal string or number")
    if isinstance(value, Decimal):
        raw = value
    elif isinstance(value, int):
        raw = Decimal(value)
    elif isinstance(value, str):
        text = value.strip()
        if not text:
            raise ValueError(f"{name} is empty")
        try:
            raw = Decimal(text)
        except InvalidOperation as exc:
            raise ValueError(f"{name} is not a valid number") from exc
    else:
        raise ValueError(f"{name} must be a decimal string or number")
    if not raw.is_finite():
        raise ValueError(f"{name} must be finite")
    if not allow_negative and raw < 0:
        raise ValueError(f"{name} must be non-negative")
    return raw.quantize(CENT, rounding=ROUND_HALF_UP)


def parse_percent(value: object, name: str) -> Decimal:
    if isinstance(value, bool) or isinstance(value, float) or value is None:
        raise ValueError(f"{name} must be a number")
    if isinstance(value, Decimal):
        raw = value
    elif isinstance(value, int):
        raw = Decimal(value)
    elif isinstance(value, str):
        text = value.strip()
        if not text:
            raise ValueError(f"{name} is empty")
        try:
            raw = Decimal(text)
        except InvalidOperation as exc:
            raise ValueError(f"{name} is not a valid number") from exc
    else:
        raise ValueError(f"{name} must be a number")
    if not raw.is_finite() or raw < 0 or raw > 100:
        raise ValueError(f"{name} must be between 0 and 100")
    return raw


def quantize(value: Decimal) -> Decimal:
    result = value.quantize(CENT, rounding=ROUND_HALF_UP)
    return Decimal("0.00") if result == 0 else result


def format_money(value: Decimal) -> str:
    return f"{quantize(value):.2f}"
