"""Dependency resolution over SemVer constraints."""
from __future__ import annotations

from .range import satisfies
from .version import parse_version


def resolve(requirements: object, registry: object) -> dict[str, str]:
    if not isinstance(requirements, dict) or not isinstance(registry, dict):
        raise ValueError("requirements and registry must be objects")
    result: dict[str, str] = {}
    for name, constraint in requirements.items():
        entries = registry.get(name)
        if not isinstance(entries, list):
            raise ValueError(f"package not found: {name}")
        matches = [
            parse_version(entry["version"])
            for entry in entries
            if isinstance(entry, dict) and satisfies(parse_version(entry["version"]), constraint)
        ]
        if not matches:
            raise ValueError(f"no version satisfies constraints for {name}")
        result[name] = str(max(matches))
    return result
