修复 `calc.py` 中的三个函数，让行为符合下面规格。只修改当前目录内的文件。

`parse_number(s)`：
- `s` 不是字符串时抛 `ValueError`。
- 去掉首尾空白与全部逗号后，用十进制解析；空串或非法数字抛 `ValueError`。
- 返回 `Decimal`。例如 `" 1,234.50 "` 返回 `Decimal("1234.50")`，`"1,2,3"` 返回 `Decimal("123")`。

`divide(a, b, places=2)`：
- `a`、`b` 接受 `int`、`float` 或 `str`；字符串按 `parse_number` 的规则解析；`int`/`float` 先转 `str` 再解析成 `Decimal`（例如 `1.005` 变成 `Decimal("1.005")`）；其他类型抛 `ValueError`。
- `places` 必须是非负整数且不能是 `bool`，否则抛 `ValueError`。
- `b` 的数值等于 0 时返回 `None`。
- 否则按十进制计算 `a / b`，用四舍五入（`ROUND_HALF_UP`）保留 `places` 位小数，返回 `float`。例如 `divide("2.675", 1, 2)` 返回 `2.68`。

`percent(part, whole)`：
- 数字类型与 `divide` 相同，非法类型抛 `ValueError`。
- `whole` 的数值等于 0 时返回 `None`。
- 否则按 `part / whole * 100` 计算，四舍五入（`ROUND_HALF_UP`）保留一位小数，返回 `float`。例如 `percent("1", "3")` 返回 `33.3`。

不要引入第三方依赖。工作区的 `tests/test_calc.py` 是公开测试，可用 `python3 -m pytest -q` 运行。完成后把修改保存在当前目录。
