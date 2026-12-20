"""Small SemVer range and dependency resolver used by the benchmark task."""
from .range import satisfies
from .resolver import resolve
from .version import Version, parse_version

__all__ = ["Version", "parse_version", "resolve", "satisfies"]
