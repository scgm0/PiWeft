using PiWeft.Ai;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 延迟缓冲池的阈值与清零语义：大块不能长期滞留，租到的数组必须覆盖请求长度。
public sealed class PooledArrayTests
{
	[Fact]
	public void RentHandlesThresholdsAndOversize()
	{
		Assert.Empty(PooledArray<byte>.Rent(0));
		Assert.Empty(PooledArray<byte>.Rent(-1));
		foreach (var size in new[] { 1, 1024, 64 * 1024, 128 * 1024, 128 * 1024 + 1, 1024 * 1024, 1024 * 1024 + 1 })
		{
			var array = PooledArray<byte>.Rent(size);
			Assert.True(array.Length >= size);
			PooledArray<byte>.Return(array);
		}

		var oversized = PooledArray<byte>.Rent(1024 * 1024 + 1);
		Assert.Equal(1024 * 1024 + 1, oversized.Length);
		PooledArray<byte>.Return(oversized, clearArray: true);
	}

	[Fact]
	public void ReturnWithClearClearsSharedAndLargeBuffers()
	{
		var small = PooledArray<byte>.Rent(1024);
		Array.Fill(small, (byte)7);
		PooledArray<byte>.Return(small, clearArray: true);
		var smallAgain = PooledArray<byte>.Rent(1024);
		Assert.All(smallAgain.AsSpan(0, 1024).ToArray(), value => Assert.Equal(0, value));
		PooledArray<byte>.Return(smallAgain);

		var large = PooledArray<byte>.Rent(200_000);
		Array.Fill(large, (byte)7);
		PooledArray<byte>.Return(large, clearArray: true);
		var largeAgain = PooledArray<byte>.Rent(200_000);
		Assert.All(largeAgain.AsSpan(0, 200_000).ToArray(), value => Assert.Equal(0, value));
		PooledArray<byte>.Return(largeAgain);
	}

	[Fact]
	public void ReturnEmptyDoesNotThrow()
	{
		PooledArray<byte>.Return([]);
		PooledArray<char>.Return([], clearArray: true);
	}
}
