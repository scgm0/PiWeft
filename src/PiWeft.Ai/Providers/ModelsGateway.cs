using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Json;

namespace PiWeft.Ai.Providers;

internal static class JsonPayload
{
	private static readonly JsonWriterOptions WriterOptions = new()
	{
		Indented = false,
		SkipValidation = true,

		// 与 JS 的 JSON.stringify 保持一致：请求体不做 HTML 相关转义。
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	public static ReadOnlyMemory<byte> Write(Action<Utf8JsonWriter> write, int estimatedBytes = 4096)
	{
		// 请求里带图时体积以 base64 为主，按预估分配能省掉十来次翻倍扩容。
		var buffer = new ArrayBufferWriter<byte>(estimatedBytes > 4096 ? estimatedBytes : 4096);
		using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
		{
			write(writer);
			writer.Flush();
		}

		// 直接交出缓冲切片：ToArray 会为每个请求再复制一份整块请求体（长会话是几十 MB）。
		return buffer.WrittenMemory;
	}

	public static ReadOnlyMemory<byte> WriteNode(JsonNode node, int estimatedBytes = 4096) =>
		Write(writer => node.WriteTo(writer, PiJson.NodeOptions), estimatedBytes);

	/// <summary>把节点写为 JSON 请求体；未指定估算时按节点内容估算容量，避免大 base64 反复扩容。</summary>
	public static ReadOnlyMemoryContent NodeContent(JsonNode node, int estimatedBytes = 0)
	{
		var content = new ReadOnlyMemoryContent(WriteNode(node, estimatedBytes > 0 ? estimatedBytes : EstimateNodeBytes(node)));
		content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
		return content;
	}

	private static int EstimateNodeBytes(JsonNode? node)
	{
		long total = 16;
		Estimate(node, ref total);
		return total > int.MaxValue ? int.MaxValue : (int)total;
	}

	private static void Estimate(JsonNode? node, ref long total)
	{
		switch (node)
		{
			case null:
				total += 4;
				break;
			case JsonObject obj:
				total += 2;
				foreach (var pair in obj)
				{
					total += pair.Key.Length + 4;
					Estimate(pair.Value, ref total);
				}
				break;
			case JsonArray array:
				total += 2;
				foreach (var item in array)
				{
					total += 1;
					Estimate(item, ref total);
				}
				break;
			case JsonValue value:
				if (value.GetValueKind() == JsonValueKind.String)
				{
					total += value.GetValue<string>().Length + 2L;
				}
				else
				{
					total += 24;
				}
				break;
			default:
				total += 64;
				break;
		}
	}
}

public interface IApiProvider
{
	string Api { get; }

	AssistantMessageEventStream Stream(Model model, Context context, StreamOptions options);
}

public sealed class ModelsGateway
{
	private readonly Dictionary<string, IApiProvider> _providers = new(StringComparer.Ordinal);

	public ModelsGateway(ModelRegistry registry)
	{
		Registry = registry;
	}

	public ModelRegistry Registry { get; }

	public void Register(IApiProvider provider)
	{
		ArgumentNullException.ThrowIfNull(provider);
		_providers[provider.Api] = provider;
	}

	public bool TryGetProvider(string api, [NotNullWhen(true)] out IApiProvider? provider) =>
		_providers.TryGetValue(api, out provider);

	public IApiProvider GetProvider(string api) =>
		_providers.TryGetValue(api, out var provider)
			? provider
			: throw new InvalidOperationException($"no provider registered for api '{api}'");

	public AssistantMessageEventStream Stream(string modelId, Context context, StreamOptions? options = null)
	{
		var model = Registry.Resolve(modelId)
			?? throw new InvalidOperationException($"unknown model '{modelId}'");

		return Stream(model, context, options);
	}

	public AssistantMessageEventStream Stream(Model model, Context context, StreamOptions? options = null) =>
		GetProvider(model.Api).Stream(model, context, options ?? new StreamOptions());
}
