using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using PiWeft.Ai.Json;
using PiWeft.Ai.Utils;

namespace PiWeft.Ai.Providers.Anthropic;

/// Anthropic Messages API（<c>anthropic-messages</c>）的流式适配器。请求用 <see cref="Utf8JsonWriter"/> 手写，
/// SSE 响应用 <c>System.Net.ServerSentEvents</c> 解析；整条链路
/// 都不使用反射，满足 NativeAOT 要求。
public sealed class AnthropicProvider : IApiProvider
{
	public const string ApiId = "anthropic-messages";
	public const string AnthropicVersion = "2023-06-01";
	public const string OAuthBeta = "claude-code-20250219,oauth-2025-04-20";
	private const string InlineToolsBeta = "inline-tools-2026-09-15";
	private const string MessageThreadsBeta = "message-threads-2026-08-12";
	private const string FineGrainedToolStreamingBeta = "fine-grained-tool-streaming-2025-05-14";
	public const string MidConversationOutputConfigBeta = "mid-conversation-output-config-2026-07-01";
	public const string ThinkingBindingControlsBeta = "thinking-binding-controls-2026-08-01";
	public const string ServerSideFallbackBeta = "server-side-fallback-2026-07-01";
	public const string ClaudeCliUserAgent = "claude-cli/2.1.322";
	public const string DefaultBaseUrl = "https://api.anthropic.com";

	private static readonly byte[] DoneMarker = "[DONE]"u8.ToArray();

	private readonly HttpClient _http;

	public AnthropicProvider(HttpClient? httpClient = null) => _http = httpClient ?? SharedHttpClient.Instance;

	public string Api => ApiId;

	public AssistantMessageEventStream Stream(Model model, Context context, StreamOptions options)
	{
		var stream = new AssistantMessageEventStream();
		_ = Task.Run(() => RunAsync(model, context, options, stream), CancellationToken.None);
		return stream;
	}

	private async Task RunAsync(Model model, Context context, StreamOptions options, AssistantMessageEventStream stream)
	{
		var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		// 超时只覆盖「等响应头」：正文长流（长时间思考、慢生成）不能被固定时限切断。
		HeaderTimeoutScope? headerTimeout = null;
		AnthropicStreamState? activeState = null;
		var cancellationToken = options.CancellationToken;

		try
		{
			var apiKey = await ResolveApiKeyAsync(model, options, cancellationToken).ConfigureAwait(false);
			if (string.IsNullOrEmpty(apiKey))
			{
				Fail(stream, model, startedAt, "Missing Anthropic API key. Set ANTHROPIC_API_KEY or pass ApiKey.");
				return;
			}

			var messages = Transcript.Normalize(context, model);
			var tools = Transcript.GetTools(messages);
			var isAnthropicOAuth = apiKey.StartsWith("sk-ant-oat", StringComparison.Ordinal);
			var claudeCodeToolNames = ClaudeCodeNames.Enabled(model, options, isAnthropicOAuth);
			var thinking = ResolveThinking(model, options);
			var maxTokens = ResolveMaxTokens(model, options, thinking);

			// Claude 对严格工具的额度/文法有上限（工具数、联合类型参数数），超了整个请求 400。
			// 命中时把「希望严格」的降级成普通 schema 重发一次；声明了 require 的仍会报错。
			var disablePreferredStrictTools = StrictToolRejections.HaveRejected(options.SessionId);
			var diagnostics = new List<AssistantDiagnostic>();
			// message thread：session id 存在且端点支持时，后续请求只发新增消息。
			var threadSessionId = ThreadSessionId(model, options);
			var nativeToolChanges = AnthropicWire.NativeToolChanges(model, messages);
			var threadRetried = false;
			while (true)
			{
				// 上一次尝试可能已经把响应头等到了（严限重试）：先收掉它的计时器。
				headerTimeout?.Dispose();
				headerTimeout = ProviderHttp.BeginHeaderTimeout(options);
				activeState = null;
				var hasPreferredStrictTools = !disablePreferredStrictTools && HasPreferredStrictTools(model, tools);
				var bytes = BuildPayload(model, messages, tools, options, thinking, maxTokens, disablePreferredStrictTools, isAnthropicOAuth, claudeCodeToolNames);
				JsonObject? fullBody = null;
				if (threadSessionId is { } session)
				{
					// 只有 thread 模式才需要把请求体读成对象：普通请求直接用字节，省一次解析。
					fullBody = JsonNode.Parse(bytes.Span) as JsonObject;
					if (fullBody is not null)
					{
						var kind = AnthropicThreads.Decide(session, fullBody, out var prefixCount, out var replyId);
						bytes = AnthropicThreads.WriteBody(fullBody, kind, prefixCount, replyId);
					}
				}

				using var request = BuildRequest(model, bytes, messages, options, apiKey, nativeToolChanges, threadSessionId is not null, tools.Count > 0);
				// 这是请求体（模型请求快照的观测点），不是流式事件。
				options.NotifyRequestPayload(bytes.Span, model);

				// 请求发出即算一次上游活动：响应头到达之前的静默从这一刻起算。
				options.NotifyActivity();
				using var response = await _http
					.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token)
					.ConfigureAwait(false);
				headerTimeout.Stop();
				options.NotifyActivity();

				options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);

				if (response.IsSuccessStatusCode)
				{
					await using var bodyStream = await ProviderHttp
						.ReadBodyAsync(response, options, options.CancellationToken)
						.ConfigureAwait(false);

					await ParseAsync(bodyStream, model, options, stream, startedAt, tools, claudeCodeToolNames, hasPreferredStrictTools, diagnostics, options.CancellationToken, state => activeState = state)
						.ConfigureAwait(false);
					if (threadSessionId is { } recordSession && fullBody is not null)
					{
						await RecordThreadReplyAsync(recordSession, fullBody, model, stream, claudeCodeToolNames).ConfigureAwait(false);
					}

					return;
				}

				var bodyText = await ProviderHttp.ReadBodyTextAsync(response, options, options.CancellationToken).ConfigureAwait(false);
				if (!disablePreferredStrictTools && hasPreferredStrictTools &&
					(int)response.StatusCode == 400 && IsInvalidRequestError(bodyText) &&
					StrictToolRejections.Reason(bodyText) is { } rejectionReason)
				{
					disablePreferredStrictTools = true;
					StrictToolRejections.Mark(options.SessionId);
					diagnostics.Add(StrictToolRejections.Diagnostic(
						"anthropic_strict_tools_fallback",
						rejectionReason,
						AnthropicErrorMessage(bodyText)));
					continue;
				}

				// thread 被拒（过期、并发续接、前缀变了、端点不认识 thread 字段）时重发一次完整请求。
				if (threadSessionId is { } failedSession && !threadRetried &&
					(int)response.StatusCode == 400 && fullBody is not null)
				{
					var code = ThreadErrorCode(bodyText);
					if (AnthropicThreads.StartsNewThread(code))
					{
						threadRetried = true;
						AnthropicThreads.Reset(failedSession);
						continue;
					}

					if (AnthropicThreads.ThreadsUnsupported(code, (int)response.StatusCode, bodyText))
					{
						// 端点不支持 thread：本会话之后按普通请求发送，重发时不带 thread。
						threadRetried = true;
						AnthropicThreads.TurnOff(failedSession);
						threadSessionId = null;
						continue;
					}
				}

				Fail(
					stream,
					model,
					startedAt,
					$"Anthropic request failed ({(int)response.StatusCode}): {Truncate(bodyText, 2000)}");
				return;
			}
		}
		catch (OperationCanceledException) when (options.CancellationToken.IsCancellationRequested)
		{
			const string message = "Request aborted";
			Fail(stream, model, startedAt, message, StopReason.Aborted, activeState?.FailureMessage(message, StopReason.Aborted));
		}
		catch (OperationCanceledException)
		{
			var message = headerTimeout is { } timeout ? ProviderHttp.TimeoutMessage(timeout) : "Request timed out";
			Fail(stream, model, startedAt, message, StopReason.Error, activeState?.FailureMessage(message, StopReason.Error));
		}
		catch (Exception ex)
		{
			var message = ProviderHttp.DescribeError(ex);
			Fail(stream, model, startedAt, message, StopReason.Error, activeState?.FailureMessage(message, StopReason.Error));
		}
		finally
		{
			headerTimeout?.Dispose();
		}
	}

	/// 本次请求里是否有「希望严格」且真的能发严格 schema 的工具：只有它们值得为额度超限重试。
	private static bool HasPreferredStrictTools(Model model, IReadOnlyList<Tool> tools)
	{
		if (!AnthropicWire.SupportsStrictTools(model))
		{
			return false;
		}

		foreach (var tool in tools)
		{
			if (ConstrainedSampling.PrefersStrictJsonSchema(tool) &&
				ConstrainedSampling.ResolveStrictJsonSchema(
					tool, supportsStrictMode: true, ConstrainedSampling.IsAnthropicStrictUnsupportedKeyword) == true)
			{
				return true;
			}
		}

		return false;
	}

	/// 构造完整请求体（未加 thread）。message thread 的哈希与续接都基于这份字节。
	private static ReadOnlyMemory<byte> BuildPayload(
		Model model,
		IReadOnlyList<Message> messages,
		IReadOnlyList<Tool> tools,
		StreamOptions options,
		ThinkingConfig thinking,
		int maxTokens,
		bool disablePreferredStrictTools,
		bool isAnthropicOAuth,
		bool claudeCodeToolNames)
	{
		var bytes = JsonPayload.Write(
			writer => AnthropicWire.WriteRequest(
				writer, model, messages, tools, options, thinking, maxTokens, isAnthropicOAuth, disablePreferredStrictTools, claudeCodeToolNames),
			Transcript.EstimateRequestBytes(messages, tools));

		if (options.OnPayload is { } onPayload)
		{
			var node = JsonNode.Parse(bytes.Span);
			if (node is not null && onPayload(node, model) is { } replaced)
			{
				bytes = JsonPayload.WriteNode(replaced, bytes.Length);
			}
		}

		return bytes;
	}

	private static string? ThreadSessionId(Model model, StreamOptions options)
	{
		if (string.IsNullOrEmpty(options.SessionId) ||
			string.Equals(options.CacheRetention, CacheRetentions.None, StringComparison.Ordinal) ||
			!AnthropicThreads.Enabled(model) ||
			AnthropicThreads.IsOff(options.SessionId))
		{
			return null;
		}

		return options.SessionId;
	}

	/// Anthropic 把 thread 相关错误码放在 <c>error.details.error_code</c>。
	internal static string? ThreadErrorCode(string body)
	{
		try
		{
			return JsonNode.Parse(body)?["error"]?["details"]?["error_code"] is JsonValue value &&
				value.TryGetValue<string>(out var code)
				? code
				: null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	/// 记录下一次可续接的位置：完整请求消息 + 本次回复。fallback 回复服务器不保存，跳过。
	private static async Task RecordThreadReplyAsync(
		string sessionId,
		JsonObject fullBody,
		Model model,
		AssistantMessageEventStream stream,
		bool claudeCodeToolNames)
	{
		try
		{
			var reply = await stream.Result.ConfigureAwait(false);
			// 服务端 fallback（回复模型与请求模型不同）的回复服务器不保存，不能续接。
			if (reply.ResponseId is not { Length: > 0 } replyId ||
				(reply.ResponseModel is { Length: > 0 } reported && !string.Equals(reported, model.Id, StringComparison.Ordinal)))
			{
				return;
			}

			AnthropicThreads.Record(sessionId, fullBody, AnthropicWire.WriteAssistantReply(reply, model, claudeCodeToolNames), replyId);
		}
		catch (Exception)
		{
			// 记录失败只是下一次请求重发完整上下文，不影响本次回复。
		}
	}

	private HttpRequestMessage BuildRequest(
		Model model,
		ReadOnlyMemory<byte> bytes,
		IReadOnlyList<Message> messages,
		StreamOptions options,
		string apiKey,
		bool nativeToolChanges,
		bool messageThreads,
		bool hasTools)
	{
		var isAnthropicOAuth = apiKey.StartsWith("sk-ant-oat", StringComparison.Ordinal);

		var baseUrl = string.IsNullOrEmpty(model.BaseUrl)
			? DefaultBaseUrl
			: ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl);
		// Anthropic 官方 API key 用 x-api-key；Claude OAuth 与 GitHub Copilot 用 Bearer。
		// Copilot 的 Anthropic 代理还要求浏览器直连标记；它不接受 x-api-key 形式的 Copilot token。
		var isCopilot = string.Equals(model.Provider, "github-copilot", StringComparison.Ordinal);

		var request = new HttpRequestMessage(HttpMethod.Post, MessagesEndpoint(baseUrl))
		{
			Content = new ReadOnlyMemoryContent(bytes),
		};

		request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
		request.Headers.TryAddWithoutValidation("accept", "text/event-stream");
		request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
		request.Headers.TryAddWithoutValidation("user-agent", SharedHttpClient.UserAgent);

		var betas = new List<string>();
		if (isAnthropicOAuth)
		{
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
			// Claude Code CLI 的 UA / x-app / beta 是 OAuth 订阅凭据的配套元数据，与 pi-ai 对齐。
			request.Headers.Remove("user-agent");
			request.Headers.TryAddWithoutValidation("user-agent", ClaudeCliUserAgent);
			request.Headers.TryAddWithoutValidation("x-app", "cli");
			request.Headers.TryAddWithoutValidation("anthropic-dangerous-direct-browser-access", "true");
			betas.AddRange(OAuthBeta.Split(','));
		}
		else if (isCopilot)
		{
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
			request.Headers.TryAddWithoutValidation("anthropic-dangerous-direct-browser-access", "true");
		}
		else if (string.Equals(model.Provider, "cloudflare-ai-gateway", StringComparison.Ordinal))
		{
			// AI Gateway 的凭据是网关令牌，上游密钥由网关 BYOK 管理；发 x-api-key 会被网关拒绝。
			request.Headers.TryAddWithoutValidation("cf-aig-authorization", "Bearer " + apiKey);
		}
		else
		{
			request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
		}

		if (ModelCompat.FlagOr(model, "supportsMidConvoEffort", false))
		{
			betas.Add(MidConversationOutputConfigBeta);
			betas.Add(ThinkingBindingControlsBeta);
		}

		if (ModelCompat.Array(model, "allowedFallbackModels").Count > 0)
		{
			betas.Add(ServerSideFallbackBeta);
		}

		if (nativeToolChanges)
		{
			// 中段 tool_addition/tool_removal 块属于 inline tools beta，不发会被拒。
			betas.Add(InlineToolsBeta);
		}

		if (messageThreads)
		{
			betas.Add(MessageThreadsBeta);
		}

		if (hasTools &&
			!DeepSeekCompat.IsDeepSeek(model) &&
			!AnthropicWire.SupportsEagerToolInputStreaming(model))
		{
			// 不支持逐工具 eager_input_streaming 的端点退回旧版细化工具流式 beta。
			betas.Add(FineGrainedToolStreamingBeta);
		}

		if (betas.Count > 0)
		{
			request.Headers.TryAddWithoutValidation("anthropic-beta", string.Join(',', betas));
		}

		ProviderHttp.ApplyHeaders(request, model.Headers);
		ProviderHttp.ApplyNullableHeaders(request, options.Headers);

		ProviderAuthHeader.Apply(model, apiKey, request);
		ProviderSessionHeaders.ApplyAnthropic(model, options, request);
		CopilotHeaders.Apply(model, messages, request);
		OpenCodeHeaders.Apply(model, options, request);
		return request;
	}

	private static async Task ParseAsync(
		Stream body,
		Model model,
		StreamOptions options,
		AssistantMessageEventStream stream,
		long startedAt,
		IReadOnlyList<Tool> tools,
		bool claudeCodeToolNames,
		bool hasPreferredStrictTools,
		IReadOnlyList<AssistantDiagnostic> diagnostics,
		CancellationToken cancellationToken,
		Action<AnthropicStreamState>? onState = null)
	{
		var state = new AnthropicStreamState(model, stream, startedAt, tools, claudeCodeToolNames);
		onState?.Invoke(state);
		foreach (var diagnostic in diagnostics)
		{
			state.AddDiagnostic(diagnostic);
		}
		var sse = new SseJsonReader();
		var parser = SseParser.Create<bool>(new TrailingNewlineStream(body), (eventType, span) =>
		{
			if (span.SequenceEqual(DoneMarker))
			{
				return false;
			}

			using var document = sse.Parse(eventType, span);
			options.NotifyStreamEvent(document.RootElement, model);
			state.Handle(eventType, document.RootElement);
			return true;
		});

		await foreach (var item in parser.EnumerateAsync(cancellationToken).ConfigureAwait(false))
		{
			if (!item.Data)
			{
				break; // data: [DONE]
			}
		}

		if (hasPreferredStrictTools && state.RawStopReason == "schema_enforcement_failed")
		{
			// 下一次请求起把「希望严格」的工具直接发成普通 schema，免得再撞同一错误。
			StrictToolRejections.Mark(options.SessionId);
			state.AddDiagnostic(StrictToolRejections.Diagnostic(
				"anthropic_strict_tools_fallback",
				"schema_enforcement_failed"));
		}

		state.FinishStream();
	}

	/// Anthropic SDK 会自己拼 <c>/v1/messages</c>；兼容端点常把 <c>/v1</c> 写在 baseUrl 里，
	/// 直接再拼会得到 <c>/v1/v1/messages</c>。与 deepseek-harness 的 messagesApiRoot 一致，
	/// 末尾正好是 <c>/v1</c> 时复用它。
	internal static string MessagesEndpoint(string baseUrl)
	{
		var root = baseUrl.TrimEnd('/');
		return root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
			? root + "/messages"
			: root + "/v1/messages";
	}

	internal static ThinkingConfig ResolveThinking(Model model, StreamOptions options)
	{
		if (!model.Reasoning)
		{
			return ThinkingConfig.None;
		}

		var level = ThinkingLevelResolver.Clamp(model, options.ThinkingLevel ?? ThinkingLevels.High);
		if (level == ThinkingLevels.Off)
		{
			return ThinkingConfig.Disabled;
		}

		if (DeepSeekCompat.IsDeepSeek(model))
		{
			return ThinkingConfig.EnabledEffort(DeepSeekCompat.EffortFor(model, level));
		}

		// Opus 5.5 / Fable 这类模型只接受 adaptive thinking；发 budget_tokens 会 400。
		return ModelCompat.FlagOr(model, "forceAdaptiveThinking", false)
			? ThinkingConfig.Adaptive(EffortFor(model, level))
			: ThinkingConfig.On(BudgetFor(level, options.ThinkingBudgets));
	}

	/// 把思考级别映射成 Anthropic 的 effort。目录里的 thinkingLevelMap 优先，未声明时按 pi 的默认表。
	private static string EffortFor(Model model, string level)
	{
		if (model.ThinkingLevelMap?.TryGetValue(level, out var mapped) == true &&
			mapped is "low" or "medium" or "high" or "xhigh" or "max")
		{
			return mapped;
		}

		return level switch
		{
			ThinkingLevels.Minimal or ThinkingLevels.Low => "low",
			ThinkingLevels.Medium => "medium",
			_ => "high",
		};
	}

	internal static int BudgetFor(string level, IReadOnlyDictionary<string, int>? customBudgets = null)
	{
		if (customBudgets?.TryGetValue(level, out var custom) == true && custom > 0)
		{
			return custom;
		}

		return level switch
		{
			ThinkingLevels.Minimal => 1024,
			ThinkingLevels.Low => 2048,
			ThinkingLevels.Medium => 8192,
			ThinkingLevels.High => 16384,
			ThinkingLevels.XHigh => 32768,
			ThinkingLevels.Max => 65536,
			_ => 2048,
		};
	}

	private static int ResolveMaxTokens(Model model, StreamOptions options, ThinkingConfig thinking)
	{
		var maxTokens = options.MaxTokens ?? model.MaxTokens;
		// Adaptive thinking 不占 budget_tokens，不能把 max_tokens 抬过模型上限。
		if (thinking.Mode == ThinkingMode.Budget && maxTokens <= thinking.BudgetTokens)
		{
			maxTokens = thinking.BudgetTokens + 1024;
		}

		return maxTokens;
	}

	private static bool IsInvalidRequestError(string body)
	{
		try
		{
			return JsonNode.Parse(body)?["error"]?["type"] is JsonValue type &&
				type.TryGetValue<string>(out var value) &&
				string.Equals(value, "invalid_request_error", StringComparison.Ordinal);
		}
		catch (JsonException)
		{
			return false;
		}
	}

	private static string? AnthropicErrorMessage(string body)
	{
		try
		{
			return JsonNode.Parse(body)?["error"]?["message"] is JsonValue message &&
				message.TryGetValue<string>(out var value)
				? value
				: null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	internal static void ResetSessionStrictTools(string sessionId) => StrictToolRejections.Reset(sessionId);

	private static Task<string?> ResolveApiKeyAsync(Model model, StreamOptions options, CancellationToken cancellationToken) =>
		ProviderEnvironment.ResolveApiKeyAsync(model.Provider, options, cancellationToken);

	internal static void Fail(
		AssistantMessageEventStream stream,
		Model model,
		long startedAt,
		string message,
		StopReason reason = StopReason.Error,
		AssistantMessage? partial = null)
	{
		// 流已经开始后出错（取消、空闲超时、网络断开）时保留已收到的内容与用量，
		// 与 pi 一致；还没开始解析（缺 key、HTTP 错误）才落回空消息。
		var error = partial is null
			? new AssistantMessage
			{
				Api = ApiId,
				Provider = model.Provider,
				Model = model.Id,
				Timestamp = startedAt,
				StopReason = reason,
				ErrorMessage = message,
			}
			: partial with { StopReason = reason, ErrorMessage = message };

		stream.Push(new ErrorEvent { Reason = reason, Partial = error });
	}

	internal static string Truncate(string value, int max) =>
		value.Length <= max ? value : string.Concat(value.AsSpan(0, max), "…");
}
