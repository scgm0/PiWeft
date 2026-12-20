class Triangle:
    def __init__(self, base: int, height: int):
        self.base = base
        self.height = height

    def area(self):
        if self.base < 0 or self.height < 0:
            raise ValueError("negative dimension")
        return self.base * self.height / 2
