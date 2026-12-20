"""Most frequent strings."""


def top_k_frequent(nums: list[str], k: int) -> list[str]:
    if k <= 0:
        return []
    return sorted(set(nums), key=lambda item: (-nums.count(item), item))[:k]
