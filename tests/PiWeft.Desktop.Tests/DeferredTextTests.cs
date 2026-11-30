using PiWeft.Ai;
using Xunit;

namespace PiWeft.Desktop.Tests;

public sealed class DeferredTextTests
{
	[Fact]
	public void ATaggedToolResultIsShownWithoutAcpEchoes()
	{
		TextContent[] blocks = [new() { Text = "<acp tokens=\"1\" type=\"tool\">m00001</acp>\nreal output" }];

		Assert.Equal("real output", DeferredText.Of(blocks, stripTags: true)!.Materialize());
		Assert.StartsWith("<acp", DeferredText.Of(blocks)!.Materialize(), StringComparison.Ordinal);
	}
}
