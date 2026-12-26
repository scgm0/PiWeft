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

	[Fact]
	public void ContainsFindsMatchesInsideAndAcrossContentBlocks()
	{
		TextContent[] blocks =
		[
			new() { Text = "head ends with need" },
			new() { Text = "le in the next block" },
		];
		var text = DeferredText.Of(blocks)!;

		// 跨块边界：“needs” 一半在前一块、一半在后一块。
		Assert.True(text.Contains("needle", StringComparison.Ordinal));
		Assert.True(text.Contains("HEAD", StringComparison.OrdinalIgnoreCase));
		Assert.False(text.Contains("absent", StringComparison.Ordinal));
		// 比整篇还长的词直接否定，不走进块循环。
		Assert.False(text.Contains(new string('x', text.Length + 1), StringComparison.Ordinal));
		Assert.True(text.Contains(string.Empty, StringComparison.Ordinal));
	}

	[Fact]
	public void ContainsAccumulatesAcrossManyShortBlocks()
	{
		TextContent[] blocks = [new() { Text = "a" }, new() { Text = "b" }, new() { Text = "c" }];
		var text = DeferredText.Of(blocks)!;
		Assert.True(text.Contains("abc", StringComparison.OrdinalIgnoreCase));
		Assert.False(text.Contains("abcd", StringComparison.Ordinal));
		Assert.True(text.Contains("bc", StringComparison.Ordinal));
	}

	[Fact]
	public void ContainsFastPathWorksWithoutTagMarkers()
	{
		TextContent[] blocks = [new() { Text = "real out" }, new() { Text = "put" }];
		var text = DeferredText.Of(blocks, stripTags: true)!;
		Assert.True(text.Contains("output", StringComparison.Ordinal));
		Assert.False(text.Contains("acp", StringComparison.Ordinal));
	}

	[Fact]
	public void ContainsStillWorksWhenTagsAreStripped()
	{
		TextContent[] blocks = [new() { Text = "<acp tokens=\"1\" type=\"tool\">m00001</acp>\nreal output" }];
		var text = DeferredText.Of(blocks, stripTags: true)!;

		Assert.True(text.Contains("real output", StringComparison.Ordinal));
		Assert.False(text.Contains("acp", StringComparison.Ordinal));
	}
}
