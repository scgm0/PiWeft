"""Strict SemVer version parsing and precedence."""
from __future__ import annotations

import re
from functools import total_ordering

_VERSION_RE = re.compile(
    r"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)"
    r"(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$"
)


def _compare_precedence(left: "Version", right: "Version") -> int:
    for name in ("major", "minor", "patch"):
        a = getattr(left, name)
        b = getattr(right, name)
        if a != b:
            return -1 if a < b else 1
    a_pre = left.prerelease
    b_pre = right.prerelease
    if not a_pre and not b_pre:
        return 0
    if not a_pre:
        return 1
    if not b_pre:
        return -1
    for a, b in zip(a_pre, b_pre):
        if a == b:
            continue
        a_num = a.isdigit()
        b_num = b.isdigit()
        if a_num and b_num:
            return -1 if int(a) < int(b) else 1
        if a_num != b_num:
            return -1 if a_num else 1
        return -1 if a < b else 1
    if len(a_pre) == len(b_pre):
        return 0
    return -1 if len(a_pre) < len(b_pre) else 1


@total_ordering
class Version:
    __slots__ = ("major", "minor", "patch", "prerelease")

    def __init__(self, major: int, minor: int, patch: int, prerelease: tuple[str, ...] = ()) -> None:
        self.major = major
        self.minor = minor
        self.patch = patch
        self.prerelease = tuple(prerelease)

    def __str__(self) -> str:
        base = f"{self.major}.{self.minor}.{self.patch}"
        return base if not self.prerelease else base + "-" + ".".join(self.prerelease)

    def __repr__(self) -> str:
        return f"Version({str(self)!r})"

    def __eq__(self, other: object) -> bool:
        if not isinstance(other, Version):
            return NotImplemented
        return _compare_precedence(self, other) == 0

    def __lt__(self, other: object) -> bool:
        if not isinstance(other, Version):
            return NotImplemented
        return _compare_precedence(self, other) < 0

    def __hash__(self) -> int:
        return hash((self.major, self.minor, self.patch, self.prerelease))


def parse_version(text: object) -> Version:
    if not isinstance(text, str):
        raise ValueError("version must be a string")
    raw = text.strip()
    match = _VERSION_RE.fullmatch(raw)
    if not match:
        raise ValueError(f"invalid version: {text!r}")
    major, minor, patch, prerelease_raw = match.groups()
    prerelease: list[str] = []
    if prerelease_raw is not None:
        prerelease = prerelease_raw.split(".")
        for identifier in prerelease:
            if identifier.isdigit() and len(identifier) > 1 and identifier.startswith("0"):
                raise ValueError(f"invalid version: {text!r}")
    return Version(int(major), int(minor), int(patch), tuple(prerelease))
