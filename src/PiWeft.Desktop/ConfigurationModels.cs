using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers;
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
		if (!CliEnvironment.SupportsApi(api)) throw new ArgumentException(Strings.ConfigUnsupportedApi);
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

	public static JsonObject UpsertModel(JsonObject source, string provider, int? index, string id, string name, int context, int maxTokens, bool reasoning, bool image, ModelCostValues? cost = null)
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
		model["contextWindow"] = context;
		model["maxTokens"] = maxTokens;
		model["reasoning"] = reasoning;
		model["input"] = image ? new JsonArray("text", "image") : new JsonArray("text");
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
	public static (JsonObject Root, int Added) AddMissingModels(
		JsonObject source,
		string provider,
		IReadOnlyList<RemoteModelInfo> models,
		int contextWindow = 128000,
		int maxTokens = 8192)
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

			var node = new JsonObject
			{
				["id"] = model.Id,
				["name"] = string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name.Trim(),
				["contextWindow"] = context,
				["maxTokens"] = output,
				["reasoning"] = model.Reasoning ?? false,
				["input"] = model.Input is { Count: > 0 } input
					? new JsonArray([.. input.Select(static value => (JsonNode?)JsonValue.Create(value))])
					: new JsonArray("text"),
			};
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
	public static int Number(JsonNode? node, string key, int fallback) => node?[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : fallback;
	public static double Decimal(JsonNode? node, string key, double fallback = 0) => node?[key] is JsonValue value && value.TryGetValue<double>(out var number) ? number : fallback;
	public static bool Flag(JsonNode? node, string key) => node?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

	private static bool IsValidCost(ModelCostValues cost) =>
		IsRate(cost.Input) && IsRate(cost.Output) && IsRate(cost.CacheRead) && IsRate(cost.CacheWrite);

	private static bool IsRate(double value) => double.IsFinite(value) && value >= 0;
}

public readonly record struct ModelCostValues(double Input, double Output, double CacheRead, double CacheWrite);
