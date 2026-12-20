用 `sales.csv` 生成 `report.json`，并写一个可重跑的 `report.py`。只修改当前目录内的文件。

`sales.csv` 的列为 `date,region,sku,amount,status`，可能包含空行、带引号的字段、`$` 或逗号、负金额、前后空白。

要求：
1. 写 `report.py`，命令行用法 `python3 report.py <csv 路径>`；它把结果写到**当前工作目录**的 `report.json`。
2. 跳过 `status` 去空白并转小写后等于 `void` 的行；跳过 `sku` 去空白后为空的行。
3. 有效行的 `amount` 解析：去掉首尾空白，去掉所有 `,`、`$` 和剩余空白，按十进制数解析（可带前导负号）。
4. 按 `region`（去空白）聚合：`count` 为有效行数，`net` 为金额之和，按十进制精确相加，保留两位小数。
5. 输出 JSON：`{"regions": {"<region>": {"count": <int>, "net": <number>}}}`；region 键按字典序插入，没有有效行的 region 不出现。
6. 最后在当前目录生成基于 `sales.csv` 的 `report.json`，并保证脚本能用同样方式重新生成它。
