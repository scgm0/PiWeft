using System.Collections.Frozen;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Auth;
using PiWeft.Ai.Providers;
using PiWeft.Ai.Providers.OpenDesign;
using PiWeft.Ai.Utils;
using PiWeft.Cli;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.Desktop;

public static class ConfigurationModels
{
	public static void ValidateId(string id)
	{
		if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || HasControl(id)) throw new ArgumentException(Strings.ConfigNameRequired);
	}

	private static bool HasControl(ReadOnlySpan<char> value)
	{
		foreach (var ch in value)
		{
			if (char.IsControl(ch)) return true;
		}

		return false;
	}

	/// 界面管理的 compat 布尔键；顺序即表单显示顺序。未写入的键交给运行时判定。
	public static readonly string[] CompatKeys =
	[
		"forceAdaptiveThinking",
		"supportsTemperature",
		"supportsReasoningEffort",
		"supportsDeveloperRole",
		"requiresReasoningContentOnAssistantMessages",
		"supportsStrictMode",
		"supportsStore",
	];

	private static readonly FrozenSet<string> ManagedCompatKeys = [with(StringComparer.Ordinal), .. CompatKeys];

	/// 读一个 compat 布尔开关；缺失或不是布尔时返回 null（交给运行时判定）。
	public static bool? CompatFlag(JsonNode? owner, string key) =>
		owner?["compat"]?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

	/// 读全部界面管理的 compat 键；未写入的键为 null。
	public static Dictionary<string, bool?> ReadCompat(JsonNode? owner)
	{
		var compat = owner?["compat"] as JsonObject;
		Dictionary<string, bool?> values = [with(CompatKeys.Length, StringComparer.Ordinal)];
		foreach (var key in CompatKeys)
		{
			values[key] = compat?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
		}

		return values;
	}

	/// 写界面管理的 compat 键：null 删除（跟随默认），true/false 显式写入；未知键原样保留。
	public static void ApplyCompat(JsonObject owner, IReadOnlyDictionary<string, bool?> compat)
	{
		foreach (var (key, value) in compat)
		{
			if (!ManagedCompatKeys.Contains(key)) continue;
			if (value is null)
			{
				if (owner["compat"] is not JsonObject existing) continue;
				existing.Remove(key);
				if (existing.Count == 0) owner.Remove("compat");
				continue;
			}

			if (owner["compat"] is not JsonObject target)
			{
				target = new JsonObject();
				owner["compat"] = target;
			}

			target[key] = value.Value;
		}
	}

	/// 读 headers 里的某个头（大小写不敏感）；不存在或不是字符串时返回空串。
	public static string Header(JsonNode? owner, string name)
	{
		if (owner?["headers"] is not JsonObject headers) return string.Empty;
		foreach (var (key, value) in headers)
		{
			if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) &&
				value is JsonValue node && node.TryGetValue<string>(out var text))
			{
				return text;
			}
		}

		return string.Empty;
	}

	/// 写一个请求头：空值删除该头；headers 为空时删键；同名头先移除再写入（覆盖语义）。
	public static void SetHeader(JsonObject owner, string name, string value)
	{
		var headers = owner["headers"] as JsonObject;
		List<string>? matches = null;
		if (headers is not null)
		{
			foreach (var (key, _) in headers)
			{
				if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) continue;
				matches ??= [with(capacity: 2)];
				matches.Add(key);
			}
		}

		if (string.IsNullOrWhiteSpace(value))
		{
			if (headers is null || matches is null) return;
			foreach (var key in matches) headers.Remove(key);
			if (headers.Count == 0) owner.Remove("headers");
			return;
		}

		if (headers is null)
		{
			headers = new JsonObject();
			owner["headers"] = headers;
		}

		if (matches is not null)
		{
			foreach (var key in matches) headers.Remove(key);
		}

		headers[name] = value.Trim();
	}

	/// 供应商级 User-Agent（headers 里的 User-Agent；没写就是空串，由运行时决定）。
	public static string ProviderUserAgent(JsonNode? provider) => Header(provider, "User-Agent");

	/// 逐模型 User-Agent 覆盖（provider.modelOverrides[modelId].headers）。
	public static string ModelUserAgent(JsonNode? provider, string modelId) =>
		modelId.Length == 0 ? string.Empty : Header(provider?["modelOverrides"]?[modelId], "User-Agent");

	/// 写/清除逐模型 User-Agent 覆盖；保留 modelOverrides 里的其它字段，清空后不留空对象。
	public static void SetModelUserAgent(JsonObject provider, string modelId, string value)
	{
		if (modelId.Length == 0) return;
		if (string.IsNullOrWhiteSpace(value))
		{
			if (provider["modelOverrides"]?[modelId] is not JsonObject existing) return;
			SetHeader(existing, "User-Agent", string.Empty);
			TryPruneModelOverride(provider, modelId);
			return;
		}

		if (provider["modelOverrides"] is not JsonObject overrides)
		{
			overrides = new JsonObject();
			provider["modelOverrides"] = overrides;
		}

		if (overrides[modelId] is not JsonObject entry)
		{
			entry = new JsonObject();
			overrides[modelId] = entry;
		}

		SetHeader(entry, "User-Agent", value);
	}

	private static void TryPruneModelOverride(JsonObject provider, string modelId)
	{
		if (provider["modelOverrides"] is not JsonObject overrides) return;
		if (overrides[modelId] is JsonObject entry && entry.Count == 0) overrides.Remove(modelId);
		if (overrides.Count == 0) provider.Remove("modelOverrides");
	}

	/// 配置本身是否带内联 apiKey（不含 auth.json / 环境变量）。
	public static bool HasInlineKey(JsonNode? provider) => Text(provider, "apiKey").Trim().Length > 0;

	/// auth.json 里明文 api_key 的摘要（长度、末 4 位），供表单提示「留空沿用」；
	/// 命令型与模板变量拿不到实际值，此时返回 null 不下断言。
	public static (int Length, string Tail)? AuthKeyHint(AuthStore.StoredApiKey? stored)
	{
		if (stored is not { HasKey: true, Key: { } key }) return null;
		if (stored.IsCommand || stored.IsTemplate) return null;
		return (key.Length, key.Length <= 4 ? key : key[^4..]);
	}

	/// auth.json 条目是否已为该供应商配置凭据（含命令、模板、环境变量与外部凭据标记）。
	public static bool HasStoredKey(AuthStore.StoredApiKey? stored) => stored is { IsConfigured: true };

	public static JsonObject UpsertProvider(JsonObject source, string? oldName, string name, string baseUrl, string api, string? key,
		string? userAgent = null, IReadOnlyDictionary<string, bool?>? compat = null)
	{
		ValidateId(name);
		if (userAgent is not null && HasControl(userAgent)) throw new ArgumentException(Strings.ConfigUserAgentInvalid);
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
		var provider = oldName is not null && providers[oldName] is JsonObject existing ? existing : new JsonObject();
		provider["baseUrl"] = baseUrl.Trim();
		provider["api"] = api;
		if (!string.IsNullOrEmpty(key)) provider["apiKey"] = key;
		if (userAgent is not null) SetHeader(provider, "User-Agent", userAgent);
		if (compat is not null) ApplyCompat(provider, compat);
		FillDeepSeekCompat(provider, name, baseUrl.Trim(), api, provider);
		provider["models"] ??= new JsonArray();
		if (oldName is null)
		{
			providers[name] = provider;
		}
		else if (oldName != name)
		{
			providers.Remove(oldName);
			providers[name] = provider;
		}

		return root;
	}

	/// <summary>新增或替换供应商下的一个模型条目；未识别的字段原样保留。</summary>
	public static JsonObject UpsertModel(JsonObject source, string provider, int? index, string id, string name, int context, int maxTokens, bool reasoning, bool image, ModelCostValues? cost = null, string? api = null, IReadOnlyDictionary<string, string?>? thinkingLevelMap = null, string? userAgent = null, IReadOnlyDictionary<string, bool?>? compat = null)
	{
		ValidateId(id);
		var modelId = id.Trim();
		if (context <= 0 || maxTokens <= 0 || maxTokens > context) throw new ArgumentException(Strings.ConfigPositiveNumber);
		if (userAgent is not null && HasControl(userAgent)) throw new ArgumentException(Strings.ConfigUserAgentInvalid);
		var root = source.DeepClone().AsObject();
		var entry = root["providers"]?[provider] as JsonObject ?? throw new ArgumentException(Strings.ConfigNameRequired);
		var models = entry["models"] as JsonArray ?? new JsonArray();
		if (entry["models"] is null) entry["models"] = models;
		if (index is { } at && (at < 0 || at >= models.Count)) throw new ArgumentException(Strings.ConfigModelIdRequired);
		for (var slot = 0; slot < models.Count; slot++)
		{
			if (index is { } current && slot == current) continue;
			if (Text(models[slot], "id") == modelId) throw new ArgumentException(Strings.ConfigNameExists);
		}
		var previousId = index is { } previous && models[previous] is JsonObject oldModel ? Text(oldModel, "id") : string.Empty;
		var model = index is { } position && models[position] is JsonObject existing ? existing : new JsonObject();
		model["id"] = modelId;
		model["name"] = string.IsNullOrWhiteSpace(name) ? modelId : name.Trim();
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

			// 只有表单确实提供了价格才写入，避免把已有 cost 覆盖成 0；
			// 在已有 cost 上只改四项，tiers 等未建模字段原样保留。
			var costNode = model["cost"] as JsonObject ?? new JsonObject();
			costNode["input"] = values.Input;
			costNode["output"] = values.Output;
			costNode["cacheRead"] = values.CacheRead;
			costNode["cacheWrite"] = values.CacheWrite;
			model["cost"] = costNode;
		}

		if (compat is not null) ApplyCompat(model, compat);
		var effectiveApi = string.IsNullOrWhiteSpace(api) ? Text(entry, "api") : api.Trim();
		FillDeepSeekCompat(model, provider, Text(entry, "baseUrl"), effectiveApi, entry);
		if (index is { } replace)
		{
			if (!ReferenceEquals(models[replace], model)) models[replace] = model;
		}
		else
		{
			models.Add((JsonNode)model);
		}
		// 改 ID 时把逐模型覆盖（modelOverrides）跟过去，否则用户配的 UA/兼容覆盖静默丢失。
		if (previousId.Length > 0 && !string.Equals(previousId, modelId, StringComparison.Ordinal))
		{
			MoveModelOverride(entry, previousId, modelId);
		}
		if (userAgent is not null) SetModelUserAgent(entry, modelId, userAgent);
		return root;
	}

	/// 保存时按 provider/模型名/baseUrl 补齐 DeepSeek 中转站的 compat 默认值；
	/// 用户显式写过的键（含 false）保持不动，按「跟随」删掉后由这里重新给默认。
	private static void FillDeepSeekCompat(JsonObject owner, string? provider, string? baseUrl, string? api, JsonObject? providerOwner)
	{
		var providerBaseUrl = providerOwner is not null ? Text(providerOwner, "baseUrl") : baseUrl;
		var modelBaseUrl = Text(owner, "baseUrl");
		var effectiveBaseUrl = modelBaseUrl.Length > 0 ? modelBaseUrl : string.IsNullOrWhiteSpace(providerBaseUrl) ? baseUrl : providerBaseUrl;
		var modelId = Text(owner, "id");
		if (modelId.Length == 0 && owner["models"] is JsonArray models)
		{
			// provider 级保存：provider 名与 baseUrl 都不含 deepseek 时，代理内模型 id 也参与判定。
			foreach (var node in models)
			{
				if (node is JsonObject entry && DeepSeekCompat.ContainsDeepSeek(Text(entry, "id")))
				{
					modelId = Text(entry, "id");
					break;
				}
			}
		}

		var merged = DeepSeekCompat.ApplyDefaults(
			owner["compat"] as JsonObject,
			provider,
			effectiveBaseUrl,
			modelId,
			string.IsNullOrWhiteSpace(api) ? "openai-completions" : api);
		if (merged is null or { Count: 0 }) return;
		// ApplyDefaults 返回的是新对象或原对象；原样写回确保缺失键落盘。
		if (!ReferenceEquals(merged, owner["compat"])) owner["compat"] = merged.DeepClone();
	}

	/// 把模型挪一格（delta = -1 上移 / +1 下移）；越界时原样返回。
	public static JsonObject MoveModel(JsonObject source, string provider, int index, int delta)
	{
		if (delta == 0) return source;
		var sourceEntry = source["providers"]?[provider] as JsonObject ?? throw new ArgumentException(Strings.ConfigNameRequired);
		if (sourceEntry["models"] is not JsonArray sourceModels || index < 0 || index >= sourceModels.Count) throw new ArgumentException(Strings.ConfigModelIdRequired);
		var target = index + delta;
		if (target < 0 || target >= sourceModels.Count) return source;
		var root = source.DeepClone().AsObject();
		var models = root["providers"]![provider]!["models"]!.AsArray();
		var node = models[index]!;
		models.RemoveAt(index);
		models.Insert(target, node);
		return root;
	}

	/// 复制一个模型条目：新 ID 用 -copy 后缀避开重名；名称与 ID 相同时一起改，逐模型覆盖也一并复制。
	public static JsonObject DuplicateModel(JsonObject source, string provider, int index)
	{
		var sourceEntry = source["providers"]?[provider] as JsonObject ?? throw new ArgumentException(Strings.ConfigNameRequired);
		if (sourceEntry["models"] is not JsonArray sourceModels || index < 0 || index >= sourceModels.Count || sourceModels[index] is not JsonObject original)
			throw new ArgumentException(Strings.ConfigModelIdRequired);
		var root = source.DeepClone().AsObject();
		var entry = root["providers"]![provider]!.AsObject();
		var models = entry["models"]!.AsArray();
		var clone = original.DeepClone().AsObject();
		var baseId = Text(clone, "id");
		if (baseId.Length == 0) baseId = "model";
		HashSet<string> taken = [with(StringComparer.Ordinal)];
		foreach (var model in models)
		{
			if (model is JsonObject existingModel) taken.Add(Text(existingModel, "id"));
		}
		var id = baseId + "-copy";
		for (var suffix = 2; taken.Contains(id); suffix++) id = $"{baseId}-copy-{suffix}";
		clone["id"] = id;
		if (string.Equals(Text(clone, "name"), baseId, StringComparison.Ordinal)) clone["name"] = id;
		models.Insert(index + 1, clone);
		if (entry["modelOverrides"] is JsonObject overrides && overrides[baseId] is JsonObject overrideNode)
		{
			overrides[id] = overrideNode.DeepClone();
		}

		return root;
	}

	/// 按索引批量删除模型，并清掉对应的逐模型覆盖。
	public static JsonObject RemoveModels(JsonObject source, string provider, IReadOnlyCollection<int> indexes)
	{
		var sourceEntry = source["providers"]?[provider] as JsonObject ?? throw new ArgumentException(Strings.ConfigNameRequired);
		if (indexes.Count == 0 || sourceEntry["models"] is not JsonArray sourceModels) return source;
		var count = sourceModels.Count;
		var anyValid = false;
		foreach (var index in indexes)
		{
			if (index >= 0 && index < count) { anyValid = true; break; }
		}
		if (!anyValid) return source;

		var root = source.DeepClone().AsObject();
		var entry = root["providers"]![provider]!.AsObject();
		var models = entry["models"]!.AsArray();
		List<int> positions = [with(capacity: indexes.Count), .. indexes];
		positions.Sort();
		HashSet<string> removed = [with(StringComparer.Ordinal)];
		var last = int.MaxValue;
		for (var at = positions.Count - 1; at >= 0; at--)
		{
			var index = positions[at];
			if (index == last) continue;
			last = index;
			if (index < 0 || index >= count) continue;
			if (Text(models[index], "id") is { Length: > 0 } id) removed.Add(id);
			models.RemoveAt(index);
		}

		if (removed.Count > 0 && entry["modelOverrides"] is JsonObject overrides)
		{
			foreach (var id in removed) overrides.Remove(id);
			if (overrides.Count == 0) entry.Remove("modelOverrides");
		}

		return root;
	}

	private static void MoveModelOverride(JsonObject provider, string oldId, string newId)
	{
		if (provider["modelOverrides"] is not JsonObject overrides) return;
		if (oldId.Length == 0 || !overrides.TryGetPropertyValue(oldId, out var node) || node is null) return;
		overrides.Remove(oldId);
		if (!overrides.ContainsKey(newId)) overrides[newId] = node;
		if (overrides.Count == 0) provider.Remove("modelOverrides");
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
		if (source["providers"]?[provider] is not JsonObject sourceEntry)
		{
			throw new ArgumentException(Strings.ConfigNameRequired);
		}

		var known = new HashSet<string>(StringComparer.Ordinal);
		if (sourceEntry["models"] is JsonArray existing)
		{
			foreach (var model in existing)
			{
				if (Text(model, "id") is { Length: > 0 } id) known.Add(id);
			}
		}

		var pending = new List<RemoteModelInfo>(models.Count);
		foreach (var model in models)
		{
			if (model.Id.Length > 0 && known.Add(model.Id)) pending.Add(model);
		}
		if (pending.Count == 0)
		{
			return (source, 0);
		}

		var root = source.DeepClone().AsObject();
		var entry = root["providers"]![provider]!.AsObject();
		var target = entry["models"] as JsonArray;
		if (target is null)
		{
			target = new JsonArray();
			entry["models"] = target;
		}
		var providerIsImage = Text(entry, "api") is OpenDesignImagesProvider.ApiId;
		foreach (var model in pending)
		{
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
			if (providerIsImage)
			{
				node["type"] = "image";
			}
			else if (model.Type is ModelType.Image or ModelType.Classifier)
			{
				node["type"] = model.Type == ModelType.Image ? "image" : "classifier";
			}
			if (model.ThinkingLevelMap is { Count: > 0 } thinking)
			{
				node["thinkingLevelMap"] = new JsonObject(thinking.Select(static pair =>
					new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value is null ? null : JsonValue.Create(pair.Value))));
			}

			target.Add((JsonNode)node);
		}

		return (root, pending.Count);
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

		// 精确 id 不中时按家族键匹配：中转站常把官方模型写成
		// deepseek-ai/DeepSeek-V4.1-Flash 或 ~deepseek/deepseek-flash-latest，
		// 不归一就补不到上下文窗口、思考档位与图片能力。
		var family = FamilyKey(id);
		if (family.Length == 0)
		{
			return fallback;
		}

		foreach (var model in known)
		{
			if (!string.Equals(FamilyKey(model.Id), family, StringComparison.Ordinal))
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

	private static readonly string[] ServiceTierTokens = ["free", "latest", "batch", "online", "proxy", "beta"];

	/// 家族键：取路径尾段、转小写、非字母数字换成 <c>-</c>，再剥掉尾部的服务档位词。
	private static string FamilyKey(string id)
	{
		var value = id.Trim();
		var slash = value.LastIndexOf('/');
		if (slash >= 0) value = value[(slash + 1)..];
		var builder = new System.Text.StringBuilder(value.Length);
		foreach (var ch in value)
		{
			if (char.IsAsciiLetterOrDigit(ch)) builder.Append(char.ToLowerInvariant(ch));
			else if (builder.Length > 0 && builder[^1] != '-')
				builder.Append('-');
		}

		var tokens = builder.ToString().Trim('-').Split('-', StringSplitOptions.RemoveEmptyEntries).ToList();
		while (tokens.Count > 1 && ServiceTierTokens.Contains(tokens[^1], StringComparer.Ordinal))
		{
			tokens.RemoveAt(tokens.Count - 1);
		}

		return string.Join('-', tokens);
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
		var family = FamilyKey(id);
		foreach (var model in known)
		{
			if (!string.Equals(model.Provider, provider, StringComparison.Ordinal) &&
				(string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase) ||
					(family.Length > 0 && string.Equals(FamilyKey(model.Id), family, StringComparison.Ordinal))) &&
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
		foreach (var node in models)
		{
			if (node is JsonObject entry && Text(entry, "id") is { Length: > 0 } id && ids.Contains(id) && !HasImageInput(entry["input"]))
			{
				updated++;
			}
		}

		if (updated == 0)
		{
			return (source, 0);
		}

		var root = source.DeepClone().AsObject();
		foreach (var node in root["providers"]![provider]!["models"]!.AsArray())
		{
			if (node is JsonObject entry && Text(entry, "id") is { Length: > 0 } id && ids.Contains(id) && !HasImageInput(entry["input"]))
			{
				entry["input"] = new JsonArray("text", "image");
			}
		}

		return (root, updated);
	}

	internal static bool HasImageInput(JsonNode? node) =>
		node is JsonArray array && array.Any(static item =>
			item is JsonValue value && value.TryGetValue<string>(out var text) && text == "image");

	/// 修正旧版本拉取留下的缺省类型：端点已声明为图像模型、配置里没有 type 的条目补上 image。
	/// 只动没有 type 的旧条目；用户显式写成 chat/classifier 的不覆盖；显式 image 缺 api/input 也补齐。
	public static (JsonObject Root, int Repaired) RepairFetchedImageModels(
		JsonObject source,
		string provider,
		IReadOnlyList<RemoteModelInfo> fetched)
	{
		ValidateId(provider);
		if (fetched.Count == 0 || source["providers"]?[provider]?["models"] is not JsonArray sourceModels)
		{
			return (source, 0);
		}

		var byId = new Dictionary<string, RemoteModelInfo>(StringComparer.Ordinal);
		foreach (var model in fetched)
		{
			if (model.Type == ModelType.Image && model.Id.Length > 0)
			{
				byId[model.Id] = model;
			}
		}
		if (byId.Count == 0)
		{
			return (source, 0);
		}

		var needsRepair = false;
		foreach (var node in sourceModels)
		{
			if (node is JsonObject entry && NeedsImageRepair(entry, byId))
			{
				needsRepair = true;
				break;
			}
		}
		if (!needsRepair)
		{
			return (source, 0);
		}

		var root = source.DeepClone().AsObject();
		var repaired = 0;
		foreach (var node in root["providers"]![provider]!["models"]!.AsArray())
		{
			if (node is not JsonObject entry) continue;
			var id = Text(entry, "id");
			if (id is null || !byId.TryGetValue(id, out var fetchedModel)) continue;
			// 有字符串 type 就视为用户/新版配置：显式 chat/classifier 不碰；
			// 显式 image 仍要补 api/input，这类条目是上一版拉取留下的。
			var declared = entry["type"] is JsonValue existing && existing.TryGetValue<string>(out var text) && text.Length > 0
				? text
				: null;
			if (declared is not null && !string.Equals(declared, "image", StringComparison.Ordinal))
			{
				continue;
			}

			var changed = false;
			if (declared is null)
			{
				entry["type"] = "image";
				changed = true;
			}
			// 旧条目也可能没有模型级 api，继续继承 provider 的聊天协议；端点/目录能确定时补上。
			if (fetchedModel.Api is { Length: > 0 } api && string.IsNullOrWhiteSpace(Text(entry, "api")))
			{
				entry["api"] = api;
				changed = true;
			}
			// 旧条目默认只写了 text；端点声明了图片输入时一并补上，否则图像生成收不到参考图。
			if (fetchedModel.Input is { Count: > 0 } input && IsLegacyTextInput(entry["input"]))
			{
				entry["input"] = new JsonArray([.. input.Select(static value => (JsonNode?)JsonValue.Create(value))]);
				changed = true;
			}
			if (changed) repaired++;
		}

		return (root, repaired);
	}

	private static bool NeedsImageRepair(JsonObject entry, Dictionary<string, RemoteModelInfo> byId)
	{
		var id = Text(entry, "id");
		if (id is null || !byId.TryGetValue(id, out var fetchedModel)) return false;
		var declared = entry["type"] is JsonValue existing && existing.TryGetValue<string>(out var text) && text.Length > 0
			? text
			: null;
		if (declared is not null && !string.Equals(declared, "image", StringComparison.Ordinal)) return false;
		if (declared is null) return true;
		if (fetchedModel.Api is { Length: > 0 } && string.IsNullOrWhiteSpace(Text(entry, "api"))) return true;
		return fetchedModel.Input is { Count: > 0 } && IsLegacyTextInput(entry["input"]);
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
