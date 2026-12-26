using PiWeft.CodingAgent.ContextFold;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public sealed class FoldTextScrubTests
{
	[Fact]
	public void ValidTextIncludingSurrogatePairsIsReturnedUnchanged()
	{
		var value = "中文 😀 \uD83D\uDE00 end";
		Assert.Same(value, FoldText.ScrubLoneSurrogates(value));
	}

	[Fact]
	public void LoneSurrogatesBecomeReplacementCharactersAndPairsStayIntact()
	{
		Assert.Equal("\uFFFDabc", FoldText.ScrubLoneSurrogates("\uD800abc"));
		Assert.Equal("abc\uFFFD", FoldText.ScrubLoneSurrogates("abc\uDC00"));
		Assert.Equal("\uFFFD\uD800\uDC00", FoldText.ScrubLoneSurrogates("\uD800\uD800\uDC00"));
		Assert.Equal("\uFFFDz", FoldText.ScrubLoneSurrogates("\uDC00z"));
	}
}
