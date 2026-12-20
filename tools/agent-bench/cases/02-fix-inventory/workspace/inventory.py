"""Inventory transaction processing."""


def apply_transactions(inventory: dict[str, int], transactions: list[dict]):
    stock = inventory
    errors = []
    for txn in transactions:
        sku = txn["sku"]
        kind = txn["type"]
        qty = txn["qty"]
        if kind == "sale":
            stock[sku] = stock.get(sku, 0) - qty
        elif kind in ("return", "restock"):
            stock[sku] = stock.get(sku, 0) + qty
        else:
            errors.append(f"unknown:{kind}")
    return stock, errors
