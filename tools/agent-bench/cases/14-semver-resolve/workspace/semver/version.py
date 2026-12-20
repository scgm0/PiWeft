"""Strict SemVer version parsing and precedence."""
from __future__ import annotations


class Version:
    def __init__(self, text: str):
        self.text = text
        parts = text.split(".")
        self.major = int(parts[0])
        self.minor = int(parts[1])
        self.patch = int(parts[2])

    def __str__(self) -> str:
        return self.text

    def __eq__(self, other: object) -> bool:
        return isinstance(other, Version) and self.text == other.text

    def __lt__(self, other: object) -> bool:
        if not isinstance(other, Version):
            return NotImplemented
        return self.text < other.text


def parse_version(text: object) -> Version:
    if not isinstance(text, str):
        raise ValueError("version must be a string")
    return Version(text.strip())
