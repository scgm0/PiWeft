using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace PiWeft.Ai.Providers.OpenDesign;

/// <summary>
/// OpenDesign 媒体 API：<c>POST /api/v1/media/images/generations</c> 返回 202 与
/// <c>task_id</c>，轮询 <c>GET /api/v1/media/images/tasks/{id}</c>，成功后从
/// <c>assets[].url</c> 下载图片。有参考图时改走 <c>/media/images/edits</c>：
/// 每张图先 uploads → PUT → commit，再带 asset id 提交。产物地址是限时签名 URL，
/// 下载时不能带 Bearer。
/// </summary>
public sealed class OpenDesignImagesProvider : IImageTaskApiProvider
{
	public const string ApiId = "opendesign-images";

	private const int MaxErrorBodyChars = 2000;

	private const int MaxSubmitAttempts = 3;

	private const int MaxDownloadAttempts = 3;

	private readonly HttpClient _http;

	public OpenDesignImagesProvider(HttpClient? httpClient = null) =>
		_http = httpClient ?? SharedHttpClient.Instance;

	public string Api => ApiId;

	public Task<ImageGenerationResult> GenerateAsync(
		Model model,
		ImageGenerationRequest request,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default) =>
		ImagesGateway.RunTaskAsync(this, model, request, options, cancellationToken);

	public async Task<ImageTaskSubmission> SubmitTaskAsync(
		Model model,
		ImageGenerationRequest request,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default)
	{
		try
		{
			if (!string.Equals(model.Api, ApiId, StringComparison.Ordinal))
			{
				return new ImageTaskSubmission { ErrorMessage = $"Unsupported image API: {model.Api}" };
			}

			List<string> promptParts = [with(capacity: request.Input.Count)];
			List<ImageContent> images = [with(capacity: request.Input.Count)];
			foreach (var block in request.Input)
			{
				switch (block)
				{
					case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
						promptParts.Add(text.Text);
						break;
					case ImageContent image:
						images.Add(image);
						break;
				}
			}

			if (images.Count > 0 && !model.SupportsImages)
			{
				return new ImageTaskSubmission
				{
					ErrorMessage = $"OpenDesign model {model.Id} does not support image input",
				};
			}

			var prompt = string.Join("\n\n", promptParts);
			if (prompt.Length == 0)
			{
				return new ImageTaskSubmission { ErrorMessage = "OpenDesign image tasks require a text prompt" };
			}

			if (string.Equals(request.Background, "transparent", StringComparison.OrdinalIgnoreCase) &&
				request.OutputFormat is { } format &&
				(string.Equals(format, "jpeg", StringComparison.OrdinalIgnoreCase) ||
				 string.Equals(format, "gif", StringComparison.OrdinalIgnoreCase)))
			{
				return new ImageTaskSubmission
				{
					ErrorMessage = "Transparent background needs an alpha-capable output_format (png, webp, or svg), not jpeg or gif",
				};
			}

			var apiKey = await ProviderEnvironment.ResolveApiKeyAsync(model.Provider, new StreamOptions
			{
				ApiKey = options.ApiKey,
				Headers = options.Headers,
			}, cancellationToken).ConfigureAwait(false);
			if (string.IsNullOrWhiteSpace(apiKey))
			{
				return new ImageTaskSubmission { ErrorMessage = $"No API key for provider: {model.Provider}" };
			}

			var mediaBase = MediaBase(model);
			List<string> assetIds = [with(capacity: images.Count)];
			foreach (var image in images)
			{
				assetIds.Add(await UploadImageAsync(model, mediaBase, apiKey, image, options, cancellationToken).ConfigureAwait(false));
			}

			var body = BuildBody(model, prompt, request, assetIds);
			if (options.OnPayload?.Invoke(body, model) is { } replaced)
			{
				body = (JsonObject)replaced;
			}

			// 有参考图必须走 edits；generations 只收纯文本。
			var endpoint = assetIds.Count > 0 ? "/media/images/edits" : "/media/images/generations";
			var idempotencyKey = Guid.NewGuid().ToString("D");

			for (var attempt = 0; ; attempt++)
			{
				HttpResponseMessage response;
				try
				{
					using var httpRequest = ImageWire.CreateJsonRequest(
						mediaBase + endpoint,
						apiKey,
						model,
						options,
						body);
					// 同一次提交重试复用同一个 key，服务端才能把重试认成同一任务。
					httpRequest.Headers.TryAddWithoutValidation("idempotency-key", idempotencyKey);
					response = await SendAsync(httpRequest, options, cancellationToken).ConfigureAwait(false);
				}
				catch (HttpRequestException) when (attempt < MaxSubmitAttempts - 1)
				{
					await Task.Delay(RetryBackoff(attempt), cancellationToken).ConfigureAwait(false);
					continue;
				}

				using (response)
				{
					options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);
					var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
					if (!response.IsSuccessStatusCode)
					{
						if (attempt < MaxSubmitAttempts - 1 && IsTransient(response.StatusCode))
						{
							await Task.Delay(RetryBackoff(attempt), cancellationToken).ConfigureAwait(false);
							continue;
						}

						return new ImageTaskSubmission
						{
							ErrorMessage = FormatError("submit", (int)response.StatusCode, payload),
						};
					}

					var root = JsonNode.Parse(payload) as JsonObject;
					if (ImageJson.ErrorMessage(root?["error"]) is { } error)
					{
						return new ImageTaskSubmission { ErrorMessage = error };
					}

					var taskId = ImageJson.String(root?["task_id"]) ?? ImageJson.String(root?["taskId"]);
					return string.IsNullOrWhiteSpace(taskId)
						? new ImageTaskSubmission { ErrorMessage = "OpenDesign did not return a task_id" }
						: new ImageTaskSubmission { TaskId = taskId, ApiKey = apiKey };
				}
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// 取消让网关统一转成 Aborted；这里不伪装成提交失败。
			throw;
		}
		catch (OperationCanceledException)
		{
			return new ImageTaskSubmission { ErrorMessage = "Image task submission timed out" };
		}
		catch (Exception exception)
		{
			return new ImageTaskSubmission { ErrorMessage = exception.Message };
		}
	}

	/// 参考图走三步：创建 upload、PUT 字节到预签名地址、commit。返回生成的 asset_id。
	/// PUT 不能带 Bearer；签名 URL 自带鉴权。
	private async Task<string> UploadImageAsync(
		Model model,
		string mediaBase,
		string apiKey,
		ImageContent image,
		ProviderRequestOptions options,
		CancellationToken cancellationToken)
	{
		if (!image.TryGetByteArray(out var bytes) || bytes.Length == 0)
		{
			throw new InvalidOperationException("OpenDesign reference image is empty or not valid base64");
		}

		var mimeType = image.MimeType is { Length: > 0 } mime &&
			mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
				? mime
				: "image/png";
		using var createRequest = ImageWire.CreateJsonRequest(
			mediaBase + "/media/uploads",
			apiKey,
			model,
			options,
			new JsonObject
			{
				["mime_type"] = mimeType,
				["size_bytes"] = bytes.Length,
			});
		using var createResponse = await SendAsync(createRequest, options, cancellationToken).ConfigureAwait(false);
		options.OnResponse?.Invoke(ProviderHttp.FromResponse(createResponse), model);
		var createPayload = await createResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		if (!createResponse.IsSuccessStatusCode)
		{
			throw new InvalidOperationException(FormatError("upload create", (int)createResponse.StatusCode, createPayload));
		}

		var createRoot = JsonNode.Parse(createPayload) as JsonObject;
		var assetId = ImageJson.String(createRoot?["asset_id"]) ?? ImageJson.String(createRoot?["assetId"]);
		var uploadUrl = ImageJson.String(createRoot?["upload_url"]) ?? ImageJson.String(createRoot?["uploadUrl"]);
		if (string.IsNullOrWhiteSpace(assetId) || string.IsNullOrWhiteSpace(uploadUrl))
		{
			throw new InvalidOperationException("OpenDesign upload did not return asset_id and upload_url");
		}

		using var putRequest = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
		{
			Content = new ByteArrayContent(bytes),
		};
		putRequest.Content.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
		putRequest.Headers.TryAddWithoutValidation("user-agent", SharedHttpClient.UserAgent);
		using var putResponse = await SendAsync(putRequest, options, cancellationToken).ConfigureAwait(false);
		options.OnResponse?.Invoke(ProviderHttp.FromResponse(putResponse), model);
		if (!putResponse.IsSuccessStatusCode)
		{
			var putPayload = await putResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
			throw new InvalidOperationException(FormatError("upload put", (int)putResponse.StatusCode, putPayload));
		}

		using var commitRequest = ImageWire.CreateJsonRequest(
			mediaBase + "/media/uploads/" + Uri.EscapeDataString(assetId) + "/commit",
			apiKey,
			model,
			options,
			new JsonObject());
		using var commitResponse = await SendAsync(commitRequest, options, cancellationToken).ConfigureAwait(false);
		options.OnResponse?.Invoke(ProviderHttp.FromResponse(commitResponse), model);
		var commitPayload = await commitResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		if (!commitResponse.IsSuccessStatusCode)
		{
			throw new InvalidOperationException(FormatError("upload commit", (int)commitResponse.StatusCode, commitPayload));
		}

		var commitRoot = JsonNode.Parse(commitPayload) as JsonObject;
		var status = ImageJson.String(commitRoot?["status"]);
		if (status is { Length: > 0 } && !string.Equals(status, "ready", StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException($"OpenDesign upload {assetId} is not ready (status: {status})");
		}

		return assetId;
	}

	public async Task<ImageTaskSnapshot> GetTaskAsync(
		Model model,
		ImageTaskSubmission submission,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default)
	{
		var taskId = submission.TaskId;
		var snapshot = new ImageTaskSnapshot { TaskId = taskId };
		try
		{
			// 正常路径复用提交时解析的 key；直接调用这个 provider 且没带 key 时才回退去读。
			var apiKey = submission.ApiKey;
			if (string.IsNullOrWhiteSpace(apiKey))
			{
				apiKey = await ProviderEnvironment.ResolveApiKeyAsync(model.Provider, new StreamOptions
				{
					ApiKey = options.ApiKey,
					Headers = options.Headers,
				}, cancellationToken).ConfigureAwait(false);
			}

			if (string.IsNullOrWhiteSpace(apiKey))
			{
				return snapshot with { State = ImageTaskState.Failed, ErrorMessage = $"No API key for provider: {model.Provider}" };
			}

			var mediaBase = MediaBase(model);
			using var httpRequest = new HttpRequestMessage(
				HttpMethod.Get,
				mediaBase + "/media/images/tasks/" + Uri.EscapeDataString(taskId));
			httpRequest.Headers.TryAddWithoutValidation("user-agent", SharedHttpClient.UserAgent);
			ImageJson.ApplyJsonRequestHeaders(httpRequest, apiKey, model, options);

			using var response = await SendAsync(httpRequest, options, cancellationToken).ConfigureAwait(false);
			options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);

			var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				// 5xx/429/408 只是这一轮没拿到；任务还在跑，交给网关按连续失败次数决定。
				return snapshot with
				{
					State = IsTransient(response.StatusCode) ? ImageTaskState.Running : ImageTaskState.Failed,
					ErrorMessage = FormatError("poll", (int)response.StatusCode, payload),
				};
			}

			var root = JsonNode.Parse(payload) as JsonObject;
			IReadOnlyList<ImageTaskAsset> assets = [];
			if (root?["assets"] is JsonArray assetNodes)
			{
				List<ImageTaskAsset> parsed = [with(capacity: assetNodes.Count)];
				foreach (var node in assetNodes)
				{
					if (node is not JsonObject asset ||
						ImageJson.String(asset["url"]) is not { Length: > 0 } url)
					{
						continue;
					}

					var kind = ImageJson.String(asset["kind"]);
					if (kind is { Length: > 0 } && !string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}

					parsed.Add(new ImageTaskAsset
					{
						Url = url,
						MimeType = ImageJson.String(asset["mime_type"]) ?? ImageJson.String(asset["mimeType"]) ?? "image/png",
						SizeBytes = Math.Max(ImageJson.Long(asset["size_bytes"]), ImageJson.Long(asset["sizeBytes"])),
					});
				}

				assets = parsed;
			}

			return snapshot with
			{
				State = ParseState(ImageJson.String(root?["status"])),
				ErrorMessage = ImageJson.ErrorMessage(root?["error"]) ?? ImageJson.String(root?["message"]),
				ResponseId = ImageJson.String(root?["request_id"]) ?? ImageJson.String(root?["requestId"]),
				Assets = assets,
				Usage = ImageJson.ParsePiUsage(root?["usage"], model),
			};
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// 取消让网关统一转成 Aborted；这里不伪装成任务失败。
			throw;
		}
		catch (OperationCanceledException)
		{
			// 单轮请求超时也先当作可重试；总超时由网关的 deadline 兜底。
			return snapshot with { State = ImageTaskState.Running, ErrorMessage = "Image task poll timed out" };
		}
		catch (Exception exception)
		{
			return snapshot with { State = ImageTaskState.Running, ErrorMessage = exception.Message };
		}
	}

	public async Task<ImageGenerationResult> DownloadTaskAsync(
		Model model,
		ImageTaskSnapshot task,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default)
	{
		var result = new ImageGenerationResult
		{
			Api = model.Api,
			Provider = model.Provider,
			Model = model.Id,
			Usage = task.Usage ?? new Usage(),
			ResponseId = task.ResponseId,
		};

		try
		{
			var asset = task.Assets.FirstOrDefault(static asset => !string.IsNullOrWhiteSpace(asset.Url));
			if (asset is null)
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = $"OpenDesign task {task.TaskId} succeeded without an image asset",
				};
			}

			for (var attempt = 0; ; attempt++)
			{
				HttpResponseMessage response;
				try
				{
					// 签名 URL 自带鉴权，附加 Bearer 会让 S3 校验失败。
					using var httpRequest = new HttpRequestMessage(HttpMethod.Get, asset.Url);
					httpRequest.Headers.TryAddWithoutValidation("user-agent", SharedHttpClient.UserAgent);
					response = await SendAsync(httpRequest, options, cancellationToken).ConfigureAwait(false);
				}
				catch (HttpRequestException) when (attempt < MaxDownloadAttempts - 1)
				{
					await Task.Delay(RetryBackoff(attempt), cancellationToken).ConfigureAwait(false);
					continue;
				}

				using (response)
				{
					options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);
					if (!response.IsSuccessStatusCode)
					{
						var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
						if (attempt < MaxDownloadAttempts - 1 && IsTransient(response.StatusCode))
						{
							await Task.Delay(RetryBackoff(attempt), cancellationToken).ConfigureAwait(false);
							continue;
						}

						return result with
						{
							StopReason = StopReason.Error,
							ErrorMessage = FormatError("download", (int)response.StatusCode, payload),
						};
					}

					var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
					if (bytes.Length == 0)
					{
						return result with
						{
							StopReason = StopReason.Error,
							ErrorMessage = $"OpenDesign task {task.TaskId} returned an empty image",
						};
					}

					// 下载得到的是新数组，直接交给字节背书的块，省掉一次 base64 编码；
					// codemode 落盘时会走 TryGetByteArray 直接拿字节。
					return result with
					{
						Output = [ImageContent.FromOwnedBytes(bytes, ImageMime(asset.MimeType, response))],
						StopReason = StopReason.Stop,
					};
				}
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return result with { StopReason = StopReason.Aborted, ErrorMessage = "Image task download was aborted" };
		}
		catch (OperationCanceledException)
		{
			return result with { StopReason = StopReason.Error, ErrorMessage = "Image task download timed out" };
		}
		catch (Exception exception)
		{
			return result with { StopReason = StopReason.Error, ErrorMessage = exception.Message };
		}
	}

	private static JsonObject BuildBody(
		Model model,
		string prompt,
		ImageGenerationRequest request,
		IReadOnlyList<string> assetIds)
	{
		var body = new JsonObject
		{
			["model"] = model.Id,
			["prompt"] = prompt,
		};

		if (assetIds.Count > 0)
		{
			var images = new JsonArray();
			foreach (var assetId in assetIds)
			{
				images.Add((JsonNode)JsonValue.Create(assetId)!);
			}

			body["images"] = images;
		}

		var output = new JsonObject();
		if (request.AspectRatio is { Length: > 0 } aspectRatio)
		{
			output["aspect_ratio"] = aspectRatio;
		}

		if (request.Size is { Length: > 0 } size)
		{
			output["resolution"] = size;
		}

		if (output.Count > 0)
		{
			body["output"] = output;
		}

		if (request.Background is { Length: > 0 } background)
		{
			body["background"] = background;
		}

		if (request.OutputFormat is { Length: > 0 } outputFormat)
		{
			body["output_format"] = outputFormat;
		}

		return body;
	}

	/// 把推理网关的 <c>.../v1</c> 换成媒体端点；媒体 API 不跟随版本段。
	private static string MediaBase(Model model)
	{
		var raw = ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl).Trim();
		if (raw.Length == 0)
		{
			throw new InvalidOperationException(
				$"OpenDesign image model {model.Id} needs a baseUrl such as https://amr-link.open-design.ai");
		}

		var uri = new Uri(raw, UriKind.Absolute);
		var path = uri.AbsolutePath.TrimEnd('/');
		if (path.EndsWith("/api/v1", StringComparison.Ordinal))
		{
			return $"{uri.Scheme}://{uri.Authority}{path}";
		}

		if (path.EndsWith("/v1", StringComparison.Ordinal))
		{
			var prefix = path[..^3].TrimEnd('/');
			return $"{uri.Scheme}://{uri.Authority}{prefix}/api/v1";
		}

		return $"{uri.Scheme}://{uri.Authority}/api/v1";
	}

	private static ImageTaskState ParseState(string? status) => status?.ToLowerInvariant() switch
	{
		"queued" => ImageTaskState.Queued,
		"running" or "processing" or "in_progress" => ImageTaskState.Running,
		"succeeded" or "success" or "completed" => ImageTaskState.Succeeded,
		"failed" or "error" => ImageTaskState.Failed,
		"cancelled" or "canceled" => ImageTaskState.Cancelled,
		// 未知状态继续轮询，交总超时兜底；直接判失败会让新状态立刻中断。
		_ => ImageTaskState.Running,
	};

	private static string ImageMime(string? assetMime, HttpResponseMessage response)
	{
		if (assetMime is { Length: > 0 } && assetMime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
		{
			return assetMime;
		}

		return response.Content.Headers.ContentType?.MediaType is { Length: > 0 } mediaType
			? mediaType
			: "image/png";
	}

	private async Task<HttpResponseMessage> SendAsync(
		HttpRequestMessage request,
		ProviderRequestOptions options,
		CancellationToken cancellationToken)
	{
		using var timeout = options.TimeoutMs is > 0
			? new CancellationTokenSource(TimeSpan.FromMilliseconds(options.TimeoutMs.Value))
			: null;
		using var linked = timeout is null
			? null
			: CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
		return await _http.SendAsync(
			request,
			HttpCompletionOption.ResponseHeadersRead,
			linked?.Token ?? cancellationToken).ConfigureAwait(false);
	}

	private static bool IsTransient(HttpStatusCode status)
	{
		var code = (int)status;
		return code is 408 or 425 or 429 || code >= 500;
	}

	private static TimeSpan RetryBackoff(int attempt) =>
		TimeSpan.FromMilliseconds(200 * (attempt + 1));

	private static string FormatError(string stage, int status, string payload)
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
				return $"OpenDesign {stage} failed ({status}): {message}{(code is { Length: > 0 } ? $" ({code})" : string.Empty)}";
			}
		}
		catch (System.Text.Json.JsonException)
		{
			// 网关可能返回 HTML 错误页，走下面的截断正文。
		}

		return $"OpenDesign {stage} failed ({status}): {payload.Trim()}";
	}
}
