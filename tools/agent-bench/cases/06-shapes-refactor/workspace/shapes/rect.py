class Rect:
    def __init__(self, width: int, height: int):
        self.width = width
        self.height = height

    def area(self):
        if self.width < 0 or self.height < 0:
            raise ValueError("negative dimension")
        return self.width * self.height
