using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using PiWeft.Ai.Json;
namespace PiWeft.Ai.Providers.Bedrock;

/// Bedrock Converse API（<c>bedrock-converse-stream</c>）的流式适配器。请求用 SigV4 签名，
/// 响应是 AWS 二进制事件流而非 SSE；两者都在本程序集内实现，因此
/// 不需要 AWS SDK。
public sealed class BedrockConverseProvider : IApiProvider
{
	public const string ApiId = "bedrock-converse-stream";
	public const string ServiceName = "bedrock";

	private readonly HttpClient _http;

	public BedrockConverseProvider(HttpClient? httpClient = null) =>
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
		HeaderTimeoutScope? headerTimeout = null;
		var cancellationToken = options.CancellationToken;

		try
		{
			var credentials = AwsCredentials.FromEnvironment(model.Provider);
			if (!credentials.IsValid)
			{
				PushFailure(
					stream,
					model,
					startedAt,
					"Missing AWS credentials. Set AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY.");
				return;
			}

			var messages = Transcript.Normalize(context, model);
			var tools = Transcript.GetTools(messages);
			var thinkingBudget = ResolveThinkingBudget(model, options);
			var maxTokens = options.MaxTokens ?? (model.MaxTokens > 0 ? model.MaxTokens : null);
			var disablePreferredStrictTools = StrictToolRejections.HaveRejected(options.SessionId);
			var diagnostics = new List<AssistantDiagnostic>();

			while (true)
			{
				headerTimeout?.Dispose();
				headerTimeout = ProviderHttp.BeginHeaderTimeout(options);
				var hasPreferredStrictTools = BedrockWire.HasPreferredStrictTools(model, tools, disablePreferredStrictTools);
				using var request = BuildRequest(
					model,
					messages,
					tools,
					options,
					thinkingBudget,
					maxTokens,
					credentials,
					disablePreferredStrictTools);

				using var response = await _http
					.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token)
					.ConfigureAwait(false);
				headerTimeout.Stop();

				options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);

				if (!response.IsSuccessStatusCode)
				{
					var body = await ProviderHttp.ReadBodyTextAsync(response, options, options.CancellationToken).ConfigureAwait(false);
					if (!disablePreferredStrictTools && hasPreferredStrictTools &&
						IsValidationException(response, body) &&
						StrictToolRejections.Reason(body) is { } rejectionReason)
					{
						disablePreferredStrictTools = true;
						StrictToolRejections.Mark(options.SessionId);
						diagnostics.Add(StrictToolRejections.Diagnostic(
							"bedrock_strict_tools_fallback",
							rejectionReason,
							AwsErrorMessage(body)));
						continue;
					}

					PushFailure(stream, model, startedAt, $"Bedrock request failed ({(int)response.StatusCode}): {Truncate(body, 2000)}");
					return;
				}

				await using var bodyStream = await ProviderHttp.ReadBodyAsync(response, options, cancellationToken).ConfigureAwait(false);

				var state = new BedrockStreamState(model, stream, startedAt);
				foreach (var diagnostic in diagnostics)
				{
					state.AddDiagnostic(diagnostic);
				}

				await foreach (var message in AwsEventStream.ReadAsync(bodyStream, cancellationToken).ConfigureAwait(false))
				{
					state.Handle(message);
				}

				state.FinishAtEof();
				return;
			}
		}
		catch (OperationCanceledException) when (options.CancellationToken.IsCancellationRequested)
		{
			PushFailure(stream, model, startedAt, "Request aborted", StopReason.Aborted);
		}
		catch (OperationCanceledException)
		{
			PushFailure(stream, model, startedAt,
				headerTimeout is { } timeout ? ProviderHttp.TimeoutMessage(timeout) : "Request timed out");
		}
		catch (Exception ex)
		{
			PushFailure(stream, model, startedAt, ProviderHttp.DescribeError(ex));
		}
		finally
		{
			headerTimeout?.Dispose();
		}
	}

	private static HttpRequestMessage BuildRequest(
		Model model,
		IReadOnlyList<Message> messages,
		IReadOnlyList<Tool> tools,
		StreamOptions options,
		int? thinkingBudget,
		int? maxTokens,
		AwsCredentials credentials,
		bool disablePreferredStrictTools)
	{
		var bytes = JsonPayload.Write(
			writer => BedrockWire.WriteRequest(
				writer,
				model,
				messages,
				tools,
				options,
				thinkingBudget,
				maxTokens,
				disablePreferredStrictTools),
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
		var url = BuildUrl(model);
		var region = ResolveRegion(model);

		var signed = AwsSignatureV4.Sign(
			"POST",
			url,
			new Dictionary<string, string>(StringComparer.Ordinal)
			{
				["content-type"] = "application/json",
				["accept"] = "application/vnd.amazon.eventstream",
			},
			bytes,
			region,
			ServiceName,
			credentials);

		var request = new HttpRequestMessage(HttpMethod.Post, url)
		{
			Content = new ReadOnlyMemoryContent(bytes),
		};

		request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
		request.Headers.TryAddWithoutValidation("accept", "application/vnd.amazon.eventstream");
		request.Headers.TryAddWithoutValidation("x-amz-date", signed.Headers["x-amz-date"]);
		request.Headers.TryAddWithoutValidation("x-amz-content-sha256", signed.Headers["x-amz-content-sha256"]);
		request.Headers.TryAddWithoutValidation("authorization", signed.Authorization);

		if (signed.Headers.TryGetValue("x-amz-security-token", out var token))
		{
			request.Headers.TryAddWithoutValidation("x-amz-security-token", token);
		}

		ProviderHttp.ApplyNullableHeaders(request, options.Headers);

		return request;
	}

	internal static string BuildUrl(Model model)
	{
		var baseUrl = string.IsNullOrEmpty(model.BaseUrl)
			? "https://bedrock-runtime.us-east-1.amazonaws.com"
			: ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl).TrimEnd('/');

		return $"{baseUrl}/model/{Uri.EscapeDataString(model.Id)}/converse-stream";
	}

	internal static string ResolveRegion(Model model)
	{
		if (!string.IsNullOrEmpty(model.BaseUrl) &&
			Uri.TryCreate(model.BaseUrl, UriKind.Absolute, out var uri) &&
			uri.Host.StartsWith("bedrock-runtime.", StringComparison.OrdinalIgnoreCase))
		{
			var host = uri.Host["bedrock-runtime.".Length..];
			var separator = host.IndexOf('.');
			if (separator > 0)
			{
				return host[..separator];
			}
		}

		return Environment.GetEnvironmentVariable("AWS_REGION")
			?? Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION")
			?? "us-east-1";
	}

	internal static int? ResolveThinkingBudget(Model model, StreamOptions options)
	{
		if (!model.Reasoning || !model.Id.StartsWith("anthropic.", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		var level = ThinkingLevelResolver.Clamp(model, options.ThinkingLevel ?? ThinkingLevels.High);
		return level == ThinkingLevels.Off
			? null
			: Anthropic.AnthropicProvider.BudgetFor(level, options.ThinkingBudgets);
	}

	private static bool IsValidationException(HttpResponseMessage response, string body)
	{
		if (response.Headers.TryGetValues("x-amzn-errortype", out var values) &&
			values.Any(static value => value.StartsWith("ValidationException", StringComparison.OrdinalIgnoreCase)))
		{
			return true;
		}

		return body.Contains("ValidationException", StringComparison.Ordinal);
	}

	private static string? AwsErrorMessage(string body)
	{
		try
		{
			var node = JsonNode.Parse(body) as JsonObject;
			var value = node?["message"] ?? node?["Message"];
			return value is JsonValue message && message.TryGetValue<string>(out var text) ? text : null;
		}
		catch (JsonException)
		{
			return null;
		}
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
