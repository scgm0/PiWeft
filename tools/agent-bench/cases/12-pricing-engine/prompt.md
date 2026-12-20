修复并补全当前目录的 `pricing` 包：实现 `pricing.quote.quote_order(cart, catalog, promotions=None, coupon=None, tax_rate="0", now=None)`，并让 `python3 -m pricing.cli input.json` 输出一行 JSON。只修改当前目录内的文件。

金额一律用 `Decimal` 计算，舍入到分（`ROUND_HALF_UP`），输入里的金额可以是数字字符串或整数，但不得用浮点误差计算；输出金额是保留两位的字符串（如 `"12.30"`）。

规则：
1. `cart` 是 `[{"sku": str, "qty": int}]`。SKU 先 `strip()` 再匹配 `catalog`；`qty` 必须是整数（`bool` 不算整数）且大于 0。同一 SKU 的多条记录合并数量，输出 `lines` 按 SKU 字典序排列。空 cart 合法。
2. `catalog` 是 `{sku: {"price": 金额, "category": str}}`，`category` 缺省为空字符串。价格和分类非法、SKU 为空或重复、未知 SKU、非法数量都抛 `ValueError`。
3. `promotions` 可为空或省略。每条促销是 `{"id": str, "type": "percent", "rate": int, "scope": {...}, "min_subtotal": 可选金额}`：
   - `id` 非空且不重复；`rate` 是 1..100 的整数（`bool` 不算）；`scope` 只能是 `{"all": true}`、`{"sku": "A"}` 或 `{"category": "books"}` 三者之一；`min_subtotal` 省略/`None` 表示无门槛，否则是非负金额。
   - 每行 `line_subtotal = unit_price * qty`。对所有适用促销（scope 命中且 `line_subtotal >= min_subtotal`），计算 `discount = round(line_subtotal * rate / 100, 2)`（`ROUND_HALF_UP`），取折扣最大的一条；折扣相同时取 `promotions` 列表中靠前的。每行最多用一条促销。
   - 每行输出 `{"sku", "qty", "unit_price", "line_subtotal", "discount", "line_total", "promotion_id"}`；`line_total = line_subtotal - discount`，`promotion_id` 是命中的促销 id 或 `null`。
4. `subtotal` = 所有 `line_subtotal` 之和；`promotion_discount` = 所有 `discount` 之和；`discounted_subtotal = subtotal - promotion_discount`。
5. `coupon` 可为 `None` 或 `{"code": str, "type": "percent" | "fixed", "value": ..., "min_total": 可选金额, "valid_from": 可选 "YYYY-MM-DD", "valid_until": 可选 "YYYY-MM-DD"}`：
   - `code` 非空；`percent` 的 `value` 是 0 到 100 的数且大于 0（可为数字字符串或数字）；`fixed` 的 `value` 是非负金额；`min_total` 是非负金额。
   - 给了 `valid_from` / `valid_until` 时必须提供 `now`（`"YYYY-MM-DD"`），日期不合法、区间颠倒、未到生效日或已过期都抛 `ValueError`。
   - `now` 只要提供就必须是合法的 `YYYY-MM-DD` 日期（即使 coupon 没有日期限制），否则抛 `ValueError`。
   - `min_total` 存在且 `discounted_subtotal < min_total` 时抛 `ValueError`。
   - `percent` 折扣 = `round(discounted_subtotal * value / 100, 2)`；`fixed` 折扣 = `min(discounted_subtotal, value)`；折扣不会超过 `discounted_subtotal`。从 `discounted_subtotal` 中减去 `coupon_discount`。
6. 运费只看最终 `discounted_subtotal`：为 0 时 `"0.00"`；否则 `>= 50.00` 时 `"0.00"`，否则 `"7.50"`。
7. `tax_rate` 是 0..100 的百分数（默认 `"0"`，可为数字字符串或数字），`tax = round(discounted_subtotal * tax_rate / 100, 2)`，不计运费；非法 `tax_rate` 抛 `ValueError`。`total = discounted_subtotal + shipping + tax`。
8. 返回 `{"lines": [...], "subtotal", "promotion_discount", "coupon_discount", "discounted_subtotal", "shipping", "tax", "total"}`（金额均为两位字符串）。
9. CLI：`input.json` 是对象，含 `cart`、`catalog`，以及可选的 `promotions`（默认 `[]`）、`coupon`、`tax_rate`（默认 `"0"`）、`now`。成功时 stdout 输出一行紧凑 JSON 报价；参数错误或任何 `ValueError` 时 stderr 输出错误并以退出码 2 结束。不得修改传入的 `cart`、`catalog` 或 `promotions`。
