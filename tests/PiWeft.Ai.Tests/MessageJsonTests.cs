using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using Xunit;

namespace PiWeft.Ai.Tests;

public class MessageJsonTests
{
	[Fact]
	public void AssistantMessage_RoundTrips_Diagnostics()
	{
		var message = new AssistantMessage
		{
			Api = "openai-responses",
			Provider = "openai",
			Model = "gpt-6.2-sol",
			StopReason = StopReason.Stop,
			Diagnostics =
			[
				new AssistantDiagnostic
				{
					Type = "openai_input_transformations",
					Timestamp = 1_700_000_000_001,
					Details = new JsonObject
					{
						["transformations"] = new JsonArray
						{
							(JsonNode?)new JsonObject
							{
								["type"] = "reasoning",
								["id"] = "rs_1",
								["action"] = "removed",
								["reason"] = "prefix_mismatch",
							},
						},
					},
				},
				// 未来新增的诊断类型与错误字段也要原样往返，不能因为不认识就丢。
				new AssistantDiagnostic
				{
					Type = "some_future_diagnostic",
					Timestamp = 1_700_000_000_002,
					Error = new JsonObject
					{
						["name"] = "ProviderError",
						["message"] = "boom",
					},
				},
			],
		};

		var back = Assert.IsType<AssistantMessage>(PiJson.DeserializeMessage(PiJson.SerializeMessage(message)));

		Assert.Equal(2, back.Diagnostics!.Count);
		var diagnostic = back.Diagnostics[0];
		Assert.Equal("openai_input_transformations", diagnostic.Type);
		Assert.Equal(1_700_000_000_001, diagnostic.Timestamp);
		var transformation = diagnostic.Details!["transformations"]!.AsArray()[0]!.AsObject();
		Assert.Equal("prefix_mismatch", transformation["reason"]!.GetValue<string>());

		var future = back.Diagnostics[1];
		Assert.Equal("some_future_diagnostic", future.Type);
		Assert.Equal("ProviderError", future.Error!["name"]!.GetValue<string>());
	}

	[Fact]
	public void AssistantMessage_RoundTrips_AllBlockKinds()
	{
		var message = new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "anthropic",
			Model = "claude-sonnet-4-5",
			Timestamp = 1_700_000_000_000,
			StopReason = StopReason.ToolUse,
			Content =
			[
				new ThinkingContent { Thinking = "let me think", ThinkingSignature = "sig" },
				new TextContent { Text = "hello" },
				new ToolCall { Id = "call_1", Name = "read", Arguments = new JsonObject { ["path"] = "a.txt" } },
			],
			Usage = new Usage
			{
				Input = 10,
				Output = 20,
				CacheRead = 3,
				CacheWrite = 4,
				TotalTokens = 37,
				Cost = new UsageCost { Input = 0.1, Output = 0.2, Total = 0.3 },
			},
		};

		var json = PiJson.SerializeMessage(message);
		var back = Assert.IsType<AssistantMessage>(PiJson.DeserializeMessage(json));

		Assert.Equal("anthropic", back.Provider);
		Assert.Equal("claude-sonnet-4-5", back.Model);
		Assert.Equal(StopReason.ToolUse, back.StopReason);
		Assert.Equal(3, back.Content.Count);
		Assert.Equal("let me think", Assert.IsType<ThinkingContent>(back.Content[0]).Thinking);
		Assert.Equal("hello", Assert.IsType<TextContent>(back.Content[1]).Text);
		var call = Assert.IsType<ToolCall>(back.Content[2]);
		Assert.Equal("read", call.Name);
		Assert.Equal("a.txt", call.Arguments["path"]!.GetValue<string>());
		Assert.Equal(37, back.Usage.TotalTokens);
		Assert.Equal(0.3, back.Usage.Cost.Total, 6);
		Assert.Equal(1_700_000_000_000, back.Timestamp);
	}

	[Fact]
	public void SystemMessage_WithStringContent_RoundTrips()
	{
		var message = new SystemMessage
		{
			Content = MessageContent.FromText("be helpful"),
			Sections = new Dictionary<string, string?> { ["tools"] = "use them", ["gone"] = null },
			Timestamp = 42,
		};

		var back = Assert.IsType<SystemMessage>(PiJson.DeserializeMessage(PiJson.SerializeMessage(message)));

		Assert.Equal("be helpful", back.Content.Text);
		Assert.Equal("use them", back.Sections!["tools"]);
		Assert.Null(back.Sections["gone"]);
	}

	[Fact]
	public void UserMessage_WithImageBlocks_RoundTrips()
	{
		var message = new UserMessage
		{
			Content = MessageContent.FromBlocks(
			[
				new TextContent { Text = "what is this" },
				new ImageContent { Data = "AAAA", MimeType = "image/png" },
			]),
			Timestamp = 7,
		};

		var back = Assert.IsType<UserMessage>(PiJson.DeserializeMessage(PiJson.SerializeMessage(message)));

		Assert.False(back.Content.IsText);
		Assert.Equal(2, back.Content.Blocks!.Count);
		Assert.Equal("image/png", Assert.IsType<ImageContent>(back.Content.Blocks[1]).MimeType);
	}

	[Fact]
	public void ToolResultMessage_RoundTrips_WithErrorAndDuration()
	{
		var message = new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "bash",
			IsError = true,
			Content = [new TextContent { Text = "boom" }],
			Details = new JsonObject { ["exitCode"] = 1 },
			Timestamp = 9,
			DurationMs = 12.5,
		};

		var back = Assert.IsType<ToolResultMessage>(PiJson.DeserializeMessage(PiJson.SerializeMessage(message)));

		Assert.True(back.IsError);
		Assert.Equal(12.5, back.DurationMs);
		Assert.Equal(1, back.Details!["exitCode"]!.GetValue<int>());
	}

	[Fact]
	public void UserMessage_ParsesPiWireShape()
	{
		const string json = """{"role":"user","content":"hi","timestamp":5}""";
		var back = Assert.IsType<UserMessage>(PiJson.DeserializeMessage(json));
		Assert.Equal("hi", back.Content.Text);
		Assert.Equal(5, back.Timestamp);
	}
}

/// JSON 写出保留中文与必要的 JSON 引号转义，避免可读内容变成 \uXXXX。
/// 源生成上下文、消息序列化与 JsonNode 四个入口共用同一编码器配置，合并为理论用例 + 引号用例。
public class JsonEscapingTests
{
	private const string Command = "echo \"=== 我这条会话的启动时间 ===\"";

	[Theory]
	[InlineData("中")]
	[InlineData("<tag> & 'quote'")]
	[InlineData("\"quoted\"")]
	public void EverySerializationEntryPointKeepsTextReadableWithoutUnicodeEscapes(string text)
	{
		// 源生成上下文：模型目录与认证文件。
		Assert.DoesNotContain("\\u", SerializeThroughContext(text));
		Assert.DoesNotContain("\\u", SerializeThroughAuthContext(text));

		// 消息序列化：工具参数里的可读文本。
		var message = new AssistantMessage
		{
			Timestamp = 1,
			Api = "openai-completions",
			Provider = "openai",
			Model = "gpt-test",
			StopReason = StopReason.ToolUse,
			Content =
			[
				new ToolCall
				{
					Id = "call_1",
					Name = "bash",
					Arguments = new System.Text.Json.Nodes.JsonObject { ["command"] = text },
				},
			],
		};

		Assert.DoesNotContain("\\u", PiJson.SerializeMessage(message));
	}

	[Fact]
	public void JsonNodesAndMessagesKeepQuotesEscapedWithoutUnicodeEscapes()
	{
		// JsonNode 与消息写出都要保留 \" 转义，不换成 \u0022。
		var node = new System.Text.Json.Nodes.JsonObject { ["command"] = Command };
		var nodeJson = node.ToJsonString(PiWeft.Ai.Json.PiJson.NodeOptions);
		Assert.Contains("\"command\":\"echo \\\"=== 我这条会话的启动时间 ===\\\"\"", nodeJson);
		Assert.DoesNotContain("\\u0022", nodeJson);
		Assert.DoesNotContain("\\u6211", nodeJson);

		var message = new AssistantMessage
		{
			Timestamp = 1,
			Api = "openai-completions",
			Provider = "openai",
			Model = "gpt-test",
			StopReason = StopReason.ToolUse,
			Content =
			[
				new ToolCall
				{
					Id = "call_1",
					Name = "bash",
					Arguments = new System.Text.Json.Nodes.JsonObject { ["command"] = Command },
				},
			],
		};

		var messageJson = PiJson.SerializeMessage(message);
		Assert.Contains("我这条会话的启动时间", messageJson);
		Assert.Contains("\\\"=== ", messageJson);
		Assert.DoesNotContain("\\u0022", messageJson);
		Assert.DoesNotContain("\\u6211", messageJson);
	}

	[Fact]
	public void SerializeMessageNodeAndDeserializeBlocksMatchStringForms()
	{
		var message = new AssistantMessage
		{
			Api = "openai-responses",
			Provider = "openai",
			Model = "gpt-6.2-sol",
			StopReason = StopReason.ToolUse,
			Timestamp = 1_700_000_000_000,
			Content =
			[
				new TextContent { Text = "中文 😀 \"quoted\"" },
				new ThinkingContent { Thinking = "reasoning", ThinkingSignature = "sig" },
				new ToolCall
				{
					Id = "call_1",
					Name = "bash",
					Arguments = new JsonObject { ["command"] = "echo \"你好\" 😀" },
				},
			],
		};

		var expected = PiJson.SerializeMessage(message);
		var node = PiJson.SerializeMessageNode(message);
		Assert.NotNull(node);
		Assert.Equal(JsonNode.Parse(expected)!.ToJsonString(), node!.ToJsonString());

		var blocksJson = PiJson.SerializeBlocks(message.Content)!.ToJsonString();
		var fromNode = PiJson.DeserializeBlocks(JsonNode.Parse(blocksJson));
		Assert.NotNull(fromNode);
		Assert.Equal(blocksJson, PiJson.SerializeBlocks(fromNode)!.ToJsonString());
	}

	private static string SerializeThroughContext(string text)
	{
		var model = new Model { Id = text, Provider = "test", Name = text };
		return JsonSerializer.Serialize(model, PiJsonContext.Default.Model);
	}

	private static string SerializeThroughAuthContext(string text)
	{
		var credentials = new PiWeft.Ai.Auth.CodexCredentials { Access = text, Refresh = text };
		var context = PiWeft.Ai.Auth.AuthJsonContext.Default;

		var json = JsonSerializer.Serialize(credentials, context.CodexCredentials);
		Assert.Equal(text, JsonSerializer.Deserialize(json, context.CodexCredentials)!.Access);
		return json;
	}

	[Fact]
	public void DuplicateToolArgumentKeysKeepTheLastValue()
	{
		var json = """
			{"type":"toolCall","id":"c1","name":"bash","arguments":{"command":"a","command":"b","nested":{"x":1,"x":2},"items":[{"k":1,"k":2}]}}
			""";
		var block = Assert.IsType<ToolCall>(JsonSerializer.Deserialize(json, PiJsonContext.Default.ContentBlock));

		Assert.Equal("b", block.Arguments["command"]!.GetValue<string>());
		Assert.Equal(2, block.Arguments["nested"]!["x"]!.GetValue<int>());
		Assert.Equal(2, block.Arguments["items"]!.AsArray()[0]!["k"]!.GetValue<int>());
	}
}
