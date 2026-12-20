在当前目录实现 `slugify.py` 中的 `slugify(text)`。只修改当前目录内的文件。

规则：
1. 先用 Unicode NFKD 分解，再丢弃所有非 ASCII 字符（é 变成 e，日本語 被丢弃）。
2. 转为小写。
3. 把连续的 `[a-z0-9]` 之外的字符替换成一个 `-`。
4. 去掉首尾的 `-`；结果为空时返回空字符串。

不要引入第三方依赖；保留 `slugify.py` 中的函数名和参数。工作区的 `tests/test_slugify.py` 是公开测试，可用 `python3 -m pytest -q` 运行。完成后把修改保存在当前目录。
