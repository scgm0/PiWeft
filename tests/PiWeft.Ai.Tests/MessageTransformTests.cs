using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Utils;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class MessageTransformTests
{
	private static Model TextModel() => new()
	{
		Id = "target",
		Provider = "p",
		Api = "anthropic-messages",
		Input = ["text"],
	};

	[Fact]
	public void ThinkingFromAnotherModelIsDropped()
	{
		var messages = new List<Message>
		{
			new AssistantMessage
			{
				Provider = "old",
				Api = "old-api",
				Model = "old-model",
				Content =
				[
					new ThinkingContent { Thinking = "old reasoning", ThinkingSignature = "sig" },
					new TextContent { Text = "answer" },
				],
			},
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		var assistant = Assert.IsType<AssistantMessage>(Assert.Single(transformed));
		Assert.DoesNotContain(assistant.Content, static block => block is ThinkingContent);
		Assert.Contains(assistant.Content, static block => block is TextContent { Text: "answer" });
	}

	[Fact]
	public void CrossModelTextKeepsDeferredStorage()
	{
		var body = new string('延', TextContent.DeferredTextThreshold + 10);
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(body), body.Length) with { TextSignature = "sig" };
		var messages = new List<Message>
		{
			new AssistantMessage
			{
				Provider = "old",
				Api = "old-api",
				Model = "old-model",
				Content = [block],
			},
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		var assistant = Assert.IsType<AssistantMessage>(Assert.Single(transformed));
		var text = Assert.IsType<TextContent>(Assert.Single(assistant.Content));
		Assert.True(text.IsTextDeferred);
		Assert.Null(text.TextSignature);
		Assert.Equal(body, text.Text);
	}

	[Fact]
	public void FailedAssistantMessagesAreNotReplayed()
	{
		var messages = new List<Message>
		{
			new UserMessage { Content = MessageContent.FromText("q") },
			new AssistantMessage { StopReason = StopReason.Error, ErrorMessage = "boom" },
			new AssistantMessage { StopReason = StopReason.Aborted },
			new UserMessage { Content = MessageContent.FromText("again") },
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		Assert.Equal(2, transformed.Count);
		Assert.All(transformed, static message => Assert.IsType<UserMessage>(message));
	}

	[Fact]
	public void EmptyAssistantMessagesAreNotReplayed()
	{
		var messages = new List<Message>
		{
			new UserMessage { Content = MessageContent.FromText("q") },
			new AssistantMessage { StopReason = StopReason.Stop, Content = [] },
			new UserMessage { Content = MessageContent.FromText("again") },
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		Assert.Equal(2, transformed.Count);
		Assert.All(transformed, static message => Assert.IsType<UserMessage>(message));
	}

	[Fact]
	public void AbortedAssistantReplaysTextAndThinkingWithoutToolCalls()
	{
		var messages = new List<Message>
		{
			new UserMessage { Content = MessageContent.FromText("q") },
			new AssistantMessage
			{
				StopReason = StopReason.Aborted,
				Content =
				[
					new ThinkingContent { Thinking = "half a thought" },
					new TextContent { Text = "half an answer" },
					new ToolCall { Id = "partial", Name = "read", Arguments = new JsonObject() },
				],
			},
			new UserMessage { Content = MessageContent.Empty },
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		// 中止的半截回答与思考要能被「继续生成」接上；没执行完的工具调用不进重放。
		Assert.Equal(3, transformed.Count);
		var assistant = Assert.IsType<AssistantMessage>(transformed[1]);
		Assert.Equal(StopReason.Aborted, assistant.StopReason);
		Assert.Collection(
			assistant.Content,
			block => Assert.Equal("half a thought", Assert.IsType<ThinkingContent>(block).Thinking),
			block => Assert.Equal("half an answer", Assert.IsType<TextContent>(block).Text));
	}

	[Fact]
	public void AbortedAssistantWithOnlyThinkingIsStillReplayed()
	{
		var messages = new List<Message>
		{
			new UserMessage { Content = MessageContent.FromText("q") },
			new AssistantMessage
			{
				StopReason = StopReason.Aborted,
				Content =
				[
					new ThinkingContent { Thinking = "only thinking" },
					new ToolCall { Id = "partial", Name = "read", Arguments = new JsonObject() },
				],
			},
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		// 思考不能被整条丢掉：后续单元靠它接着写，没执行完的工具调用仍然剔除。
		Assert.Equal(2, transformed.Count);
		var assistant = Assert.IsType<AssistantMessage>(transformed[1]);
		var thinking = Assert.IsType<ThinkingContent>(Assert.Single(assistant.Content));
		Assert.Equal("only thinking", thinking.Thinking);
	}

	[Fact]
	public void AbortedAssistantWithOnlyToolCallsIsNotReplayed()
	{
		var messages = new List<Message>
		{
			new UserMessage { Content = MessageContent.FromText("q") },
			new AssistantMessage
			{
				StopReason = StopReason.Aborted,
				Content = [new ToolCall { Id = "partial", Name = "read", Arguments = new JsonObject() }],
			},
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		// 只剩半截工具调用：没有可接着写的内容，整条不进重放。
		Assert.Single(transformed);
		Assert.IsType<UserMessage>(transformed[0]);
	}

	[Fact]
	public void OrphanedToolCallsGetSyntheticResultsBeforeTheNextUserTurn()
	{
		var messages = new List<Message>
		{
			new AssistantMessage
			{
				Content = [new ToolCall { Id = "call-1", Name = "read", Arguments = new JsonObject() }],
			},
			new UserMessage { Content = MessageContent.FromText("next") },
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		Assert.Equal(3, transformed.Count);
		var result = Assert.IsType<ToolResultMessage>(transformed[1]);
		Assert.Equal("call-1", result.ToolCallId);
		Assert.True(result.IsError);
		Assert.IsType<UserMessage>(transformed[2]);
	}

	[Fact]
	public void ImagesAreDowngradedForTextOnlyModels()
	{
		var messages = new List<Message>
		{
			new UserMessage
			{
				Content = MessageContent.FromBlocks([new ImageContent { Data = "x", MimeType = "image/png" }]),
			},
			new ToolResultMessage
			{
				ToolCallId = "c",
				ToolName = "read",
				Content = [new ImageContent { Data = "x", MimeType = "image/png" }],
			},
		};

		var transformed = MessageTransform.Transform(messages, TextModel());

		var user = Assert.IsType<UserMessage>(transformed[0]);
		Assert.All(user.Content.Blocks!, static block => Assert.IsType<TextContent>(block));
		var result = Assert.IsType<ToolResultMessage>(transformed[1]);
		Assert.All(result.Content, static block => Assert.IsType<TextContent>(block));
	}

	[Fact]
	public void TextOnlyModelKeepsImageFreeDeferredToolResultsUnchanged()
	{
		var text = new string('x', TextContent.DeferredTextThreshold + 10);
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		var message = new ToolResultMessage
		{
			ToolCallId = "c",
			ToolName = "bash",
			Content = [block],
		};

		var transformed = MessageTransform.Transform([message], TextModel());
		var result = Assert.IsType<ToolResultMessage>(Assert.Single(transformed));

		Assert.Same(message, result);
		Assert.Same(block, Assert.Single(result.Content));
	}

	[Fact]
	public void LongToolCallIdsAreNormalizedTogetherWithTheirResults()
	{
		var longId = new string('x', 120);
		var messages = new List<Message>
		{
			new AssistantMessage
			{
				Provider = "old",
				Api = "old-api",
				Model = "old-model",
				Content = [new ToolCall { Id = longId, Name = "read", Arguments = new JsonObject() }],
			},
			new ToolResultMessage
			{
				ToolCallId = longId,
				ToolName = "read",
				Content = [new TextContent { Text = "ok" }],
			},
		};

		var transformed = MessageTransform.Transform(messages, TextModel());
		var assistant = Assert.IsType<AssistantMessage>(transformed[0]);
		var call = Assert.IsType<ToolCall>(Assert.Single(assistant.Content));
		var result = Assert.IsType<ToolResultMessage>(transformed[1]);
		Assert.Equal(call.Id, result.ToolCallId);
		Assert.True(call.Id.Length <= 64);
	}

	[Fact]
	public void JsonRepairFixesInvalidEscapesAndTrailingCommas()
	{
		var (value, error) = JsonRepair.ParseObject("""{"path":"C:\\usepackage","n":1,}""");

		Assert.Null(error);
		Assert.Equal("C:\\usepackage", value!["path"]!.GetValue<string>());
	}

	[Fact]
	public void JsonRepairKeepsTheLastDuplicateKey()
	{
		// 实测 deepseek 会写成 "timeout":10,"timeout":10。JSON.parse 取最后一个，
		// JsonObject 延迟建字典时却会抛，两条路径都要收敛。
		var (value, error) = JsonRepair.ParseObject(
			"""{"command":"ls","timeout":10,"timeout":20,"edits":[{"oldText":"a","oldText":"b"}]}""");

		Assert.Null(error);
		Assert.Equal(20, value!["timeout"]!.GetValue<int>());
		Assert.Equal("b", value["edits"]![0]!["oldText"]!.GetValue<string>());
		Assert.Equal(3, value.Count);
	}

	[Fact]
	public void InvalidArgumentsReturnAnErrorWithTheOriginalText()
	{
		var (value, error) = JsonRepair.ParseObject("""{"path": """);

		Assert.Null(value);
		Assert.NotNull(error);
		Assert.Contains("Received arguments", error);
	}
}
