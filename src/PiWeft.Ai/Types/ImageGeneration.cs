using System.Text.Json.Nodes;

namespace PiWeft.Ai;

public sealed record ImageGenerationRequest
{
	public IReadOnlyList<ContentBlock> Input { get; init; } = [];

	/// 供应商原样收下的宽高比，如 <c>16:9</c>；取值取决于模型。
	public string? AspectRatio { get; init; }

	/// 分辨率档位，如 <c>1K</c> / <c>2K</c>；供应商原样收下。
	public string? Size { get; init; }

	/// 背景模式，如 <c>transparent</c>；由供应商原样收下，不支持的模型会拒绝。
	public string? Background { get; init; }

	/// 输出格式，如 <c>png</c> / <c>jpeg</c> / <c>svg</c>；由供应商原样收下。
	public string? OutputFormat { get; init; }

	/// 任务式供应商的总等待上限（毫秒）；<=0 用 <see cref="ImagesGateway.DefaultTaskTimeoutMs"/>。
	public int TaskTimeoutMs { get; init; }

	/// 任务式供应商的轮询间隔（毫秒）；<=0 用 <see cref="ImagesGateway.DefaultTaskPollIntervalMs"/>。
	public int TaskPollIntervalMs { get; init; }
}

public sealed record ImageGenerationResult
{
	public string Api { get; init; } = string.Empty;

	public string Provider { get; init; } = string.Empty;

	public string Model { get; init; } = string.Empty;

	public IReadOnlyList<ContentBlock> Output { get; init; } = [];

	public Usage Usage { get; init; } = new();

	public StopReason StopReason { get; init; } = StopReason.Stop;

	public string? ErrorMessage { get; init; }

	public string? ResponseId { get; init; }

	public long Timestamp { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public interface IImageApiProvider
{
	string Api { get; }

	Task<ImageGenerationResult> GenerateAsync(
		Model model,
		ImageGenerationRequest request,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default);
}

/// 任务式图像供应商的状态。
public enum ImageTaskState
{
	Queued,
	Running,
	Succeeded,
	Failed,
	Cancelled,
}

/// 任务产物：签名下载地址与元数据。
public sealed record ImageTaskAsset
{
	public string Url { get; init; } = string.Empty;

	public string MimeType { get; init; } = "image/png";

	public long SizeBytes { get; init; }
}

/// 一次任务查询的结果。
public sealed record ImageTaskSnapshot
{
	public string TaskId { get; init; } = string.Empty;

	public ImageTaskState State { get; init; }

	public string? ErrorMessage { get; init; }

	public string? ResponseId { get; init; }

	public IReadOnlyList<ImageTaskAsset> Assets { get; init; } = [];

	public Usage? Usage { get; init; }
}

/// 提交结果：task id 或错误。
public sealed record ImageTaskSubmission
{
	public string TaskId { get; init; } = string.Empty;

	public string? ErrorMessage { get; init; }

	public bool Ok => TaskId.Length > 0 && ErrorMessage is null;

	/// 提交时已解析的凭据。轮询复用同一份，避免每秒重读 auth.json 或重复执行命令型凭据。
	/// 只在程序集内可见，不随记录打印或序列化。
	internal string? ApiKey { get; init; }
}

/// 提交、查询、下载分开的供应商；等待与轮询由网关负责。
public interface IImageTaskApiProvider : IImageApiProvider
{
	Task<ImageTaskSubmission> SubmitTaskAsync(
		Model model,
		ImageGenerationRequest request,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default);

	Task<ImageTaskSnapshot> GetTaskAsync(
		Model model,
		ImageTaskSubmission submission,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default);

	Task<ImageGenerationResult> DownloadTaskAsync(
		Model model,
		ImageTaskSnapshot task,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default);
}

public sealed class ImagesGateway
{
	/// 任务式供应商的默认总等待上限：生成常以分钟计。
	public const int DefaultTaskTimeoutMs = 600_000;

	/// 任务式供应商的默认轮询间隔。
	public const int DefaultTaskPollIntervalMs = 1_000;

	/// 连续这么多次轮询报错后才判失败；单次 5xx/429/超时不该终结一个仍在跑的任务。
	public const int MaxConsecutivePollFailures = 5;

	private readonly Dictionary<string, IImageApiProvider> _providers = new(StringComparer.Ordinal);

	public void Register(IImageApiProvider provider)
	{
		ArgumentNullException.ThrowIfNull(provider);
		_providers[provider.Api] = provider;
	}

	public Task<ImageGenerationResult> GenerateAsync(
		Model model,
		ImageGenerationRequest request,
		ProviderRequestOptions? options = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(model);
		if (!_providers.TryGetValue(model.Api, out var provider))
		{
			return Task.FromResult(new ImageGenerationResult
			{
				Api = model.Api,
				Provider = model.Provider,
				Model = model.Id,
				StopReason = StopReason.Error,
				ErrorMessage = $"No image provider registered for api: {model.Api}",
			});
		}

		var resolved = options ?? new ProviderRequestOptions();
		return provider is IImageTaskApiProvider taskProvider
			? RunTaskAsync(taskProvider, model, request, resolved, cancellationToken)
			: provider.GenerateAsync(model, request, resolved, cancellationToken);
	}

	/// 任务式供应商的公共流程：提交，反复查询，成功后下载。
	/// provider 自己的 <c>GenerateAsync</c> 也调用这里，直接调用 provider 与走网关的行为一致。
	public static async Task<ImageGenerationResult> RunTaskAsync(
		IImageTaskApiProvider provider,
		Model model,
		ImageGenerationRequest request,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default)
	{
		var timeoutMs = request.TaskTimeoutMs > 0 ? request.TaskTimeoutMs : DefaultTaskTimeoutMs;
		var pollIntervalMs = request.TaskPollIntervalMs > 0 ? request.TaskPollIntervalMs : DefaultTaskPollIntervalMs;
		var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);

		try
		{
			var submission = await provider.SubmitTaskAsync(model, request, options, cancellationToken).ConfigureAwait(false);
			if (!submission.Ok)
			{
				return Failed(model, submission.ErrorMessage ?? "Image task submission failed");
			}

			var consecutiveFailures = 0;
			// 间隔不能超过总超时，否则第一次等待就可能睡过 deadline。
			var timerIntervalMs = Math.Min(pollIntervalMs, Math.Max(1, timeoutMs));
			using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(timerIntervalMs));
			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var snapshot = await provider.GetTaskAsync(model, submission, options, cancellationToken).ConfigureAwait(false);
				switch (snapshot.State)
				{
					case ImageTaskState.Succeeded:
						return await provider.DownloadTaskAsync(model, snapshot, options, cancellationToken).ConfigureAwait(false);
					case ImageTaskState.Failed:
					case ImageTaskState.Cancelled:
						return Failed(
							model,
							snapshot.ErrorMessage ?? $"Image task {snapshot.TaskId} {snapshot.State.ToString().ToLowerInvariant()}");
					default:
						if (snapshot.ErrorMessage is { Length: > 0 })
						{
							consecutiveFailures++;
							if (consecutiveFailures >= MaxConsecutivePollFailures)
							{
								return Failed(model, snapshot.ErrorMessage);
							}
						}
						else
						{
							consecutiveFailures = 0;
						}

						break;
				}

				if (DateTimeOffset.UtcNow >= deadline)
				{
					return Failed(model, $"Image task {submission.TaskId} timed out after {timeoutMs} ms");
				}

				if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
				{
					return Failed(model, "Image task polling stopped");
				}
			}
		}
		catch (OperationCanceledException)
		{
			return new ImageGenerationResult
			{
				Api = model.Api,
				Provider = model.Provider,
				Model = model.Id,
				StopReason = StopReason.Aborted,
				ErrorMessage = "Image task was aborted",
			};
		}
	}

	private static ImageGenerationResult Failed(Model model, string message) => new()
	{
		Api = model.Api,
		Provider = model.Provider,
		Model = model.Id,
		StopReason = StopReason.Error,
		ErrorMessage = message,
	};
}

internal static class ImageJson
{
	public static string? String(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

	public static long Long(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;

	public static string? ImageDataUrl(JsonNode? image)
	{
		var url = String(image) ?? String(image?["image_url"]) ?? String(image?["image_url"]?["url"]);
		if (url is null || !url.StartsWith("data:", StringComparison.Ordinal))
		{
			return null;
		}

		var comma = url.IndexOf(',');
		return comma > 0 ? url[(comma + 1)..] : null;
	}

	public static string? ImageMimeType(JsonNode? image)
	{
		var url = String(image) ?? String(image?["image_url"]) ?? String(image?["image_url"]?["url"]);
		if (url is null || !url.StartsWith("data:", StringComparison.Ordinal))
		{
			return null;
		}

		var semicolon = url.IndexOf(';', StringComparison.Ordinal);
		return semicolon > 5 ? url[5..semicolon] : null;
	}

	/// <summary>OpenRouter 风格的错误体：<c>{"message":"..."}</c> 或 <c>{"code":...}</c>。</summary>
	public static string? ErrorMessage(JsonNode? error) =>
		String(error?["message"])?.Trim() is { Length: > 0 } message
			? message
			: String(error?["code"])?.Trim() is { Length: > 0 } code
				? $"Provider error ({code})"
				: null;

	/// <summary>
	/// 用量：prompt/completion 与缓存字段按 pi 的口径拆开。
	/// <paramref name="allowDirectCost"/> 对应 POST /images 可能直接给 <c>usage.cost</c> 的情形。
	/// </summary>
	public static Usage ParseUsage(JsonNode? raw, Model model, bool allowDirectCost = false)
	{
		var prompt = Long(raw?["prompt_tokens"]);
		var completion = Long(raw?["completion_tokens"]);
		var cacheWrite = Long(raw?["prompt_tokens_details"]?["cache_write_tokens"]);
		var cached = Long(raw?["prompt_tokens_details"]?["cached_tokens"]);
		var cacheRead = Math.Max(0, cached - cacheWrite);
		var input = prompt > 0 ? Math.Max(0, prompt - cacheRead - cacheWrite) : 0;
		var usage = CostCalculator.Calculate(model, new Usage
		{
			Input = input,
			Output = completion,
			CacheRead = cacheRead,
			CacheWrite = cacheWrite,
			TotalTokens = Math.Max(0, prompt) + Math.Max(0, completion),
		});

		if (allowDirectCost && raw?["is_byok"] is null && raw?["cost"] is JsonValue cost &&
			cost.TryGetValue<double>(out var total) && total >= 0)
		{
			// 没有 is_byok 时直接报的是总价，不做逐项拆分。
			usage = usage with { Cost = usage.Cost with { Total = total } };
		}

		return usage;
	}

	/// <summary>
	/// <c>pi-image</c> / <c>pi-decision</c> 的用量：<c>input</c>/<c>output</c>/<c>cacheRead</c>/<c>cacheWrite</c>/<c>totalTokens</c>，
	/// 有后端报价时信任 <c>cost</c>，否则按目录价计算。与 OpenRouter 的 <c>prompt/completion</c> 口径不同。
	/// </summary>
	public static Usage? ParsePiUsage(JsonNode? raw, Model model)
	{
		if (raw is not JsonObject value)
		{
			return null;
		}

		var hasTokens = value["input"] is JsonValue || value["output"] is JsonValue;
		var costNode = value["cost"] as JsonObject;
		var hasProviderCost = false;
		double providerTotal = 0;
		if (costNode?["total"] is JsonValue totalValue &&
			totalValue.TryGetValue<double>(out var reportedCost) && reportedCost >= 0)
		{
			hasProviderCost = true;
			providerTotal = reportedCost;
		}
		if (!hasTokens && !hasProviderCost)
		{
			return null;
		}

		var input = NonNegative(value["input"]);
		var output = NonNegative(value["output"]);
		var cacheRead = NonNegative(value["cacheRead"]);
		var cacheWrite = NonNegative(value["cacheWrite"]);
		var totalTokens = value["totalTokens"] is JsonValue totalNode &&
			totalNode.TryGetValue<double>(out var reportedTotal) && reportedTotal >= 0
				? (long)reportedTotal
				: input + output + cacheRead + cacheWrite;

		var usage = new Usage
		{
			Input = input,
			Output = output,
			CacheRead = cacheRead,
			CacheWrite = cacheWrite,
			TotalTokens = totalTokens,
		};

		if (!hasProviderCost)
		{
			return CostCalculator.Calculate(model, usage);
		}

		return usage with
		{
			Cost = new UsageCost
			{
				Input = NonNegative(costNode?["input"]),
				Output = NonNegative(costNode?["output"]),
				CacheRead = NonNegative(costNode?["cacheRead"]),
				CacheWrite = NonNegative(costNode?["cacheWrite"]),
				Total = providerTotal,
			},
		};
	}

	private static long NonNegative(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<double>(out var number) && number > 0
			? (long)number
			: 0;

	public static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
	{
		foreach (var (name, value) in headers ?? new Dictionary<string, string>())
		{
			request.Headers.TryAddWithoutValidation(name, value);
		}
	}

	public static void ApplyNullableHeaders(
		HttpRequestMessage request,
		IReadOnlyDictionary<string, string?>? headers)
	{
		foreach (var (name, value) in headers ?? new Dictionary<string, string?>())
		{
			if (value is null)
			{
				request.Headers.Remove(name);
			}
			else
			{
				request.Headers.TryAddWithoutValidation(name, value);
			}
		}
	}

	/// <summary>构造 OpenAI 兼容 JSON 请求头：bearer、accept、user-agent、模型头与会话头。</summary>
	public static void ApplyJsonRequestHeaders(
		HttpRequestMessage request,
		string apiKey,
		Model model,
		ProviderRequestOptions options)
	{
		request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
		request.Headers.TryAddWithoutValidation("accept", "application/json");
		ApplyHeaders(request, model.Headers);
		ApplyNullableHeaders(request, options.Headers);
	}
}
