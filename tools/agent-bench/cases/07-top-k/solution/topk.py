"""Reference solution (not part of the task workspace)."""
from collections import Counter


def top_k_frequent(nums: list[str], k: int) -> list[str]:
    if k <= 0 or not nums:
        return []
    counts = Counter(nums)
    ordered = sorted(counts.items(), key=lambda pair: (-pair[1], pair[0]))
    return [item for item, _ in ordered[:k]]
