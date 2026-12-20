重构 `shapes` 包，消除重复的面积计算，保持 CLI 行为不变。只修改当前目录内的文件。

要求：
1. 新建 `shapes/geometry.py`，提供 `rect_area(width, height)` 和 `triangle_area(base, height)`：任一维度为负数时抛 `ValueError`；返回值与现有公式一致（`rect_area(3, 4) == 12`，`triangle_area(6, 4) == 12.0`）。
2. `Rect.area()` 与 `Triangle.area()` 改为调用上面的函数，不要在类里重复面积公式。
3. `python3 -m shapes.cli` 的行为保持不变：
   - `rect 3 4` 输出 `12`；
   - `triangle 6 4` 输出 `12.0`；
   - 任一维度为负时输出 `invalid`，退出码 2；
   - 未知形状或参数个数不对时退出码 2。
4. 不要修改 `tests/test_shapes.py` 中的断言。

工作区的 `tests/test_shapes.py` 是公开测试，可用 `python3 -m pytest -q` 运行。完成后把修改保存在当前目录。
