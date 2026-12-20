import sys

from .rect import Rect
from .triangle import Triangle


def main(argv: list[str]) -> int:
    if len(argv) != 4:
        return 2
    kind = argv[1]
    try:
        first = int(argv[2])
        second = int(argv[3])
    except ValueError:
        return 2
    if first < 0 or second < 0:
        print("invalid")
        return 2
    if kind == "rect":
        shape = Rect(first, second)
    elif kind == "triangle":
        shape = Triangle(first, second)
    else:
        return 2
    print(shape.area())
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
