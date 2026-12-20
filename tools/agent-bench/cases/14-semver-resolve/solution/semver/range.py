"""SemVer range matching with caret, tilde and wildcard constraints."""
from __future__ import annotations

import re

from .version import Version, parse_version

_WILDCARD_MAJOR = re.compile(r"^(0|[1-9]\d*)\.\*$")
_WILDCARD_MINOR = re.compile(r"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.\*$")


def _comparator_list(text: str) -> list[tuple[str, Version | None]]:
    raw = text.strip()
    if not raw:
        raise ValueError("empty range")
    result: list[tuple[str, Version | None]] = []
    for token in raw.split():
        if token == "*":
            result.append(("any", None))
            continue
        if token.startswith("^"):
            version = parse_version(token[1:])
            if version.major > 0:
                upper = Version(version.major + 1, 0, 0)
            elif version.minor > 0:
                upper = Version(0, version.minor + 1, 0)
            else:
                upper = Version(0, 0, version.patch + 1)
            result.extend([(">=", version), ("<", upper)])
            continue
        if token.startswith("~"):
            version = parse_version(token[1:])
            upper = Version(version.major, version.minor + 1, 0)
            result.extend([(">=", version), ("<", upper)])
            continue
        matched_operator = False
        for op in (">=", "<=", ">", "<", "="):
            if token.startswith(op):
                version = parse_version(token[len(op):])
                result.append((op, version))
                matched_operator = True
                break
        if matched_operator:
            continue
        wildcard_major = _WILDCARD_MAJOR.fullmatch(token)
        if wildcard_major:
            major = int(wildcard_major.group(1))
            result.extend([(">=", Version(major, 0, 0)), ("<", Version(major + 1, 0, 0))])
            continue
        wildcard_minor = _WILDCARD_MINOR.fullmatch(token)
        if wildcard_minor:
            major = int(wildcard_minor.group(1))
            minor = int(wildcard_minor.group(2))
            result.extend([(">=", Version(major, minor, 0)), ("<", Version(major, minor + 1, 0))])
            continue
        result.append(("=", parse_version(token)))
    return result


def satisfies(version: str | Version, constraint: str) -> bool:
    parsed = parse_version(version) if isinstance(version, str) else version
    if not isinstance(parsed, Version):
        raise ValueError("version must be a string or Version")
    if not isinstance(constraint, str):
        raise ValueError("constraint must be a string")
    for op, bound in _comparator_list(constraint):
        if op == "any":
            continue
        assert bound is not None
        if op == ">=":
            ok = parsed >= bound
        elif op == ">":
            ok = parsed > bound
        elif op == "<=":
            ok = parsed <= bound
        elif op == "<":
            ok = parsed < bound
        else:
            ok = parsed == bound
        if not ok:
            return False
    return True
