"""Reference solution (not part of the task workspace)."""
from decimal import Decimal, ROUND_HALF_UP


def parse_number(s: str) -> Decimal:
    if not isinstance(s, str):
        raise ValueError("not a string")
    text = s.strip().replace(",", "")
    if not text:
        raise ValueError("empty number")
    try:
        return Decimal(text)
    except Exception as exc:  # noqa: BLE001
        raise ValueError(f"invalid number: {s!r}") from exc


def _to_decimal(value) -> Decimal:
    if isinstance(value, bool):
        raise ValueError("bool is not a number")
    if isinstance(value, str):
        return parse_number(value)
    if isinstance(value, (int, float)):
        if value != value or value in (float("inf"), float("-inf")):
            raise ValueError("non-finite number")
        return Decimal(str(value))
    raise ValueError(f"unsupported number type: {type(value).__name__}")


def _places(places) -> int:
    if isinstance(places, bool) or not isinstance(places, int) or places < 0:
        raise ValueError("places must be a non-negative integer")
    return places


def _round_half_up(value: Decimal, places: int) -> Decimal:
    quantum = Decimal(1).scaleb(-places)
    return value.quantize(quantum, rounding=ROUND_HALF_UP)


def divide(a, b, places=2) -> float | None:
    decimal_a = _to_decimal(a)
    decimal_b = _to_decimal(b)
    digits = _places(places)
    if decimal_b == 0:
        return None
    return float(_round_half_up(decimal_a / decimal_b, digits))


def percent(part, whole) -> float | None:
    decimal_part = _to_decimal(part)
    decimal_whole = _to_decimal(whole)
    if decimal_whole == 0:
        return None
    return float(_round_half_up(decimal_part * 100 / decimal_whole, 1))
