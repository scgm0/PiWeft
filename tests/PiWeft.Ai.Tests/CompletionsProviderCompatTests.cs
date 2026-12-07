using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 两个只在少数端点生效的 compat 键：ZAI 的工具流式开关、baseten 的 chat_template_args。
public class CompletionsProviderCompatTests
{
	private const string Body = """
		data: {"id":"chatcmpl-1","model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"ok"},"finish_reason":null}]}

		data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

		data: [DONE]


		""";

	private static HttpResponseMessage Sse() => new(HttpStatusCode.OK)
	{
		Content = new StringContent(Body, Encoding.UTF8, "text/event-stream"),
	};

	private static Model Model(string provider, JsonObject? compat) => new()
	{
		Id = "m",
		Provider = provider,
		Api = OpenAiCompletionsProvider.ApiId,
		BaseUrl = "https://example.invalid/v1",
		Reasoning = true,
		ContextWindow = 64_000,
		MaxTokens = 8192,
		Compat = compat,
	};

	private static Tool Tool(string name) => new()
	{
		Name = name,
		Description = $"Use {name}.",
		Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
	};

	private static Context Context() => new()
	{
		Tools = [Tool("read")],
		Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
	};

	private static async Task<JsonElement> RunAsync(Model model, StreamOptions options)
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse() };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		await foreach (var _ in provider.Stream(model, Context(), options))
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		return document.RootElement.Clone();
	}

	[Fact]
	public async Task ZaiStreamsToolArguments()
	{
		var root = await RunAsync(
			Model("zai", new JsonObject { ["zaiToolStream"] = true }),
			new StreamOptions { ApiKey = "test-key" });

		Assert.True(root.GetProperty("tool_stream").GetBoolean());
	}

	[Fact]
	public async Task ChatTemplateArgsFollowTheThinkingState()
	{
		var model = Model("baseten", new JsonObject
		{
			["chatTemplateArgs"] = new JsonObject
			{
				["enable_thinking"] = new JsonObject { ["$var"] = "thinking.enabled" },
				["reasoning_effort"] = new JsonObject { ["$var"] = "thinking.level", ["omitWhenOff"] = true },
			},
		});

		var root = await RunAsync(model, new StreamOptions { ApiKey = "test-key" });

		var args = root.GetProperty("chat_template_args");
		Assert.True(args.GetProperty("enable_thinking").GetBoolean());
		// thinking.level 还没有映射，omitWhenOff 之外的空变量会被丢掉。
		Assert.False(args.TryGetProperty("reasoning_effort", out _));
	}

	[Fact]
	public async Task ChatTemplateArgsAreOmittedWhenThinkingIsOff()
	{
		var model = Model("baseten", new JsonObject
		{
			["chatTemplateArgs"] = new JsonObject
			{
				["enable_thinking"] = new JsonObject { ["$var"] = "thinking.enabled", ["omitWhenOff"] = true },
			},
		});

		var root = await RunAsync(model, new StreamOptions { ApiKey = "test-key", ThinkingLevel = "off" });

		Assert.False(root.TryGetProperty("chat_template_args", out _));
	}
}
