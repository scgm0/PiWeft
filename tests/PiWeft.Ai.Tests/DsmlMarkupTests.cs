using System.Text.Json.Nodes;
using PiWeft.Ai;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class DsmlMarkupTests
{
	private const string Residue = "</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>";

	[Theory]
	[InlineData("</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>", "")]
	[InlineData("</｜｜DSML｜｜ parameter>\n</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>", "")]
	[InlineData("</｜｜DSML｜｜ calls>", "")]
	[InlineData("m01302</｜｜DSML｜｜ parameter>\n</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>", "m01302")]
	[InlineData("</|DSML|invoke>\n</|DSML|calls>", "")]
	[InlineData("</｜\u200BDSML｜ invoke>", "")]
	[InlineData("</｜DSML｜ calls>", "")]
	[InlineData("</DSML/calls>", "</DSML/calls>")]
	public void Strip_RemovesOrphanTagsAndKeepsPlainText(string text, string expected)
	{
		Assert.Equal(expected, DsmlMarkup.Strip(text));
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
}
