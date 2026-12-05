using Xunit;

namespace PiWeft.BrowserUser.Tests;

/// 按键组合的解析：全是纯字符串映射，不需要浏览器。
public sealed class BrowserKeyTests
{
	[Theory]
	[InlineData("enter")]
	[InlineData("ENTER")]
	[InlineData("Return")]
	public void EnterAlwaysCarriesTheCarriageReturn(string combination)
	{
		var parsed = BrowserSession.ParseKey(combination);

		Assert.Equal(("Enter", "Enter", 13, "\r"), (parsed.Key, parsed.Code, parsed.KeyCode, parsed.Text));
	}

	[Fact]
	public void ModifiersPeelFromTheLeft()
	{
		var parsed = BrowserSession.ParseKey("Control+Shift+A");

		Assert.Equal(2 | 8, parsed.Modifiers);
		Assert.Equal("A", parsed.Key);
		// 带 Ctrl 的组合只做组合键，不产生字符。
		Assert.Null(parsed.Text);
	}

	[Fact]
	public void PlainModifierSuppressesTheCharacter()
	{
		var parsed = BrowserSession.ParseKey("Ctrl+a");

		Assert.Equal(2, parsed.Modifiers);
		Assert.Equal("a", parsed.Key);
		Assert.Null(parsed.Text);
	}

	[Fact]
	public void FunctionKeysMapToTheirCode()
	{
		var parsed = BrowserSession.ParseKey("f5");

		Assert.Equal(("F5", "F5"), (parsed.Code, parsed.Key));
		Assert.Equal(116, parsed.KeyCode);
	}

	[Fact]
	public void SpaceIsAPlainCharacter()
	{
		var parsed = BrowserSession.ParseKey("space");

		Assert.Equal((" ", "Space", 32), (parsed.Key, parsed.Code, parsed.KeyCode));
	}

	[Theory]
	[InlineData("Ctrl++")]
	[InlineData("Ctrl+Unknown")]
	[InlineData("Super+Nope")]
	public void UnknownKeysAreRejected(string combination) =>
		Assert.Throws<BrowserException>(() => BrowserSession.ParseKey(combination));
}
