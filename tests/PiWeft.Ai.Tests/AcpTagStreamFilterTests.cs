using PiWeft.Ai;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class AcpTagStreamFilterTests
{
	[Fact]
	public void SplitTagsNeverLeakAcrossChunks()
	{
		var full = "before <acp tokens=\"1\" type=\"text\">m00175</acp> after";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new AcpTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]) + filter.Flush();

			Assert.True(text == "before  after", $"split={split} text={text}");
		}
	}

	[Fact]
	public void IncompleteAcpLookalikeDoesNotStallStreaming()
	{
		var filter = new AcpTagStreamFilter();
		Assert.Equal("code <acpfoo", filter.Push("code <acpfoo"));
		Assert.Equal(" bar", filter.Push(" bar"));
		Assert.Equal(string.Empty, filter.Flush());
	}

	[Fact]
	public void ProseInsideATagStaysVisible()
	{
		var filter = new AcpTagStreamFilter();
		var text = filter.Push("answer <acp tokens=\"1\">") + filter.Push("kept</acp>");

		Assert.Equal("answer kept", text);
	}
}
