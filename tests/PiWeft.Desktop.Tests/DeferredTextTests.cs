using System.Text;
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
	[Fact]
	public void TerminalAndDsmlTransformsApplyOnlyWhenRequested()
	{
		TextContent[] blocks = [new() { Text = "前文\nGOAL_COMPLETE\n<acp tokens=\"1\" type=\"text\">m00001</acp>visible</｜｜DSML｜｜ calls>" }];

		var stripped = DeferredText.Of(blocks, stripTags: true, stripTerminal: true, stripDsml: true)!;
		Assert.Equal("前文\nvisible", stripped.Materialize());
		Assert.True(stripped.Contains("visible", StringComparison.Ordinal));
		Assert.False(stripped.Contains("GOAL_COMPLETE", StringComparison.Ordinal));
		Assert.False(stripped.Contains("DSML", StringComparison.Ordinal));
		Assert.Equal("前文", stripped.Prefix(2));
		// 同样内容不请求剥离时按原文保留，并视为不同的正文来源。
		var raw = DeferredText.Of(blocks, stripTags: true)!;
		Assert.NotEqual(stripped.Materialize(), raw.Materialize());
		Assert.False(stripped.SameAs(raw));
	}

	[Fact]
	public void DeferredContentSearchCoversBlocksAndBoundariesWithoutDecoding()
	{
		TextContent[] blocks =
		[
			TextContent.FromUtf8(Encoding.UTF8.GetBytes(new string('前', 2100) + "need"), new string('前', 2100).Length + 4),
			TextContent.FromUtf8(Encoding.UTF8.GetBytes("le in next 中文 block"), 19),
		];
		var text = DeferredText.Of(blocks, stripTags: true)!;

		Assert.True(text.Contains("needle", StringComparison.OrdinalIgnoreCase));
		Assert.True(text.Contains("NEEDLE", StringComparison.OrdinalIgnoreCase));
		Assert.True(text.Contains("中文", StringComparison.OrdinalIgnoreCase));
		Assert.True(text.Contains("e", StringComparison.OrdinalIgnoreCase));
		Assert.False(text.Contains("absent", StringComparison.OrdinalIgnoreCase));

		ThinkingContent[] thoughts =
		[
			ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(new string('思', 2100) + "tail"), 2104),
			ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes("head 中文 end"), 11),
		];
		var thinking = DeferredText.OfThinking(thoughts)!;

		Assert.True(thinking.Contains("tail\n\nhead", StringComparison.Ordinal));
		Assert.True(thinking.Contains("中文", StringComparison.OrdinalIgnoreCase));
		Assert.True(thinking.Contains("\n\n", StringComparison.Ordinal));
		Assert.False(thinking.Contains("tailhead", StringComparison.Ordinal));
		Assert.Equal(2104 + 2 + 11, thinking.Length);
	}

	[Fact]
	public void ThinkingSourcesJoinBlocksWithBlankLineWithoutCopying()
	{
		ContentBlock[] blocks = [new ThinkingContent { Thinking = "第一段" }, new ThinkingContent { Redacted = true, Thinking = "隐藏" }, new ThinkingContent { Thinking = "第二段" }];
		var text = DeferredText.OfThinking(blocks)!;
		var expected = "第一段\n\n第二段";

		Assert.Equal(expected.Length, text.Length);
		Assert.Equal(expected, text.Materialize());
		Assert.Equal("第一段\n", text.Prefix(4));
		Assert.Equal("段\n\n第", text.Slice(2, 4));
		Assert.Equal('\n', text.At(3));
		Assert.Equal('二', text.At(6));
		Assert.True(text.Contains("段\n\n第", StringComparison.Ordinal));
		Assert.True(text.Contains("\n\n", StringComparison.Ordinal));
		Assert.True(text.Contains("二", StringComparison.Ordinal));
		Assert.False(text.Contains("第一段第二段", StringComparison.Ordinal));
		Assert.False(text.Contains("隐藏", StringComparison.Ordinal));
		Assert.True(text.SameAs(DeferredText.OfThinking(blocks)));
		Assert.Null(DeferredText.OfThinking([new TextContent { Text = "正文" }]));
	}

	[Fact]
	public void FilteredSliceAndPrefixMatchMaterializedText()
	{
		var body = string.Concat(Enumerable.Repeat("中文 mixed\n", 900));
		var raw = "<acp tokens=\"1\" type=\"text\">m00001</acp>\n可见正文" + body;
		var tagged = TextContent.FromUtf8(Encoding.UTF8.GetBytes(raw), raw.Length);
		var deferred = DeferredText.Of([tagged], stripTags: true)!;
		var full = deferred.Materialize();
		Assert.Equal(full.Substring(3, Math.Min(30, full.Length - 3)), deferred.Slice(3, 30));
		Assert.Equal(full, deferred.Slice(0, raw.Length));
		Assert.Equal(full[^10..], deferred.Slice(deferred.Length - 10, 10));
		foreach (var limit in new[] { 0, 1, 2, 3, 5, 8, 12, 20, deferred.Length })
		{
			Assert.Equal(full[..Math.Min(limit, full.Length)], deferred.Prefix(limit));
		}

		Assert.True(tagged.IsTextDeferred);
	}

	[Fact]
	public void CrossBlockSliceKeepsSurrogateBoundary()
	{
		TextContent[] blocks = [new() { Text = "a🚀" }, new() { Text = "b" }];
		var text = DeferredText.Of(blocks)!;
		Assert.Equal("a\uD83D", text.Slice(0, 2));
		Assert.Equal("a🚀b", text.Materialize());
	}


}
