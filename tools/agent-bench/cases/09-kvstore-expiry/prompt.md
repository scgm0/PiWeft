修复 `kvstore.py` 中的 `Store`，让行为符合下面规格。只修改当前目录内的文件。

1. 键必须完整匹配 `^[A-Za-z0-9_.-]+$`（注意结尾不能多出换行）；否则 `set` 抛 `ValueError`。
2. `ttl` 必须是 `int`（`bool` 不算）且 `>= 0`，否则 `set` 抛 `ValueError`。
3. `set(key, value, ttl=0, now=None)`：`now` 默认取 `time.time()`，测试会传入整数。`ttl == 0` 表示永不过期（`expires_at` 为 `None`）；否则 `expires_at = now + ttl`。同一 key 连续 `set` 时 `version` 从 1 开始每次加 1；`delete` 后记录不存在，再次 `set` 从 1 开始。返回记录字典 `{"key": key, "value": value, "expires_at": expires_at, "version": version}`，并立即持久化到文件。
4. `get(key, now=None)`：不存在返回 `None`；存在但 `expires_at` 不为 `None` 且 `now >= expires_at` 时视为过期，删除该记录并立即保存，返回 `None`；否则返回 `value`。
5. `delete(key, now=None)`：删除记录并保存。只有原本存在且未过期时返回 `True`；不存在或已过期（过期记录同样删除）返回 `False`。
6. `keys(now=None)`：返回所有未过期 key，按字典序升序的列表；不要求清理过期记录。
7. 重新 `Store(path)` 应能读到文件里已保存的记录；文件不存在视为空存储。

不要引入第三方依赖。工作区的 `tests/test_kvstore.py` 是公开测试，可用 `python3 -m pytest -q` 运行。完成后把修改保存在当前目录。
