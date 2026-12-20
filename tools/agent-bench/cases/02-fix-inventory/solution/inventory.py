"""Reference solution (not part of the task workspace)."""


def _norm_sku(value) -> str:
    if not isinstance(value, str):
        return ""
    return value.strip().upper()


def apply_transactions(inventory: dict[str, int], transactions: list[dict]):
    stock: dict[str, int] = {}
    for raw_sku, qty in inventory.items():
        sku = _norm_sku(raw_sku)
        if sku:
            stock[sku] = stock.get(sku, 0) + qty
    errors: list[str] = []
    for txn in transactions:
        raw_sku = txn.get("sku")
        sku = _norm_sku(raw_sku)
        raw_type = txn.get("type")
        if not sku:
            errors.append("invalid_sku")
            continue
        kind = raw_type.strip().lower() if isinstance(raw_type, str) else ""
        if kind not in ("sale", "return", "restock"):
            errors.append(f"unknown:{raw_type}")
            continue
        qty = txn.get("qty")
        if isinstance(qty, bool) or not isinstance(qty, int) or qty <= 0:
            errors.append("invalid_qty")
            continue
        if kind == "sale":
            available = stock.get(sku, 0)
            if available < qty:
                errors.append(f"insufficient:{sku}")
                continue
            stock[sku] = available - qty
        else:
            stock[sku] = stock.get(sku, 0) + qty
    return stock, errors
