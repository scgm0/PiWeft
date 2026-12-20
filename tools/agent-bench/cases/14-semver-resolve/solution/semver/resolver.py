"""Deterministic dependency resolution over SemVer constraints."""
from __future__ import annotations

from .range import _comparator_list, satisfies
from .version import Version, parse_version


def _normalize_registry(registry: object) -> dict[str, list[tuple[Version, dict[str, str]]]]:
    if not isinstance(registry, dict):
        raise ValueError("registry must be an object")
    packages: dict[str, list[tuple[Version, dict[str, str]]]] = {}
    for name, entries in registry.items():
        if not isinstance(name, str) or not name.strip():
            raise ValueError("package name must be a non-empty string")
        if not isinstance(entries, list):
            raise ValueError(f"registry entry for {name} must be a list")
        seen: set[Version] = set()
        parsed_entries: list[tuple[Version, dict[str, str]]] = []
        for entry in entries:
            if not isinstance(entry, dict):
                raise ValueError(f"version entry for {name} must be an object")
            version = parse_version(entry.get("version"))
            if version in seen:
                raise ValueError(f"duplicate version for {name}: {version}")
            seen.add(version)
            requires = entry.get("requires", {})
            if requires is None:
                requires = {}
            if not isinstance(requires, dict):
                raise ValueError(f"requires for {name} {version} must be an object")
            dependencies: dict[str, str] = {}
            for dep, constraint in requires.items():
                if not isinstance(dep, str) or not dep.strip():
                    raise ValueError(f"invalid dependency name for {name} {version}")
                if not isinstance(constraint, str):
                    raise ValueError(f"invalid constraint for {dep}")
                _comparator_list(constraint)
                dependencies[dep] = constraint
            parsed_entries.append((version, dependencies))
        parsed_entries.sort(key=lambda item: item[0], reverse=True)
        packages[name] = parsed_entries
    return packages


def resolve(requirements: object, registry: object) -> dict[str, str]:
    if not isinstance(requirements, dict):
        raise ValueError("requirements must be an object")
    root: dict[str, str] = {}
    for name, constraint in requirements.items():
        if not isinstance(name, str) or not name.strip():
            raise ValueError("requirement package name must be a non-empty string")
        if not isinstance(constraint, str):
            raise ValueError(f"constraint for {name} must be a string")
        _comparator_list(constraint)
        root[name] = constraint
    packages = _normalize_registry(registry)

    selected: dict[str, Version] = {}
    limit = 1000 + len(packages) * len(packages)
    for _ in range(limit):
        reachable: list[str] = []
        queue = list(root.keys())
        seen_reachable: set[str] = set()
        while queue:
            name = queue.pop(0)
            if name in seen_reachable:
                continue
            seen_reachable.add(name)
            reachable.append(name)
            if name in selected and name in packages:
                for version, dependencies in packages[name]:
                    if version == selected[name]:
                        queue.extend(dependencies.keys())
                        break

        constraints: dict[str, list[str]] = {name: [constraint] for name, constraint in root.items()}
        for name in reachable:
            if name not in selected:
                continue
            for version, dependencies in packages.get(name, []):
                if version == selected[name]:
                    for dep, constraint in dependencies.items():
                        constraints.setdefault(dep, []).append(constraint)
                    break

        new_selected: dict[str, Version] = {}
        for name in reachable:
            versions = packages.get(name)
            if versions is None:
                raise ValueError(f"package not found: {name}")
            ranges = constraints.get(name, [])
            chosen: Version | None = None
            for version, _ in versions:
                if all(satisfies(version, constraint) for constraint in ranges):
                    chosen = version
                    break
            if chosen is None:
                raise ValueError(f"no version satisfies constraints for {name}")
            new_selected[name] = chosen

        if new_selected == selected:
            return {name: str(version) for name, version in new_selected.items()}
        selected = new_selected
    raise ValueError("resolution did not converge")
