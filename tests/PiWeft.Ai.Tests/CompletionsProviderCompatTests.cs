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

	private static async Task<JsonDocument> CaptureAsync(Model model, StreamOptions options)
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse() };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		await foreach (var _ in provider.Stream(model, Context(), options))
		{
		}

		return JsonDocument.Parse(handler.LastBody!);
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
	public async Task ZaiSendsThinkingSwitchAndMappedEffort()
	{
		var model = Model("zai", new JsonObject
		{
			["thinkingFormat"] = "zai",
			["supportsReasoningEffort"] = true,
		}) with
		{
			ThinkingLevelMap = new Dictionary<string, string?> { ["high"] = "high" },
		};

		using var on = await CaptureAsync(
			model,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		var thinking = on.RootElement.GetProperty("thinking");
		Assert.Equal("enabled", thinking.GetProperty("type").GetString());
		Assert.False(thinking.GetProperty("clear_thinking").GetBoolean());
		Assert.Equal("high", on.RootElement.GetProperty("reasoning_effort").GetString());

		using var off = await CaptureAsync(
			model,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Off });
		Assert.Equal("disabled", off.RootElement.GetProperty("thinking").GetProperty("type").GetString());
		Assert.False(off.RootElement.TryGetProperty("reasoning_effort", out _));
	}

	[Fact]
	public async Task OpenRouterSendsNestedReasoningEffort()
	{
		var model = Model("openrouter", new JsonObject { ["thinkingFormat"] = "openrouter" }) with
		{
			ThinkingLevelMap = new Dictionary<string, string?> { ["off"] = "none", ["high"] = "high" },
		};

		using var on = await CaptureAsync(
			model,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		Assert.Equal("high", on.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
		Assert.False(on.RootElement.TryGetProperty("reasoning_effort", out _));

		using var off = await CaptureAsync(
			model,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Off });
		Assert.Equal("none", off.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
	}

	[Fact]
	public async Task TogetherSendsReasoningToggleWithoutEffort()
	{
		var model = Model("together", new JsonObject
		{
			["thinkingFormat"] = "together",
			["supportsReasoningEffort"] = false,
		});

		using var on = await CaptureAsync(
			model,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		Assert.True(on.RootElement.GetProperty("reasoning").GetProperty("enabled").GetBoolean());
		Assert.False(on.RootElement.TryGetProperty("reasoning_effort", out _));

		using var off = await CaptureAsync(
			model,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Off });
		Assert.False(off.RootElement.GetProperty("reasoning").GetProperty("enabled").GetBoolean());
	}

	[Fact]
	public async Task QwenChatTemplateSendsEnableThinkingKwargs()
	{
		var model = Model("llama.cpp", new JsonObject { ["thinkingFormat"] = "qwen-chat-template" });

		using var on = await CaptureAsync(
			model,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		var kwargs = on.RootElement.GetProperty("chat_template_kwargs");
		Assert.True(kwargs.GetProperty("enable_thinking").GetBoolean());
		Assert.True(kwargs.GetProperty("preserve_thinking").GetBoolean());

		using var off = await CaptureAsync(
			model,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Off });
		Assert.False(off.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
	}

	[Fact]
	public async Task PromptCacheKeyIsOmittedExceptOpenAiOrLongRetention()
	{
		var options = new StreamOptions { ApiKey = "test-key", SessionId = "session-1" };

		// 普通端点 auto 模式不带 prompt_cache_key：中转站不需要，多余参数可能被拒。
		using var relay = await CaptureAsync(Model("custom", null), options);
		Assert.False(relay.RootElement.TryGetProperty("prompt_cache_key", out _));

		// 显式 enabled 才带。
		using var enabled = await CaptureAsync(Model("custom", new JsonObject { ["promptCacheKeyMode"] = "enabled" }), options);
		Assert.Equal("session-1", enabled.RootElement.GetProperty("prompt_cache_key").GetString());

		// 长缓存且端点支持时带 key，并给 24h retention。
		using var longCache = await CaptureAsync(
			Model("custom", null),
			options with { CacheRetention = CacheRetentions.Long });
		Assert.Equal("session-1", longCache.RootElement.GetProperty("prompt_cache_key").GetString());
		Assert.Equal("24h", longCache.RootElement.GetProperty("prompt_cache_retention").GetString());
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
