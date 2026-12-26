using PiWeft.Ai.Utils;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class TextSanitizerTests
{
	[Fact]
	public void ValidTextIncludingSurrogatePairsIsReturnedUnchanged()
	{
		var value = "中文 😀 \uD83D\uDE00 end";
		Assert.Same(value, TextSanitizer.SanitizeSurrogates(value));
	}

	[Fact]
	public void LoneSurrogatesAreDroppedWithoutBreakingAdjacentValidPairs()
	{
		Assert.Equal("abc", TextSanitizer.SanitizeSurrogates("\uD800abc"));
		Assert.Equal("abc", TextSanitizer.SanitizeSurrogates("abc\uDC00"));
		Assert.Equal("x\uD800\uDC00y", TextSanitizer.SanitizeSurrogates("x\uD800\uD800\uDC00y"));
		Assert.Equal("z", TextSanitizer.SanitizeSurrogates("\uDC00\uD800z"));
		Assert.Equal(string.Empty, TextSanitizer.SanitizeSurrogates("\uD800"));
	}
}
