using System.Net;
using System.Net.ServerSentEvents;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Auth;

using PiWeft.Ai.Json;
using PiWeft.Ai.Utils;
namespace PiWeft.Ai.Providers.OpenAi;

/// ChatGPT Codex 后端（<c>openai-codex-responses</c>）的流式适配器。它使用 Responses 线格式，
/// 面向 <c>https://chatgpt.com/backend-api/codex</c>，用 ChatGPT OAuth 凭据鉴权，并且始终发送
/// <c>store: false</c>，该端点强制要求这个值。
public sealed class OpenAiCodexResponsesProvider : IApiProvider
{
	public const string ApiId = "openai-codex-responses";

	private static readonly byte[] DoneMarker = "[DONE]"u8.ToArray();

	private readonly HttpClient _http;
	private readonly HttpClient _authHttp;

	public OpenAiCodexResponsesProvider(HttpClient? httpClient = null)
	{
		_http = httpClient ?? SharedHttpClient.Instance;

		// 令牌刷新不经过调用方提供的处理器，因为那个处理器只服务于推理流量；
		// 共享独立连接池，避免每个 provider 实例泄漏一个 HttpClient。
		_authHttp = SharedHttpClient.Instance;
	}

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
		using var headerTimeout = ProviderHttp.BeginHeaderTimeout(options);
		var cancellationToken = options.CancellationToken;

		try
		{
			// 显式传入的 key 优先，调用方借此注入自己保管的短期令牌。
			var credentials = !string.IsNullOrEmpty(options.ApiKey)
				? new CodexCredentials { Access = options.ApiKey, Refresh = string.Empty }
				: await CodexAuth.ResolveAsync(_authHttp, agentDir: null, authBaseUrl: null, cancellationToken)
					.ConfigureAwait(false);

			var accountId = CodexAuth.GetAccountId(credentials.Access)
				?? throw new CodexAuthException("Failed to extract the ChatGPT account id from the access token");

			var messages = Transcript.Normalize(context, model);
			var tools = Transcript.GetTools(messages);
			var reasoningEffort = OpenAiResponsesProvider.ResolveReasoningEffort(model, options);
			// Codex 后端从 GPT-6 起接受 configuration_update：思考档变化不发在 reasoning.effort 上，
			// 否则每次换档都会改掉请求前缀，提示词缓存全部失效。
			var configurationUpdateEffort = ModelCompat.FlagOr(model, "supportsMidConvoEffort", false) ? reasoningEffort : null;
			var maxOutputTokens = OpenAiContextBudget.Clamp(model, messages, options.MaxTokens ?? (model.MaxTokens > 0 ? model.MaxTokens : null));
			if (maxOutputTokens is { } requestedTokens)
			{
				// Responses API 拒绝 16 以下的 max_output_tokens。
				maxOutputTokens = Math.Max(16, requestedTokens);
			}
			var cacheKey = options.SessionId ?? options.Metadata?["prompt_cache_key"]?.GetValue<string>();

			var body = BuildRequestBody(
				model,
				messages,
				tools,
				options,
				reasoningEffort,
				maxOutputTokens,
				cacheKey,
				configurationUpdateEffort);
			var transport = (options.Transport ?? "auto").ToLowerInvariant();
			var webSocket = transport is "websocket" or "websocket-cached" or "auto";
			if (webSocket)
			{
				var handled = await RunWebSocketAsync(
					model,
					body,
					options,
					stream,
					startedAt,
					accountId,
					credentials.Access,
					allowFallback: transport == "auto",
					configurationUpdateEffort,
					cancellationToken).ConfigureAwait(false);
				if (handled)
				{
					return;
				}
			}

			using var request = BuildHttpRequest(model, body, options, accountId, credentials.Access);
			using var response = await _http
				.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token)
				.ConfigureAwait(false);
			headerTimeout.Stop();

			options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);

			if (!response.IsSuccessStatusCode)
			{
				var errorBody = await ProviderHttp.ReadBodyTextAsync(response, options, options.CancellationToken).ConfigureAwait(false);
				PushFailure(stream, model, startedAt, $"Codex request failed ({(int)response.StatusCode}): {Truncate(errorBody, 2000)}");
				return;
			}

			await using var bodyStream = await ProviderHttp.ReadBodyAsync(response, options, cancellationToken).ConfigureAwait(false);

			var state = new OpenAiResponsesStreamState(model, stream, startedAt, ApiId, configurationUpdateEffort);
			var sse = new SseJsonReader();
			var parser = SseParser.Create<bool>(bodyStream, (eventType, span) =>
			{
				if (span.SequenceEqual(DoneMarker))
				{
					return false;
				}

				using var document = sse.Parse(eventType, span);
				options.NotifyStreamEvent(document.RootElement, model);
				state.Handle(document.RootElement);
				return true;
			});

			await foreach (var item in parser.EnumerateAsync(cancellationToken).ConfigureAwait(false))
			{
				if (!item.Data)
				{
					break; // data: [DONE]
				}
			}

			state.FinishAtEof();
		}
		catch (OperationCanceledException) when (options.CancellationToken.IsCancellationRequested)
		{
			PushFailure(stream, model, startedAt, "Request aborted", StopReason.Aborted);
		}
		catch (OperationCanceledException)
		{
			PushFailure(stream, model, startedAt, ProviderHttp.TimeoutMessage(headerTimeout));
		}
		catch (Exception ex)
		{
			PushFailure(stream, model, startedAt, ProviderHttp.DescribeError(ex));
		}
	}

	private static ReadOnlyMemory<byte> BuildRequestBody(
		Model model,
		IReadOnlyList<Message> messages,
		IReadOnlyList<Tool> tools,
		StreamOptions options,
		string? reasoningEffort,
		int? maxOutputTokens,
		string? cacheKey,
		string? configurationUpdateEffort)
	{
		var bytes = JsonPayload.Write(
			writer => OpenAiResponsesWire.WriteRequest(
				writer,
				model,
				messages,
				tools,
				options,
				reasoningEffort,
				maxOutputTokens,
				modelNameOverride: null,
				store: false,
				promptCacheKey: cacheKey,
				supportsStrictMode: ModelCompat.Flag(model, "supportsStrictMode") ?? true,
				systemPromptAsInputItem: true,
				configurationUpdateEffort: configurationUpdateEffort),
			Transcript.EstimateRequestBytes(messages, tools));

		if (options.OnPayload is { } onPayload)
		{
			var node = JsonNode.Parse(bytes.Span);
			if (node is not null && onPayload(node, model) is { } replaced)
			{
				bytes = Encoding.UTF8.GetBytes(replaced.ToJsonString(PiJson.NodeOptions));
			}
		}

		options.NotifyRequestPayload(bytes.Span, model);
		return bytes;
	}

	private static HttpRequestMessage BuildHttpRequest(
		Model model,
		ReadOnlyMemory<byte> bytes,
		StreamOptions options,
		string accountId,
		string accessToken)
	{
		var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(model))
		{
			Content = new ReadOnlyMemoryContent(bytes),
		};

		request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
		request.Headers.TryAddWithoutValidation("accept", "text/event-stream");
		request.Headers.TryAddWithoutValidation("originator", "pi");
		request.Headers.TryAddWithoutValidation("user-agent", SharedHttpClient.UserAgent);
		request.Headers.TryAddWithoutValidation("authorization", $"Bearer {accessToken}");
		request.Headers.TryAddWithoutValidation("chatgpt-account-id", accountId);

		ProviderHttp.ApplyHeaders(request, model.Headers);
		ProviderHttp.ApplyNullableHeaders(request, options.Headers);

		OpenCodeHeaders.Apply(model, options, request);
		return request;
	}

	private async Task<bool> RunWebSocketAsync(
		Model model,
		ReadOnlyMemory<byte> body,
		StreamOptions options,
		AssistantMessageEventStream stream,
		long startedAt,
		string accountId,
		string accessToken,
		bool allowFallback,
		string? configurationUpdateEffort,
		CancellationToken cancellationToken)
	{
		var started = false;
		using var socket = new ClientWebSocket();
		try
		{
			var requestId = options.SessionId is { Length: > 0 } sessionId ? sessionId : Guid.NewGuid().ToString("N");
			SetWebSocketHeaders(socket, model, options, accountId, accessToken, requestId);

			// 等握手与首事件受 TimeoutMs 限制；开始出流后改为每帧的空闲超时，不切断慢但仍在产出的长流。
			using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			var headerTimeoutMs = options.TimeoutMs is > 0 ? options.TimeoutMs.Value : 15_000;
			connectTimeout.CancelAfter(TimeSpan.FromMilliseconds(headerTimeoutMs));
			await socket.ConnectAsync(new Uri(BuildWebSocketUrl(model)), connectTimeout.Token).ConfigureAwait(false);

			var payload = JsonNode.Parse(body.Span) as JsonObject ?? new JsonObject();
			payload["type"] = "response.create";
			var frame = Encoding.UTF8.GetBytes(payload.ToJsonString(PiJson.NodeOptions));
			await socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, connectTimeout.Token).ConfigureAwait(false);

			var state = new OpenAiResponsesStreamState(model, stream, startedAt, ApiId, configurationUpdateEffort);
			var buffer = new byte[64 * 1024];
			var received = new MemoryStream();
			var terminal = false;
			using var idleTimeout = options.IdleTimeoutMs is > 0
				? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
				: null;
			var idleTimeoutMs = options.IdleTimeoutMs is > 0 ? options.IdleTimeoutMs.Value : 0;
			while (!terminal && socket.State == WebSocketState.Open)
			{
				WebSocketReceiveResult result;
				try
				{
					if (started && idleTimeout is not null)
					{
						idleTimeout.CancelAfter(idleTimeoutMs);
					}

					var receiveToken = started ? idleTimeout?.Token ?? cancellationToken : connectTimeout.Token;
					result = await socket.ReceiveAsync(buffer, receiveToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (
					started && idleTimeout is not null && !cancellationToken.IsCancellationRequested)
				{
					throw new TimeoutException($"Codex WebSocket idle timeout after {idleTimeoutMs} ms");
				}
				catch (OperationCanceledException) when (!started && !cancellationToken.IsCancellationRequested)
				{
					throw new TimeoutException($"Codex WebSocket timed out waiting for first event after {headerTimeoutMs} ms");
				}
				finally
				{
					idleTimeout?.CancelAfter(Timeout.Infinite);
				}

				if (result.MessageType == WebSocketMessageType.Close)
				{
					// 带上服务器给的 close 原因：Codex 的 60 分钟上限会以 websocket_connection_limit_reached 关闭，
					// 自动重试靠这段文本判定「换个连接就能继续」。
					throw new InvalidOperationException(
						$"Codex WebSocket closed before response.completed ({result.CloseStatus}: {result.CloseStatusDescription})");
				}

				received.Write(buffer, 0, result.Count);
				if (!result.EndOfMessage)
				{
					continue;
				}

				if (received.Length == 0)
				{
					continue;
				}

				using (var document = JsonDocument.Parse(received.GetBuffer().AsMemory(0, (int)received.Length)))
				{
					started = true;
					options.NotifyStreamEvent(document.RootElement, model);
					state.Handle(document.RootElement);
					terminal = IsTerminalEvent(document.RootElement);
				}

				received.SetLength(0);
			}

			if (!terminal)
			{
				throw new InvalidOperationException("Codex WebSocket ended before response.completed");
			}

			state.FinishAtEof();
			return true;
		}
		catch (Exception) when (
			!started &&
			allowFallback &&
			!cancellationToken.IsCancellationRequested)
		{
			// “auto” 在握手/首帧失败时静默回退到 SSE。
			return false;
		}
		catch (Exception exception)
		{
			PushFailure(
				stream,
				model,
				startedAt,
				cancellationToken.IsCancellationRequested ? "Request aborted" : $"Codex WebSocket failed: {ProviderHttp.DescribeError(exception)}",
				cancellationToken.IsCancellationRequested ? StopReason.Aborted : StopReason.Error);
			return true;
		}
	}

	private static void SetWebSocketHeaders(
		ClientWebSocket socket,
		Model model,
		StreamOptions options,
		string accountId,
		string accessToken,
		string requestId)
	{
		socket.Options.SetRequestHeader("originator", "pi");
		socket.Options.SetRequestHeader("user-agent", SharedHttpClient.UserAgent);
		socket.Options.SetRequestHeader("authorization", $"Bearer {accessToken}");
		socket.Options.SetRequestHeader("chatgpt-account-id", accountId);
		socket.Options.SetRequestHeader("OpenAI-Beta", "responses_websockets=2026-02-06");
		socket.Options.SetRequestHeader("x-client-request-id", requestId);
		socket.Options.SetRequestHeader("session-id", requestId);

		if (model.Headers is { Count: > 0 } modelHeaders)
		{
			foreach (var (name, value) in modelHeaders)
			{
				socket.Options.SetRequestHeader(name, value);
			}
		}

		if (options.Headers is { Count: > 0 } extra)
		{
			foreach (var (name, value) in extra)
			{
				if (value is not null)
				{
					socket.Options.SetRequestHeader(name, value);
				}
			}
		}
	}

	private static bool IsTerminalEvent(JsonElement root)
	{
		var type = root.TryGetProperty("type", out var typeNode) ? typeNode.GetString() : null;
		return type is "response.completed" or "response.done" or "response.incomplete" or "response.failed" or "error";
	}

	internal static string BuildWebSocketUrl(Model model)
	{
		var uri = new Uri(BuildUrl(model));
		var builder = new UriBuilder(uri)
		{
			Scheme = uri.Scheme switch
			{
				"https" => "wss",
				"http" => "ws",
				_ => uri.Scheme,
			},
		};
		return builder.Uri.ToString();
	}

	internal static string BuildUrl(Model model)
	{
		var baseUrl = string.IsNullOrEmpty(model.BaseUrl)
			? "https://chatgpt.com/backend-api"
			: ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl).TrimEnd('/');

		if (baseUrl.EndsWith("/codex/responses", StringComparison.Ordinal))
		{
			return baseUrl;
		}

		return baseUrl.EndsWith("/codex", StringComparison.Ordinal)
			? $"{baseUrl}/responses"
			: $"{baseUrl}/codex/responses";
	}

	private static void PushFailure(
		AssistantMessageEventStream stream,
		Model model,
		long startedAt,
		string message,
		StopReason reason = StopReason.Error)
	{
		var error = new AssistantMessage
		{
			Api = ApiId,
			Provider = model.Provider,
			Model = model.Id,
			Timestamp = startedAt,
			StopReason = reason,
			ErrorMessage = message,
		};

		stream.Push(new ErrorEvent { Reason = reason, Partial = error });
	}

	private static string Truncate(string value, int max) =>
		value.Length <= max ? value : string.Concat(value.AsSpan(0, max), "…");
}
