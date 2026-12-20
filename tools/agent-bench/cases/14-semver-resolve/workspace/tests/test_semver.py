from semver.range import satisfies
from semver.resolver import resolve
from semver.version import parse_version


def test_basic_version_order():
    assert parse_version("1.0.0") > parse_version("0.9.9")
    assert str(parse_version(" 1.2.3 ")) == "1.2.3"


def test_basic_range():
    assert satisfies("1.2.3", ">=1.0.0 <2.0.0")
    assert not satisfies("2.0.0", "^1.2.3")


def test_basic_resolve():
    registry = {"a": [{"version": "1.0.0"}, {"version": "1.2.0"}]}
    assert resolve({"a": "^1.0.0"}, registry) == {"a": "1.2.0"}
