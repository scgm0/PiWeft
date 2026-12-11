using System.Net;
using System.Text;
using System.Text.Json;
using PiWeft.Ai;
using PiWeft.Ai.Providers.Anthropic;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 继续生成落的空 user 消息只在本地开一轮请求：写请求体时整条丢掉，
/// 模型看到的最后一条仍是那半截回答。判空散在各家 wire 里，这里按线钉住，
/// 免得改动 WriteUser 的早退条件后空消息静默漏进请求。
public class ContinueGenerationWireTests
{
	private static Context ContinueContext() => new()
	{
		Messages =
		[
			new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
			new AssistantMessage
			{
				Content = [new TextContent { Text = "half" }],
				StopReason = StopReason.Length,
				Timestamp = 2,
			},
			new UserMessage
			{
				Content = MessageContent.Empty,
				CustomType = "piweft-continue",
				Display = false,
				Timestamp = 3,
			},
		],
	};

	// 断言共用：只剩原提问与半截回答，没有空 content 的条目。
	private static void AssertOnlyTheHalfReply(JsonElement messages)
	{
		Assert.Equal(2, messages.GetArrayLength());
		Assert.Equal("user", messages[0].GetProperty("role").GetString());
		Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
		foreach (var message in messages.EnumerateArray())
		{
			Assert.False(message.TryGetProperty("content", out var content) && content.ValueKind switch
			{
				JsonValueKind.String => content.GetString()!.Length == 0,
				JsonValueKind.Array => content.GetArrayLength() == 0,
				_ => false,
			});
		}
	}

	private static StreamOptions Options() => new() { ApiKey = "test-key", MaxTokens = 512 };

	private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK)
	{
		Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
	};

	private static Model Claude() => new()
	{
		Id = "claude-sonnet-4-5",
		Provider = "anthropic",
		Api = AnthropicProvider.ApiId,
		BaseUrl = "https://api.anthropic.com",
		Reasoning = true,
		ContextWindow = 200_000,
		MaxTokens = 8192,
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

	[Fact]
	public async Task Anthropic_DropsTheEmptyContinueMessage()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(AnthropicBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		await Drain(provider.Stream(Claude(), ContinueContext(), Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		AssertOnlyTheHalfReply(document.RootElement.GetProperty("messages"));
	}

	[Fact]
	public async Task Completions_DropsTheEmptyContinueMessage()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(CompletionsBody) };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));

		await Drain(provider.Stream(DeepSeek(), ContinueContext(), Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		AssertOnlyTheHalfReply(document.RootElement.GetProperty("messages"));
	}

	[Fact]
	public async Task Responses_DropsTheEmptyContinueMessage()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(ResponsesBody) };
		var provider = new OpenAiResponsesProvider(new HttpClient(handler));

		await Drain(provider.Stream(Gpt(), ContinueContext(), Options()));

		using var document = JsonDocument.Parse(handler.LastBody!);
		AssertOnlyTheHalfReply(document.RootElement.GetProperty("input"));
	}

	private static async Task Drain(AssistantMessageEventStream stream)
	{
		await foreach (var _ in stream)
		{
		}
	}
}
