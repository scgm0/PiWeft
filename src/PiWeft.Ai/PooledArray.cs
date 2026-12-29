using System.Buffers;

namespace PiWeft.Ai;

/// <summary>按长度选择池化或直接分配的数组缓冲，避免共享池在线程本地长期保留大数组。</summary>
/// 阈值按元素个数计算：不超过 128 KiB 元素的块回共享池，复用线程本地槽位；更大且不超过
/// 1 MiB 元素的块进每桶只保留一块的全局池，超过的直接交给 GC。并行扫描的块应控制在
/// 共享池范围内，否则每桶一块会在多 worker 并发时反复分配大数组并互相争锁。
public static class PooledArray<T>
{
	private const int SmallLimit = 128 * 1024;
	private const int LargeLimit = 1024 * 1024;
	private static readonly ArrayPool<T> LargePool = ArrayPool<T>.Create(LargeLimit, 1);

	/// <summary>租用至少 <paramref name="length"/> 个元素的数组。</summary>
	public static T[] Rent(int length)
	{
		if (length <= 0)
		{
			return [];
		}

		if (length <= SmallLimit)
		{
			return ArrayPool<T>.Shared.Rent(length);
		}

		return length <= LargeLimit ? LargePool.Rent(length) : new T[length];
	}

	/// <summary>归还由 <see cref="Rent"/> 借出的数组；超大数组直接交给 GC。</summary>
	public static void Return(T[] array, bool clearArray = false)
	{
		if (array.Length == 0)
		{
			return;
		}

		if (array.Length <= SmallLimit)
		{
			ArrayPool<T>.Shared.Return(array, clearArray);
		}
		else if (array.Length <= LargeLimit)
		{
			LargePool.Return(array, clearArray);
		}
	}
}
