import pytest

from expr import evaluate


def test_basic_precedence():
    assert evaluate("1 + 2 * 3") == 7


def test_parentheses():
    assert evaluate("(1 + 2) * 3") == 9


def test_unary_and_truncation():
    assert evaluate("-7 / 2") == -3


def test_variables():
    assert evaluate("x * (y + 1)", {"x": 3, "y": 4}) == 15


def test_left_associative_division():
    assert evaluate("20 / 3 / 2") == 3


def test_division_by_zero():
    with pytest.raises(ValueError):
        evaluate("1 / 0")
