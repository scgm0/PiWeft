using PiWeft.Ai;
using System.Text;
using Xunit;

namespace PiWeft.Ai.Tests;

public class ModelTests
{
	private static readonly ModelRegistry Registry = ModelRegistry.LoadDefault();

	[Fact]
	public void DefaultCatalog_LoadsRealModels()
	{
		Assert.True(Registry.Count > 1000, $"expected the full catalog, got {Registry.Count} models");
		Assert.Contains("anthropic", Registry.Providers);
		Assert.Contains("openai", Registry.Providers);
	}

	[Fact]
	public void AnthropicCatalog_ExposesChatModels()
	{
		var models = Registry.ChatModels("anthropic");
		Assert.NotEmpty(models);
		Assert.All(models, m => Assert.Equal("anthropic-messages", m.Api));

		var sonnet = models.FirstOrDefault(m => m.Id.Contains("sonnet", StringComparison.Ordinal));
		Assert.NotNull(sonnet);
		Assert.True(sonnet!.ContextWindow > 0);
		Assert.True(sonnet.MaxTokens > 0);
	}

	[Fact]
	public void DeepSeekCatalogEntryDeclaresTheThinkingSwitch()
	{
		// 目录的 compat.thinkingFormat 决定请求里怎么开关思考；读不到它，DeepSeek 就会一直按默认开启思考。
		var model = Registry.Get("deepseek", "deepseek-flash");

		Assert.NotNull(model);
		Assert.Equal("deepseek", model!.Compat?["thinkingFormat"]?.GetValue<string>());
	}

	[Fact]
	public void CatalogPromptCacheLifetimesAreLoaded()
	{
		var model = Registry.Resolve("anthropic", "claude-fable-5");

		Assert.NotNull(model);
		Assert.Equal(300, model!.PromptCache!["short"]);
		Assert.Equal(3600, model.PromptCache["long"]);
	}

	[Fact]
	public void AddCatalogUsesTheProviderKeyAndClampsNegativeCosts()
	{
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
			"""{"demo":[{"id":"x","provider":"wrong","cost":{"input":-1,"output":2,"cacheRead":0,"cacheWrite":0}}]}"""));
		var registry = new ModelRegistry();

		Assert.Equal(1, registry.AddCatalog(stream));
		var model = registry.Get("demo", "x");
		Assert.NotNull(model);
		Assert.Equal("demo", model!.Provider);
		Assert.Equal(0, model.Cost.Input);
	}

	[Fact]
	public void AddCatalogRejectsEntriesWithoutId()
	{
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"demo":[{"name":"no id"}]}"""));

		Assert.ThrowsAny<System.Text.Json.JsonException>(() => new ModelRegistry().AddCatalog(stream));
	}

	[Fact]
	public void CostCalculator_AppliesPerMillionRates()
	{
		var model = new Model
		{
			Id = "test",
			Provider = "test",
			Cost = new ModelCost { Input = 3, Output = 15, CacheRead = 0.3, CacheWrite = 3.75 },
		};

		var usage = new Usage { Input = 1_000_000, Output = 1_000_000, CacheRead = 1_000_000, CacheWrite = 1_000_000 };
		var cost = CostCalculator.Calculate(model, usage).Cost;

		Assert.Equal(3.0, cost.Input, 6);
		Assert.Equal(15.0, cost.Output, 6);
		Assert.Equal(0.3, cost.CacheRead, 6);
		Assert.Equal(3.75, cost.CacheWrite, 6);
		Assert.Equal(3.0 + 15.0 + 0.3 + 3.75, cost.Total, 6);
	}

	[Fact]
	public void CostCalculator_AppliesHighestMatchingTier()
	{
		var model = new Model
		{
			Id = "tiered",
			Provider = "test",
			Cost = new ModelCost
			{
				Input = 3,
				Output = 15,
				Tiers = [new ModelCostTier { InputTokensAbove = 200_000, Input = 6, Output = 22.5 }],
			},
		};

		var below = CostCalculator.Calculate(model, new Usage { Input = 199_999 }).Cost;
		Assert.Equal(3 * 199_999 / 1_000_000.0, below.Input, 6);

		// Crossing the threshold re-rates the whole request, not just the excess.
		var above = CostCalculator.Calculate(model, new Usage { Input = 200_001, Output = 1_000_000 }).Cost;
		Assert.Equal(6 * 200_001 / 1_000_000.0, above.Input, 6);
		Assert.Equal(22.5, above.Output, 6);
	}

	[Fact]
	public void CostCalculator_ChargesDoubleInputForOneHourCacheWrites()
	{
		var model = new Model
		{
			Id = "anthropic-ish",
			Provider = "test",
			Cost = new ModelCost { Input = 10, CacheWrite = 1 },
		};

		var usage = new Usage { CacheWrite = 1_000_000, CacheWrite1h = 1_000_000 };
		var cost = CostCalculator.Calculate(model, usage).Cost;

		// All of it is a 1h write: charged at 2x base input (20/M), not the 1h rate.
		Assert.Equal(20.0, cost.CacheWrite, 6);
	}

	[Fact]
	public void ThinkingLevels_NonReasoningModelOnlySupportsOff()
	{
		var model = new Model { Id = "plain", Provider = "test", Reasoning = false };
		Assert.Equal([ThinkingLevels.Off], ThinkingLevelResolver.GetSupported(model));
	}

	[Fact]
	public void ThinkingLevels_ClampPicksNearestSupported()
	{
		// Levels absent from the map stay supported; an explicit null removes one; xhigh/max need an explicit value.
		var model = new Model
		{
			Id = "reasoner",
			Provider = "test",
			Reasoning = true,
			ThinkingLevelMap = new Dictionary<string, string?> { ["low"] = "low", ["high"] = "high" },
		};

		Assert.Equal(
			[ThinkingLevels.Off, ThinkingLevels.Minimal, ThinkingLevels.Low, ThinkingLevels.Medium, ThinkingLevels.High],
			ThinkingLevelResolver.GetSupported(model));
		Assert.Equal(ThinkingLevels.Minimal, ThinkingLevelResolver.Clamp(model, ThinkingLevels.Minimal));
		Assert.Equal(ThinkingLevels.Medium, ThinkingLevelResolver.Clamp(model, ThinkingLevels.Medium));
		Assert.Equal(ThinkingLevels.High, ThinkingLevelResolver.Clamp(model, "max"));

		var onlyHigh = model with
		{
			ThinkingLevelMap = new Dictionary<string, string?>
			{
				["minimal"] = null,
				["low"] = null,
				["medium"] = null,
				["high"] = "high",
			},
		};

		Assert.Equal([ThinkingLevels.Off, ThinkingLevels.High], ThinkingLevelResolver.GetSupported(onlyHigh));
		Assert.Equal(ThinkingLevels.High, ThinkingLevelResolver.Clamp(onlyHigh, ThinkingLevels.Low));
		Assert.Equal(ThinkingLevels.Off, ThinkingLevelResolver.Clamp(onlyHigh, ThinkingLevels.Off));
	}

	[Fact]
	public void ThinkingLevelsFollowPiDefaultingRules()
	{
		Assert.Equal(["off"], ThinkingLevelResolver.GetSupported(false, null));
		Assert.Equal(["off", "minimal", "low", "medium", "high"], ThinkingLevelResolver.GetSupported(true, null));

		var mapped = new Dictionary<string, string?>(StringComparer.Ordinal)
		{
			["minimal"] = null,
			["xhigh"] = "xhigh",
			["max"] = null,
		};

		Assert.Equal(
			["off", "low", "medium", "high", "xhigh"],
			ThinkingLevelResolver.GetSupported(true, mapped));

		// 内置目录里最常见的形状：off 被显式关掉，收敛时升到下一个可用档位。
		var noOff = new Dictionary<string, string?>(StringComparer.Ordinal) { ["off"] = null };
		Assert.Equal(["minimal", "low", "medium", "high"], ThinkingLevelResolver.GetSupported(true, noOff));
		Assert.Equal(
			ThinkingLevels.Minimal,
			ThinkingLevelResolver.Clamp(new Model { Reasoning = true, ThinkingLevelMap = noOff }, ThinkingLevels.Off));
	}

	[Fact]
	public void ThinkingLevelEditsWritePiCompatibleMap()
	{
		Assert.Null(ThinkingLevelResolver.WithLevel(null, "low", true));

		var disabled = ThinkingLevelResolver.WithLevel(null, "low", false);
		Assert.NotNull(disabled);
		Assert.Null(disabled!["low"]);
		Assert.Equal(["off", "minimal", "medium", "high"], ThinkingLevelResolver.GetSupported(true, disabled));

		var enabled = ThinkingLevelResolver.WithLevel(null, "xhigh", true);
		Assert.Equal("xhigh", enabled!["xhigh"]);
		Assert.Null(ThinkingLevelResolver.WithLevel(enabled, "xhigh", false));

		var kept = ThinkingLevelResolver.WithLevel(
			new Dictionary<string, string?>(StringComparer.Ordinal) { ["high"] = "32768" }, "high", true);
		Assert.Equal("32768", kept!["high"]);

		var roundTrip = ThinkingLevelResolver.WithLevel(kept, "high", false);
		Assert.Null(roundTrip!["high"]);
		Assert.Equal("32768", ThinkingLevelResolver.WithLevel(roundTrip, "high", true, "32768")!["high"]);
	}
}

/// 价格的负占位值：OpenRouter 对路由模型（`openrouter/auto`）报 -1，pi 一律当 0。
/// 界面上显示 -$1,000,000/1M 会让人以为计费坏了。
public class NegativeCostTests
{
	[Fact]
	public void NegativeRatesAreClampedToZero()
	{
		var model = new Model
		{
			Id = "openrouter/auto",
			Provider = "openrouter",
			Name = "Auto",
			Cost = new ModelCost { Input = -1_000_000, Output = -1_000_000 },
		};

		var sanitized = ModelRegistry.SanitizeCost(model);

		Assert.Equal(0, sanitized.Cost.Input);
		Assert.Equal(0, sanitized.Cost.Output);
	}

	[Fact]
	public void NormalRatesAreLeftAlone()
	{
		var model = new Model
		{
			Id = "gpt-test",
			Provider = "openai",
			Name = "Test",
			Cost = new ModelCost { Input = 0.3, Output = 1.2, CacheRead = 0.03 },
		};

		Assert.Same(model, ModelRegistry.SanitizeCost(model));
	}

	[Fact]
	public void EmbeddedCatalogHasNoNegativePrices()
	{
		var registry = ModelRegistry.LoadDefault();

		// 目录里任何负价都会在费用显示上变成负数金额。
		foreach (var model in registry.List())
		{
			Assert.True(model.Cost.Input >= 0, $"{model.Provider}/{model.Id} input={model.Cost.Input}");
			Assert.True(model.Cost.Output >= 0, $"{model.Provider}/{model.Id} output={model.Cost.Output}");
			Assert.True(model.Cost.CacheRead >= 0, $"{model.Provider}/{model.Id} cacheRead={model.Cost.CacheRead}");
			Assert.True(model.Cost.CacheWrite >= 0, $"{model.Provider}/{model.Id} cacheWrite={model.Cost.CacheWrite}");
		}
	}
}

/// 重试分类与退避：对应 pi 的 <c>utils/retry.ts</c>。配额类错误不该重试，
/// 网络抖动与服务端临时故障该重试。
public class RetryClassifierTests
{
	private static AssistantMessage Failure(string message) => new()
	{
		Content = [],
		Api = "openai-completions",
		Provider = "openrouter",
		Model = "auto",
		StopReason = StopReason.Error,
		ErrorMessage = message,
	};

	[Theory]
	[InlineData("The upstream provider returned an error")]
	[InlineData("Provider returned error")]
	[InlineData("429 Too Many Requests")]
	[InlineData("Service Unavailable")]
	[InlineData("The service is temporarily unavailable")]
	[InlineData("upstream_stream_read_error")]
	[InlineData("Stream was interrupted")]
	[InlineData("HTTP/2 stream failed")]
	[InlineData("request to https://ark.cn-beijing.volces.com failed, reason: ")]
	[InlineData("connection refused")]
	[InlineData("Connection closed.")]
	[InlineData("connection reset by peer")]
	[InlineData("read ECONNRESET")]
	[InlineData("write EPIPE")]
	[InlineData("connect ETIMEDOUT 1.2.3.4:443")]
	[InlineData("fetch failed")]
	[InlineData("Anthropic stream ended before message_stop")]
	[InlineData("The response ended prematurely. (ResponseEnded)")]
	[InlineData("Request timed out")]
	[InlineData("400 status code (no body)")]
	[InlineData("413 status code (no body)")]
	[InlineData("模型服务暂时不可用，请稍后重试")]
	[InlineData("stream_read_error")]
	[InlineData("unexpected EOF")]
	[InlineData("http2 error: GOAWAY received")]
	[InlineData("juzi-r4: The host is configured as a Cloudflare Tunnel, but Cloudflare is currently unable to reach it.")]
	[InlineData("520 status code")]
	[InlineData("basispoints_tool_arguments_stalled: Tool arguments stopped making progress")]
	[InlineData("The SSL connection could not be established, see inner exception.")]
	[InlineData("Could not create SSL/TLS secure channel.")]
	[InlineData("The handshake failed due to an unexpected packet format.")]
	[InlineData("An existing connection was forcibly closed by the remote host.")]
	[InlineData("The remote party has closed the transport stream.")]
	[InlineData("Codex WebSocket closed before response.completed (CloseStatus: 1011: websocket_connection_limit_reached)")]
	[InlineData("Codex WebSocket failed: The WebSocket closed with status 1000 (NormalClosure)")]
	[InlineData("The provider is temporarily unavailable. Retry shortly.")]
	[InlineData("admission ceiling: waited 73.4s in queue")]
	[InlineData("{\"type\":\"error\",\"error\":{\"type\":\"api_error\",\"message\":\"Unable to complete this request right now.\"}}")]
	[InlineData("Provider returned an empty response")]
	[InlineData("The model stopped before completing the response")]
	[InlineData("The provider ended the response before it is complete.")]
	[InlineData("The connection to the provider was reset.")]
	[InlineData("The provider reported a failure while generating the response.")]
	[InlineData("Unable to process request. Repeat the request later.")]
	[InlineData("provider finish_reason: error")]
	[InlineData("upstream_error: upstream SSE stream failed")]
	[InlineData("provider stopped with: malformed_response")]
	[InlineData("provider stopped with: error (server error)")]
	[InlineData("Throttling error: Too many tokens, please wait before trying again.")]
	[InlineData("525 status code")]
	public void TransientFailuresAreRetryable(string message) =>
		Assert.True(RetryClassifier.IsRetryable(Failure(message)));

	[Fact]
	public void OrdinaryBadRequestsAreNotRetried()
	{
		Assert.False(RetryClassifier.IsRetryable(Failure("400 status code: invalid request")));
		Assert.False(RetryClassifier.IsRetryable(Failure("413 payload too large for this gateway")));
	}

	[Fact]
	public void CertificateFailuresAreNotRetried()
	{
		// 外层说 SSL 握手失败，内层写明证书：本地配置问题，退避重试与手动继续都不会变好。
		Assert.False(RetryClassifier.IsRetryable(Failure(
			"The SSL connection could not be established, see inner exception. " +
			"(AuthenticationException: The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot)")));
		Assert.False(RetryClassifier.IsRetryable(Failure("The remote certificate is invalid because of errors in the certificate chain: NotTimeValid")));
	}

	[Theory]
	[InlineData("Insufficient Balance")]
	[InlineData("You exceeded your current quota, please check your plan and billing details")]
	[InlineData("Your credit balance is too low to access the API")]
	[InlineData("invalid x-api-key")]
	[InlineData("authentication_error: invalid api key")]
	[InlineData("model not found: gpt-9")]
	[InlineData("This model's maximum context length is 8192 tokens")]
	[InlineData("context window exceeded")]
	public void ModelSwitchFailuresKeepManualContinueButDoNotAutoRetry(string message)
	{
		var failure = Failure(message);

		// 退避重试救不了这些错误，但用户换个模型/供应商再点「继续生成」有意义。
		Assert.False(RetryClassifier.IsRetryable(failure));
		Assert.True(RetryClassifier.IsManuallyRecoverable(failure));
	}

	[Fact]
	public void ManualContinueIgnoresTheRetryDelayCap()
	{
		const string rateLimited = "429 Too Many Requests: retry after 7200 seconds";

		// 冷却两个小时：自动重试不等，但换模型后手动重发能接上。
		Assert.False(RetryClassifier.IsRetryable(Failure(rateLimited)));
		Assert.True(RetryClassifier.IsManuallyRecoverable(Failure(rateLimited)));
	}

	[Fact]
	public void ManualContinueStillSkipsPermanentFailures()
	{
		Assert.False(RetryClassifier.IsManuallyRecoverable(Failure(
			"The SSL connection could not be established, see inner exception. " +
			"(AuthenticationException: The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot)")));
		Assert.False(RetryClassifier.IsManuallyRecoverable(Failure("400 status code: invalid request")));
		Assert.False(RetryClassifier.IsManuallyRecoverable(Failure("Provider finish_reason: content_filter")));
		Assert.False(RetryClassifier.IsManuallyRecoverable(Failure("")));
	}

	/// 火山方舟的排队错误：403 + 嵌套 JSON，没有 429/限流字样，曾经直接当作不可重试。
	[Fact]
	public void ProviderQueueErrorsAreRetryable()
	{
		const string ark =
			"""
			OpenAI-compatible request failed (403): {"code":"403","message":"{\"code\":\"10605\",\"message\":\"\\\"isQueued\\\":true,\\"dfmodel\\":{\\"queueCount\\\":0,\\"queueType\\\":\\"p3\\\",\\"retryAfterSeconds\\\":30}}"}"}
			""";

		Assert.True(RetryClassifier.IsRetryable(Failure(ark)));
		Assert.Equal(30_000, RetryClassifier.ServerDelayMs(ark));
	}

	[Fact]
	public void QueuedRetryWaitsForTheProviderHintInsteadOfTheBackoff()
	{
		var policy = new RetryPolicy(BaseDelayMs: 2000, MaxAgentDelayMs: 60_000);

		// retryAfterSeconds 比退避长时听供应商的；超出上限时按上限截，不无限等。
		Assert.Equal(30_000, RetryClassifier.DelayMs(policy, 1, "retryAfterSeconds\":30"));
		Assert.Equal(60_000, RetryClassifier.DelayMs(policy, 1, "retry-after: 600"));

		// 没有提示时回到指数退避。
		Assert.Equal(2000, RetryClassifier.DelayMs(policy, 1, "429 Too Many Requests"));
		Assert.Equal(4000, RetryClassifier.DelayMs(policy, 2, null));
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("connection refused")]
	[InlineData("retry-after: Wed, 21 Oct 2015 07:28:00 GMT")]
	[InlineData("retryAfterSeconds\":0")]
	public void AbsentOrUnparsableRetryHintsFallBackToBackoff(string? message) =>
		Assert.Null(RetryClassifier.ServerDelayMs(message));

	[Theory]
	[InlineData("insufficient_quota: you exceeded your current quota")]
	[InlineData("Monthly usage limit reached")]
	[InlineData("GoUsageLimitError")]
	[InlineData("Your billing account is not active")]
	[InlineData("subscription_sharing_workplace_individual_usage_limit_exceeded")]
	public void QuotaAndBillingFailuresAreNotRetryable(string message) =>
		Assert.False(RetryClassifier.IsRetryable(Failure(message)));

	[Theory]
	[InlineData("429 Too Many Requests: {\"code\":\"1308\",\"message\":\"usage limit reached\"}")]
	[InlineData("{'code': 1308, 'message': 'quota'}")]
	public void ZhipuUsageLimitIsNotRetryable(string message) =>
		Assert.False(RetryClassifier.IsRetryable(Failure(message)));

	[Theory]
	[InlineData("request req_429abc failed")]
	[InlineData("processed 1500 bytes")]
	[InlineData("trace id 9500f")]
	[InlineData("upstream retry marker ECONNRESETX")]
	[InlineData("socket code_ETIMEDOUT_seen")]
	public void StatusCodesInsideIdentifiersDoNotTriggerRetries(string message) =>
		Assert.False(RetryClassifier.IsRetryable(Failure(message)));

	[Fact]
	public void VeryLongProviderRetryHintsAreNotRetryable()
	{
		// 2026-11-05 实际会话：配额到第二天才重置，retry_after 74505 秒。
		const string quota =
			"""
			Responses request failed (429): {"error": {"message": "upstream rate limit reached for this model; retry in 74505s", "type": "rate_limit_error", "code": 429, "retry_after": 74505}}
			""";

		Assert.False(RetryClassifier.IsRetryable(Failure(quota)));
		// 十几秒/几分钟的排队仍然值得自动重试。
		Assert.True(RetryClassifier.IsRetryable(Failure("429 Too Many Requests: retry_after: 30")));
		Assert.True(RetryClassifier.IsRetryable(Failure("429 Too Many Requests: retry-after: 600")));
	}

	[Fact]
	public void SuccessAndAbortsAreNeverRetried()
	{
		Assert.False(RetryClassifier.IsRetryable(Failure("timeout") with { StopReason = StopReason.Stop }));
		Assert.False(RetryClassifier.IsRetryable(Failure("timeout") with { StopReason = StopReason.Aborted }));
		Assert.False(RetryClassifier.IsRetryable(Failure(string.Empty)));
	}

	[Fact]
	public void BackoffDoublesAndIsCapped()
	{
		var policy = new RetryPolicy(BaseDelayMs: 2000, MaxAgentDelayMs: 60_000);

		Assert.Equal(2000, RetryClassifier.DelayMs(policy, 1));
		Assert.Equal(4000, RetryClassifier.DelayMs(policy, 2));
		Assert.Equal(8000, RetryClassifier.DelayMs(policy, 3));
		Assert.Equal(60_000, RetryClassifier.DelayMs(policy, 10));
		Assert.Equal(60_000, RetryClassifier.DelayMs(policy, 200));
	}

	[Fact]
	public void ZeroBaseDelayMeansNoWait() =>
		Assert.Equal(0, RetryClassifier.DelayMs(new RetryPolicy(BaseDelayMs: 0), 3));

	[Fact]
	public void RegistryKeepsSameIdAcrossModelTypesAndResolvesByType()
	{
		var registry = new ModelRegistry();
		registry.Add(new Model { Id = "shared", Provider = "p", Api = "openai-completions", Type = ModelType.Chat });
		registry.Add(new Model { Id = "shared", Provider = "p", Api = "openai-decisions", Type = ModelType.Classifier });
		registry.Add(new Model { Id = "shared", Provider = "p", Api = "openrouter-images", Type = ModelType.Image });

		Assert.Equal(3, registry.Count);
		Assert.Equal(ModelType.Chat, registry.Get("p", "shared")!.Type);
		Assert.Equal("openai-decisions", registry.Get("p", "shared", ModelType.Classifier)!.Api);
		Assert.Equal("openrouter-images", registry.Get("p", "shared", ModelType.Image)!.Api);
		Assert.Single(registry.ChatModels("p"));
		Assert.Single(registry.ClassifierModels("p"));
		Assert.Single(registry.ImageModels("p"));
		Assert.Equal(ModelType.Classifier, registry.Resolve("p", "shared", ModelType.Classifier)!.Type);

		Assert.True(registry.Remove("p", "shared", ModelType.Image));
		Assert.Null(registry.Get("p", "shared", ModelType.Image));
		Assert.NotNull(registry.Get("p", "shared", ModelType.Classifier));

		Assert.True(registry.Remove("p", "shared"));
		Assert.Empty(registry.List());
	}

	[Fact]
	public void RegistryGetFallsBackOnlyToUniqueNonChatModel()
	{
		var registry = new ModelRegistry();
		registry.Add(new Model { Id = "shared", Provider = "p", Api = "openai-decisions", Type = ModelType.Classifier });
		Assert.Equal(ModelType.Classifier, registry.Get("p", "shared")!.Type);

		registry.Add(new Model { Id = "shared", Provider = "p", Api = "openrouter-images", Type = ModelType.Image });
		Assert.Null(registry.Get("p", "shared"));
		Assert.Equal(ModelType.Image, registry.Get("p", "shared", ModelType.Image)!.Type);

		registry.Add(new Model { Id = "shared", Provider = "p", Api = "openai-completions", Type = ModelType.Chat });
		Assert.Equal(ModelType.Chat, registry.Get("p", "shared")!.Type);
	}

	[Fact]
	public void RegistryListCachesInvalidateOnAddAndRemove()
	{
		var registry = new ModelRegistry();
		registry.Add(new Model { Id = "chat", Provider = "p", Api = "openai-completions", Type = ModelType.Chat });
		Assert.Single(registry.List());
		Assert.Single(registry.ChatModels());
		Assert.Single(registry.FindById("chat"));

		registry.Add(new Model { Id = "image", Provider = "p", Api = "openai-completions", Type = ModelType.Image });
		Assert.Equal(2, registry.List().Count);
		Assert.Single(registry.ChatModels());
		Assert.Single(registry.ImageModels());
		Assert.Single(registry.FindById("image"));

		Assert.True(registry.Remove("p", "chat"));
		Assert.Single(registry.List());
		Assert.Empty(registry.ChatModels());
		Assert.Empty(registry.FindById("chat"));
	}
}
