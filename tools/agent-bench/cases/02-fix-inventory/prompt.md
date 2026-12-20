修复 `inventory.py` 中的 `apply_transactions`，让行为符合下面规格。只修改当前目录内的文件。

签名：`apply_transactions(inventory: dict[str, int], transactions: list[dict]) -> tuple[dict[str, int], list[str]]`

1. 返回新的库存字典和错误列表；不得修改传入的 `inventory` 或任何交易记录。
2. 所有 SKU（包括输入库存的键与交易里的 sku）先 `strip()` 再转大写。规范化后同名的库存键要合并相加。SKU 为空时追加错误 `invalid_sku` 并跳过该交易。
3. 交易类型先 `strip()` 再转小写。类型既不是 `sale`、`return`、`restock` 时，追加 `unknown:<type 的原始值>` 并跳过，不再校验数量。
4. `qty` 必须是整数（`bool` 不算整数）且大于 0，否则追加 `invalid_qty` 并跳过。
5. `sale`：库存足够时扣减；不足时库存不变并追加 `insufficient:<规范化 SKU>`。库存可以降到 0，但不要删除键；原本不存在的 SKU 因余额不足时也不要创建。
6. `return` 和 `restock`：增加数量；原本不存在的 SKU 从 0 开始加。
7. 错误按交易出现顺序追加。

工作区的 `tests/test_inventory.py` 是公开测试，可用 `python3 -m pytest -q` 运行。完成后把修改保存在当前目录。
