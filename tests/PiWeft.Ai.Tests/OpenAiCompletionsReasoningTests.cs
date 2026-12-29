using System.Net;
using System.Text;
using System.Text.Json;
using PiWeft.Ai;
using PiWeft.Ai.Providers.OpenAi;
using PiWeft.Ai.Utils;
using Xunit;

namespace PiWeft.Ai.Tests;

/// openai-completions 的思考回放元数据：原文字段名、OpenRouter reasoning_details、Copilot reasoning_opaque。
public class OpenAiCompletionsReasoningTests
{
	private static Model CopilotModel() => new()
	{
		Id = "claude-opus-5.5",
		Provider = "github-copilot",
		Api = OpenAiCompletionsProvider.ApiId,
		BaseUrl = "https://api.githubcopilot.com",
		Reasoning = true,
		ContextWindow = 200_000,
		MaxTokens = 32_000,
	};

	private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK)
	{
		Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
	};

	private static async Task<AssistantMessage> RunAsync(Model model, string sse, IReadOnlyList<Message>? messages = null)
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(sse) };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		var stream = provider.Stream(
			model,
			new Context { Messages = messages ?? [new UserMessage { Content = MessageContent.FromText("hi") }] },
			new StreamOptions { ApiKey = "k" });
		await foreach (var _ in stream)
		{
		}

		return await stream.Result;
	}

	private static async Task<JsonDocument> ReplayAsync(
		Model model,
		IReadOnlyList<Message> messages,
		StreamOptions? options = null)
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse("data: [DONE]\n\n") };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		var stream = provider.Stream(model, new Context { Messages = messages }, options ?? new StreamOptions { ApiKey = "k" });
		await foreach (var _ in stream)
		{
		}

		return JsonDocument.Parse(handler.LastBody!);
	}

	[Fact]
	public void SignaturesRoundTripInAllThreeFormats()
	{
		var field = new CompletionsReasoningReplay(CompletionsReasoningKind.Field, Field: "reasoning_text");
		Assert.Equal("reasoning_text", CompletionsReasoningReplay.Encode(field));
		Assert.Equal(field, CompletionsReasoningReplay.Decode(CompletionsReasoningReplay.Encode(field)));

		var details = new CompletionsReasoningReplay(
			CompletionsReasoningKind.Details,
			Details: [new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.text", ["text"] = "plan" }]);
		var decoded = CompletionsReasoningReplay.Decode(CompletionsReasoningReplay.Encode(details));
		Assert.Equal(CompletionsReasoningKind.Details, decoded!.Kind);
		Assert.Single(decoded.Details!);

		var opaque = new CompletionsReasoningReplay(CompletionsReasoningKind.Opaque, Field: "reasoning_content", Opaque: "xx");
		Assert.Equal(opaque, CompletionsReasoningReplay.Decode(CompletionsReasoningReplay.Encode(opaque)));
		var noField = new CompletionsReasoningReplay(CompletionsReasoningKind.Opaque, Opaque: "xx");
		Assert.Equal(noField, CompletionsReasoningReplay.Decode(CompletionsReasoningReplay.Encode(noField)));
	}

	[Fact]
	public void UnknownSignaturesDecodeToNothing()
	{
		Assert.Null(CompletionsReasoningReplay.Decode(null));
		Assert.Null(CompletionsReasoningReplay.Decode(string.Empty));
		Assert.Null(CompletionsReasoningReplay.Decode("thinking"));
		Assert.Null(CompletionsReasoningReplay.Decode("[]"));
		Assert.Null(CompletionsReasoningReplay.Decode("""[{"type":"reasoning.text"}]"""));
		Assert.Null(CompletionsReasoningReplay.Decode("""{"field":"reasoning"}"""));
		Assert.Null(CompletionsReasoningReplay.Decode("""{"field":"bogus","reasoning_opaque":"x"}"""));
	}

	[Fact]
	public async Task QwenFormatSendsEnableThinkingAndTheBudgetField()
	{
		var model = new Model
		{
			Id = "qwen3.6-flash",
			Provider = "qwen-token-plan",
			Api = OpenAiCompletionsProvider.ApiId,
			BaseUrl = "https://dashscope.example/v1",
			Reasoning = true,
			ContextWindow = 128_000,
			MaxTokens = 8192,
			Compat = new System.Text.Json.Nodes.JsonObject
			{
				["thinkingFormat"] = "qwen",
				["supportsReasoningEffort"] = false,
				["thinkingTokenBudgetField"] = "thinking_budget",
			},
		};

		using var on = await ReplayAsync(
			model,
			[new UserMessage { Content = MessageContent.FromText("hi") }],
			new StreamOptions { ApiKey = "k", ThinkingLevel = ThinkingLevels.Medium });
		Assert.True(on.RootElement.GetProperty("enable_thinking").GetBoolean());
		Assert.True(on.RootElement.GetProperty("thinking_budget").GetInt32() > 0);
		Assert.False(on.RootElement.TryGetProperty("reasoning_effort", out _));

		using var off = await ReplayAsync(
			model,
			[new UserMessage { Content = MessageContent.FromText("hi") }],
			new StreamOptions { ApiKey = "k", ThinkingLevel = ThinkingLevels.Off });
		Assert.False(off.RootElement.GetProperty("enable_thinking").GetBoolean());
		Assert.False(off.RootElement.TryGetProperty("thinking_budget", out _));
	}

	[Fact]
	public async Task ChatTemplateFormatSendsTheMappedEffort()
	{
		var model = new Model
		{
			Id = "preset-model",
			Provider = "llama.cpp",
			Api = OpenAiCompletionsProvider.ApiId,
			BaseUrl = "http://127.0.0.1:8080/v1",
			Reasoning = true,
			ContextWindow = 32_000,
			MaxTokens = 8192,
			ThinkingLevelMap = new Dictionary<string, string?> { ["medium"] = "high" },
			Compat = new System.Text.Json.Nodes.JsonObject
			{
				["thinkingFormat"] = "chat-template",
				["chatTemplateKwargs"] = new System.Text.Json.Nodes.JsonObject
				{
					["enable_thinking"] = new System.Text.Json.Nodes.JsonObject { ["$var"] = "thinking.enabled" },
					["reasoning_effort"] = new System.Text.Json.Nodes.JsonObject { ["$var"] = "thinking.effort" },
				},
			},
		};

		using var document = await ReplayAsync(
			model,
			[new UserMessage { Content = MessageContent.FromText("hi") }],
			new StreamOptions { ApiKey = "k", ThinkingLevel = ThinkingLevels.Medium });

		var kwargs = document.RootElement.GetProperty("chat_template_kwargs");
		Assert.True(kwargs.GetProperty("enable_thinking").ValueKind == JsonValueKind.True, kwargs.GetRawText());
		Assert.Equal("high", kwargs.GetProperty("reasoning_effort").GetString());
	}

	[Fact]
	public void ContinuousDetailsDeltasMergeIntoOneEntry()
	{
		var details = new System.Text.Json.Nodes.JsonArray();
		CompletionsReasoningReplay.AppendDetail(details, new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.text", ["text"] = "a" });
		CompletionsReasoningReplay.AppendDetail(details, new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.text", ["text"] = "b", ["signature"] = "sig" });
		CompletionsReasoningReplay.AppendDetail(details, new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.encrypted", ["data"] = "secret" });

		Assert.Equal(2, details.Count);
		var merged = Assert.IsType<System.Text.Json.Nodes.JsonObject>(details[0]);
		Assert.Equal("ab", (string?)merged["text"]);
		Assert.Equal("sig", (string?)merged["signature"]);
	}

	[Fact]
	public void ResolvePrefersDetailsThenOpaqueThenTheFieldWithText()
	{
		var detailsSignature = CompletionsReasoningReplay.Encode(
			new CompletionsReasoningReplay(
				CompletionsReasoningKind.Details,
				Details: [new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.text", ["text"] = "x" }]));
		var opaqueSignature = CompletionsReasoningReplay.Encode(
			new CompletionsReasoningReplay(CompletionsReasoningKind.Opaque, Field: "reasoning_content", Opaque: "o"));

		Assert.Equal(
			CompletionsReasoningKind.Details,
			CompletionsReasoningReplay.Resolve(
			[
				new ThinkingContent { Thinking = "text", ThinkingSignature = "reasoning_content" },
				new ThinkingContent { Thinking = "text", ThinkingSignature = detailsSignature },
			])!.Kind);

		Assert.Equal(
			"o",
			CompletionsReasoningReplay.Resolve(
			[
				new ThinkingContent { Thinking = "text", ThinkingSignature = "reasoning_content" },
				new ThinkingContent { Thinking = string.Empty, ThinkingSignature = opaqueSignature },
			])!.Opaque);
	}

	[Fact]
	public void SignatureOnlyTextDeltasAreKept()
	{
		// Claude 的末尾签名块只有 signature、没有 text（OpenRouter / Bifrost）：不能整条丢掉。
		var detail = new System.Text.Json.Nodes.JsonObject
		{
			["type"] = "reasoning.text",
			["signature"] = "sig",
		};

		var parsed = CompletionsReasoningReplay.ParseDetail(detail);
		Assert.NotNull(parsed);
		Assert.Equal(string.Empty, (string?)parsed!["text"]);
		Assert.Equal("sig", (string?)parsed["signature"]);

		// 没有 text 也没有 signature 的条目仍然无效。
		Assert.Null(CompletionsReasoningReplay.ParseDetail(new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.text" }));
	}

	[Fact]
	public void ParseDetailReadsJsonElementWithoutRawTextRoundTrip()
	{
		using var document = JsonDocument.Parse("""
			{"type":"reasoning.text","text":"plan","signature":"sig","index":0,"extra":{"nested":[1,true]}}
			""");
		var parsed = CompletionsReasoningReplay.ParseDetail(document.RootElement);
		Assert.NotNull(parsed);
		Assert.Equal("plan", (string?)parsed!["text"]);
		Assert.Equal("sig", (string?)parsed["signature"]);
		Assert.Equal(0, (int?)parsed["index"]);
		Assert.Equal(1, (int?)parsed["extra"]!["nested"]![0]);

		using var signatureOnly = JsonDocument.Parse("""{"type":"reasoning.text","signature":"sig"}""");
		var normalized = CompletionsReasoningReplay.ParseDetail(signatureOnly.RootElement);
		Assert.Equal(string.Empty, (string?)normalized!["text"]);
		Assert.Equal("sig", (string?)normalized["signature"]);

		using var invalid = JsonDocument.Parse("""{"type":"reasoning.text"}""");
		Assert.Null(CompletionsReasoningReplay.ParseDetail(invalid.RootElement));
	}

	[Fact]
	public void DeltasWithDifferentIndicesStayDiscrete()
	{
		var details = new System.Text.Json.Nodes.JsonArray();
		CompletionsReasoningReplay.AppendDetail(
			details,
			new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.text", ["text"] = "a", ["index"] = 0 });
		CompletionsReasoningReplay.AppendDetail(
			details,
			new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.text", ["text"] = "b", ["index"] = 1 });
		CompletionsReasoningReplay.AppendDetail(
			details,
			new System.Text.Json.Nodes.JsonObject { ["type"] = "reasoning.text", ["text"] = "c", ["index"] = 1 });

		// 不同 index 是不同条目；同 index 才合并。
		Assert.Equal(2, details.Count);
		Assert.Equal("a", (string?)details[0]!["text"]);
		Assert.Equal("bc", (string?)details[1]!["text"]);
	}

	[Fact]
	public void DetailAccumulatorProducesTheSameArrayAsAppendDetail()
	{
		// 累积器只换了合并的存储方式（StringBuilder），条目切分与字段合并必须与 AppendDetail 一致。
		System.Text.Json.Nodes.JsonObject[] sequence =
		[
			new() { ["type"] = "reasoning.text", ["text"] = "a", ["index"] = 0 },
			new() { ["type"] = "reasoning.text", ["text"] = "b", ["index"] = 0, ["signature"] = "sig" },
			new() { ["type"] = "reasoning.summary", ["summary"] = "s1", ["index"] = 0 },
			new() { ["type"] = "reasoning.summary", ["summary"] = "s2", ["index"] = 0 },
			new() { ["type"] = "reasoning.text", ["text"] = "c", ["index"] = 1 },
			new() { ["type"] = "reasoning.text", ["text"] = "d", ["index"] = 0 },
			new() { ["type"] = "reasoning.encrypted", ["data"] = "secret", ["index"] = 2 },
		];

		var expected = new System.Text.Json.Nodes.JsonArray();
		foreach (var detail in sequence)
		{
			CompletionsReasoningReplay.AppendDetail(expected, detail);
		}

		var actual = new System.Text.Json.Nodes.JsonArray();
		var accumulator = new CompletionsReasoningReplay.DetailAccumulator();
		foreach (var detail in sequence)
		{
			accumulator.Append(actual, detail);
		}

		accumulator.Flush(actual);

		Assert.Equal(expected.ToJsonString(), actual.ToJsonString());
	}

	[Fact]
	public async Task CopilotOpaqueReasoningIsStoredAndReplayedWithTheText()
	{
		// Copilot 先流 reasoning_text，末尾补一个 reasoning_opaque；丢掉它，下一轮就续不上思考状态。
		const string body = """
			data: {"id":"c1","choices":[{"index":0,"delta":{"reasoning_text":"plan"},"finish_reason":null}]}

			data: {"id":"c1","choices":[{"index":0,"delta":{"reasoning_opaque":"opaque-token"},"finish_reason":null}]}

			data: {"id":"c1","choices":[{"index":0,"delta":{"content":"done"}}]}

			data: {"id":"c1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

			data: [DONE]

			""";

		var message = await RunAsync(CopilotModel(), body);
		var thinking = Assert.IsType<ThinkingContent>(message.Content[0]);
		var replay = CompletionsReasoningReplay.Decode(thinking.ThinkingSignature);
		Assert.Equal(CompletionsReasoningKind.Opaque, replay!.Kind);
		Assert.Equal("reasoning_text", replay.Field);
		Assert.Equal("opaque-token", replay.Opaque);

		using var document = await ReplayAsync(
			CopilotModel(),
			[
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
				message,
				new UserMessage { Content = MessageContent.FromText("again"), Timestamp = 3 },
			]);
		var assistant = document.RootElement.GetProperty("messages")[1];
		Assert.Equal("plan", assistant.GetProperty("reasoning_text").GetString());
		Assert.Equal("opaque-token", assistant.GetProperty("reasoning_opaque").GetString());
	}

	[Fact]
	public async Task OpaqueWithoutReasoningTextIsStillReplayed()
	{
		const string body = """
			data: {"id":"c2","choices":[{"index":0,"delta":{"reasoning_opaque":"only-opaque"},"finish_reason":null}]}

			data: {"id":"c2","choices":[{"index":0,"delta":{"content":"done"}}]}

			data: {"id":"c2","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

			data: [DONE]

			""";

		var message = await RunAsync(CopilotModel(), body);
		using var document = await ReplayAsync(
			CopilotModel(),
			[
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
				message,
			]);
		var assistant = document.RootElement.GetProperty("messages")[1];
		Assert.Equal("only-opaque", assistant.GetProperty("reasoning_opaque").GetString());
		Assert.False(assistant.TryGetProperty("reasoning_text", out _));
		Assert.False(assistant.TryGetProperty("reasoning", out _));
	}

	[Fact]
	public async Task ReasoningDetailsReplaceTheRawReasoningField()
	{
		const string body = """
			data: {"id":"o1","choices":[{"index":0,"delta":{"reasoning_details":[{"type":"reasoning.text","text":"plan"}]},"finish_reason":null}]}

			data: {"id":"o1","choices":[{"index":0,"delta":{"reasoning_details":[{"type":"reasoning.text","text":" more"}]},"finish_reason":null}]}

			data: {"id":"o1","choices":[{"index":0,"delta":{"content":"done"}}]}

			data: {"id":"o1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

			data: [DONE]

			""";

		var model = CopilotModel() with { Provider = "openrouter", BaseUrl = "https://openrouter.ai/api/v1" };
		var message = await RunAsync(model, body);
		var thinking = Assert.IsType<ThinkingContent>(message.Content[0]);
		Assert.Empty(thinking.Thinking);
		var replay = CompletionsReasoningReplay.Decode(thinking.ThinkingSignature);
		Assert.Equal(CompletionsReasoningKind.Details, replay!.Kind);
		Assert.Equal("plan more", (string?)replay.Details![0]!["text"]);

		using var document = await ReplayAsync(
			model,
			[
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
				message,
			]);
		var assistant = document.RootElement.GetProperty("messages")[1];
		Assert.Equal("plan more", assistant.GetProperty("reasoning_details")[0].GetProperty("text").GetString());
		Assert.False(assistant.TryGetProperty("reasoning", out _));
		Assert.False(assistant.TryGetProperty("reasoning_text", out _));
	}

	[Fact]
	public async Task GroqModelsGetNonStrictTools()
	{
		// Groq 只对 response_format 做约束解码：严格工具会让省略的可选参数变成 400
		// （`missing properties: 'timeout'`）。目录里已把 supportsStrictMode 关掉，这里锁住线上结果。
		var model = ModelRegistry.LoadDefault().Get("groq", "openai/gpt-oss-120b");
		Assert.NotNull(model);
		Assert.False(ModelCompat.FlagOr(model!, "supportsStrictMode", true));

		var handler = new FakeHttpHandler { Responder = _ => Sse("data: [DONE]\n\n") };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		var tool = new Tool
		{
			Name = "read",
			Description = "read a file",
			Parameters = new System.Text.Json.Nodes.JsonObject
			{
				["type"] = "object",
				["properties"] = new System.Text.Json.Nodes.JsonObject
				{
					["path"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "string" },
					["offset"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "number" },
				},
				["required"] = new System.Text.Json.Nodes.JsonArray("path"),
			},
			ConstrainedSampling = new System.Text.Json.Nodes.JsonObject
			{
				["type"] = "json_schema",
				["strict"] = "prefer",
			},
		};

		var stream = provider.Stream(
			model!,
			new Context
			{
				Messages = [new UserMessage { Content = MessageContent.FromText("hi") }],
				Tools = [tool],
			},
			new StreamOptions { ApiKey = "k" });
		await foreach (var _ in stream)
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		var function = document.RootElement.GetProperty("tools")[0].GetProperty("function");
		Assert.False(function.TryGetProperty("strict", out _));
		Assert.Equal(
			"path",
			string.Join(",", function.GetProperty("parameters").GetProperty("required").EnumerateArray().Select(static value => value.GetString())));
	}

	[Fact]
	public async Task OpencodeGoReasoningIsStoredAsReasoningContent()
	{
		const string body = """
			data: {"id":"g1","choices":[{"index":0,"delta":{"reasoning":"plan"},"finish_reason":null}]}

			data: {"id":"g1","choices":[{"index":0,"delta":{"content":"done"}}]}

			data: {"id":"g1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

			data: [DONE]

			""";

		var model = CopilotModel() with { Provider = "opencode-go", BaseUrl = "https://opencode.ai/zen/go/v1" };
		var message = await RunAsync(model, body);
		var thinking = Assert.IsType<ThinkingContent>(message.Content[0]);
		Assert.Equal("reasoning_content", thinking.ThinkingSignature);

		using var document = await ReplayAsync(
			model,
			[
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
				message,
			]);
		Assert.Equal(
			"plan",
			document.RootElement.GetProperty("messages")[1].GetProperty("reasoning_content").GetString());
	}

	[Fact]
	public void ResolveReadsLargeDeferredDetailsAndOpaqueSignatures()
	{
		var detailSecret = new string('d', 700);
		var detailsSignature = CompletionsReasoningReplay.Encode(new CompletionsReasoningReplay(
			CompletionsReasoningKind.Details,
			Details: [new System.Text.Json.Nodes.JsonObject
			{
				["type"] = "reasoning.text",
				["text"] = "plan",
				["signature"] = detailSecret,
			}]));
		Assert.True(detailsSignature.Length >= 512);
		var details = CompletionsReasoningReplay.Resolve([new ThinkingContent { Thinking = "text", ThinkingSignature = detailsSignature }]);
		Assert.NotNull(details);
		Assert.Equal(CompletionsReasoningKind.Details, details!.Kind);
		Assert.Equal(detailSecret, (string?)details.Details![0]!["signature"]);

		var opaqueSecret = new string('o', 700);
		var opaqueSignature = CompletionsReasoningReplay.Encode(new CompletionsReasoningReplay(
			CompletionsReasoningKind.Opaque,
			Field: "reasoning_content",
			Opaque: opaqueSecret));
		Assert.True(opaqueSignature.Length >= 512);
		var opaque = CompletionsReasoningReplay.Resolve([new ThinkingContent { Thinking = string.Empty, ThinkingSignature = opaqueSignature }]);
		Assert.NotNull(opaque);
		Assert.Equal(CompletionsReasoningKind.Opaque, opaque!.Kind);
		Assert.Equal(opaqueSecret, opaque.Opaque);

		Assert.Null(CompletionsReasoningReplay.Resolve([
			new ThinkingContent { Thinking = "text", ThinkingSignature = new string('[', 600) },
		]));
	}
}
