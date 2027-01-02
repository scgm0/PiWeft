using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 大段正文延迟存储：解析后只留 UTF-8，读出来还是原文。
public class DeferredTextTests
{
	private const int Threshold = TextContent.DeferredTextThreshold;

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(Threshold - 1)]
	[InlineData(Threshold)]
	[InlineData(Threshold + 1)]
	[InlineData(Threshold * 3)]
	public void TextBlock_Defers_OnlyAboveThreshold(int length)
	{
		var text = new string('a', length);

		var block = Assert.IsType<TextContent>(PiJsonValue.ReadBlock(ParseBlock(BlockLine(text))));

		Assert.Equal(length, block.TextLength);
		Assert.Equal(text, block.Text);
		// 阈值本身仍走字符串：多存一份字节不如直接留字符串。
		Assert.Equal(length > Threshold, block.IsTextDeferred);
	}

	[Fact]
	public void DeferredText_KeepsSignature_AndDecodesEveryRead()
	{
		var text = new string('x', Threshold * 2) + "尾巴";
		var line = BlockLine(text, signature: "sig-1");

		var block = Assert.IsType<TextContent>(PiJsonValue.ReadBlock(ParseBlock(line)));

		Assert.True(block.IsTextDeferred);
		Assert.Equal("sig-1", block.TextSignature);
		Assert.Equal(text, block.Text);
		// 不常驻缓存：第二次读走同一条解码路径，值不变、也不多留一份 UTF-16。
		Assert.Equal(text, block.Text);
		Assert.Equal(text.Length, block.TextLength);
	}

	[Fact]
	public void DeferredText_PreservesSurrogatePairs()
	{
		var lineText = "中文输出 🚀 混排 text 👩‍👩‍👧‍👦 ok\r\n";
		var text = string.Concat(Enumerable.Repeat(lineText, 512));

		var block = Assert.IsType<TextContent>(PiJsonValue.ReadBlock(ParseBlock(BlockLine(text))));

		Assert.True(text.Length > Threshold);
		Assert.True(block.IsTextDeferred);
		Assert.Equal(text.Length, block.TextLength);
		Assert.Equal(text, block.Text);
	}

	[Fact]
	public void LoneSurrogate_FallsBackToString()
	{
		// 孤立代理项编成 UTF-8 会变成 U+FFFD，回来就不是同一段文字了。直接用内存里的
		// JsonObject 造这个输入：经过 JSON 文本的路径上 System.Text.Json 已经替换过了。
		var text = new string('a', Threshold) + "\ud800";

		var block = Assert.IsType<TextContent>(PiJsonValue.ReadBlock(
			new JsonObject { ["type"] = "text", ["text"] = text }));

		Assert.False(block.IsTextDeferred);
		Assert.Equal(text, block.Text);
	}

	[Fact]
	public void PairedSurrogateAfterPlainText_StillDefers()
	{
		var text = new string('a', Threshold) + "🚀";

		var block = Assert.IsType<TextContent>(PiJsonValue.ReadBlock(ParseBlock(BlockLine(text))));

		Assert.True(block.IsTextDeferred);
		Assert.Equal(text, block.Text);
	}

	[Fact]
	public void InvalidUtf8_FallsBackToString()
	{
		var block = TextContent.FromUtf8([0xFF, 0xFE], 2);

		Assert.False(block.IsTextDeferred);
		Assert.Equal("\uFFFD\uFFFD", block.Text);
	}

	[Fact]
	public void DeferredText_EqualsInlineText_AndHashesAlike()
	{
		var text = new string('重', Threshold * 2);
		var deferred = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		var inline = new TextContent { Text = text };

		Assert.True(deferred.IsTextDeferred);
		Assert.Equal(inline, deferred);
		Assert.Equal(inline.GetHashCode(), deferred.GetHashCode());
		Assert.Equal(inline with { TextSignature = "sig" }, deferred with { TextSignature = "sig" });
	}

	[Fact]
	public void DeferredText_Defaults_AreEmpty()
	{
		var block = new TextContent();

		Assert.Equal(string.Empty, block.Text);
		Assert.Equal(0, block.TextLength);
		Assert.False(block.IsTextDeferred);
	}

	[Fact]
	public void WithExpression_ReplacesDeferredStorage()
	{
		var text = new string('a', Threshold * 2);
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);

		// 流式追加走 with { Text = … }：换掉正文就必须丢掉旧的 UTF-8，否则读到的是旧内容。
		var appended = block with { Text = block.Text + "!" };

		Assert.False(appended.IsTextDeferred);
		Assert.Equal(text + "!", appended.Text);
		Assert.Equal(text.Length + 1, appended.TextLength);
	}

	[Fact]
	public void MessageRoundTrip_LongToolResult_IsByteIdentical()
	{
		var text = string.Concat(Enumerable.Range(0, 4000).Select(static index => $"line {index} 输出\n"));
		var message = new ToolResultMessage
		{
			ToolCallId = "call-1",
			ToolName = "bash",
			Content = [new TextContent { Text = text }],
			Timestamp = 1_700_000_000_000,
		};

		var json = PiJson.SerializeMessage(message);
		var back = Assert.IsType<ToolResultMessage>(PiJson.DeserializeMessage(json));
		var block = Assert.IsType<TextContent>(Assert.Single(back.Content));

		Assert.True(block.IsTextDeferred);
		Assert.Equal(text, block.Text);
		Assert.Equal(json, PiJson.SerializeMessage(back));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(Threshold - 1)]
	[InlineData(Threshold)]
	[InlineData(Threshold + 1)]
	[InlineData(Threshold * 3)]
	public void ThinkingBlock_Defers_OnlyAboveThreshold(int length)
	{
		var text = new string('思', length);
		var line = new JsonObject { ["type"] = "thinking", ["thinking"] = text }.ToJsonString();
		var block = Assert.IsType<ThinkingContent>(PiJsonValue.ReadBlock(ParseBlock(line)));

		Assert.Equal(length, block.ThinkingLength);
		Assert.Equal(text, block.Thinking);
		Assert.Equal(length > Threshold, block.IsThinkingDeferred);
	}

	[Fact]
	public void DeferredThinking_ReadsPrefixSliceSuffixAndCharactersLikeInline()
	{
		var text = string.Concat(Enumerable.Repeat("中文 mixed\n", 600));
		var deferred = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		var inline = new ThinkingContent { Thinking = text };

		Assert.True(deferred.IsThinkingDeferred);
		Assert.Equal(inline.ThinkingLength, deferred.ThinkingLength);
		foreach (var limit in new[] { 0, 1, 2, 3, 7, 1024, 4096, text.Length - 1, text.Length, text.Length + 10 })
		{
			Assert.Equal(inline.Prefix(limit), deferred.Prefix(limit));
			Assert.Equal(inline.Suffix(limit), deferred.Suffix(limit));
			var start = Math.Min(limit / 2, text.Length);
			var count = Math.Min(limit, text.Length - start);
			Assert.Equal(inline.Slice(start, count), deferred.Slice(start, count));
		}

		Assert.True(deferred.Contains("mixed", StringComparison.OrdinalIgnoreCase));
		Assert.True(deferred.Contains("中文", StringComparison.OrdinalIgnoreCase));
		Assert.True(deferred.Contains("中", StringComparison.Ordinal));
		Assert.False(deferred.Contains("missing", StringComparison.OrdinalIgnoreCase));
		Assert.False(deferred.HasAcpTagMarker());
		Assert.True(deferred.HasNonWhitespace());

		var emojiText = new string('a', Threshold) + "🚀z";
		var emoji = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(emojiText), emojiText.Length);
		Assert.Equal(emojiText[Threshold], emoji.At(Threshold));
		Assert.Equal(emojiText[Threshold + 1], emoji.At(Threshold + 1));
		Assert.Equal(emojiText[Threshold + 2], emoji.At(Threshold + 2));
		Assert.True(emoji.Contains("🚀", StringComparison.Ordinal));
	}

	[Fact]
	public void ThinkingRoundTrip_PreservesSignatureRedactedAndBytes()
	{
		var text = string.Concat(Enumerable.Repeat("思考 with 🚀 and newline\n", 500));
		var message = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content =
			[
				new ThinkingContent { Thinking = text, ThinkingSignature = "sig", Redacted = false },
				new ThinkingContent { Thinking = new string('b', Threshold + 10), Redacted = true },
			],
			StopReason = StopReason.Stop,
			Timestamp = 5,
		};

		var json = PiJson.SerializeMessage(message);
		var back = Assert.IsType<AssistantMessage>(PiJson.DeserializeMessage(json));
		var first = Assert.IsType<ThinkingContent>(back.Content[0]);
		var second = Assert.IsType<ThinkingContent>(back.Content[1]);

		Assert.True(first.IsThinkingDeferred);
		Assert.Equal(text, first.Thinking);
		Assert.Equal("sig", first.ThinkingSignature);
		Assert.False(first.Redacted);
		Assert.Equal(new string('b', Threshold + 10), second.Thinking);
		Assert.True(second.Redacted);
		Assert.Equal(json, PiJson.SerializeMessage(back));
	}

	[Fact]
	public void DeferredThinking_TagMarkerIsDetectedWithoutDecoding()
	{
		var text = new string('x', Threshold + 10) + "<acp tokens=\"1\" type=\"text\">m1</acp>";
		var block = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);

		Assert.True(block.IsThinkingDeferred);
		Assert.True(block.HasAcpTagMarker());
		Assert.Equal(text, block.Thinking);

		var plain = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(new string('y', Threshold + 10)), Threshold + 10);
		Assert.False(plain.HasAcpTagMarker());
	}

	private static string BlockLine(string text, string? signature = null)
	{
		var block = new JsonObject { ["type"] = "text", ["text"] = text };
		if (signature is not null)
		{
			block["textSignature"] = signature;
		}

		// 再过一遍 JSON 文本：会话文件读进来的就是这一形状。
		return block.ToJsonString();
	}

	private static JsonObject ParseBlock(string line) => Assert.IsType<JsonObject>(JsonNode.Parse(line));

	[Fact]
	public void DeferredText_DetectsNonWhitespaceWithoutDecoding()
	{
		var blank = string.Concat(Enumerable.Repeat(" \t\r\n\u3000", 1024));
		var blankBlock = TextContent.FromUtf8(Encoding.UTF8.GetBytes(blank), blank.Length);
		Assert.True(blankBlock.IsTextDeferred);
		Assert.False(blankBlock.HasNonWhitespace());

		var visible = new string(' ', Threshold) + "中";
		var visibleBlock = TextContent.FromUtf8(Encoding.UTF8.GetBytes(visible), visible.Length);
		Assert.True(visibleBlock.IsTextDeferred);
		Assert.True(visibleBlock.HasNonWhitespace());

		Assert.True(new TextContent { Text = " \n中" }.HasNonWhitespace());
		Assert.False(new TextContent { Text = " \n\t" }.HasNonWhitespace());
	}

	[Theory]
	[InlineData("plain ascii")]
	[InlineData("path /tmp/文件\nline\t\"quoted\" \\ end")]
	[InlineData("中文全角！©…🚀\n")]
	public void JsonUtf8TextProperty_DeferredMatchesInline(string value)
	{
		var text = value + new string('x', Threshold + 1);
		var inline = new TextContent { Text = text };
		var deferred = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		Assert.True(deferred.IsTextDeferred);

		Assert.Equal(SerializeTextProperty(inline), SerializeTextProperty(deferred));
	}

	[Fact]
	public void DeferredText_PrefixAndCopyPrefixAgreeAcrossBoundaries()
	{
		var text = string.Concat(Enumerable.Repeat("中文输出 🚀 mixed\n", 700));
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		Assert.True(block.IsTextDeferred);

		foreach (var limit in new[] { 0, 1, 2, 3, 6, 7, 16, 1024, 4096, text.Length - 1, text.Length, text.Length + 10 })
		{
			var expected = block.Prefix(limit);
			var buffer = new char[limit];
			var written = block.CopyPrefix(limit, buffer);
			Assert.Equal(expected, new string(buffer, 0, written));
		}

		var streaming = TextContent.FromStreaming(new StringBuilder(text));
		var streamingBuffer = new char[1024];
		var streamingWritten = streaming.CopyPrefix(1024, streamingBuffer);
		Assert.Equal(streaming.Prefix(1024), new string(streamingBuffer, 0, streamingWritten));
	}

	[Fact]
	public void DeferredText_SliceMatchesInlineAndDecodesOnlyWindow()
	{
		var body = string.Concat(Enumerable.Repeat("中文 mixed 🚀\n", 800));
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(body), body.Length);
		Assert.True(block.IsTextDeferred);
		Assert.Equal(body, block.Slice(0, body.Length));
		foreach (var (start, count) in new[] { (0, 0), (0, 1), (1, 5), (17, 64), (body.Length - 10, 10), (body.Length - 3, 99) })
		{
			Assert.Equal(body.Substring(start, Math.Min(count, body.Length - start)), block.Slice(start, count));
		}

		foreach (var index in new[] { 0, 1, 5, 100, body.Length - 1 })
		{
			Assert.Equal(body[index], block.At(index));
		}
	}

	[Fact]
	public void ChunkedSearchMatchesInlineForMixedQueries()
	{
		var builder = new StringBuilder();
		var random = new Random(20261228);
		while (builder.Length < 18000)
		{
			switch (random.Next(5))
			{
				case 0: builder.Append("中文段落 mixed ASCII 测试\n"); break;
				case 1: builder.Append("emoji 🚀 与代理对 👩‍👩‍👧‍👦\n"); break;
				case 2: builder.Append("needle "); break;
				case 3: builder.Append("NEEDLE Value "); break;
				default: builder.Append('x', 17); builder.Append('\n'); break;
			}
		}
		builder.Append("tail needle end");
		builder.Append('中', 6000);
		var text = builder.ToString();
		Assert.True(Encoding.UTF8.GetByteCount(text) > 32768);
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		Assert.True(block.IsTextDeferred);

		foreach (var term in new[]
		{
			"needle", "NEEDLE", "NeEdLe", "中文", "🚀", "\n", "ab", "a", "zzzz", "eT", "tail needle",
		})
		{
			Assert.Equal(
				text.Contains(term, StringComparison.OrdinalIgnoreCase),
				block.Contains(term, StringComparison.OrdinalIgnoreCase));
			Assert.Equal(
				text.Contains(term, StringComparison.Ordinal),
				block.Contains(term, StringComparison.Ordinal));
		}
	}

	[Fact]
	public void SurrogateAndStreamingBoundariesMatchInlineText()
	{
		foreach (var text in new[] { "a🚀b", "🚀x", "x🚀" })
		{
			var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
			var thinking = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
			Assert.True(block.IsTextDeferred);
			Assert.True(thinking.IsThinkingDeferred);

			for (var limit = 0; limit <= text.Length + 1; limit++)
			{
				var expectedPrefix = text[..Math.Min(limit, text.Length)];
				Assert.Equal(expectedPrefix, block.Prefix(limit));
				Assert.Equal(expectedPrefix, thinking.Prefix(limit));

				var buffer = new char[Math.Max(1, limit)];
				var written = block.CopyPrefix(limit, buffer);
				Assert.Equal(expectedPrefix, new string(buffer, 0, written));
				written = thinking.CopyPrefix(limit, buffer);
				Assert.Equal(expectedPrefix, new string(buffer, 0, written));

				var suffixLength = Math.Min(limit, text.Length);
				var expectedSuffix = suffixLength == 0 ? string.Empty : text[^suffixLength..];
				Assert.Equal(expectedSuffix, block.Suffix(limit));
				Assert.Equal(expectedSuffix, thinking.Suffix(limit));
			}

			for (var start = 0; start <= text.Length; start++)
			{
				for (var count = 0; start + count <= text.Length; count++)
				{
					var expected = text.Substring(start, count);
					Assert.Equal(expected, block.Slice(start, count));
					Assert.Equal(expected, thinking.Slice(start, count));
				}
			}

			for (var index = 0; index < text.Length; index++)
			{
				Assert.Equal(text[index], block.At(index));
				Assert.Equal(text[index], thinking.At(index));
			}
		}

		var stream = new StringBuilder(" \t");
		var streaming = ThinkingContent.FromStreaming(stream);
		Assert.False(streaming.HasNonWhitespace());
		Assert.False(streaming.Contains("x", StringComparison.OrdinalIgnoreCase));
		Assert.False(streaming.HasAcpTagMarker());
		stream.Append("<acp tokens=\"1\">x</acp>");
		Assert.True(streaming.HasNonWhitespace());
		Assert.True(streaming.Contains("x", StringComparison.Ordinal));
		Assert.True(streaming.HasAcpTagMarker());
		Assert.Equal(" \t<acp tokens=\"1\">x</acp>", streaming.Thinking);
	}

	[Fact]
	public void DeferredThinking_CopyPrefixMatchesPrefixAcrossBoundaries()
	{
		var text = string.Concat(Enumerable.Repeat("思考 🚀 mixed\n", 700));
		var block = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		Assert.True(block.IsThinkingDeferred);

		foreach (var limit in new[] { 0, 1, 2, 3, 6, 7, 16, 1024, 4096, text.Length - 1, text.Length, text.Length + 10 })
		{
			var expected = block.Prefix(limit);
			var buffer = new char[limit];
			var written = block.CopyPrefix(limit, buffer);
			Assert.Equal(expected, new string(buffer, 0, written));
		}

		var streaming = ThinkingContent.FromStreaming(new StringBuilder(text));
		var streamingBuffer = new char[1024];
		var streamingWritten = streaming.CopyPrefix(1024, streamingBuffer);
		Assert.Equal(streaming.Prefix(1024), new string(streamingBuffer, 0, streamingWritten));
	}

	private static byte[] SerializeTextProperty(TextContent text)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		}))
		{
			writer.WriteStartObject();
			JsonUtf8String.WriteTextProperty(writer, "text", text);
			writer.WriteEndObject();
			writer.Flush();
		}

		return buffer.WrittenSpan.ToArray();
	}

	[Fact]
	public void StreamingTextMaterializesOnFirstReadAndThenReusesIt()
	{
		var buffer = new System.Text.StringBuilder("hello");
		var block = TextContent.FromStreaming(buffer);

		// 流式期间只 append，不物化。
		buffer.Append(" world");
		Assert.Equal(11, block.TextLength);

		var first = block.Text;
		Assert.Equal("hello world", first);
		// 第一次读之后缓存同一个实例：最终消息被渲染、写盘、导出时不再各解一遍。
		Assert.Same(first, block.Text);

		// 流式块没有 UTF-8 来源，写回走字符串路径。
		Assert.False(block.IsTextDeferred);
		Assert.False(block.TryGetUtf8(out _));
	}

	[Fact]
	public void StreamingThinkingMaterializesOnFirstReadAndComparesByText()
	{
		var buffer = new System.Text.StringBuilder("think");
		var block = ThinkingContent.FromStreaming(buffer, "sig");
		buffer.Append("ing");

		Assert.Equal(8, block.ThinkingLength);
		var first = block.Thinking;
		Assert.Equal("thinking", first);
		Assert.Same(first, block.Thinking);

		// 相等性按内容：两个来源不同但正文相同的块必须相等（record 默认会比较 buffer 引用）。
		var same = new ThinkingContent { Thinking = "thinking", ThinkingSignature = "sig" };
		Assert.Equal(same, block);
		Assert.Equal(same.GetHashCode(), block.GetHashCode());
	}
	[Fact]
	public void DeferredText_ChunkedAsciiSearchMatchesInlineSemantics()
	{
		// 首块正好解出 8197 个中文字符，让 needle 跨过首块末尾，验证 carry 重叠。
		var text = new string('中', 8195) + "needle crossing boundary" + new string('文', 8200) + "needle tail";
		Assert.True(Encoding.UTF8.GetByteCount(text) > 32768);
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		Assert.True(block.IsTextDeferred);

		foreach (var term in new[] { "needle", "NEEDLE", "NeEdLe", "needle crossing", "中文", "文n", "e tail", "zzzz", "中" })
		{
			Assert.Equal(
				text.Contains(term, StringComparison.OrdinalIgnoreCase),
				block.Contains(term, StringComparison.OrdinalIgnoreCase));
		}

		// 搜索不应把延迟块改回常驻字符串。
		Assert.True(block.IsTextDeferred);
		Assert.False(block.Contains("needle across none", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void DeferredText_MarkerPrechecksStayOnUtf8()
	{
		var prose = new string('x', Threshold * 2);
		var clean = TextContent.FromUtf8(Encoding.UTF8.GetBytes(prose), prose.Length);
		Assert.True(clean.IsTextDeferred);
		Assert.False(clean.MightContainDsml());
		Assert.True(clean.IsTextDeferred);

		var marker = "x\n<INVOKE name=\"t\">broken";
		var tagged = TextContent.FromUtf8(Encoding.UTF8.GetBytes(marker), marker.Length);
		Assert.True(tagged.MightContainDsml());
		var inline = new TextContent { Text = marker };
		Assert.False(inline.IsTextDeferred);
		Assert.True(inline.MightContainDsml());

		var largeTagged = prose + "\n<invoke name=\"t\">";
		var deferredTagged = TextContent.FromUtf8(Encoding.UTF8.GetBytes(largeTagged), largeTagged.Length);
		Assert.True(deferredTagged.IsTextDeferred);
		Assert.True(deferredTagged.MightContainDsml());
		Assert.True(deferredTagged.IsTextDeferred);
	}
	[Fact]
	public void LargeThinkingSignatureIsStoredAsUtf8AndWritesRawJson()
	{
		var signature = "{\"encrypted_content\":\"" + new string('s', 600) + "\",\"id\":\"rs_1\"}";
		var block = new ThinkingContent { Thinking = "x", ThinkingSignature = signature };
		Assert.True(block.TryGetSignatureUtf8(out var utf8));
		Assert.Equal(signature, Encoding.UTF8.GetString(utf8));
		Assert.Null(block.RawSignature);
		Assert.True(block.HasSignature);
		Assert.True(block.HasNonWhitespaceSignature());
		Assert.Equal(signature, block.ThinkingSignature);

		var copy = block with { Thinking = "y" };
		Assert.True(copy.TryGetSignatureUtf8(out _));
		Assert.Equal(signature, copy.ThinkingSignature);

		using var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
		{
			writer.WriteStartObject();
			JsonUtf8String.WriteSignatureProperty(writer, "thinkingSignature", block);
			writer.WriteEndObject();
		}

		using var document = JsonDocument.Parse(stream.ToArray());
		Assert.Equal(signature, document.RootElement.GetProperty("thinkingSignature").GetString());

		var empty = new ThinkingContent { ThinkingSignature = string.Empty };
		Assert.False(empty.HasSignature);
		Assert.Equal(string.Empty, empty.ThinkingSignature);
		Assert.False(empty.TryGetSignatureUtf8(out _));
	}

	[Fact]
	public void LargeDeferredSlicesMatchInlineWithoutPoolingFullPrefix()
	{
		var body = string.Concat(Enumerable.Repeat("中文😀abc", 240));
		var text = TextContent.FromUtf8(Encoding.UTF8.GetBytes(body), body.Length);
		Assert.Equal(body[..600], text.Prefix(600));
		Assert.Equal(body.Substring(300, 543), text.Slice(300, 543));
		Assert.Equal(body[^700..], text.Suffix(700));

		var thought = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(body), body.Length);
		Assert.Equal(body[..600], thought.Prefix(600));
		Assert.Equal(body.Substring(300, 543), thought.Slice(300, 543));
		Assert.Equal(body[^700..], thought.Suffix(700));
		Assert.True(thought.Contains("中文😀abc", StringComparison.Ordinal));
		Assert.False(thought.Contains("不存在的串", StringComparison.Ordinal));
	}

	[Fact]
	public void Utf8DecodeExactHandlesBoundariesAndSplitSurrogates()
	{
		var text = new string('中', 300) + "a🚀b";
		var bytes = Encoding.UTF8.GetBytes(text);
		Assert.Equal(string.Empty, Utf8Decode.Exact(bytes, 0, bytes.Length, 0));
		Assert.Equal(text, Utf8Decode.Exact(bytes, 0, bytes.Length, text.Length));
		Assert.Equal(new string('中', 256), Utf8Decode.Exact(bytes, 0, bytes.Length, 256));
		Assert.Equal(new string('中', 257), Utf8Decode.Exact(bytes, 0, bytes.Length, 257));
		Assert.Equal(text[..301], Utf8Decode.Exact(bytes, 0, bytes.Length, 301));
		Assert.Null(Utf8Decode.Exact(bytes, 0, bytes.Length, 302));
		Assert.Equal(text[..303], Utf8Decode.Exact(bytes, 0, bytes.Length, 303));
		Assert.Equal(text, Utf8Decode.Exact(bytes, 0, bytes.Length, 304));
		Assert.Equal("a", Utf8Decode.Exact(bytes, 900, 5, 1));
		Assert.Null(Utf8Decode.Exact(bytes, -1, 1, 1));
		Assert.Null(Utf8Decode.Exact(bytes, 0, bytes.Length + 1, 1));
		Assert.Null(Utf8Decode.Exact([0x80], 0, 1, 1));
	}

	[Fact]
	public void DeferredSignatureWhitespaceMatchesStringSemantics()
	{
		var nbsp = new string('\u00A0', 600);
		var nbspBlock = new ThinkingContent { ThinkingSignature = nbsp };
		Assert.True(nbspBlock.TryGetSignatureUtf8(out _));
		Assert.False(nbspBlock.HasNonWhitespaceSignature());

		var ideographic = new string('\u3000', 600);
		Assert.False(new ThinkingContent { ThinkingSignature = ideographic }.HasNonWhitespaceSignature());
		Assert.False(new ThinkingContent { ThinkingSignature = " \t\r\n" + nbsp }.HasNonWhitespaceSignature());
		Assert.True(new ThinkingContent { ThinkingSignature = nbsp + "x" }.HasNonWhitespaceSignature());
		Assert.False(new ThinkingContent { ThinkingSignature = "\u00A0\u3000" }.HasNonWhitespaceSignature());
	}

	[Theory]
	[InlineData("plain ascii and 中文")]
	[InlineData("quote \" backslash \\ newline \n tab \t backspace \u0008 formfeed \u000C cr \r control \u0001")]
	[InlineData("emoji 🚀 and cjk 中文")]
	[InlineData("c1 \u0085\u009F and separators \u2028\u2029")]
	public void JsonUtf8String_MatchesWriteStringValue(string value)
	{
		var utf8 = Encoding.UTF8.GetBytes(value);
		if (JsonUtf8String.NeedsStringPath(utf8))
		{
			// 含代理项 / C1 / U+2028 的输入由调用方走字符串路径，第二组用例覆盖。
			return;
		}

		var baseline = SerializeJsonString(value);
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		}))
		{
			JsonUtf8String.Write(writer, utf8);
			writer.Flush();
		}

		Assert.Equal(baseline, buffer.WrittenSpan.ToArray());
		Assert.Equal(buffer.WrittenCount, JsonUtf8String.DirectEncodedLength(utf8));
	}

	[Fact]
	public void JsonUtf8String_AsciiControlsMatchWriteStringValue()
	{
		var value = new string(Enumerable.Range(0, 0x80).Select(static code => (char)code).ToArray());
		var utf8 = Encoding.UTF8.GetBytes(value);
		Assert.False(JsonUtf8String.NeedsStringPath(utf8));
		var baseline = SerializeJsonString(value);
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		}))
		{
			JsonUtf8String.Write(writer, utf8);
			writer.Flush();
		}

		Assert.Equal(baseline, buffer.WrittenSpan.ToArray());
		Assert.Equal(buffer.WrittenCount, JsonUtf8String.DirectEncodedLength(utf8));
	}

	[Theory]
	[InlineData("plain ascii and 中文")]
	[InlineData("quote \" slash \\ newline \n control \u0001")]
	[InlineData("emoji 🚀 and cjk 中文")]
	[InlineData("c1 \u0085\u009F and separators \u2028\u2029")]
	public void DeferredTextAndSignatureJson_MatchesInlineWriter(string value)
	{
		var textValue = value + new string('x', Threshold);
		var baselineText = SerializeTextProperty(new TextContent { Text = textValue });
		var deferredText = TextContent.FromUtf8(Encoding.UTF8.GetBytes(textValue), textValue.Length);
		Assert.Equal(baselineText, SerializeTextProperty(deferredText));

		var signature = value + new string('s', 600);
		var block = new ThinkingContent { Thinking = "x", ThinkingSignature = signature };
		Assert.True(block.HasSignature);
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		}))
		{
			JsonUtf8String.WriteSignatureValue(writer, block);
			writer.Flush();
		}

		Assert.Equal(SerializeJsonString(signature), buffer.WrittenSpan.ToArray());
	}

	[Theory]
	[InlineData("plain ascii and 中文")]
	[InlineData("quote \" slash \\ newline \n control \u0001")]
	[InlineData("emoji 🚀 and cjk 中文")]
	[InlineData("c1 \u0085\u009F and separators \u2028\u2029")]
	public void DeferredThinkingJson_MatchesInlineWriter(string value)
	{
		var thinkingValue = value + new string('x', Threshold);
		var inlineBlock = new ThinkingContent { Thinking = thinkingValue };
		var deferredBlock = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(thinkingValue), thinkingValue.Length);
		Assert.True(deferredBlock.IsThinkingDeferred);
		Assert.Equal(SerializeThinkingProperty(inlineBlock), SerializeThinkingProperty(deferredBlock));
	}

	private static byte[] SerializeThinkingProperty(ThinkingContent block)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		}))
		{
			writer.WriteStartObject();
			JsonUtf8String.WriteThinkingProperty(writer, "thinking", block);
			writer.WriteEndObject();
			writer.Flush();
		}

		return buffer.WrittenSpan.ToArray();
	}

	private static byte[] SerializeJsonString(string value)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		}))
		{
			writer.WriteStringValue(value);
			writer.Flush();
		}

		return buffer.WrittenSpan.ToArray();
	}

}
