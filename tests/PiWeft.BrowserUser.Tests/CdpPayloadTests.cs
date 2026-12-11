using Xunit;

namespace PiWeft.BrowserUser.Tests;

/// 原始响应缓冲从池里租：内容要原样可读，归还后不能再读。
public sealed class CdpPayloadTests
{
	[Fact]
	public void RentingCopiesTheWholePayload()
	{
		var source = new byte[3 * 1024 * 1024];
		for (var index = 0; index < source.Length; index += 4096)
		{
			source[index] = (byte)(index & 0xFF);
		}

		using var payload = CdpPayload.Rent(source);

		Assert.Equal(source.Length, payload.Length);
		var span = payload.Span;
		for (var index = 0; index < span.Length; index += 4096)
		{
			Assert.Equal(source[index], span[index]);
		}
	}

	[Fact]
	public void PayloadSpanIsInvalidAfterDispose()
	{
		var payload = CdpPayload.Rent(new byte[1024]);
		payload.Dispose();

		Assert.Throws<ObjectDisposedException>(() => _ = payload.Span.Length);
	}
}
