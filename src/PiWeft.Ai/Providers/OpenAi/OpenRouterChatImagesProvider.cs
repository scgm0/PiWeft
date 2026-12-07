using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai.Json;

namespace PiWeft.Ai.Providers.OpenAi;

public sealed class OpenRouterChatImagesProvider : IImageApiProvider
{
	/// OpenRouter 的 chat completions 图像生成，旧名 <c>openrouter-images</c> 现在指 POST /images。
	public const string ApiId = "openrouter-chat-images";
	private readonly HttpClient _http;

	public OpenRouterChatImagesProvider(HttpClient? httpClient = null) => _http = httpClient ?? SharedHttpClient.Instance;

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

			var content = new JsonArray();
			foreach (var block in request.Input)
			{
				switch (block)
				{
					case TextContent text:
						content.Add((JsonNode?)new JsonObject
						{
							["type"] = "text",
							["text"] = text.Text,
						});
						break;
					case ImageContent image:
						content.Add((JsonNode?)new JsonObject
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

			var outputModalities = new JsonArray();
			outputModalities.Add((JsonNode?)"image");
			if (model.Output?.Contains("text", StringComparer.Ordinal) == true)
			{
				outputModalities.Add((JsonNode?)"text");
			}

			var messages = new JsonArray();
			messages.Add((JsonNode?)new JsonObject
			{
				["role"] = "user",
				["content"] = content,
			});
			var body = new JsonObject
			{
				["model"] = model.Id,
				["messages"] = messages,
				["stream"] = false,
				["modalities"] = outputModalities,
			};

			var imageConfig = new JsonObject();
			if (request.AspectRatio is { Length: > 0 } aspectRatio)
			{
				imageConfig["aspect_ratio"] = aspectRatio;
			}

			if (request.Size is { Length: > 0 } size)
			{
				imageConfig["image_size"] = size;
			}

			if (imageConfig.Count > 0)
			{
				body["image_config"] = imageConfig;
			}

			if (options.OnPayload?.Invoke(body, model) is { } replaced)
			{
				body = (JsonObject)replaced;
			}

			var baseUrl = string.IsNullOrEmpty(model.BaseUrl)
				? "https://openrouter.ai/api/v1"
				: ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl).TrimEnd('/');
			using var httpRequest = ImageWire.CreateJsonRequest(
				baseUrl + "/chat/completions",
				apiKey,
				model,
				options,
				body);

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
			var message = root?["choices"]?[0]?["message"] as JsonObject;
			var output = new List<ContentBlock>();
			if (message?["content"] is JsonValue contentValue && contentValue.TryGetValue<string>(out var contentText) && contentText.Length > 0)
			{
				output.Add(new TextContent { Text = contentText });
			}

			if (message?["images"] is JsonArray images)
			{
				foreach (var image in images)
				{
					if (ImageJson.ImageDataUrl(image) is { Length: > 0 } data)
					{
						output.Add(new ImageContent
						{
							Data = data,
							MimeType = ImageJson.ImageMimeType(image) ?? "image/png",
						});
					}
				}
			}

			return result with
			{
				Output = output,
				ResponseId = ImageJson.String(root?["id"]),
				Usage = ImageJson.ParseUsage(root?["usage"], model),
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
