using System.Text.Json.Nodes;

namespace PiWeft.Ai;

public sealed record ImageGenerationRequest
{
	public IReadOnlyList<ContentBlock> Input { get; init; } = [];

	/// 供应商原样收下的宽高比，如 <c>16:9</c>；取值取决于模型。
	public string? AspectRatio { get; init; }

	/// 分辨率档位，如 <c>1K</c> / <c>2K</c>；供应商原样收下。
	public string? Size { get; init; }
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

public sealed class ImagesGateway
{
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

		return provider.GenerateAsync(model, request, options ?? new ProviderRequestOptions(), cancellationToken);
	}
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
