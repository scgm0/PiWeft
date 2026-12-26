using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;

namespace PiWeft.Cli;

public static class LlamaRouter
{
	public const string BaseUrlVariable = "LLAMA_BASE_URL";
	public const string ApiKeyVariable = "LLAMA_API_KEY";
	public const string DefaultBaseUrl = "http://127.0.0.1:9931";

	private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(30) };

	public sealed record ModelInfo(
		string Id,
		string Status,
		string? Name,
		int? ContextWindow = null,
		int? MaxTokens = null,
		bool SupportsImages = false,
		string? Source = null,
		IReadOnlyList<string>? StatusArgs = null);

	/// llama.cpp 一个模型的来源与预设关系：决定 rank 与 label，让 preset 排在缓存副本之前。
	public sealed record CatalogEntry(ModelInfo Model, int Rank, string? Label, bool IsLoaded);

	/// <c>/props</c> 里与思考有关的部分。
	public sealed record ServerProps(string? ChatTemplate, IReadOnlyList<string> EffortLevels);

	/// 从 <c>/props</c> 读出的思考配置：是否思考、档位映射、以及 wire 上怎么发。
	public sealed record Thinking(
		bool Reasoning,
		IReadOnlyDictionary<string, string?>? ThinkingLevelMap = null,
		JsonObject? Compat = null);

	public sealed record HuggingFaceModel(string Id, long Downloads);

	public sealed record HuggingFaceDetails(string Id, string Gated, IReadOnlyList<string> Quantizations);

	public static string BaseUrl => Environment.GetEnvironmentVariable(BaseUrlVariable) is { Length: > 0 } value
		? value.TrimEnd('/')
		: DefaultBaseUrl;

	public static string InferenceBaseUrl => BaseUrl + "/v1";

	public static Model ToModel(ModelInfo model, Thinking? thinking = null, int rank = 0, string? label = null)
	{
		var context = model.ContextWindow is > 0 ? model.ContextWindow.Value : 128000;
		thinking ??= new Thinking(false);
		var compat = new JsonObject
		{
			["supportsStore"] = false,
			["supportsUsageInStreaming"] = true,
			["supportsStrictMode"] = false,
			["maxTokensField"] = "max_tokens",
		};
		if (thinking.Compat is { } extra)
		{
			foreach (var (key, value) in extra)
			{
				compat[key] = value?.DeepClone();
			}
		}

		return new Model
		{
			Id = model.Id,
			Name = model.Name is { Length: > 0 } name ? name : model.Id,
			Provider = "llama.cpp",
			Api = "openai-completions",
			BaseUrl = InferenceBaseUrl,
			Input = model.SupportsImages ? ["text", "image"] : ["text"],
			ContextWindow = context,
			MaxTokens = model.MaxTokens is > 0 ? model.MaxTokens.Value : 32768,
			Reasoning = thinking.Reasoning,
			ThinkingLevelMap = thinking.ThinkingLevelMap is null
				? null
				: new Dictionary<string, string?>(thinking.ThinkingLevelMap, StringComparer.Ordinal),
			Compat = compat,
			Rank = rank,
			Label = label,
			Type = ModelType.Chat,
		};
	}

	private static readonly string[] EffortLevels = [ThinkingLevels.Minimal, ThinkingLevels.Low, ThinkingLevels.Medium, ThinkingLevels.High, ThinkingLevels.XHigh, ThinkingLevels.Max];

	/// <summary>
	/// 从 <c>/props</c> 读思考：模板能区分哪些 effort 就给哪些档，只有 <c>enable_thinking</c>
	/// 的模板给开关与 medium。旧服务端不报能力，按模板文本判断。
	/// </summary>
	public static Thinking ThinkingFromProps(ServerProps? props)
	{
		if (props is null)
		{
			return new Thinking(false);
		}

		if (EffortLevels.Any(level => props.EffortLevels.Contains(level, StringComparer.Ordinal)))
		{
			var map = new Dictionary<string, string?>(StringComparer.Ordinal)
			{
				[ThinkingLevels.Off] = props.EffortLevels.Contains("none", StringComparer.Ordinal) ? "none" : null,
			};
			foreach (var level in EffortLevels)
			{
				map[level] = props.EffortLevels.Contains(level, StringComparer.Ordinal) ? level : null;
			}

			return new Thinking(true, map, new JsonObject
			{
				["supportsReasoningEffort"] = false,
				["thinkingFormat"] = "chat-template",
				["chatTemplateKwargs"] = new JsonObject
				{
					["enable_thinking"] = new JsonObject { ["$var"] = "thinking.enabled" },
					["reasoning_effort"] = new JsonObject { ["$var"] = "thinking.effort" },
				},
			});
		}

		if (props.ChatTemplate?.Contains("enable_thinking", StringComparison.Ordinal) == true)
		{
			return new Thinking(true, new Dictionary<string, string?>(StringComparer.Ordinal)
			{
				[ThinkingLevels.Off] = "off",
				[ThinkingLevels.Minimal] = null,
				[ThinkingLevels.Low] = null,
				[ThinkingLevels.Medium] = "medium",
				[ThinkingLevels.High] = null,
				[ThinkingLevels.XHigh] = null,
			}, new JsonObject { ["supportsReasoningEffort"] = false, ["thinkingFormat"] = "qwen-chat-template" });
		}

		return new Thinking(false);
	}

	/// <summary>按 pi 的 llama.cpp 规则给目录条目排序：已加载（含 sleeping）在前，再按 rank，最后 id。</summary>
	public static IReadOnlyList<CatalogEntry> Classify(IReadOnlyList<ModelInfo> catalog)
	{
		var presetRepos = PresetRepos(catalog, "--hf-repo");
		var draftRepos = PresetRepos(catalog, "--hf-repo-draft");
		var entries = catalog.Select(model => EntryOf(model, presetRepos, draftRepos)).ToList();
		entries.Sort(static (left, right) =>
		{
			var loaded = (right.IsLoaded ? 1 : 0) - (left.IsLoaded ? 1 : 0);
			if (loaded != 0)
			{
				return loaded;
			}

			return left.Rank != right.Rank ? left.Rank - right.Rank : string.CompareOrdinal(left.Model.Id, right.Model.Id);
		});
		return entries;
	}

	private static List<(string Preset, string Repo)> PresetRepos(IReadOnlyList<ModelInfo> catalog, string flag)
	{
		var repos = new List<(string, string)>();
		foreach (var model in catalog)
		{
			if (!string.Equals(model.Source, "preset", StringComparison.Ordinal) || model.StatusArgs is not { } args)
			{
				continue;
			}

			for (var index = 0; index + 1 < args.Count; index++)
			{
				if (string.Equals(args[index], flag, StringComparison.Ordinal))
				{
					repos.Add((model.Id, args[index + 1].ToLowerInvariant()));
				}
			}
		}

		return repos;
	}

	private static CatalogEntry EntryOf(ModelInfo model, List<(string Preset, string Repo)> repos, List<(string Preset, string Repo)> drafts)
	{
		var loaded = model.Status is "loaded" or "sleeping";
		if (string.Equals(model.Source, "preset", StringComparison.Ordinal))
		{
			return new CatalogEntry(model, 0, "preset", loaded);
		}

		if (string.Equals(model.Source, "models_dir", StringComparison.Ordinal))
		{
			return new CatalogEntry(model, 0, "models-dir", loaded);
		}

		if (string.Equals(model.Source, "cache", StringComparison.Ordinal))
		{
			var repo = repos.Find(entry => CacheEntryOf(model.Id, entry.Repo));
			if (repo.Preset is not null)
			{
				return new CatalogEntry(model, 2, $"hf cache · same repo as {repo.Preset}", loaded);
			}

			var draft = drafts.Find(entry => CacheEntryOf(model.Id, entry.Repo));
			return draft.Preset is not null
				? new CatalogEntry(model, 3, $"hf cache · draft for {draft.Preset}", loaded)
				: new CatalogEntry(model, 1, "hf cache", loaded);
		}

		return new CatalogEntry(model, 0, null, loaded);
	}

	// 缓存 id 是 owner/name:tag；preset 只写仓库时，该仓库的每个量化都算它的副本。
	private static bool CacheEntryOf(string id, string repo)
	{
		var lower = id.ToLowerInvariant();
		return repo.Contains(':') ? lower == repo : lower.StartsWith(repo + ":", StringComparison.Ordinal);
	}

	/// <summary>
	/// 读一个模型的 <c>/props</c>：chat 模板与它能区分的 effort 档。已加载与 sleeping 的模型都能直接问，
	/// sleeping 的会从缓存的 props 回答，不会把模型叫醒。
	/// </summary>
	public static async Task<ServerProps> PropsAsync(
		string model,
		HttpMessageHandler? handler = null,
		CancellationToken cancellationToken = default)
	{
		var query = $"/props?model={Uri.EscapeDataString(model)}&autoload=false";
		var payload = await RequestAsync(HttpMethod.Get, query, null, handler, cancellationToken).ConfigureAwait(false);
		var template = payload?["chat_template"]?.GetValue<string>();
		var levels = payload?["chat_template_caps"]?["reasoning_effort_levels"] is JsonArray array
			? array.Select(static value => value?.GetValue<string>() ?? string.Empty).ToArray()
			: [];
		return new ServerProps(template, levels);
	}

	public static async Task<IReadOnlyList<ModelInfo>> ListAsync(
		HttpMessageHandler? handler = null,
		CancellationToken cancellationToken = default)
	{
		var payload = await RequestAsync(HttpMethod.Get, "/models", null, handler, cancellationToken).ConfigureAwait(false);
		if (payload?["data"] is not JsonArray data)
		{
			throw new InvalidOperationException("llama.cpp 没有返回 data 数组；请确认服务器以 router 模式启动。");
		}

		var models = new List<ModelInfo>();
		foreach (var item in data)
		{
			if (item is not JsonObject model || model["id"]?.GetValue<string>() is not { Length: > 0 } id)
			{
				continue;
			}

			var status = model["status"] is JsonObject statusObject
				? statusObject["value"]?.GetValue<string>() ?? "unknown"
				: model["status"]?.GetValue<string>() ?? "unknown";
			var statusArgs = model["status"]?["args"] is JsonArray args
				? args.Select(static value => value?.GetValue<string>() ?? string.Empty).ToArray()
				: null;
			var meta = model["meta"] as JsonObject;
			var context = IntOf(meta?["n_ctx"]) ?? IntOf(meta?["n_ctx_train"]) ?? ArgInt(model);
			var maxTokens = IntOf(meta?["n_predict"]) ?? 32768;
			var modalities = model["architecture"]?["input_modalities"] as JsonArray;
			var images = modalities?.Any(static value => value?.GetValue<string>() == "image") == true;
			models.Add(new ModelInfo(id, status, model["name"]?.GetValue<string>(), context, maxTokens, images,
				model["source"]?.GetValue<string>(), statusArgs));
		}

		return models;
	}

	public static Task LoadAsync(string model, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default) =>
		RequestAsync(HttpMethod.Post, "/models/load", new JsonObject { ["model"] = model }, handler, cancellationToken);

	public static Task UnloadAsync(string model, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default) =>
		RequestAsync(HttpMethod.Post, "/models/unload", new JsonObject { ["model"] = model }, handler, cancellationToken);

	public static Task DownloadAsync(string model, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default) =>
		RequestAsync(HttpMethod.Post, "/models", new JsonObject { ["model"] = model }, handler, cancellationToken);

	public static async Task<IReadOnlyList<HuggingFaceModel>> SearchHuggingFaceAsync(
		string query,
		HttpMessageHandler? handler = null,
		CancellationToken cancellationToken = default)
	{
		var payload = await GetJsonAsync(
			$"https://huggingface.co/api/models?search={Uri.EscapeDataString(query)}&filter=gguf&sort=downloads&direction=-1&limit=20",
			handler,
			cancellationToken).ConfigureAwait(false);
		var models = new List<HuggingFaceModel>();
		if (payload is JsonArray array)
		{
			foreach (var item in array)
			{
				if (item is JsonObject model && model["id"]?.GetValue<string>() is { Length: > 0 } id)
				{
					models.Add(new HuggingFaceModel(id, model["downloads"]?.GetValue<long>() ?? 0));
				}
			}
		}

		return models;
	}

	public static async Task<HuggingFaceDetails?> HuggingFaceDetailsAsync(
		string repository,
		HttpMessageHandler? handler = null,
		CancellationToken cancellationToken = default)
	{
		var encoded = string.Join('/', repository.Split('/').Select(Uri.EscapeDataString));
		var payload = await GetJsonAsync(
			$"https://huggingface.co/api/models/{encoded}?blobs=true",
			handler,
			cancellationToken).ConfigureAwait(false);
		if (payload is not JsonObject model)
		{
			return null;
		}

		var gated = model["gated"]?.GetValue<string>() ?? (model["gated"]?.GetValue<bool>() == true ? "auto" : "false");
		var quantizations = new SortedSet<string>(StringComparer.Ordinal);
		if (model["siblings"] is JsonArray siblings)
		{
			foreach (var item in siblings)
			{
				if (item?["rfilename"]?.GetValue<string>() is not { } filename || !filename.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				var stem = Path.GetFileNameWithoutExtension(filename);
				if (stem.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)) continue;
				var marker = stem.ToUpperInvariant();
				foreach (var quant in new[] { "Q4_K_M", "Q5_K_M", "Q6_K", "Q8_0", "IQ4_XS", "IQ4_NL", "BF16", "F16" })
				{
					if (marker.EndsWith(quant, StringComparison.Ordinal)) quantizations.Add(quant);
				}
			}
		}

		return new HuggingFaceDetails(repository, gated, [.. quantizations]);
	}

	private static async Task<JsonNode?> GetJsonAsync(
		string url,
		HttpMessageHandler? handler,
		CancellationToken cancellationToken)
	{
		using var owned = handler is null ? null : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
		var client = owned ?? SharedClient;
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		request.Headers.TryAddWithoutValidation("accept", "application/json");
		if (Environment.GetEnvironmentVariable("HF_TOKEN") is { Length: > 0 } token)
		{
			request.Headers.TryAddWithoutValidation("authorization", $"Bearer {token}");
		}

		using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
		var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {Encoding.UTF8.GetString(bytes)}");
		}

		return bytes.Length > 0 ? JsonNode.Parse(bytes.AsSpan()) : null;
	}

	private static int? IntOf(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

	private static int? ArgInt(JsonObject model)
	{
		if (model["status"]?["args"] is not JsonArray args) return null;
		for (var index = 0; index + 1 < args.Count; index++)
		{
			var flag = args[index]?.GetValue<string>();
			if (flag is "--ctx-size" or "-c" or "-ctx" &&
				int.TryParse(args[index + 1]?.ToString(), out var value) && value > 0)
			{
				return value;
			}
		}

		return null;
	}

	private static async Task<JsonNode?> RequestAsync(
		HttpMethod method,
		string path,
		JsonObject? body,
		HttpMessageHandler? handler,
		CancellationToken cancellationToken)
	{
		using var owned = handler is null ? null : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
		var client = owned ?? SharedClient;
		using var request = new HttpRequestMessage(method, BaseUrl + path);
		request.Headers.TryAddWithoutValidation("accept", "application/json");
		if (Environment.GetEnvironmentVariable(ApiKeyVariable) is { Length: > 0 } key)
		{
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
		}

		if (body is not null)
		{
			request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
		}

		using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
		var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
		JsonNode? payload = null;
		if (bytes.Length > 0)
		{
			try
			{
				payload = JsonNode.Parse(bytes.AsSpan());
			}
			catch (JsonException)
			{
				// 非 JSON 的成功响应按空处理。
			}
		}

		if (!response.IsSuccessStatusCode)
		{
			var text = Encoding.UTF8.GetString(bytes);
			var message = payload?["error"]?.ToString() ?? text.Trim();
			throw new InvalidOperationException(
				$"llama.cpp HTTP {(int)response.StatusCode}{(message.Length > 0 ? $": {message}" : string.Empty)}");
		}

		return payload;
	}
}
