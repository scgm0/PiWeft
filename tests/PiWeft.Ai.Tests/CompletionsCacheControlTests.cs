using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

/// OpenRouter 上的 Anthropic 模型接受 anthropic 风格的 cache_control；
/// 把断点透传过去才有缓存读折扣。断点固定落在首条 system、最后一个工具、最后一条对话消息。
public class CompletionsCacheControlTests
{
	private const string Body = """
		data: {"id":"chatcmpl-1","model":"claude-sonnet-4-5","choices":[{"index":0,"delta":{"role":"assistant","content":"ok"},"finish_reason":null}]}

		data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

		data: [DONE]


		""";

	private static HttpResponseMessage Sse() => new(HttpStatusCode.OK)
	{
		Content = new StringContent(Body, Encoding.UTF8, "text/event-stream"),
	};

	private static Model ClaudeModel() => new()
	{
		Id = "anthropic/claude-sonnet-4-5",
		Provider = "openrouter",
		Api = OpenAiCompletionsProvider.ApiId,
		BaseUrl = "https://openrouter.ai/api/v1",
		Reasoning = true,
		ContextWindow = 200_000,
		MaxTokens = 8192,
		Compat = new JsonObject { ["cacheControlFormat"] = "anthropic" },
	};

	private static Tool Tool(string name) => new()
	{
		Name = name,
		Description = $"Use {name}.",
		Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
	};

	private static Context Context() => new()
	{
		Tools = [Tool("read"), Tool("write")],
		Messages =
		[
			new SystemMessage { Content = MessageContent.FromText("BASE"), Timestamp = 1 },
			new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
		],
	};

	private static async Task<string> RunAsync(Model model, StreamOptions options)
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse() };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		await foreach (var _ in provider.Stream(model, Context(), options))
		{
		}

		return handler.LastBody!;
	}

	[Fact]
	public async Task PlacesBreakpointsOnTheSystemToolAndLastMessage()
	{
		using var document = JsonDocument.Parse(await RunAsync(ClaudeModel(), new StreamOptions { ApiKey = "test-key" }));
		var root = document.RootElement;

		var system = root.GetProperty("messages")[0];
		Assert.Equal(JsonValueKind.Array, system.GetProperty("content").ValueKind);
		Assert.Equal("ephemeral", system.GetProperty("content")[0].GetProperty("cache_control").GetProperty("type").GetString());

		var tools = root.GetProperty("tools");
		Assert.True(tools[tools.GetArrayLength() - 1].TryGetProperty("cache_control", out var toolCache));
		Assert.Equal("ephemeral", toolCache.GetProperty("type").GetString());
		Assert.False(tools[0].TryGetProperty("cache_control", out _));

		var messages = root.GetProperty("messages");
		var last = messages[messages.GetArrayLength() - 1];
		Assert.Equal(JsonValueKind.Array, last.GetProperty("content").ValueKind);
		Assert.True(last.GetProperty("content")[0].TryGetProperty("cache_control", out _));
	}

	[Fact]
	public async Task LongRetentionSendsOneHourTtl()
	{
		using var document = JsonDocument.Parse(
			await RunAsync(ClaudeModel(), new StreamOptions { ApiKey = "test-key", CacheRetention = CacheRetentions.Long }));

		var system = document.RootElement.GetProperty("messages")[0];
		Assert.Equal("1h", system.GetProperty("content")[0].GetProperty("cache_control").GetProperty("ttl").GetString());
	}

	[Fact]
	public async Task LeavesOrdinaryEndpointsAlone()
	{
		var model = ClaudeModel() with { Provider = "deepseek", BaseUrl = "https://api.deepseek.com/v1", Compat = null };
		using var document = JsonDocument.Parse(await RunAsync(model, new StreamOptions { ApiKey = "test-key" }));

		var system = document.RootElement.GetProperty("messages")[0];
		Assert.Equal(JsonValueKind.String, system.GetProperty("content").ValueKind);
		Assert.False(document.RootElement.GetProperty("tools")[0].TryGetProperty("cache_control", out _));
	}
}
