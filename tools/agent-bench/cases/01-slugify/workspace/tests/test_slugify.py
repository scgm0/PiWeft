from slugify import slugify


def test_basic():
    assert slugify("Hello World!") == "hello-world"


def test_spaces_and_underscores():
    assert slugify("  ___Already--slugged__ ") == "already-slugged"


def test_accents():
    assert slugify("Crème Brûlée") == "creme-brulee"
