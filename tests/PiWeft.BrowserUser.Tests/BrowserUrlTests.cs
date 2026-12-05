using Xunit;

namespace PiWeft.BrowserUser.Tests;

/// 地址收敛：没写 scheme 的按 https，其余只认 http/https。
/// 用 <see cref="Uri"/> 判而不是前缀判，下面几条就是前缀判会放过去的写法。
public sealed class BrowserUrlTests
{
	[Theory]
	[InlineData("example.com", "https://example.com/")]
	[InlineData("  example.com/docs  ", "https://example.com/docs")]
	[InlineData("http://127.0.0.1:8080/x", "http://127.0.0.1:8080/x")]
	[InlineData("localhost:8080", "https://localhost:8080/")]
	[InlineData("localhost:5173/dev", "https://localhost:5173/dev")]
	[InlineData("https://example.com/a?b=1#c", "https://example.com/a?b=1#c")]
	public void PlainHostsGetHttpsAndHttpSurvives(string raw, string expected) =>
		Assert.Equal(expected, BrowserUrl.Normalize(raw));

	[Theory]
	[InlineData("javascript:alert(1)")]
	[InlineData("JavaScript:alert(1)")]
	[InlineData("file:///etc/passwd")]
	[InlineData("data:text/html,<h1>x</h1>")]
	[InlineData("chrome://settings")]
	[InlineData("about:blank")]
	[InlineData("")]
	[InlineData("   ")]
	public void EverythingElseIsRejected(string raw) =>
		Assert.Throws<BrowserException>(() => BrowserUrl.Normalize(raw));

	[Fact]
	public void RejectionNamesTheScheme()
	{
		var error = Assert.Throws<BrowserException>(() => BrowserUrl.Normalize("file:///etc/passwd"));
		Assert.Contains("http", error.Message, StringComparison.Ordinal);
		Assert.Contains("file", error.Message, StringComparison.Ordinal);
	}
}
