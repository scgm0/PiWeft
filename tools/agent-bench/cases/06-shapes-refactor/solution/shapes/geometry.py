"""Reference solution (not part of the task workspace)."""


def _require_non_negative(*values: float) -> None:
    if any(value < 0 for value in values):
        raise ValueError("negative dimension")


def rect_area(width: float, height: float) -> float:
    _require_non_negative(width, height)
    return width * height


def triangle_area(base: float, height: float) -> float:
    _require_non_negative(base, height)
    return base * height / 2
