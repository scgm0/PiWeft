using System.Text.Json.Nodes;

namespace PiWeft.Ai.Providers.PiImage;

/// <summary>
/// <c>pi-image</c> 协议：向 <c>&lt;baseUrl&gt;/image</c> 发一次 <c>{ model, context, options }</c>，
/// 响应是完整的 <c>{ output, usage?, responseId? }</c>。Radius 网关的图像模型就说这种协议。
/// </summary>
public sealed class PiImageProvider : IImageApiProvider
{
	public const string ApiId = "pi-image";

	private const int MaxErrorBodyChars = 2000;

	private readonly HttpClient _http;

	public PiImageProvider(HttpClient? httpClient = null) =>
		_http = httpClient ?? SharedHttpClient.Instance;

	public string Api => ApiId;

	public async Task<ImageGenerationResult> GenerateAsync(
		Model model,
		ImageGenerationRequest request,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default)
	{
		var started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		var result = new ImageGenerationResult
		{
			Api = model.Api,
			Provider = model.Provider,
			Model = model.Id,
			Timestamp = started,
		};

		try
		{
			if (!string.Equals(model.Api, ApiId, StringComparison.Ordinal))
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = $"Unsupported image API: {model.Api}",
				};
			}

			var hasInputImages = request.Input.Any(static block => block is ImageContent);
			if (hasInputImages && !model.SupportsImages)
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = $"Pi Image model {model.Id} does not support image input",
				};
			}

			var apiKey = await ProviderEnvironment.ResolveApiKeyAsync(model.Provider, new StreamOptions
			{
				ApiKey = options.ApiKey,
				Headers = options.Headers,
			}, cancellationToken).ConfigureAwait(false);
			if (string.IsNullOrWhiteSpace(apiKey))
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = $"No API key for provider: {model.Provider}",
				};
			}

			var body = BuildBody(model, request, options);
			if (options.OnPayload?.Invoke(body, model) is { } replaced)
			{
				body = (JsonObject)replaced;
			}

			var baseUrl = ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl).TrimEnd('/');
			using var httpRequest = ImageWire.CreateJsonRequest(baseUrl + "/image", apiKey, model, options, body);

			using var timeout = options.TimeoutMs is > 0
				? new CancellationTokenSource(TimeSpan.FromMilliseconds(options.TimeoutMs.Value))
				: null;
			using var linked = timeout is null
				? null
				: CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
			using var response = await _http.SendAsync(
				httpRequest,
				HttpCompletionOption.ResponseHeadersRead,
				linked?.Token ?? cancellationToken).ConfigureAwait(false);
			options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);

			var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = FormatError((int)response.StatusCode, payload),
				};
			}

			var root = JsonNode.Parse(payload) as JsonObject;
			if (ImageJson.ErrorMessage(root?["error"]) is { } error)
			{
				return result with { StopReason = StopReason.Error, ErrorMessage = error };
			}

			if (root?["output"] is not JsonArray output)
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = "Pi Image returned an unexpected response",
				};
			}

			var blocks = new List<ContentBlock>(output.Count);
			for (var index = 0; index < output.Count; index++)
			{
				if (output[index] is not JsonObject item)
				{
					return result with
					{
						StopReason = StopReason.Error,
						ErrorMessage = $"Pi Image returned an invalid output block at index {index}",
					};
				}

				switch (ImageJson.String(item["type"]))
				{
					case "text":
						if (ImageJson.String(item["text"]) is not { Length: > 0 } text)
						{
							return result with
							{
								StopReason = StopReason.Error,
								ErrorMessage = $"Pi Image returned an invalid text block at index {index}",
							};
						}

						blocks.Add(new TextContent { Text = text });
						break;

					case "image":
						if (ImageJson.String(item["data"]) is not { Length: > 0 } data ||
							ImageJson.String(item["mimeType"]) is not { Length: > 0 } mimeType)
						{
							return result with
							{
								StopReason = StopReason.Error,
								ErrorMessage = $"Pi Image returned an invalid image block at index {index}",
							};
						}

						blocks.Add(new ImageContent { Data = data, MimeType = mimeType });
						break;

					default:
						return result with
						{
							StopReason = StopReason.Error,
							ErrorMessage = $"Pi Image returned an unknown output block type at index {index}",
						};
				}
			}

			return result with
			{
				Output = blocks,
				Usage = ImageJson.ParsePiUsage(root["usage"], model) ?? new Usage(),
				ResponseId = ImageJson.String(root["responseId"]),
			};
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return result with { StopReason = StopReason.Aborted, ErrorMessage = "Request aborted" };
		}
		catch (OperationCanceledException)
		{
			return result with { StopReason = StopReason.Error, ErrorMessage = "Request timed out" };
		}
		catch (Exception exception)
		{
			return result with { StopReason = StopReason.Error, ErrorMessage = exception.Message };
		}
	}

	private static JsonObject BuildBody(Model model, ImageGenerationRequest request, ProviderRequestOptions options)
	{
		var input = new JsonArray();
		foreach (var block in request.Input)
		{
			input.Add((JsonNode?)(block switch
			{
				TextContent text => new JsonObject { ["type"] = "text", ["text"] = text.Text },
				ImageContent image => new JsonObject
				{
					["type"] = "image",
					["data"] = image.Data,
					["mimeType"] = image.MimeType,
				},
				_ => null,
			}));
		}

		var body = new JsonObject
		{
			["model"] = model.Id,
			["context"] = new JsonObject { ["input"] = input },
		};

		var wireOptions = new JsonObject();
		if (request.AspectRatio is { Length: > 0 } aspectRatio)
		{
			wireOptions["aspectRatio"] = aspectRatio;
		}

		if (request.Size is { Length: > 0 } size)
		{
			wireOptions["size"] = size;
		}

		if (options.SessionId is { Length: > 0 } sessionId)
		{
			wireOptions["sessionId"] = sessionId;
		}

		if (wireOptions.Count > 0)
		{
			body["options"] = wireOptions;
		}

		return body;
	}

	private static string FormatError(int status, string payload)
	{
		if (payload.Length > MaxErrorBodyChars)
		{
			payload = payload[..MaxErrorBodyChars];
		}

		try
		{
			var parsed = JsonNode.Parse(payload) as JsonObject;
			var error = parsed?["error"];
			var message = ImageJson.String(error?["message"]);
			var code = ImageJson.String(error?["code"]);
			if (message is { Length: > 0 })
			{
				return $"Pi Image request failed ({status}): {message}{(code is { Length: > 0 } ? $" ({code})" : string.Empty)}";
			}
		}
		catch (System.Text.Json.JsonException)
		{
			// 网关可能返回 HTML 错误页，走下面的截断正文。
		}

		return $"Pi Image request failed ({status}): {payload.Trim()}";
	}
}
