from topk import top_k_frequent


def test_basic():
    assert top_k_frequent(["b", "a", "b", "c", "a", "b"], 2) == ["b", "a"]


def test_ties():
    assert top_k_frequent(["z", "y", "x"], 2) == ["x", "y"]


def test_empty():
    assert top_k_frequent([], 3) == []
