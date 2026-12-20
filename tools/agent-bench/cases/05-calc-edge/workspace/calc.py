"""Small numeric helpers."""


def parse_number(s: str):
    if not isinstance(s, str):
        raise ValueError("not a string")
    text = s.strip().replace(",", "")
    if not text:
        return 0.0
    try:
        return float(text)
    except ValueError:
        raise ValueError(f"invalid number: {s!r}")


def divide(a, b, places=2):
    return round(a / b, places)


def percent(part, whole):
    return round(part / whole * 100, 1)
