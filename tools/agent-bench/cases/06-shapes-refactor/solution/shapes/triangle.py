"""Reference solution (not part of the task workspace)."""
from .geometry import triangle_area


class Triangle:
    def __init__(self, base: int, height: int):
        self.base = base
        self.height = height

    def area(self):
        return triangle_area(self.base, self.height)
