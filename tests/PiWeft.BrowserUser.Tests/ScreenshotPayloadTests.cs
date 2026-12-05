using System.Text;
using Xunit;

namespace PiWeft.BrowserUser.Tests;

/// 截图响应解析：直接在 UTF-8 上解 Base64，不经过字符串。
public sealed class ScreenshotPayloadTests
{
	[Fact]
	public void DecodesTheBase64IntoImageBytes()
	{
		var expected = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02 };
		var payload = Encoding.UTF8.GetBytes($"{{\"data\":\"{Convert.ToBase64String(expected)}\"}}");

		Assert.Equal(expected, ScreenshotPayload.Decode(payload));
	}

	[Fact]
	public void TrimsTheSlackLeftByBase64Padding()
	{
		// 5 个字节编码成 8 个字符带一个 '='，解码缓冲会长 1 个字节，必须裁掉。
		var expected = new byte[] { 1, 2, 3, 4, 5 };
		var payload = Encoding.UTF8.GetBytes($"{{\"data\":\"{Convert.ToBase64String(expected)}\"}}");

		Assert.Equal(expected, ScreenshotPayload.Decode(payload));
	}

	[Fact]
	public void RejectsAResponseWithoutData()
	{
		Assert.Throws<BrowserException>(() => ScreenshotPayload.Decode("{}"u8));
		Assert.Throws<BrowserException>(() => ScreenshotPayload.Decode("{\"data\":\"\"}"u8));
	}
}
