using System.Text.Json.Nodes;
using PiWeft.Ai;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class AcpTagsTests
{
	[Fact]
	public void CleanStripsTextButKeepsToolArguments()
	{
		var assistant = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content =
			[
				new TextContent { Text = "<acp tokens=\"1\" type=\"text\">m00001</acp>\nanswer" },
				new ThinkingContent { Thinking = "<acp tokens=\"1\" type=\"thinking\">m00001</acp>\nthinking" },
				new ToolCall
				{
					Id = "c1",
					Name = "bash",
					Arguments = new JsonObject { ["command"] = "printf '<acp x>raw</acp>'" },
				},
			],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};

		var cleaned = AcpTags.Clean(assistant);

		Assert.Equal("answer", ((TextContent)cleaned.Content[0]).Text);
		Assert.Equal("thinking", ((ThinkingContent)cleaned.Content[1]).Thinking);
		Assert.Equal(
			"printf '<acp x>raw</acp>'",
			((ToolCall)cleaned.Content[2]).Arguments["command"]!.GetValue<string>());
	}

	[Fact]
	public void CleanLeavesToolResultContentAlone()
	{
		var result = new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "bash",
			Content = [new TextContent { Text = "literal <acp tokens=\"1\">m00001</acp> output" }],
			IsError = false,
			Timestamp = 1,
		};

		var cleaned = AcpTags.Clean(result);

		Assert.Same(result, cleaned);
		Assert.Equal(
			"literal <acp tokens=\"1\">m00001</acp> output",
			((TextContent)Assert.IsType<ToolResultMessage>(cleaned).Content[0]).Text);
	}

	[Fact]
	public async Task StreamFiltersSplitTagDeltasBeforeTheyReachTheConsumer()
	{
		var empty = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content = [],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		};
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

		stream.Push(new TextStartEvent { Partial = empty, ContentIndex = 0 });
		stream.Push(new TextDeltaEvent { Partial = empty, ContentIndex = 0, Delta = "before <acp tok" });
		stream.Push(new TextDeltaEvent { Partial = empty, ContentIndex = 0, Delta = "ens=\"1\">m00001</acp> after" });
		stream.Push(new DoneEvent { Partial = empty, Reason = StopReason.Stop });
		await stream.Result;
		await reading;

		Assert.Equal("before  after", string.Concat(deltas));
	}

	[Fact]
	public async Task StreamCleansTheFinalMessageWithoutTouchingToolArguments()
	{
		var stream = new AssistantMessageEventStream();
		stream.Push(new DoneEvent
		{
			Partial = new AssistantMessage
			{
				Api = "test",
				Provider = "test",
				Model = "m",
				Content =
				[
					new TextContent { Text = "<acp tokens=\"1\" type=\"text\">m00001</acp>\nanswer" },
					new ToolCall
					{
						Id = "c1",
						Name = "bash",
						Arguments = new JsonObject { ["command"] = "echo <acp x>raw</acp>" },
					},
				],
				StopReason = StopReason.Stop,
				Timestamp = 1,
			},
			Reason = StopReason.Stop,
		});

		var final = await stream.Result;

		Assert.Equal("answer", ((TextContent)final.Content[0]).Text);
		Assert.Equal(
			"echo <acp x>raw</acp>",
			((ToolCall)final.Content[1]).Arguments["command"]!.GetValue<string>());
	}
}
