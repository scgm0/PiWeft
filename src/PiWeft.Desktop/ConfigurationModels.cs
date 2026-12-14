using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers;
using PiWeft.Ai.Providers.OpenDesign;
using PiWeft.Cli;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.Desktop;

public static class ConfigurationModels
{
	public static void ValidateId(string id)
	{
		if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl)) throw new ArgumentException(Strings.ConfigNameRequired);
	}

	public static JsonObject UpsertProvider(JsonObject source, string? oldName, string name, string baseUrl, string api, string? key)
	{
		ValidateId(name);
		// 旧配置里的 api 可能已不在当前列表；只要没改动就允许原样保存，避免编辑别的字段时被拒。
		var existingApi = oldName is not null ? Text(source["providers"]?[oldName], "api") : null;
		if (!CliEnvironment.SupportsProviderApi(api) && !string.Equals(api, existingApi, StringComparison.Ordinal))
		{
			throw new ArgumentException(Strings.ConfigUnsupportedApi);
		}

		if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
			throw new ArgumentException(Strings.ConfigUrlRequired);
		var root = source.DeepClone().AsObject();
		var providers = root["providers"] as JsonObject ?? new JsonObject();
		if (root["providers"] is null) root["providers"] = providers;
		if (oldName != name && providers.ContainsKey(name)) throw new ArgumentException(Strings.ConfigNameExists);
		var provider = oldName is not null && providers[oldName] is JsonObject existing ? existing.DeepClone().AsObject() : new JsonObject();
		provider["baseUrl"] = baseUrl.Trim();
		provider["api"] = api;
		if (!string.IsNullOrEmpty(key)) provider["apiKey"] = key;
		provider["models"] ??= new JsonArray();
		if (oldName is not null && oldName != name) providers.Remove(oldName);
		providers[name] = provider;
		return root;
	}

	/// <summary>新增或替换供应商下的一个模型条目；未识别的字段原样保留。</summary>
	public static JsonObject UpsertModel(JsonObject source, string provider, int? index, string id, string name, int context, int maxTokens, bool reasoning, bool image, ModelCostValues? cost = null, string? api = null, IReadOnlyDictionary<string, string?>? thinkingLevelMap = null)
	{
		ValidateId(id);
		if (context <= 0 || maxTokens <= 0 || maxTokens > context) throw new ArgumentException(Strings.ConfigPositiveNumber);
		var root = source.DeepClone().AsObject();
		var entry = root["providers"]?[provider] as JsonObject ?? throw new ArgumentException(Strings.ConfigNameRequired);
		var models = entry["models"] as JsonArray ?? new JsonArray();
		if (entry["models"] is null) entry["models"] = models;
		if (index is { } at && (at < 0 || at >= models.Count)) throw new ArgumentException(Strings.ConfigModelIdRequired);
		if (models.Where((_, at) => at != index).Any(model => Text(model, "id") == id)) throw new ArgumentException(Strings.ConfigNameExists);
		var model = index is { } position && models[position] is JsonObject existing ? existing.DeepClone().AsObject() : new JsonObject();
		model["id"] = id.Trim();
		model["name"] = string.IsNullOrWhiteSpace(name) ? id.Trim() : name.Trim();
		// 空值删键即继承供应商的 api；写空串会让 ModelsFileLoader 当成显式空协议。
		if (string.IsNullOrWhiteSpace(api)) model.Remove("api");
		else model["api"] = api.Trim();
		model["contextWindow"] = context;
		model["maxTokens"] = maxTokens;
		model["reasoning"] = reasoning;
		model["input"] = image ? new JsonArray("text", "image") : new JsonArray("text");
		// 只改本版认识的档位；未知键（未来版 pi 新增的档位）原样留着，整块重建会静默丢数据。
		// 传 null 表示表单没提供映射，与 cost 一样保留已有值；传空映射才清掉已知档位。
		if (thinkingLevelMap is not null)
		{
			var merged = model["thinkingLevelMap"] as JsonObject ?? new JsonObject();
			foreach (var level in ThinkingLevels.Model)
			{
				if (thinkingLevelMap.TryGetValue(level, out var wire))
				{
					merged[level] = wire is null ? null : JsonValue.Create(wire);
				}
				else
				{
					merged.Remove(level);
				}
			}

			if (merged.Count > 0) model["thinkingLevelMap"] = merged;
			else model.Remove("thinkingLevelMap");
		}
		// 供应商协议本身只做图像时，手工新增的模型也必须是 image，否则会落成聊天模型。
		if (Text(entry, "api") is OpenDesignImagesProvider.ApiId)
		{
			model["type"] = "image";
		}
		if (cost is { } values)
		{
			if (!IsValidCost(values))
			{
				throw new ArgumentException(Strings.ConfigCostInvalid);
			}

			// 只有表单确实提供了价格才写入，避免把已有 cost 覆盖成 0。
			model["cost"] = new JsonObject
			{
				["input"] = values.Input,
				["output"] = values.Output,
				["cacheRead"] = values.CacheRead,
				["cacheWrite"] = values.CacheWrite,
			};
		}

		if (index is { } replace) models[replace] = model;
		else models.Add((JsonNode)model);
		return root;
	}

	/// 把远程目录合并进供应商：已存在的 id 跳过，新条目带上端点实报的参数；
	/// 缺失的容量用保守默认值，用户可在表单里继续修改。返回新对象与新增数量。
	/// <paramref name="imageInput"/> 里的 id 按图片输入写入：端点只报文本、用户勾选了目录能力时用它盖过去。
	public static (JsonObject Root, int Added) AddMissingModels(
		JsonObject source,
		string provider,
		IReadOnlyList<RemoteModelInfo> models,
		int contextWindow = 128000,
		int maxTokens = 8192,
		IReadOnlySet<string>? imageInput = null)
	{
		ValidateId(provider);
		var root = source.DeepClone().AsObject();
		var entry = root["providers"]?[provider] as JsonObject ?? throw new ArgumentException(Strings.ConfigNameRequired);

		var nodes = new List<JsonNode?>(entry["models"] is JsonArray existing ? existing.Count : 0);
		var known = new HashSet<string>(StringComparer.Ordinal);
		if (entry["models"] is JsonArray current)
		{
			foreach (var model in current)
			{
				nodes.Add(model?.DeepClone());
				if (Text(model, "id") is { Length: > 0 } id)
				{
					known.Add(id);
				}
			}
		}

		var added = 0;
		foreach (var model in models)
		{
			if (model.Id.Length == 0 || !known.Add(model.Id))
			{
				continue;
			}

			var context = model.ContextWindow is > 0 ? model.ContextWindow.Value : contextWindow;
			var output = model.MaxTokens is > 0 ? model.MaxTokens.Value : maxTokens;
			if (output > context)
			{
				output = context;
			}

			var input = InputsFor(model, imageInput);
			var node = new JsonObject
			{
				["id"] = model.Id,
				["name"] = string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name.Trim(),
				["contextWindow"] = context,
				["maxTokens"] = output,
				["reasoning"] = model.Reasoning ?? false,
				["input"] = new JsonArray([.. input.Select(static value => (JsonNode?)JsonValue.Create(value))]),
			};
			if (!string.IsNullOrWhiteSpace(model.Api))
			{
				node["api"] = model.Api.Trim();
			}
			if (model.Type is ModelType.Image or ModelType.Classifier)
			{
				node["type"] = model.Type == ModelType.Image ? "image" : "classifier";
			}
			if (model.ThinkingLevelMap is { Count: > 0 } thinking)
			{
				node["thinkingLevelMap"] = new JsonObject(thinking.Select(static pair =>
					new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value is null ? null : JsonValue.Create(pair.Value))));
			}

			nodes.Add(node);
			added++;
		}

		entry["models"] = new JsonArray([.. nodes]);
		return (root, added);
	}

	// 端点声明的输入模态优先；只有用户勾选了「这条其实能读图」才补 image，且只增不减。
	private static IReadOnlyList<string> InputsFor(RemoteModelInfo model, IReadOnlySet<string>? imageInput)
	{
		IReadOnlyList<string> input = model.Input is { Count: > 0 } declared ? declared : ["text"];
		return imageInput?.Contains(model.Id) == true && !input.Contains("image", StringComparer.Ordinal)
			? ["text", "image"]
			: input;
	}

	/// 用内置目录补端点没声明的能力。OpenAI 官方 <c>/models</c> 只有 id，Anthropic/Mistral
	/// 的兼容网关也可能不返回 capabilities；不补的话，已知的视觉/图像/推理模型会被写成
	/// text-only。只填端点缺的字段，端点实报值优先。
	public static IReadOnlyList<RemoteModelInfo> EnrichRemoteModels(
		IReadOnlyList<Model> known,
		string provider,
		IReadOnlyList<RemoteModelInfo> fetched)
	{
		if (known.Count == 0 || fetched.Count == 0)
		{
			return fetched;
		}

		var enriched = new List<RemoteModelInfo>(fetched.Count);
		foreach (var model in fetched)
		{
			var match = FindKnownModel(known, provider, model.Id);
			if (match is null)
			{
				enriched.Add(model);
				continue;
			}

			var input = model.Input;
			if (input is null && match.SupportsImages)
			{
				input = ["text", "image"];
			}

			var type = model.Type;
			if (type is null && match.Type is ModelType.Image or ModelType.Classifier)
			{
				type = match.Type;
			}

			var thinking = model.ThinkingLevelMap;
			if (thinking is null && match.ThinkingLevelMap is { Count: > 0 } map)
			{
				thinking = new Dictionary<string, string?>(map, StringComparer.Ordinal);
			}

			// api 只在同一 provider 下补：不同 provider 的同名 id 可能走完全不同的协议。
			var api = model.Api;
			if (api is null && string.Equals(match.Provider, provider, StringComparison.Ordinal) && match.Api is { Length: > 0 })
			{
				api = match.Api;
			}

			var context = model.ContextWindow ?? (match.ContextWindow > 0 ? match.ContextWindow : null);
			var max = model.MaxTokens ?? (match.MaxTokens > 0 ? match.MaxTokens : null);
			if (max is { } output && context is { } window && output > window)
			{
				max = window;
			}

			enriched.Add(model with
			{
				Api = api,
				Input = input,
				Type = type,
				Reasoning = model.Reasoning ?? (match.Reasoning ? true : null),
				ThinkingLevelMap = thinking,
				ContextWindow = context,
				MaxTokens = max,
			});
		}

		return enriched;
	}

	private static Model? FindKnownModel(IReadOnlyList<Model> known, string provider, string id)
	{
		Model? fallback = null;
		foreach (var model in known)
		{
			if (!string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (string.Equals(model.Provider, provider, StringComparison.Ordinal))
			{
				return model;
			}

			fallback ??= model;
		}

		return fallback;
	}

	/// 拉取结果里「配置缺图片输入」的条目，等用户逐条勾选后才写回。
	/// 网关的 <c>/models</c> 元数据会滞后于实际上线的能力：实测 OpenDesign 把 minimax-m4 报成
	/// <c>["text"]</c>，而同一网关直接收图片请求能正确读图。这类差异不自动改配置——
	/// 目录也可能过时，写错了会让真的 text-only 模型被当成视觉模型。
	public static IReadOnlyList<RemoteInputSuggestion> InputSuggestions(
		JsonObject source,
		string provider,
		IReadOnlyList<Model> known,
		IReadOnlyList<RemoteModelInfo> fetched)
	{
		var configured = new Dictionary<string, bool>(StringComparer.Ordinal);
		if (source["providers"]?[provider]?["models"] is JsonArray models)
		{
			foreach (var node in models.OfType<JsonObject>())
			{
				if (Text(node, "id") is { Length: > 0 } id)
				{
					configured[id] = HasImageInput(node["input"]);
				}
			}
		}

		var suggestions = new List<RemoteInputSuggestion>();
		foreach (var model in fetched)
		{
			// 图像生成与分类模型不吃图片输入，不参与这条建议。
			if (model.Id.Length == 0 || model.Type is ModelType.Image or ModelType.Classifier)
			{
				continue;
			}

			var declared = model.Input?.Contains("image", StringComparer.Ordinal) == true;
			var isConfigured = configured.TryGetValue(model.Id, out var configuredImage);
			if (isConfigured && configuredImage)
			{
				continue;
			}

			// 新条目按端点声明建，端点已经报了图片就不需要建议。
			if (!isConfigured && declared)
			{
				continue;
			}

			var reason = declared
				? RemoteInputSuggestionSource.Endpoint
				: CatalogSupportsImages(known, provider, model.Id)
					? RemoteInputSuggestionSource.Catalog
					: (RemoteInputSuggestionSource?)null;
			if (reason is null)
			{
				continue;
			}

			suggestions.Add(new RemoteInputSuggestion(model.Id, model.Name ?? model.Id, reason.Value));
		}

		return suggestions;
	}

	// 只有当别的供应商持同一 id 且能读图时才算数。本供应商的条目是待修正的那份配置，
	// 模型目录把 models.json 也烘进来了，拿它当依据会得出「配置自己说自己不支持图片」。
	private static bool CatalogSupportsImages(IReadOnlyList<Model> known, string provider, string id)
	{
		foreach (var model in known)
		{
			if (!string.Equals(model.Provider, provider, StringComparison.Ordinal) &&
				string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase) &&
				// 生成/分类模型也常声明 text+image 输入，但它们不吃参考图之外的图片输入。
				model.Type is not (ModelType.Image or ModelType.Classifier) &&
				model.SupportsImages)
			{
				return true;
			}
		}

		return false;
	}

	/// 给已配置的模型补图片输入。只增不减：已有 image 的条目不动，也不把 image 降回 text。
	public static (JsonObject Root, int Updated) AddImageInput(JsonObject source, string provider, IReadOnlySet<string> ids)
	{
		ValidateId(provider);
		if (ids.Count == 0 || source["providers"]?[provider]?["models"] is not JsonArray models)
		{
			return (source, 0);
		}

		var updated = 0;
		foreach (var node in models.OfType<JsonObject>())
		{
			if (Text(node, "id") is { Length: > 0 } id && ids.Contains(id) && !HasImageInput(node["input"]))
			{
				updated++;
			}
		}

		if (updated == 0)
		{
			return (source, 0);
		}

		var root = source.DeepClone().AsObject();
		foreach (var node in root["providers"]![provider]!["models"]!.AsArray().OfType<JsonObject>())
		{
			if (Text(node, "id") is { Length: > 0 } id && ids.Contains(id) && !HasImageInput(node["input"]))
			{
				node["input"] = new JsonArray("text", "image");
			}
		}

		return (root, updated);
	}

	private static bool HasImageInput(JsonNode? node) =>
		node is JsonArray array && array.Any(static item =>
			item is JsonValue value && value.TryGetValue<string>(out var text) && text == "image");

	/// 修正旧版本拉取留下的缺省类型：端点已声明为图像模型、配置里没有 type 的条目补上 image。
	/// 只动没有 type 的旧条目；用户显式写成 chat/classifier 的不覆盖。
	public static (JsonObject Root, int Repaired) RepairFetchedImageModels(
		JsonObject source,
		string provider,
		IReadOnlyList<RemoteModelInfo> fetched)
	{
		ValidateId(provider);
		var root = source.DeepClone().AsObject();
		if (root["providers"]?[provider]?["models"] is not JsonArray models)
		{
			return (root, 0);
		}

		var byId = new Dictionary<string, RemoteModelInfo>(StringComparer.Ordinal);
		foreach (var model in fetched)
		{
			if (model.Type == ModelType.Image && model.Id.Length > 0)
			{
				byId[model.Id] = model;
			}
		}

		var repaired = 0;
		foreach (var node in models.OfType<JsonObject>())
		{
			var id = Text(node, "id");
			if (id is null || !byId.TryGetValue(id, out var fetchedModel)) continue;
			// 有字符串 type 就视为用户/新版配置：显式 chat/classifier 不碰；
			// 显式 image 仍要补 api/input，这类条目是上一版拉取留下的。
			var declared = node["type"] is JsonValue existing && existing.TryGetValue<string>(out var text) && text.Length > 0
				? text
				: null;
			if (declared is not null && !string.Equals(declared, "image", StringComparison.Ordinal))
			{
				continue;
			}

			if (declared is null)
			{
				node["type"] = "image";
				repaired++;
			}

			// 旧条目也可能没有模型级 api，继续继承 provider 的聊天协议；端点/目录能确定时补上。
			if (fetchedModel.Api is { Length: > 0 } api && string.IsNullOrWhiteSpace(Text(node, "api")))
			{
				node["api"] = api;
			}
			// 旧条目默认只写了 text；端点声明了图片输入时一并补上，否则图像生成收不到参考图。
			if (fetchedModel.Input is { Count: > 0 } input && IsLegacyTextInput(node["input"]))
			{
				node["input"] = new JsonArray([.. input.Select(static value => (JsonNode?)JsonValue.Create(value))]);
			}
		}

		return (root, repaired);
	}

	private static bool IsLegacyTextInput(JsonNode? node) =>
		node is null || (node is JsonArray array && array.Count == 1 &&
		array[0] is JsonValue value && value.TryGetValue<string>(out var text) && text == "text");

	/// 读取供应商的 <c>headers</c> 并展开 <c>${VAR}</c> 与 <c>!command</c>；只在请求里用，不回写配置。
	public static IReadOnlyDictionary<string, string>? ProviderHeaders(JsonObject provider)
	{
		if (provider["headers"] is not JsonObject headers)
		{
			return null;
		}

		var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var (name, value) in headers)
		{
			if (string.IsNullOrWhiteSpace(name) || value is not JsonValue node || !node.TryGetValue<string>(out var text))
			{
				continue;
			}

			resolved[name.Trim()] = ModelsFileLoader.ResolveValue(text) ?? string.Empty;
		}

		return resolved.Count > 0 ? resolved : null;
	}

	/// 拉取目录前解析 Key：先用 models.json 的 <c>apiKey</c>，没有（或展开为空）再走会话同一套凭据链：
	/// auth.json 的 api_key（含 credential env 与 <c>!command</c>）、OAuth access token、provider 环境变量。
	/// 返回 null 表示没有可用 Key（本地端点允许匿名）。
	public static async Task<string?> ProviderApiKeyAsync(
		JsonObject provider,
		string name,
		string agentDir,
		CancellationToken cancellationToken = default)
	{
		var inline = ModelsFileLoader.ResolveValue(Text(provider, "apiKey"));
		if (!string.IsNullOrEmpty(inline))
		{
			return inline;
		}

		return await ProviderEnvironment
			.ResolveApiKeyAsync(name, new StreamOptions(), cancellationToken, agentDir)
			.ConfigureAwait(false);
	}

	public static JsonObject SetApiKey(JsonObject source, string provider, string key)
	{
		ValidateId(provider);
		if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException(Strings.ConfigKeyRequired);
		var root = source.DeepClone().AsObject();
		if (root[provider] is JsonObject oauth && Text(oauth, "type") != "api_key") throw new ArgumentException(Strings.ConfigOAuthProtected);
		var credential = root[provider] as JsonObject ?? new JsonObject();
		if (root[provider] is null) root[provider] = credential;
		credential["type"] = "api_key";
		credential["key"] = key;
		return root;
	}

	public static string Export(JsonObject source)
	{
		var root = source.DeepClone();
		Redact(root);
		return root.ToJsonString(ConfigurationStore.WriteOptions);
	}

	private static void Redact(JsonNode node)
	{
		if (node is JsonObject obj)
		{
			foreach (var (key, value) in obj.ToList())
			{
				if (IsSecret(key) || key.Equals("headers", StringComparison.OrdinalIgnoreCase) ||
					key.Equals("env", StringComparison.OrdinalIgnoreCase) || key.Equals("oauth", StringComparison.OrdinalIgnoreCase)) obj.Remove(key);
				else if (key.Equals("baseUrl", StringComparison.OrdinalIgnoreCase) && value is JsonValue urlValue &&
					urlValue.TryGetValue<string>(out var url) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
					obj[key] = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.AbsoluteUri.TrimEnd('/');
				else if (value is not null) Redact(value);
			}
		}
		else if (node is JsonArray array)
		{
			foreach (var value in array) if (value is not null) Redact(value);
		}
	}

	private static bool IsSecret(string key) => key.Contains("key", StringComparison.OrdinalIgnoreCase) ||
		key.Contains("token", StringComparison.OrdinalIgnoreCase) && !key.Equals("maxTokens", StringComparison.OrdinalIgnoreCase) ||
		key.Contains("authorization", StringComparison.OrdinalIgnoreCase) || key.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
		key.Equals("access", StringComparison.OrdinalIgnoreCase) || key.Equals("refresh", StringComparison.OrdinalIgnoreCase) ||
		key.Contains("secret", StringComparison.OrdinalIgnoreCase) || key.Contains("password", StringComparison.OrdinalIgnoreCase);

	public static string Text(JsonNode? node, string key) => node?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

	/// <summary>读模型条目的 <c>thinkingLevelMap</c>；未知档位与非法值丢掉，与 pi 的解析一致。</summary>
	public static IReadOnlyDictionary<string, string?>? ThinkingLevelMap(JsonNode? model)
	{
		if (model?["thinkingLevelMap"] is not JsonObject values)
		{
			return null;
		}

		var map = new Dictionary<string, string?>(StringComparer.Ordinal);
		foreach (var level in ThinkingLevels.Model)
		{
			if (!values.TryGetPropertyValue(level, out var value))
			{
				continue;
			}

			if (value is null)
			{
				map[level] = null;
			}
			else if (value is JsonValue wire && wire.TryGetValue<string>(out var text))
			{
				map[level] = text;
			}
		}

		return map.Count > 0 ? map : null;
	}

	/// <summary>已启用档位的短摘要：连续取首尾（<c>off → high</c>），有跳档用省略号。</summary>
	public static string ThinkingLevelsSummary(IReadOnlyList<string> levels)
	{
		if (levels.Count == 0)
		{
			return string.Empty;
		}

		if (levels.Count == 1)
		{
			return levels[0];
		}

		var first = Array.IndexOf(ThinkingLevels.Model, levels[0]);
		var last = Array.IndexOf(ThinkingLevels.Model, levels[^1]);
		return last - first == levels.Count - 1
			? $"{levels[0]} → {levels[^1]}"
			: $"{levels[0]}…{levels[^1]}";
	}

	public static int Number(JsonNode? node, string key, int fallback) => node?[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : fallback;
	public static double Decimal(JsonNode? node, string key, double fallback = 0) => node?[key] is JsonValue value && value.TryGetValue<double>(out var number) ? number : fallback;
	public static bool Flag(JsonNode? node, string key) => node?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

	private static bool IsValidCost(ModelCostValues cost) =>
		IsRate(cost.Input) && IsRate(cost.Output) && IsRate(cost.CacheRead) && IsRate(cost.CacheWrite);

	private static bool IsRate(double value) => double.IsFinite(value) && value >= 0;
}

public readonly record struct ModelCostValues(double Input, double Output, double CacheRead, double CacheWrite);

/// <summary>图片输入建议的来源。</summary>
public enum RemoteInputSuggestionSource
{
	/// <summary>端点 <c>/models</c> 已声明图片输入，配置里还是文本。</summary>
	Endpoint,

	/// <summary>端点没报图片输入，内置目录声明支持。</summary>
	Catalog,
}

/// <summary>拉取结果里一条「这条模型本该能读图」的建议。</summary>
/// <param name="Id">模型 id。</param>
/// <param name="Name">展示名，端点没给时为 id。</param>
/// <param name="Source">建议依据。</param>
public sealed record RemoteInputSuggestion(string Id, string Name, RemoteInputSuggestionSource Source);
