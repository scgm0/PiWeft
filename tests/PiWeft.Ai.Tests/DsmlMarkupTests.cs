using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class DsmlMarkupTests
{
	private const string Residue = "</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>";

	private const string BareXmlLeak =
		"<invoke name=\"computer_read\">\n<parameter name=\"action\">screenshot</parameter>\n</invoke>";

	[Theory]
	[InlineData("</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>", "")]
	[InlineData("</｜｜DSML｜｜ parameter>\n</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>", "")]
	[InlineData("</｜｜DSML｜｜ calls>", "")]
	[InlineData("m01302</｜｜DSML｜｜ parameter>\n</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>", "m01302")]
	[InlineData("</|DSML|invoke>\n</|DSML|calls>", "")]
	[InlineData("</｜\u200BDSML｜ invoke>", "")]
	[InlineData("</｜DSML｜ calls>", "")]
	[InlineData("</｜｜DSML｜｜ invocation>", "")]
	[InlineData("</｜｜DSML｜｜ c>", "")]
	[InlineData("</DSML/calls>", "</DSML/calls>")]
	public void Strip_RemovesOrphanTagsAndKeepsPlainText(string text, string expected)
	{
		Assert.Equal(expected, DsmlMarkup.Strip(text));
	}

	[Theory]
	[InlineData("</th>\n</antml:thinking>\nUse this.", "Use this.")]
	[InlineData("</antml:thinking>\nUse this.", "Use this.")]
	[InlineData("</th>\n</antml:thinking>\n用 `x`\n\n" + BareXmlLeak, "用 `x`")]
	public void Strip_RemovesLeadingThinkingClosersEvenWithoutToolTags(string text, string expected)
	{
		Assert.Equal(expected, DsmlMarkup.Strip(text));
	}

	[Fact]
	public void Strip_RemovesTruncatedParameterCloserAndKeepsFollowingProse()
	{
		var text = "</｜｜DSML｜｜ c>\n\nPress Enter to execute.";

		Assert.Equal("Press Enter to execute.", DsmlMarkup.Strip(text));
	}

	[Fact]
	public void Clean_StripsDsmlFromThinkingBlocksAndDropsEmptyOnes()
	{
		var thinking = new ThinkingContent
		{
			Thinking = "<｜DSML｜tool_calls>\n<｜DSML｜invoke name=\"grep\">\n</｜DSML｜tool_calls>",
		};
		var prose = new ThinkingContent { Thinking = "先看日志" };
		var assistant = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [thinking, prose],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		var cleaned = DsmlMarkup.Clean(assistant);

		Assert.NotSame(assistant, cleaned);
		Assert.Same(prose, Assert.Single(cleaned.Content));
	}

	[Fact]
	public void Clean_StripsDsmlFromReasoningSignatureSummary()
	{
		var signature = "{\"id\":\"rs_1\",\"type\":\"reasoning\",\"encrypted_content\":\"keep\",\"summary\":[{\"type\":\"summary_text\",\"text\":\"<invoke name=\\\"bash\\\">\\n<parameter name=\\\"command\\\">ls</parameter>\\n</invoke>\"}]}";
		var assistant = new AssistantMessage
		{
			Api = "test",
			Provider = "wd2",
			Model = "deepseek-v4.1-flash",
			Content = [new ThinkingContent { Thinking = "思考", ThinkingSignature = signature }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		var cleaned = DsmlMarkup.Clean(assistant);

		var thinking = Assert.IsType<ThinkingContent>(Assert.Single(cleaned.Content));
		Assert.DoesNotContain("invoke", thinking.ThinkingSignature, StringComparison.Ordinal);
		Assert.Contains("\"encrypted_content\":\"keep\"", thinking.ThinkingSignature, StringComparison.Ordinal);
	}

	[Fact]
	public void Clean_KeepsDeferredThinkingWithoutMarkersDeferred()
	{
		var text = new string('t', TextContent.DeferredTextThreshold + 10);
		var block = ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		var assistant = new AssistantMessage
		{
			Provider = "deepseek",
			Model = "deepseek-chat",
			Content = [block],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		var cleaned = DsmlMarkup.Clean(assistant);

		Assert.Same(assistant, cleaned);
	}

	[Fact]
	public void Strip_KeepsSurroundingProseAndRemovesTheWholeMarkupRegion()
	{
		var text = "Before.\n\n</｜｜DSML｜｜ parameter>\n</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>\n\nAfter.";

		Assert.Equal("Before.\n\nAfter.", DsmlMarkup.Strip(text));
	}

	[Fact]
	public void Strip_RemovesACompleteEnvelopeAndTruncatedOpeners()
	{
		var envelope = "Intro\n<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"bash\">\n"
			+ "<｜DSML｜ parameter name=\"command\" string=\"true\">ls</｜DSML｜ parameter>\n"
			+ "</｜DSML｜ invoke>\n</｜DSML｜ calls>\nOutro";

		Assert.Equal("Intro\n\nOutro", DsmlMarkup.Strip(envelope));
		Assert.Equal("Keep this", DsmlMarkup.Strip("Keep this\n<｜DSML｜ invoke name=\"bash\""));
		Assert.Equal("run", DsmlMarkup.Strip("run\nbash\n<｜DSML｜ invoke name=\"x\""));
		Assert.Equal("run\nbash", DsmlMarkup.Strip("run\nbash\n</｜｜DSML｜｜ calls>"));
	}

	[Fact]
	public void Strip_PreservesDsmlInsideCodeBlocksAndInlineCode()
	{
		var fenced = "示例：\n```\n</｜｜DSML｜｜ calls>\n```\n结束";
		Assert.Same(fenced, DsmlMarkup.Strip(fenced));

		var inline = "残片：</｜｜DSML｜｜ calls> 示例 `</｜｜DSML｜｜ invoke>`";
		Assert.Equal("残片：\n\n示例 `</｜｜DSML｜｜ invoke>`", DsmlMarkup.Strip(inline));

		var mixed = "示例 `</｜｜DSML｜｜ calls>` 后文</｜｜DSML｜｜ calls>";
		Assert.Equal("示例 `</｜｜DSML｜｜ calls>` 后文", DsmlMarkup.Strip(mixed));
	}

	[Fact]
	public void Clean_DropsEmptyTextBlocksButKeepsThinkingAndToolCalls()
	{
		var thinking = new ThinkingContent { Thinking = "先看日志" };
		var call = new ToolCall { Id = "c1", Name = "read", Arguments = new JsonObject() };
		var assistant = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [thinking, new TextContent { Text = Residue }, call],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		var cleaned = DsmlMarkup.Clean(assistant);

		Assert.NotSame(assistant, cleaned);
		Assert.Equal(2, cleaned.Content.Count);
		Assert.Same(thinking, cleaned.Content[0]);
		Assert.Same(call, cleaned.Content[1]);
	}

	[Fact]
	public void Clean_TrimsTextAroundResidueAndKeepsPlainTextUntouched()
	{
		var prose = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = "好的。" + Residue }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};
		Assert.Equal("好的。", ((TextContent)DsmlMarkup.Clean(prose).Content[0]).Text);

		var plain = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = "普通回复" }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};
		Assert.Same(plain, DsmlMarkup.Clean(plain));
	}

	[Fact]
	public void Clean_LeavesOtherModelsAlone()
	{
		var assistant = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "test-model",
			Content = [new TextContent { Text = Residue }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		Assert.Same(assistant, DsmlMarkup.Clean(assistant));
	}

	[Fact]
	public void CleanMessages_CleansOnlyAssistantMessagesAndReturnsSameListWhenUnchanged()
	{
		var user = new UserMessage { Content = MessageContent.FromText(Residue), Timestamp = 1 };
		var assistant = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = Residue }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};
		var messages = new Message[] { user, assistant };

		var cleaned = DsmlMarkup.CleanMessages(messages);

		Assert.NotSame(messages, cleaned);
		Assert.Same(user, cleaned[0]);
		Assert.Empty(((AssistantMessage)cleaned[1]).Content);

		var unchanged = new Message[] { user, assistant with { Model = "test-model", Content = [new TextContent { Text = Residue }] } };
		Assert.Same(unchanged, DsmlMarkup.CleanMessages(unchanged));
	}

	[Fact]
	public void IsTarget_ChecksModelProviderAndCompat()
	{
		Assert.True(DsmlMarkup.IsTarget(new Model { Id = "deepseek-v4.1-flash-1214", Provider = "OpenDesign" }));
		Assert.True(DsmlMarkup.IsTarget(new Model { Id = "auto", Provider = "deepseek-proxy" }));
		Assert.False(DsmlMarkup.IsTarget(new Model { Id = "gpt-5", Provider = "openai" }));
		Assert.True(DsmlMarkup.IsTarget(new Model
		{
			Id = "auto",
			Provider = "router",
			Compat = new JsonObject { ["streamMarkupHealingPattern"] = "dsml" },
		}));
		Assert.True(DsmlMarkup.IsTarget("deepseek-v4.1-flash", null));
		Assert.False(DsmlMarkup.IsTarget(null, null));
	}

	[Fact]
	public void Strip_RemovesBareXmlToolCallsLikeAnthropicFormat()
	{
		var screen = "LT 已重启（PID 252252，窗口 0x04c00003）。截图看画面。\n\n" + BareXmlLeak;
		Assert.Equal("LT 已重启（PID 252252，窗口 0x04c00003）。截图看画面。", DsmlMarkup.Strip(screen));

		var multiple = "前文\n\n<invoke name=\"computer_act\">\n<parameter name=\"action\">click</parameter>\n</invoke>\n" + BareXmlLeak;
		Assert.Equal("前文", DsmlMarkup.Strip(multiple));

		Assert.Equal("看画面。", DsmlMarkup.Strip("看画面。\n\n<codemode>\nconst r = await tools.computer_read({action:\"screenshot\"});\nreturn r;\n</codemode>"));
		Assert.Equal("先看看", DsmlMarkup.Strip("先看看</parameter>\n</invoke>"));
		Assert.Equal("Intro\n\nOutro", DsmlMarkup.Strip("Intro\n<function_calls>\n<invoke name=\"bash\"><parameter name=\"command\">ls</parameter></invoke>\n</function_calls>\nOutro"));
		Assert.Equal(string.Empty, DsmlMarkup.Strip("</thought>\n</analysis>\n</commentary>\n\n" + BareXmlLeak));
		Assert.Equal(string.Empty, DsmlMarkup.Strip("<antml:invoke name=\"bash\">\n<antml:parameter name=\"command\">ls</antml:parameter>\n</antml:invoke>"));
	}

	[Fact]
	public void Strip_KeepsBareXmlResidueInCodeBlocksAndInlineCode()
	{
		var fenced = "示例：\n```\n" + BareXmlLeak + "\n```\n结束";
		Assert.Same(fenced, DsmlMarkup.Strip(fenced));

		var inline = "示例：`" + BareXmlLeak.Replace("\n", " ") + "` 结束";
		Assert.Same(inline, DsmlMarkup.Strip(inline));

		var mixed = "示例 `<invoke name=\"bash\">` 后文\n\n" + BareXmlLeak;
		Assert.Equal("示例 `<invoke name=\"bash\">` 后文", DsmlMarkup.Strip(mixed));
	}

	[Fact]
	public void Strip_IgnoresOpeningInvokeWithoutNameAttribute()
	{
		var text = "Use <invoke> to describe a call.";
		Assert.Same(text, DsmlMarkup.Strip(text));
	}

	[Fact]
	public void Strip_KeepsProseMentionOfBareTags()
	{
		var invoke = "Use <invoke name=\"bash\"> to call tools. " + new string('x', 80);
		Assert.Same(invoke, DsmlMarkup.Strip(invoke));

		var toolCall = "Mention <tool_call> in prose.";
		Assert.Same(toolCall, DsmlMarkup.Strip(toolCall));

		var functionCalls = "The <function_calls> tag wraps calls.";
		Assert.Same(functionCalls, DsmlMarkup.Strip(functionCalls));

		var codeMode = "Use <codemode> when scripting.";
		Assert.Same(codeMode, DsmlMarkup.Strip(codeMode));

		var mixed = "Use <invoke name=\"bash\"> to call tools.\n\n" + BareXmlLeak;
		Assert.Equal("Use <invoke name=\"bash\"> to call tools.", DsmlMarkup.Strip(mixed));

		Assert.Equal("run", DsmlMarkup.Strip("run\nbash\n<invoke name=\"x\""));
		Assert.Equal("run", DsmlMarkup.Strip("run\r\n  bash  \r\n <invoke name=\"x\""));
	}

	[Fact]
	public void Strip_ProtectsTildeCodeFences()
	{
		var fenced = "示例：\n~~~\n" + BareXmlLeak + "\n~~~\n结束";
		Assert.Same(fenced, DsmlMarkup.Strip(fenced));
	}

	[Fact]
	public void Clean_KeepsLargeDeferredTextWithoutMarkersDeferred()
	{
		var text = new string('x', TextContent.DeferredTextThreshold + 10);
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		var assistant = new AssistantMessage
		{
			Provider = "deepseek",
			Model = "deepseek-chat",
			Content = [block],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		var cleaned = DsmlMarkup.Clean(assistant);

		Assert.Same(assistant, cleaned);
		Assert.True(Assert.IsType<TextContent>(Assert.Single(cleaned.Content)).IsTextDeferred);
	}

	[Fact]
	public void Clean_StripsDeferredTextContainingMarkers()
	{
		var prose = new string('x', TextContent.DeferredTextThreshold + 10);
		var raw = prose + "\n\n" + BareXmlLeak;
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(raw), raw.Length);
		var assistant = new AssistantMessage
		{
			Provider = "deepseek",
			Model = "deepseek-chat",
			Content = [block],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		var cleaned = DsmlMarkup.Clean(assistant);

		Assert.Equal(prose, Assert.IsType<TextContent>(Assert.Single(cleaned.Content)).Text);
	}

	[Fact]
	public void Clean_DropsBareXmlLeakTextBlock()
	{
		var assistant = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = "说明\n\n" + BareXmlLeak }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		var cleaned = DsmlMarkup.Clean(assistant);

		Assert.Equal("说明", Assert.IsType<TextContent>(Assert.Single(cleaned.Content)).Text);
	}
	[Fact]
	public void MightStrip_ThinkingBlockReportsMarkersWithoutDecoding()
	{
		var clean = new ThinkingContent { Thinking = "普通思考" };
		Assert.False(clean.MightContainDsml());

		var leak = new ThinkingContent { Thinking = "想一下 <invoke name=\"bash\">" };
		Assert.True(leak.MightContainDsml());
	}

	[Fact]
	public void MightStrip_ByteOverload_MatchesStringPrecheck()
	{
		var cases = new[]
		{
			("plain text", false),
			("<tool_calls>", true),
			("<TOOL_CALLS>", true),
			("invoke without bracket", false),
			("<other>", false),
			("中文 <invoke name=\"x\">", true),
			("｜DSML｜ without bracket", false),
			("<>DSML</>", true),
		};
		foreach (var (text, expected) in cases)
		{
			var bytes = Encoding.UTF8.GetBytes(text);
			Assert.Equal(expected, DsmlMarkup.MightStrip(text));
			Assert.Equal(expected, DsmlMarkup.MightStrip(bytes));
		}
	}


}
