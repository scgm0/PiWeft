"""SemVer range matching."""
from __future__ import annotations

from .version import Version, parse_version


def satisfies(version: str | Version, constraint: str) -> bool:
    parsed = parse_version(version) if isinstance(version, str) else version
    if constraint.strip() == "*":
        return True
    for token in constraint.split():
        if token.startswith(">="):
            if not parsed >= parse_version(token[2:]):
                return False
        elif token.startswith("<="):
            if not parsed <= parse_version(token[2:]):
                return False
        elif token.startswith(">"):
            if not parsed > parse_version(token[1:]):
                return False
        elif token.startswith("<"):
            if not parsed < parse_version(token[1:]):
                return False
        elif token.startswith("="):
            if not parsed == parse_version(token[1:]):
                return False
        elif token.startswith("^"):
            base = parse_version(token[1:])
            if not parsed >= base:
                return False
            if not parsed < Version(f"{base.major + 1}.0.0"):
                return False
        elif token.startswith("~"):
            base = parse_version(token[1:])
            if not parsed >= base:
                return False
        else:
            if not parsed == parse_version(token):
                return False
    return True
