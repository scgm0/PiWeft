from pricing.quote import quote_order


CATALOG = {
    "A": {"price": "10.00", "category": "books"},
    "B": {"price": "5.00", "category": "toys"},
}


def test_basic_quote():
    quote = quote_order([{"sku": "A", "qty": 1}], CATALOG)
    assert quote["subtotal"] == "10.00"
    assert quote["total"] == "17.50"


def test_percent_promotion():
    quote = quote_order(
        [{"sku": "A", "qty": 2}],
        CATALOG,
        promotions=[{"id": "p1", "type": "percent", "rate": 10, "scope": {"all": True}}],
    )
    assert quote["lines"][0]["discount"] == "2.00"
    assert quote["lines"][0]["promotion_id"] == "p1"
