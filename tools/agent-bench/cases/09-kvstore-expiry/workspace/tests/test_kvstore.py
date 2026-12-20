from kvstore import Store


def test_set_get_and_version(tmp_path):
    store = Store(tmp_path / "data.json")
    first = store.set("alpha", "one", now=100)
    assert first["version"] == 1
    second = store.set("alpha", "two", now=100)
    assert second["version"] == 2
    assert store.get("alpha", now=100) == "two"


def test_persistence(tmp_path):
    path = tmp_path / "data.json"
    Store(path).set("alpha", "one", now=100)
    assert Store(path).get("alpha", now=100) == "one"


def test_expiry_get(tmp_path):
    store = Store(tmp_path / "data.json")
    store.set("alpha", "one", ttl=10, now=100)
    assert store.get("alpha", now=109) == "one"
    assert store.get("alpha", now=110) is None


def test_keys_sorted_and_unexpired(tmp_path):
    store = Store(tmp_path / "data.json")
    store.set("b", "1", now=100)
    store.set("a", "1", ttl=5, now=100)
    store.set("c", "1", ttl=10, now=100)
    assert store.keys(now=104) == ["a", "b", "c"]
    assert store.keys(now=105) == ["b", "c"]


def test_delete_expired_returns_false(tmp_path):
    store = Store(tmp_path / "data.json")
    store.set("alpha", "one", ttl=5, now=100)
    assert store.delete("alpha", now=105) is False
