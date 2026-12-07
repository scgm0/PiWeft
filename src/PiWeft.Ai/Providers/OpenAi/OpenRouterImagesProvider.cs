using System.Text.Json.Nodes;

namespace PiWeft.Ai.Providers.OpenAi;

/// OpenRouter 的 <c>POST /api/v1/images</c>：提示词在顶层，参考图放 <c>input_references</c>，
/// 生成结果在 <c>data[].b64_json</c>。与 chat completions 图像生成是两套请求形状。
public sealed class OpenRouterImagesProvider : IImageApiProvider
{
	public const string ApiId = "openrouter-images";
	private readonly HttpClient _http;

	public OpenRouterImagesProvider(HttpClient? httpClient = null) => _http = httpClient ?? SharedHttpClient.Instance;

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

			var promptParts = new List<string>();
			var inputReferences = new JsonArray();
			foreach (var block in request.Input)
			{
				switch (block)
				{
					case TextContent text:
						promptParts.Add(text.Text);
						break;
					case ImageContent image:
						inputReferences.Add((JsonNode?)new JsonObject
						{
							["type"] = "image_url",
							["image_url"] = new JsonObject
							{
								["url"] = $"data:{image.MimeType};base64,{image.Data}",
							},
						});
						break;
				}
			}

			var prompt = string.Join("\n\n", promptParts).Trim();
			if (prompt.Length == 0)
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = "Image generation request requires a text prompt",
				};
			}

			var body = new JsonObject
			{
				["model"] = model.Id,
				["prompt"] = prompt,
				["response_format"] = "b64_json",
			};
			if (request.AspectRatio is { Length: > 0 } aspectRatio)
			{
				body["aspect_ratio"] = aspectRatio;
			}

			if (request.Size is { Length: > 0 } size)
			{
				body["resolution"] = size;
			}

			if (inputReferences.Count > 0)
			{
				body["input_references"] = inputReferences;
			}

			if (options.OnPayload?.Invoke(body, model) is { } replaced)
			{
				body = (JsonObject)replaced;
			}

			var baseUrl = string.IsNullOrEmpty(model.BaseUrl)
				? "https://openrouter.ai/api/v1"
				: ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl).TrimEnd('/');
			using var httpRequest = ImageWire.CreateJsonRequest(baseUrl + "/images", apiKey, model, options, body);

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
					ErrorMessage = $"OpenRouter image request failed ({(int)response.StatusCode}): {payload}",
				};
			}

			var root = JsonNode.Parse(payload) as JsonObject;
			if (ImageJson.ErrorMessage(root?["error"]) is { } error)
			{
				return result with { StopReason = StopReason.Error, ErrorMessage = error };
			}

			if (root?["data"] is not JsonArray data || data.Count == 0)
			{
				return result with { StopReason = StopReason.Error, ErrorMessage = "Provider returned no images" };
			}

			var output = new List<ContentBlock>();
			foreach (var item in data)
			{
				if (ImageJson.String(item?["b64_json"]) is not { Length: > 0 } base64)
				{
					continue;
				}

				// 有些兼容端点把完整 data URL 塞进 b64_json，先按 URL 拆。
				if (base64.StartsWith("data:", StringComparison.Ordinal))
				{
					var comma = base64.IndexOf(',');
					var semicolon = base64.IndexOf(';', StringComparison.Ordinal);
					if (comma > 0 && semicolon > 5)
					{
						output.Add(new ImageContent
						{
							Data = base64[(comma + 1)..],
							MimeType = base64[5..semicolon],
						});
					}

					continue;
				}

				// OpenRouter 判不出格式时不带 media_type；猜一个会把图片标错。
				if (ImageJson.String(item?["media_type"])?.Trim() is not { Length: > 0 } mimeType)
				{
					return result with
					{
						StopReason = StopReason.Error,
						ErrorMessage = "Provider returned an image without a media type",
					};
				}

				output.Add(new ImageContent { Data = base64, MimeType = mimeType });
			}

			if (output.Count == 0)
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = "Provider returned no inline image data",
				};
			}

			return result with
			{
				Output = output,
				ResponseId = ImageJson.String(root?["id"]),
				Usage = ImageJson.ParseUsage(root?["usage"], model, allowDirectCost: true),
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
}
