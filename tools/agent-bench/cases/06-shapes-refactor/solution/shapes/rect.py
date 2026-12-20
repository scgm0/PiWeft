"""Reference solution (not part of the task workspace)."""
from .geometry import rect_area


class Rect:
    def __init__(self, width: int, height: int):
        self.width = width
        self.height = height

    def area(self):
        return rect_area(self.width, self.height)
