using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using PiWeft.Ai.Json;
namespace PiWeft.Ai.Providers.Google;

/// Gemini 请求里的 <c>thinkingConfig</c>：按模型用 <c>thinkingLevel</c>（自适应思考）或 <c>thinkingBudget</c>。
internal readonly record struct GoogleThinkingConfig(int? Budget, string? Level, bool IncludeThoughts);

/// Google Generative Language API（<c>google-generative-ai</c>）的流式适配器，覆盖 Gemini 系列。
/// 配置好端点与鉴权后，同样的线格式也服务于 <c>google-vertex</c>。
public sealed class GoogleGenerativeAiProvider : IApiProvider
{
	public const string ApiId = "google-generative-ai";

	private static readonly byte[] DoneMarker = "[DONE]"u8.ToArray();

	private readonly HttpClient _http;

	public GoogleGenerativeAiProvider(HttpClient? httpClient = null) =>
		_http = httpClient ?? SharedHttpClient.Instance;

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
			var messages = Transcript.Normalize(context, model);
			var tools = Transcript.GetTools(messages);
			var thinking = ResolveThinkingConfig(model, options);
			var maxOutputTokens = options.MaxTokens ?? (model.MaxTokens > 0 ? model.MaxTokens : null);
			var apiKey = await ProviderEnvironment
				.ResolveApiKeyAsync(model.Provider, options, cancellationToken)
				.ConfigureAwait(false);

			using var request = BuildRequest(model, messages, tools, options, thinking, maxOutputTokens, apiKey);

			using var response = await _http
				.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token)
				.ConfigureAwait(false);
			headerTimeout.Stop();

			options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);

			if (!response.IsSuccessStatusCode)
			{
				var body = await ProviderHttp.ReadBodyTextAsync(response, options, options.CancellationToken).ConfigureAwait(false);
				PushFailure(stream, model, startedAt, $"Gemini request failed ({(int)response.StatusCode}): {Truncate(body, 2000)}");
				return;
			}

			await using var bodyStream = await ProviderHttp.ReadBodyAsync(response, options, cancellationToken).ConfigureAwait(false);

			var state = new GoogleStreamState(model, stream, startedAt);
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

	private static HttpRequestMessage BuildRequest(
		Model model,
		IReadOnlyList<Message> messages,
		IReadOnlyList<Tool> tools,
		StreamOptions options,
		GoogleThinkingConfig? thinking,
		int? maxOutputTokens,
		string? apiKey)
	{
		var bytes = JsonPayload.Write(
			writer => GoogleWire.WriteRequest(writer, model, messages, tools, options, thinking, maxOutputTokens),
			Transcript.EstimateRequestBytes(messages, tools));

		if (options.OnPayload is { } onPayload)
		{
			var node = JsonNode.Parse(bytes.Span);
			if (node is not null && onPayload(node, model) is { } replaced)
			{
				bytes = JsonPayload.WriteNode(replaced, bytes.Length);
			}
		}

		options.NotifyRequestPayload(bytes.Span, model);
		var baseUrl = string.IsNullOrEmpty(model.BaseUrl)
			? "https://generativelanguage.googleapis.com/v1beta"
			: ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl).TrimEnd('/');

		// Gemini 把模型名放在路径里；设置 alt=sse 时以 SSE 流式返回。
		var url = $"{baseUrl}/models/{Uri.EscapeDataString(model.Id)}:streamGenerateContent?alt=sse";
		var request = new HttpRequestMessage(HttpMethod.Post, url)
		{
			Content = new ReadOnlyMemoryContent(bytes),
		};

		request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
		request.Headers.TryAddWithoutValidation("accept", "text/event-stream");
		request.Headers.TryAddWithoutValidation("user-agent", SharedHttpClient.UserAgent);

		if (apiKey is { Length: > 0 })
		{
			request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
		}

		ProviderHttp.ApplyHeaders(request, model.Headers);
		ProviderHttp.ApplyNullableHeaders(request, options.Headers);

		ProviderAuthHeader.Apply(model, apiKey, request);
		OpenCodeHeaders.Apply(model, options, request);
		return request;
	}

	/// 按模型选择 Gemini 的思考开关格式：<c>compat.thinkingConfig</c>（<c>level</c>/<c>budget</c>）优先，
	/// 缺省时按模型 ID 推断。返回 <c>null</c> 表示不带 <c>thinkingConfig</c>，非推理模型即如此。
	internal static GoogleThinkingConfig? ResolveThinkingConfig(Model model, StreamOptions options)
	{
		if (!model.Reasoning)
		{
			return null;
		}

		var level = ThinkingLevelResolver.Clamp(model, options.ThinkingLevel ?? ThinkingLevels.Medium);
		if (level == ThinkingLevels.Off)
		{
			return GoogleWire.DisabledThinkingConfig(model);
		}

		if (GoogleWire.UsesThinkingLevel(model))
		{
			return new GoogleThinkingConfig(null, GoogleWire.ResolveThinkingLevel(model, level), IncludeThoughts: true);
		}

		// 旧版目录给预算型模型写数字映射；仍按数字预算处理。
		if (model.ThinkingLevelMap?.TryGetValue(level, out var mapped) == true &&
			mapped is { Length: > 0 } &&
			int.TryParse(mapped, out var mappedBudget))
		{
			return new GoogleThinkingConfig(mappedBudget, null, IncludeThoughts: true);
		}

		return new GoogleThinkingConfig(GoogleWire.ResolveThinkingBudget(model, level, options.ThinkingBudgets), null, IncludeThoughts: true);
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
