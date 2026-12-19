using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers;
using PiWeft.Ai.Utils;
using PiWeft.Cli;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.Desktop;

/// 用表单当前草稿里的供应商配置做一次「测试连接」：走与真实会话相同的协议实现
/// （地址、协议、凭据、headers、compat 一致），只发 1 个输出 token。
/// 不落盘、不改配置；草稿字段原样传入，没填的按加载口径补齐。
internal static class ProviderConnectionTester
{
	public static async Task<ProviderTestResult> TestAsync(
		JsonObject provider,
		string providerName,
		string modelId,
		string agentDir,
		CancellationToken cancellationToken = default,
		HttpMessageHandler? handler = null,
		JsonObject? globalOverrides = null)
	{
		if (string.IsNullOrWhiteSpace(modelId))
		{
			return Failed(Strings.ConfigTestNoModel);
		}

		var id = modelId.Trim();
		var modelEntry = FindModel(provider, id);
		// 与 ModelsFileLoader 的覆盖收集一致：provider 级同名覆盖整条替换根级 modelOverrides。
		var overrides = provider["modelOverrides"]?[id] as JsonObject ?? globalOverrides?[id] as JsonObject;
		var api = FirstNonEmpty(ConfigurationModels.Text(modelEntry, "api"), ConfigurationModels.Text(provider, "api")) ?? "openai-completions";
		if (overrides is not null && ConfigurationModels.Text(overrides, "api") is { Length: > 0 } overrideApi && !string.IsNullOrWhiteSpace(overrideApi))
		{
			api = overrideApi.Trim();
		}

		if (!CliEnvironment.ProviderApis.Contains(api, StringComparer.Ordinal) &&
			!CliEnvironment.ModelApis.Contains(api, StringComparer.Ordinal))
		{
			return Failed(Strings.ConfigUnsupportedApi);
		}
		// 图像等非聊天协议能保存，但不能用聊天探测路径测试。
		if (!CliEnvironment.SupportsApi(api))
		{
			return Failed(Strings.ConfigTestApiUnsupported);
		}

		var baseUrl = FirstNonEmpty(ConfigurationModels.Text(modelEntry, "baseUrl"), ConfigurationModels.Text(provider, "baseUrl")) ?? string.Empty;
		if (overrides is not null && ConfigurationModels.Text(overrides, "baseUrl") is { Length: > 0 } overrideBaseUrl && !string.IsNullOrWhiteSpace(overrideBaseUrl))
		{
			baseUrl = overrideBaseUrl.Trim();
		}

		if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
		{
			return Failed(Strings.ConfigUrlRequired);
		}

		var registry = new ModelRegistry();
		var gateway = new ModelsGateway(registry);
		// 调用方传进来的 handler 归调用方所有，这里只借用连接。
		var client = handler is null ? null : new HttpClient(handler, disposeHandler: false);
		ProviderDefaults.RegisterChatProviders(gateway, client);
		try
		{
			var contextWindow = Positive(ReadInt(overrides, "contextWindow") ?? ReadInt(modelEntry, "contextWindow")) ?? 128_000;
			var expandedBaseUrl = ProviderEnvironment.ExpandBaseUrl(providerName, baseUrl.Trim(), agentDir);
			var model = new Model
			{
				Provider = providerName,
				Id = id,
				Api = api,
				BaseUrl = expandedBaseUrl,
				Type = ReadModelType(overrides, modelEntry),
				Headers = MergeHeaders(provider, modelEntry, overrides),
				Compat = DeepSeekCompat.ApplyDefaults(MergeCompat(provider, modelEntry, overrides), providerName, expandedBaseUrl, id, api),
				Reasoning = ReadBool(overrides, "reasoning") ?? ReadBool(modelEntry, "reasoning") ?? false,
				Input = ReadInput(overrides, modelEntry),
				ContextWindow = contextWindow,
				MaxTokens = Positive(ReadInt(overrides, "maxTokens") ?? ReadInt(modelEntry, "maxTokens")) ?? 16,
				AuthHeader = ConfigurationModels.Flag(provider, "authHeader"),
			};
			var apiKey = await ConfigurationModels
				.ProviderApiKeyAsync(provider, providerName, agentDir, cancellationToken)
				.ConfigureAwait(false);
			var options = new StreamOptions
			{
				ApiKey = apiKey,
				TimeoutMs = ProviderProbe.DefaultTimeoutMs,
				CancellationToken = cancellationToken,
			};
			return await ProviderProbe.TestAsync(
				(probeModel, messages, streamOptions) =>
					gateway.Stream(probeModel, new Context { Messages = messages }, streamOptions),
				model,
				options,
				cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			return Failed("已取消");
		}
		catch (Exception exception)
		{
			return Failed(exception.Message);
		}
		finally
		{
			client?.Dispose();
		}
	}

	private static bool? ReadBool(JsonNode? owner, string key) =>
		owner?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

	private static int? ReadInt(JsonNode? owner, string key) =>
		owner?[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

	private static int? Positive(int? value) => value is > 0 ? value : null;

	private static ModelType ReadModelType(JsonNode? overrides, JsonNode? modelEntry)
	{
		var type = ConfigurationModels.Text(overrides, "type");
		if (type.Length == 0) type = ConfigurationModels.Text(modelEntry, "type");
		return type switch
		{
			"image" => ModelType.Image,
			"classifier" => ModelType.Classifier,
			_ => ModelType.Chat,
		};
	}

	private static IReadOnlyList<string> ReadInput(JsonNode? overrides, JsonNode? modelEntry)
	{
		foreach (var owner in (ReadOnlySpan<JsonNode?>)[overrides, modelEntry])
		{
			if (owner?["input"] is not JsonArray array || array.Count == 0) continue;
			List<string> values = [with(capacity: array.Count)];
			foreach (var item in array)
			{
				if (item is JsonValue text && text.TryGetValue<string>(out var value) && value.Length > 0) values.Add(value);
			}
			if (values.Count > 0) return values;
		}

		return ["text"];
	}

	private static string? FirstNonEmpty(string first, string second) =>
		!string.IsNullOrEmpty(first) ? first : !string.IsNullOrEmpty(second) ? second : null;

	private static ProviderTestResult Failed(string error) => new(false, 0, null, null, error);

	private static JsonObject? FindModel(JsonObject provider, string modelId)
	{
		if (provider["models"] is not JsonArray models) return null;
		foreach (var node in models)
		{
			if (node is JsonObject entry && string.Equals(ConfigurationModels.Text(entry, "id"), modelId, StringComparison.Ordinal)) return entry;
		}

		return null;
	}

	// 覆盖顺序与加载口径一致：供应商 headers → 模型条目 headers → modelOverrides[id].headers；
	// 只有供应商级 headers 会展开 ${VAR} 与 !command，模型级与覆盖按 models.json 原样发送。
	private static Dictionary<string, string>? MergeHeaders(JsonObject provider, JsonObject? modelEntry, JsonObject? overrides)
	{
		Dictionary<string, string> merged = [with(StringComparer.OrdinalIgnoreCase)];
		AddHeaders(merged, provider["headers"], resolve: true);
		AddHeaders(merged, modelEntry?["headers"], resolve: false);
		AddHeaders(merged, overrides?["headers"], resolve: false);
		return merged.Count > 0 ? merged : null;
	}

	private static void AddHeaders(Dictionary<string, string> merged, JsonNode? node, bool resolve)
	{
		if (node is not JsonObject headers) return;
		foreach (var (name, value) in headers)
		{
			if (string.IsNullOrWhiteSpace(name)) continue;
			if (value is null)
			{
				merged.Remove(name.Trim());
				continue;
			}

			if (value is JsonValue textNode && textNode.TryGetValue<string>(out var text))
			{
				merged[name.Trim()] = resolve ? ModelsFileLoader.ResolveValue(text) ?? string.Empty : text;
			}
		}
	}

	// 覆盖顺序与加载口径一致：供应商 compat → 模型条目 compat → modelOverrides[id].compat。
	private static JsonObject? MergeCompat(JsonObject provider, JsonObject? modelEntry, JsonObject? overrides)
	{
		var merged = new JsonObject();
		AddCompat(merged, provider["compat"]);
		AddCompat(merged, modelEntry?["compat"]);
		AddCompat(merged, overrides?["compat"]);
		return merged.Count > 0 ? merged : null;
	}

	private static void AddCompat(JsonObject merged, JsonNode? node)
	{
		if (node is not JsonObject compat) return;
		foreach (var (key, value) in compat)
		{
			merged[key] = value?.DeepClone();
		}
	}
}
