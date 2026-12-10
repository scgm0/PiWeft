using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.Anthropic;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 中段 system：模型声明 supportsMidConvoSystemMessages 时，每轮变化的章节随请求尾部发，
/// 开头提示词逐字节不变。三家 wire 的形态不同，这里各钉一条。
public class MidConversationSystemWireTests
{
	private static Context ContextWithMidConversationSystem() => new()
	{
		Messages =
		[
			new SystemMessage { Content = MessageContent.FromText("BASE"), Timestamp = 1 },
			new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
			new SystemMessage
			{
				Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
				Timestamp = 3,
			},
			new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 4 },
		],
	};

	private static StreamOptions Options() => new() { ApiKey = "test-key", MaxTokens = 512 };

	private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK)
	{
		Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
	};

	private const string AnthropicBody = """
		event: message_start
		data: {"type":"message_start","message":{"id":"msg_1","model":"claude-sonnet-4-5","role":"assistant","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":1}}}

		event: message_delta
		data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}

		event: message_stop
		data: {"type":"message_stop"}


		""";

	private const string CompletionsBody = """
		data: {"id":"chatcmpl-1","model":"deepseek-chat","choices":[{"index":0,"delta":{"role":"assistant","content":"ok"},"finish_reason":null}]}

		data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

		data: [DONE]


		""";

	private const string ResponsesBody = """
		event: response.created
		data: {"type":"response.created","response":{"id":"resp_1","model":"gpt-5","status":"in_progress"}}

		event: response.output_text.delta
		data: {"type":"response.output_text.delta","output_index":0,"content_index":0,"delta":"ok"}

		event: response.completed
		data: {"type":"response.completed","response":{"id":"resp_1","model":"gpt-5","status":"completed","usage":{"input_tokens":10,"output_tokens":1}}}


		""";

	private static Model Claude() => new()
	{
		Id = "claude-sonnet-4-5",
		Provider = "anthropic",
		Api = AnthropicProvider.ApiId,
		BaseUrl = "https://api.anthropic.com",
		Reasoning = true,
		ContextWindow = 200_000,
		MaxTokens = 8192,
		Compat = new JsonObject { ["supportsMidConvoSystemMessages"] = true },
	};

	private static Model DeepSeek() => new()
	{
		Id = "deepseek-chat",
		Provider = "deepseek",
		Api = OpenAiCompletionsProvider.ApiId,
		BaseUrl = "https://api.deepseek.com/v1",
		Reasoning = true,
		ContextWindow = 64_000,
		MaxTokens = 8192,
		Compat = new JsonObject { ["supportsMidConvoSystemMessages"] = true },
	};

	private static Model Gpt() => new()
	{
		Id = "gpt-5",
		Provider = "openai",
		Api = OpenAiResponsesProvider.ApiId,
		BaseUrl = "https://api.openai.com/v1",
		Reasoning = true,
		ContextWindow = 400_000,
		MaxTokens = 128_000,
		Compat = new JsonObject { ["supportsMidConvoSystemMessages"] = true },
	};

	private const string ExpectedUpdate = "Updated system prompt section \"plan_mode\":\n\nPLAN";

	[Fact]
	public async Task Anthropic_PutsTheUpdateInMessagesAndKeepsTheBreakpointOnTheLastUser()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		await Drain(provider.Stream(Claude(), ContextWithMidConversationSystem(), Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var root = document.RootElement;
		// 开头提示词仍在顶层 system 字段里，只有章节差量走中段。
		Assert.Equal("BASE", root.GetProperty("system")[0].GetProperty("text").GetString());

		var messages = root.GetProperty("messages");
		var mid = messages.EnumerateArray().Single(static m => m.GetProperty("role").GetString() == "system");
		Assert.Equal(ExpectedUpdate, mid.GetProperty("content")[0].GetProperty("text").GetString());
		Assert.DoesNotContain("cache_control", mid.GetProperty("content")[0].EnumerateObject().Select(static p => p.Name));

		// 断点仍在最后一条 user 上：尾部中段 system 不占额度。
		var last = messages[messages.GetArrayLength() - 1];
		Assert.Equal("user", last.GetProperty("role").GetString());
		Assert.Equal("ephemeral", last.GetProperty("content")[0].GetProperty("cache_control").GetProperty("type").GetString());
	}

	[Fact]
	public async Task Completions_SendsTheUpdateAsItsOwnMessage()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(CompletionsBody) };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));

		await Drain(provider.Stream(DeepSeek(), ContextWithMidConversationSystem(), Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var messages = document.RootElement.GetProperty("messages");
		Assert.Equal("BASE", messages[0].GetProperty("content").GetString());
		var mid = messages.EnumerateArray().Last(static m => m.GetProperty("role").GetString() == "system");
		Assert.Equal(ExpectedUpdate, mid.GetProperty("content").GetString());
		Assert.Equal("user", messages[messages.GetArrayLength() - 1].GetProperty("role").GetString());
	}

	[Fact]
	public async Task Completions_FoldsWhenTheModelDoesNotDeclareSupport()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(CompletionsBody) };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		var model = DeepSeek() with { Compat = null };

		await Drain(provider.Stream(model, ContextWithMidConversationSystem(), Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var messages = document.RootElement.GetProperty("messages");
		// 首条 system 只留原提示词：章节改成 system-reminder，前缀不再每轮重写。
		Assert.Single(messages.EnumerateArray(), static m => m.GetProperty("role").GetString() == "system");
		Assert.Equal("BASE", messages[0].GetProperty("content").GetString());
		var reminder = messages.EnumerateArray().Single(static m =>
			m.GetProperty("role").GetString() == "user" &&
			m.GetProperty("content").ValueKind == JsonValueKind.String &&
			m.GetProperty("content").GetString()!.StartsWith("<system-reminder>", StringComparison.Ordinal));
		// 内容与 dsh 一致：章节正文裸文本，名字不上屏（章节正文自己说清是什么）。
		Assert.Equal(
			"<system-reminder>\nPLAN\n</system-reminder>",
			reminder.GetProperty("content").GetString());
		// 提醒停在原来那条中段 system 的位置，也就是它之后紧接着原来的用户消息。
		Assert.Equal("next", messages[messages.GetArrayLength() - 1].GetProperty("content").GetString());
	}

	[Fact]
	public async Task Responses_SendsTheUpdateAsAnInputItem()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(ResponsesBody) };
		var provider = new OpenAiResponsesProvider(new HttpClient(handler));

		await Drain(provider.Stream(Gpt(), ContextWithMidConversationSystem(), Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var root = document.RootElement;
		Assert.Equal("BASE", root.GetProperty("instructions").GetString());
		var input = root.GetProperty("input");
		var mid = input.EnumerateArray().Single(static item =>
			item.ValueKind == JsonValueKind.Object && item.TryGetProperty("content", out var content) &&
			content.ValueKind == JsonValueKind.String &&
			content.GetString()!.StartsWith("Updated system prompt section", StringComparison.Ordinal));
		Assert.Equal(ExpectedUpdate, mid.GetProperty("content").GetString());
	}

	[Fact]
	public async Task Completions_KeepsToolsAddedMidConversationWhenFolding()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(CompletionsBody) };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		var model = DeepSeek() with { Compat = null };
		var context = new Context
		{
			Messages =
			[
				new SystemMessage
				{
					Content = MessageContent.FromText("BASE"),
					ToolsAdded = [Tool("read")],
					Timestamp = 1,
				},
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
				new SystemMessage { Content = MessageContent.Empty, ToolsAdded = [Tool("write")], Timestamp = 3 },
				new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 4 },
			],
		};

		await Drain(provider.Stream(model, context, Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var tools = document.RootElement.GetProperty("tools").EnumerateArray()
			.Select(static tool => tool.GetProperty("function").GetProperty("name").GetString()!)
			.ToList();
		// 折叠掉的中段 system 带的是差量：首条声明必须是合并后的全集，不能只剩最后加的那个。
		Assert.Equal(["read", "write"], tools);
	}

	private static Tool Tool(string name) => new()
	{
		Name = name,
		Description = $"Use {name}.",
		Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
	};

	private static Model NativeToolClaude() => Claude() with
	{
		Compat = new JsonObject
		{
			["supportsMidConvoSystemMessages"] = true,
			["supportsMidConvoToolChanges"] = true,
		},
	};

	[Fact]
	public async Task Anthropic_FixesTheToolListAndSendsAdditionsMidConversation()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			Tools = [Tool("read"), Tool("write")],
			Messages =
			[
				new SystemMessage { Content = MessageContent.FromText("BASE"), ToolsAdded = [Tool("read")], Timestamp = 1 },
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
				new SystemMessage { Content = MessageContent.Empty, ToolsAdded = [Tool("write")], Timestamp = 3 },
				new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 4 },
			],
		};

		await Drain(provider.Stream(NativeToolClaude(), context, Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var tools = document.RootElement.GetProperty("tools");
		// 请求级工具列表固定在初始声明上，另加一个永不激活的占位。
		Assert.Equal(2, tools.GetArrayLength());
		Assert.Equal("read", tools[0].GetProperty("name").GetString());
		Assert.Equal("__pi_deferred_placeholder__", tools[1].GetProperty("name").GetString());
		Assert.True(tools[1].GetProperty("defer_loading").GetBoolean());

		var mid = document.RootElement.GetProperty("messages").EnumerateArray()
			.Single(static m => m.GetProperty("role").GetString() == "system");
		var addition = mid.GetProperty("content").EnumerateArray()
			.Single(static block => block.GetProperty("type").GetString() == "tool_addition");
		Assert.Equal("write", addition.GetProperty("tool").GetProperty("definition").GetProperty("name").GetString());
	}

	[Fact]
	public async Task Anthropic_SendsToolRemovalForWithdrawnTools()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			Tools = [Tool("read")],
			Messages =
			[
				new SystemMessage { Content = MessageContent.FromText("BASE"), ToolsAdded = [Tool("read"), Tool("write")], Timestamp = 1 },
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
				new SystemMessage
				{
					Content = MessageContent.Empty,
					ToolsRemoved = [new ToolReference { Name = "write" }],
					Timestamp = 3,
				},
				new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 4 },
			],
		};

		await Drain(provider.Stream(NativeToolClaude(), context, Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var mid = document.RootElement.GetProperty("messages").EnumerateArray()
			.Single(static m => m.GetProperty("role").GetString() == "system");
		var removal = mid.GetProperty("content").EnumerateArray()
			.Single(static block => block.GetProperty("type").GetString() == "tool_removal");
		Assert.Equal("write", removal.GetProperty("tool").GetProperty("name").GetString());
	}

	[Fact]
	public async Task Anthropic_DeclaresEveryToolUpFrontWithoutNativeToolChanges()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			Tools = [Tool("read"), Tool("write")],
			Messages =
			[
				new SystemMessage { Content = MessageContent.FromText("BASE"), ToolsAdded = [Tool("read")], Timestamp = 1 },
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
				new SystemMessage
				{
					Content = MessageContent.Empty,
					Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
					ToolsAdded = [Tool("write")],
					Timestamp = 3,
				},
				new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 4 },
			],
		};

		await Drain(provider.Stream(Claude(), context, Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var tools = document.RootElement.GetProperty("tools");
		// 没有 supportsMidConvoToolChanges：工具全量发在顶层，中段只发文本，不写 tool_addition。
		Assert.Equal(2, tools.GetArrayLength());
		Assert.Equal(["read", "write"], tools.EnumerateArray().Select(static tool => tool.GetProperty("name").GetString()!).ToList());
		var mid = document.RootElement.GetProperty("messages").EnumerateArray()
			.Single(static m => m.GetProperty("role").GetString() == "system");
		Assert.DoesNotContain("tool_addition", mid.GetProperty("content").EnumerateArray().Select(static block => block.GetProperty("type").GetString()));
	}

	[Fact]
	public async Task Anthropic_AnnouncesInlineToolsBetaWhenToolChangesAreNative()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			Tools = [Tool("read")],
			Messages =
			[
				new SystemMessage { Content = MessageContent.FromText("BASE"), ToolsAdded = [Tool("read")], Timestamp = 1 },
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
			],
		};

		await Drain(provider.Stream(NativeToolClaude(), context, Options()));

		// 中段 tool_addition/tool_removal 块属于 inline tools beta；不发会被 Anthropic 拒绝。
		Assert.Contains(
			"inline-tools-2026-09-15",
			handler.LastRequest!.Headers.GetValues("anthropic-beta").Single().Split(','),
			StringComparer.Ordinal);
	}

	[Fact]
	public async Task Anthropic_AnnouncesMessageThreadsBetaInThreadMode()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
		};
		var options = Options() with { SessionId = "session-42" };

		await Drain(provider.Stream(Claude(), context, options));

		Assert.Contains(
			"message-threads-2026-08-12",
			handler.LastRequest!.Headers.GetValues("anthropic-beta").Single().Split(','),
			StringComparer.Ordinal);
	}

	[Fact]
	public async Task Anthropic_MarksToolsEagerInputStreaming()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			Tools = [Tool("read")],
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
		};

		await Drain(provider.Stream(Claude(), context, Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		Assert.True(document.RootElement.GetProperty("tools")[0].GetProperty("eager_input_streaming").GetBoolean());
	}

	[Fact]
	public async Task Anthropic_FallsBackToTheFineGrainedStreamingBeta()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var model = Claude() with { Compat = new JsonObject { ["supportsEagerToolInputStreaming"] = false } };
		var context = new Context
		{
			Tools = [Tool("read")],
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
		};

		await Drain(provider.Stream(model, context, Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		Assert.False(document.RootElement.GetProperty("tools")[0].TryGetProperty("eager_input_streaming", out _));
		Assert.Contains(
			"fine-grained-tool-streaming-2025-05-14",
			handler.LastRequest!.Headers.GetValues("anthropic-beta").Single().Split(','),
			StringComparer.Ordinal);
	}

	private static async Task Drain(AssistantMessageEventStream stream)
	{
		await foreach (var _ in stream)
		{
		}
	}
}
