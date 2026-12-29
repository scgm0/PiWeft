using System.Text;
using PiWeft.Ai;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class DsmlTagStreamFilterTests
{
	private const string Residue = "</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>";

	[Fact]
	public void SplitResidueNeverLeaksAcrossChunks()
	{
		var full = "前文 </｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls> 后文";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]);
			Assert.True(text == "前文 \n 后文", $"split={split} text={text}");
		}
	}

	[Fact]
	public void CompleteEnvelopeIsSuppressedAcrossChunks()
	{
		var full = "before <｜｜DSML｜｜ calls>\n<｜｜DSML｜｜ invoke name=\"bash\">\n"
			+ "<｜｜DSML｜｜ parameter name=\"command\" string=\"true\">ls</｜｜DSML｜｜ parameter>\n"
			+ "</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls> after";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]);
			Assert.True(text == "before  after", $"split={split} text={text}");
		}
	}

	[Theory]
	[InlineData("前文 </｜｜DSML｜｜ invocation> 后文", "前文  后文")]
	[InlineData("前文 </｜｜DSML｜｜ c>\n\nPress Enter", "前文 \n\nPress Enter")]
	[InlineData("</｜｜DSML｜｜ invocation>", "")]
	[InlineData("</｜｜DSML｜｜ c>", "")]
	public void TruncatedDsmlClosersAreSuppressedAcrossChunks(string full, string expected)
	{
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]);
			Assert.True(text == expected, $"split={split} text={text}");
		}
	}

	[Fact]
	public void LeadingResidueKeepsFollowingTextAndPendingPrefix()
	{
		var full = "</｜｜DSML｜｜ calls>后文<";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var first = filter.Push(full[..split]);
			var second = filter.Push(full[split..]);
			// 末尾的 "<" 扣在 pending 里等下一段，已经可见的只剩「后文」。
			Assert.True(first + second == "后文", $"split={split} text={first + second}");
		}
	}

	[Fact]
	public void PlainTextAndLessThanSignsAreNotStripped()
	{
		var filter = new DsmlTagStreamFilter();
		Assert.Equal("1 < 2 and x<y<z", filter.Push("1 < 2 and x<y<z"));

		var split = new DsmlTagStreamFilter();
		Assert.Equal("a", split.Push("a<"));
		Assert.Equal("< b", split.Push(" b"));
	}

	[Fact]
	public async Task AssistantMessageEventStream_CleansDeepSeekResidueAndDropsEmptyTextBlock()
	{
		var (final, deltas, stripped) = await RunStream(
			"deepseek-v4.1-flash-1214",
			"分析",
			Residue);

		Assert.True(stripped);
		Assert.DoesNotContain("DSML", string.Concat(deltas));
		var block = Assert.Single(final.Content);
		Assert.Equal("分析", Assert.IsType<ThinkingContent>(block).Thinking);
	}

	[Fact]
	public async Task AssistantMessageEventStream_FiltersThinkingDsmlAndFlagsStripped()
	{
		var full = "<｜DSML｜tool_calls>\n<｜DSML｜invoke name=\"grep\">\n</｜DSML｜tool_calls>";
		var message = BuildMessage("deepseek-v4.1-flash-1214", full, text: string.Empty);
		var stream = new AssistantMessageEventStream();
		var deltas = new List<string>();
		var reading = Task.Run(async () =>
		{
			await foreach (var @event in stream)
			{
				if (@event is ThinkingDeltaEvent delta)
				{
					deltas.Add(delta.Delta);
				}
			}
		});

		stream.Push(new StartEvent { Partial = message });
		stream.Push(new ThinkingStartEvent { Partial = message, ContentIndex = 0 });
		foreach (var chunk in full.Split('\n'))
		{
			stream.Push(new ThinkingDeltaEvent { Partial = message, ContentIndex = 0, Delta = chunk + "\n" });
		}

		stream.Push(new ThinkingEndEvent { Partial = message, ContentIndex = 0, Content = full });
		stream.Push(new DoneEvent { Partial = message, Reason = StopReason.Stop });
		var final = await stream.Result;
		await reading;

		Assert.True(stream.DsmlMarkupStripped);
		Assert.DoesNotContain("DSML", string.Concat(deltas));
		Assert.DoesNotContain("DSML", string.Concat(final.Content.OfType<ThinkingContent>().Select(thinking => thinking.Thinking)));
		Assert.DoesNotContain(final.Content, block => block is ThinkingContent thinking && thinking.Thinking.Length > 0);
	}

	[Fact]
	public async Task AssistantMessageEventStream_LeavesOtherModelThinkingAlone()
	{
		var full = "<｜DSML｜ calls>";
		var message = BuildMessage("test-model", full, text: string.Empty);
		var stream = new AssistantMessageEventStream();
		var reading = Task.Run(async () =>
		{
			await foreach (var _ in stream) { }
		});

		stream.Push(new StartEvent { Partial = message });
		stream.Push(new ThinkingStartEvent { Partial = message, ContentIndex = 0 });
		stream.Push(new ThinkingDeltaEvent { Partial = message, ContentIndex = 0, Delta = full });
		stream.Push(new ThinkingEndEvent { Partial = message, ContentIndex = 0, Content = full });
		stream.Push(new DoneEvent { Partial = message, Reason = StopReason.Stop });
		var final = await stream.Result;
		await reading;

		Assert.False(stream.DsmlMarkupStripped);
		Assert.Equal(full, Assert.IsType<ThinkingContent>(Assert.Single(final.Content.OfType<ThinkingContent>())).Thinking);
	}

	[Fact]
	public async Task AssistantMessageEventStream_CleansDoneOnlyMessages()
	{
		var message = BuildMessage("deepseek-v4.1-flash-1214", "分析", Residue);
		var stream = new AssistantMessageEventStream();
		stream.Push(new DoneEvent { Partial = message, Reason = StopReason.Stop });

		var final = await stream.Result;

		Assert.True(stream.DsmlMarkupStripped);
		Assert.Empty(final.Content.OfType<TextContent>());
	}

	[Fact]
	public async Task AssistantMessageEventStream_LeavesOtherModelsAlone()
	{
		var (final, deltas, stripped) = await RunStream("test-model", thinking: null, text: Residue);

		Assert.False(stripped);
		Assert.Equal(Residue, string.Concat(deltas));
		Assert.Equal(Residue, Assert.IsType<TextContent>(Assert.Single(final.Content)).Text);
	}

	[Fact]
	public async Task AssistantMessageEventStream_KeepsDsmlInsideCodeFenceAndDoesNotFlagLeak()
	{
		var text = "示例：\n```\n</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>\n```\n完毕";
		var (final, _, stripped) = await RunStream("deepseek-v4.1-flash-1214", thinking: null, text);

		Assert.False(stripped);
		Assert.Equal(text, Assert.IsType<TextContent>(Assert.Single(final.Content)).Text);
	}

	[Fact]
	public void BareXmlEnvelopeIsSuppressedAcrossChunks()
	{
		var full = "前文 <invoke name=\"computer_read\">\n<parameter name=\"action\">screenshot</parameter>\n</invoke> 后文";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]);
			Assert.True(text == "前文  后文", $"split={split} text={text}");
		}
	}

	[Fact]
	public void BareCodeModeBlockIsSuppressedAcrossChunks()
	{
		var full = "前文\n<codemode>\nconst r = await tools.computer_read({action:\"screenshot\"});\nreturn r;\n</codemode>\n后文";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]);
			Assert.True(text == "前文\n\n后文", $"split={split} text={text}");
		}
	}

	[Fact]
	public void PlainProseMentioningBareInvokeIsPreservedAcrossChunks()
	{
		var full = "Use <invoke name=\"bash\"> to call tools.";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]);
			Assert.True(text == full, $"split={split} text={text}");
		}
	}

	[Fact]
	public void ProseMentionBeforeBareLeakIsPreservedAndLeakIsSuppressed()
	{
		var prefix = "Use <invoke name=\"bash\"> to call tools.\n\n";
		var full = prefix + "<invoke name=\"computer_read\">\n<parameter name=\"action\">screenshot</parameter>\n</invoke>";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]);
			Assert.True(text == prefix, $"split={split} text={text}");
		}
	}

	[Fact]
	public void CodeModeBodyWithLessThanSignsDoesNotBreakSuppression()
	{
		var full = "前文\n<codemode>\nconst x = a < b;\nif (x) { y = '<'; }\n</codemode>\n后文";
		for (var split = 0; split <= full.Length; split++)
		{
			var filter = new DsmlTagStreamFilter();
			var text = filter.Push(full[..split]) + filter.Push(full[split..]);
			Assert.True(text == "前文\n\n后文", $"split={split} text={text}");
		}

		var body = string.Concat(Enumerable.Repeat("if (a < b) { c = \"d\"; }\n", 1000));
		var large = "前文\n<codemode>\n" + body + "</codemode>\n后文";
		var stream = new DsmlTagStreamFilter();
		var output = new StringBuilder();
		for (var offset = 0; offset < large.Length; offset += 64)
		{
			output.Append(stream.Push(large.Substring(offset, Math.Min(64, large.Length - offset))));
		}

		Assert.Equal("前文\n\n后文", output.ToString());
	}

	[Fact]
	public async Task AssistantMessageEventStream_CleansBareXmlLeakAndFlagsStripped()
	{
		var text = "LT 已重启。截图看画面。\n\n<invoke name=\"computer_read\">\n<parameter name=\"action\">screenshot</parameter>\n</invoke>";
		var (final, deltas, stripped) = await RunStream("deepseek-v4.1-flash-1214", thinking: null, text);

		Assert.True(stripped);
		Assert.DoesNotContain("<invoke", string.Concat(deltas));
		Assert.Equal("LT 已重启。截图看画面。", Assert.IsType<TextContent>(Assert.Single(final.Content)).Text);
	}

	[Fact]
	public async Task AssistantMessageEventStream_KeepsBareXmlInsideCodeFenceAndDoesNotFlagLeak()
	{
		var text = "示例：\n```\n<invoke name=\"bash\">\n<parameter name=\"command\">ls</parameter>\n</invoke>\n```\n完毕";
		var (final, _, stripped) = await RunStream("deepseek-v4.1-flash-1214", thinking: null, text);

		Assert.False(stripped);
		Assert.Equal(text, Assert.IsType<TextContent>(Assert.Single(final.Content)).Text);
	}

	private static async Task<(AssistantMessage Final, List<string> Deltas, bool Stripped)> RunStream(
		string modelId,
		string? thinking,
		string text)
	{
		var message = BuildMessage(modelId, thinking, text);
		var stream = new AssistantMessageEventStream();
		var deltas = new List<string>();
		var reading = Task.Run(async () =>
		{
			await foreach (var @event in stream)
			{
				if (@event is TextDeltaEvent delta)
				{
					deltas.Add(delta.Delta);
				}
			}
		});

		stream.Push(new StartEvent { Partial = message });
		stream.Push(new TextStartEvent { Partial = message, ContentIndex = thinking is null ? 0 : 1 });
		stream.Push(new TextDeltaEvent { Partial = message, ContentIndex = thinking is null ? 0 : 1, Delta = text });
		stream.Push(new TextEndEvent { Partial = message, ContentIndex = thinking is null ? 0 : 1, Content = text });
		stream.Push(new DoneEvent { Partial = message, Reason = StopReason.Stop });
		var final = await stream.Result;
		await reading;
		return (final, deltas, stream.DsmlMarkupStripped);
	}

	private static AssistantMessage BuildMessage(string modelId, string? thinking, string text)
	{
		List<ContentBlock> content = [];
		if (thinking is not null)
		{
			content.Add(new ThinkingContent { Thinking = thinking });
		}

		content.Add(new TextContent { Text = text });
		return new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = modelId,
			Content = content,
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};
	}
}
