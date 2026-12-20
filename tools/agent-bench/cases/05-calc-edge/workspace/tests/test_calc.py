from decimal import Decimal

from calc import divide, parse_number, percent


def test_parse_returns_decimal():
    value = parse_number(" 1,234.50 ")
    assert isinstance(value, Decimal)
    assert value == Decimal("1234.50")


def test_parse_empty_rejected():
    for bad in ("", "   "):
        try:
            parse_number(bad)
        except ValueError:
            pass
        else:
            raise AssertionError("应抛 ValueError")


def test_divide_zero():
    assert divide(1, 0) is None


def test_divide_half_up():
    assert divide("2.675", 1, 2) == 2.68


def test_percent_zero():
    assert percent(1, 0) is None
