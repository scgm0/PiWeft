from inventory import apply_transactions


def test_sale():
    inv, errors = apply_transactions({"A": 5}, [{"type": "sale", "sku": "A", "qty": 2}])
    assert inv == {"A": 3}
    assert errors == []


def test_return():
    inv, errors = apply_transactions({"A": 5}, [{"type": "return", "sku": "A", "qty": 3}])
    assert inv == {"A": 8}
    assert errors == []


def test_sku_normalization():
    inv, errors = apply_transactions(
        {"A": 5}, [{"type": "sale", "sku": " a ", "qty": 2}]
    )
    assert inv == {"A": 3}
    assert errors == []
