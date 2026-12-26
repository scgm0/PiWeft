using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using PiWeft.Ai.Utils;

namespace PiWeft.CodingAgent.Settings;

public sealed record ModelsProviderEntry
{
	public string? Name { get; init; }

	public string? BaseUrl { get; init; }

	public string? Api { get; init; }

	public string? ApiKey { get; init; }

	public IReadOnlyDictionary<string, string>? Headers { get; init; }

	public JsonObject? Compat { get; init; }

	public bool? AuthHeader { get; init; }

	public string? OAuth { get; init; }

	public IReadOnlyList<JsonObject>? Models { get; init; }

	public IReadOnlyDictionary<string, ModelsOverrideEntry>? ModelOverrides { get; init; }

	/// 图像模型的覆盖表，与 <c>modelOverrides</c> 同形；chat 与 image 同 id 时各改各的。
	public IReadOnlyDictionary<string, ModelsOverrideEntry>? ImageModelOverrides { get; init; }

	/// 分类器模型的覆盖表；分类器与 chat 同 id 时各改各的。
	public IReadOnlyDictionary<string, ModelsOverrideEntry>? ClassifierModelOverrides { get; init; }
}

public sealed record ModelsOverrideEntry
{
	public string? Name { get; init; }

	/// 覆盖模型级 <c>api</c>；留空继承目录/供应商。
	public string? Api { get; init; }

	/// 覆盖模型级 <c>baseUrl</c>；留空继承目录/供应商。
	public string? BaseUrl { get; init; }

	/// 覆盖模型类型；留空继承目录。
	public ModelType? Type { get; init; }

	public IReadOnlyList<string>? Input { get; init; }

	public bool? Reasoning { get; init; }

	public int? ContextWindow { get; init; }

	public int? MaxTokens { get; init; }

	public ModelCostPatch? Cost { get; init; }

	public IReadOnlyDictionary<string, string?>? ThinkingLevelMap { get; init; }

	public IReadOnlyDictionary<string, string>? Headers { get; init; }

	public JsonObject? Compat { get; init; }

	public JsonObject? InputLimits { get; init; }

	public IReadOnlyList<string>? Output { get; init; }

	public Dictionary<string, int>? PromptCache { get; init; }

	public JsonObject? SamplingParams { get; init; }
}

public sealed record ModelCostPatch
{
	public double? Input { get; init; }

	public double? Output { get; init; }

	public double? CacheRead { get; init; }

	public double? CacheWrite { get; init; }

	public double? ImageOutput { get; init; }
}

public sealed record ModelsFile
{
	public IReadOnlyDictionary<string, ModelsProviderEntry>? Providers { get; init; }

	public IReadOnlyDictionary<string, ModelsOverrideEntry>? ModelOverrides { get; init; }
}

/// 加载 <c>models.json</c> 并转换成目录条目。pi 就是靠它指向内置目录里没有的
/// OpenAI / Anthropic / Google 兼容端点（Ollama、LM Studio、vLLM、代理等）。
public static partial class ModelsFileLoader
{
	public static string UserPath(string? agentDir = null) =>
		Path.Combine(agentDir ?? Session.SessionPaths.GetAgentDir(), "models.json");

	public static string ProjectPath(string cwd) =>
		Path.Combine(Path.GetFullPath(cwd), Session.SessionPaths.ConfigDirName, "models.json");

	public sealed record Applied
	{
		public IReadOnlyList<Model> Models { get; init; } = [];

		public IReadOnlyList<VirtualModelDefinition> VirtualModels { get; init; } = [];

		public IReadOnlyDictionary<string, string> ApiKeys { get; init; } = new Dictionary<string, string>();

		public int OverrideCount { get; init; }

		public IReadOnlyDictionary<string, ModelsProviderEntry> ProviderEntries { get; init; } =
			new Dictionary<string, ModelsProviderEntry>();

		/// 读不了或格式不合法时的说明（路径 + 原因）。静默回退会让「模型找不到」无从排查。
		public IReadOnlyList<string> Diagnostics { get; init; } = [];
	}

	/// 加载并应用两个文件；同名时项目条目替换用户条目。
	/// 项目级 <c>.pi/models.json</c> 能改写端点与请求头，因此不受信的项目必须传
	/// <paramref name="includeProject"/> = <c>false</c>（与 settings / 技能同一信任边界）。
	public static Applied Load(string cwd, string? agentDir = null, bool includeProject = true)
	{
		var diagnostics = new List<string>();
		var user = Read(UserPath(agentDir), diagnostics);
		var project = includeProject ? Read(ProjectPath(cwd), diagnostics) : null;
		return Load(user, project, diagnostics);
	}

	/// 复用调用方已经读好的两个文件，避免同一份 models.json 在一次装配里读两遍。
	public static Applied Load(ModelsFile? user, ModelsFile? project, IList<string>? diagnostics = null)
	{
		var collected = diagnostics ?? new List<string>();
		var applied = user is null && project is null ? new Applied() : Apply(user, project, collected);
		return applied with { Diagnostics = collected as IReadOnlyList<string> ?? [.. collected] };
	}

	public static ModelsFile? Read(string path) => Read(path, diagnostics: null);

	/// 与 pi 1.7 一致：无效的 <c>models.json</c> 不能静默忽略，所有模式都要报出来。
	/// 一个类型写错（<c>"contextWindow": "32000"</c>）否则只会表现为「模型找不到」。
	public static ModelsFile? Read(string path, IList<string>? diagnostics)
	{
		if (!File.Exists(path))
		{
			return null;
		}

		try
		{
			return JsonSerializer.Deserialize(PiJson.StripBom(File.ReadAllText(path)), ModelsJsonContext.Default.ModelsFile);
		}
		catch (JsonException exception)
		{
			diagnostics?.Add($"{path}: {exception.Message}");
			return null;
		}
		catch (IOException exception)
		{
			diagnostics?.Add($"{path}: {exception.Message}");
			return null;
		}
	}

	internal static Applied Apply(ModelsFile? user, ModelsFile? project, IList<string>? diagnostics = null)
	{
		var providers = new Dictionary<string, ModelsProviderEntry>(StringComparer.Ordinal);
		foreach (var (name, entry) in user?.Providers ?? new Dictionary<string, ModelsProviderEntry>())
		{
			providers[name] = entry;
		}

		foreach (var (name, entry) in project?.Providers ?? new Dictionary<string, ModelsProviderEntry>())
		{
			providers[name] = entry;
		}

		var models = new List<Model>();
		var virtualModels = new List<VirtualModelDefinition>();
		var apiKeys = new Dictionary<string, string>(StringComparer.Ordinal);

		foreach (var (providerId, entry) in providers)
		{
			if (entry.ApiKey is { Length: > 0 } key)
			{
				var resolved = ResolveValue(key);
				if (resolved is { Length: > 0 })
				{
					apiKeys[providerId] = resolved;
				}
			}

			foreach (var raw in entry.Models ?? [])
			{
				// 一个条目写错只丢这一条，不连累同文件里的其它模型；原因留在诊断里。
				try
				{
					if (raw["virtual"] is JsonObject)
					{
						virtualModels.Add(ToVirtualDefinition(providerId, raw));
					}
					else
					{
						models.Add(ToModel(providerId, entry, raw));
					}
				}
				catch (Exception exception) when (exception is JsonException or InvalidOperationException)
				{
					var id = raw["id"]?.ToString() ?? "?";
					diagnostics?.Add($"models.json: {providerId}/{id}: {exception.Message}");
				}
			}
		}

		var overrideCount = 0;
		foreach (var (_, entry) in user?.ModelOverrides ?? new Dictionary<string, ModelsOverrideEntry>())
		{
			overrideCount++;
		}

		foreach (var (_, entry) in project?.ModelOverrides ?? new Dictionary<string, ModelsOverrideEntry>())
		{
			overrideCount++;
		}

		foreach (var (_, provider) in providers)
		{
			if (provider.ModelOverrides is { Count: > 0 } providerOverrides) overrideCount += providerOverrides.Count;
			if (provider.ImageModelOverrides is { Count: > 0 } imageOverrides) overrideCount += imageOverrides.Count;
			if (provider.ClassifierModelOverrides is { Count: > 0 } classifierOverrides) overrideCount += classifierOverrides.Count;
		}

		return new Applied
		{
			Models = models,
			VirtualModels = virtualModels,
			ApiKeys = apiKeys,
			OverrideCount = overrideCount,
			ProviderEntries = providers,
		};
	}

	public static int ApplyOverrides(ModelRegistry registry, ModelsFile? user, ModelsFile? project)
	{
		if (!HasOverrides(user) && !HasOverrides(project))
		{
			return 0;
		}

		var applied = 0;
		foreach (var existing in registry.List())
		{
			if (ResolveOverride(user, project, existing.Provider, existing.Id, existing.Type) is not { } entry)
			{
				continue;
			}

			var api = string.IsNullOrWhiteSpace(entry.Api) ? existing.Api : entry.Api.Trim();
			var baseUrl = string.IsNullOrWhiteSpace(entry.BaseUrl) ? existing.BaseUrl : entry.BaseUrl.Trim();
			var nextType = entry.Type ?? existing.Type;
			IReadOnlyList<string>? output;
			if (nextType == ModelType.Image)
			{
				output = entry.Output ?? (existing.Type == ModelType.Image ? existing.Output : null) ?? ["image"];
			}
			else
			{
				output = existing.Type == ModelType.Image ? null : existing.Output;
			}

			if (nextType != existing.Type)
			{
				// 旧类型条目留在目录里会多出一个同名模型；先删再按新类型加。
				registry.Remove(existing.Provider, existing.Id, existing.Type);
			}

			registry.Add(existing with
			{
				Name = entry.Name ?? existing.Name,
				Api = api,
				BaseUrl = baseUrl,
				Type = nextType,
				Input = entry.Input ?? existing.Input,
				Output = output,
				Reasoning = entry.Reasoning ?? existing.Reasoning,
				ContextWindow = entry.ContextWindow ?? existing.ContextWindow,
				MaxTokens = entry.MaxTokens ?? existing.MaxTokens,
				Cost = MergeCost(existing.Cost, entry.Cost),
				ThinkingLevelMap = MergeNullableMap(existing.ThinkingLevelMap, entry.ThinkingLevelMap),
				Headers = MergeHeaders(existing.Headers, entry.Headers),
				Compat = DeepSeekCompat.ApplyDefaults(MergeCompat(existing.Compat, entry.Compat), existing.Provider, baseUrl, existing.Id, api),
				InputLimits = MergeInputLimits(existing.InputLimits, entry.InputLimits),
				PromptCache = MergeIntMap(existing.PromptCache, entry.PromptCache),
				SamplingParams = MergeNodes(existing.SamplingParams, entry.SamplingParams),
			});

			applied++;
		}

		return applied;
	}

	private static bool HasOverrides(ModelsFile? file)
	{
		if (file?.ModelOverrides is { Count: > 0 }) return true;
		if (file?.Providers is null) return false;
		foreach (var (_, provider) in file.Providers)
		{
			if (provider.ModelOverrides is { Count: > 0 } ||
				provider.ImageModelOverrides is { Count: > 0 } ||
				provider.ClassifierModelOverrides is { Count: > 0 })
			{
				return true;
			}
		}

		return false;
	}

	/// 根级 modelOverrides 按模型 id 作用于所有供应商；供应商内的 modelOverrides 只作用于该供应商。
	/// <c>modelOverrides</c> 只改 chat，图像与分类器各走自己的覆盖表，避免同 id 的两种模型互相覆盖。
	private static ModelsOverrideEntry? ResolveOverride(
		ModelsFile? user,
		ModelsFile? project,
		string providerId,
		string id,
		ModelType type)
	{
		if (type == ModelType.Image)
		{
			return ResolveProviderMap(user, project, providerId, id, static provider => provider.ImageModelOverrides);
		}

		if (type == ModelType.Classifier)
		{
			return ResolveProviderMap(user, project, providerId, id, static provider => provider.ClassifierModelOverrides);
		}

		ModelsOverrideEntry? entry = null;
		if (user?.ModelOverrides is { } userRoot && userRoot.TryGetValue(id, out var rootEntry)) entry = rootEntry;
		if (user?.Providers is { } userProviders && userProviders.TryGetValue(providerId, out var userProvider) &&
			userProvider.ModelOverrides is { } userOverrides && userOverrides.TryGetValue(id, out var providerEntry)) entry = providerEntry;
		if (project?.ModelOverrides is { } projectRoot && projectRoot.TryGetValue(id, out var projectRootEntry)) entry = projectRootEntry;
		if (project?.Providers is { } projectProviders && projectProviders.TryGetValue(providerId, out var projectProvider) &&
			projectProvider.ModelOverrides is { } projectOverrides && projectOverrides.TryGetValue(id, out var projectProviderEntry)) entry = projectProviderEntry;
		return entry;
	}

	private static ModelsOverrideEntry? ResolveProviderMap(
		ModelsFile? user,
		ModelsFile? project,
		string providerId,
		string id,
		Func<ModelsProviderEntry, IReadOnlyDictionary<string, ModelsOverrideEntry>?> select)
	{
		ModelsOverrideEntry? entry = null;
		if (user?.Providers is { } userProviders && userProviders.TryGetValue(providerId, out var userProvider) &&
			select(userProvider) is { } userMap && userMap.TryGetValue(id, out var userEntry)) entry = userEntry;
		if (project?.Providers is { } projectProviders && projectProviders.TryGetValue(providerId, out var projectProvider) &&
			select(projectProvider) is { } projectMap && projectMap.TryGetValue(id, out var projectEntry)) entry = projectEntry;
		return entry;
	}

	public static int ApplyProviderSettings(ModelRegistry registry, ModelsFile? user, ModelsFile? project)
	{
		var providers = new Dictionary<string, ModelsProviderEntry>(StringComparer.Ordinal);
		foreach (var (name, entry) in user?.Providers ?? new Dictionary<string, ModelsProviderEntry>())
		{
			providers[name] = entry;
		}

		foreach (var (name, entry) in project?.Providers ?? new Dictionary<string, ModelsProviderEntry>())
		{
			providers[name] = entry;
		}

		var applied = 0;
		foreach (var (providerId, entry) in providers)
		{
			if (!string.IsNullOrEmpty(entry.BaseUrl) || entry.Compat is not null || entry.Headers is { Count: > 0 } || entry.AuthHeader is not null)
			{
				// provider 级 headers 也必须叠到内置模型上：Copilot 代理、TokenDance 归因、
				// 自建网关的额外鉴权头都靠它；模型自己的同名头仍然优先。
				var providerHeaders = entry.Headers is { Count: > 0 }
					? entry.Headers.ToDictionary(static pair => pair.Key, static pair => ResolveValue(pair.Value) ?? string.Empty)
					: null;
				foreach (var existing in registry.List(providerId).ToList())
				{
					var baseUrl = string.IsNullOrEmpty(entry.BaseUrl) ? existing.BaseUrl : entry.BaseUrl;
					registry.Add(existing with
					{
						BaseUrl = baseUrl,
						Compat = DeepSeekCompat.ApplyDefaults(MergeNodes(entry.Compat, existing.Compat), providerId, baseUrl, existing.Id, existing.Api),
						Headers = MergeHeaders(providerHeaders, existing.Headers),
						AuthHeader = entry.AuthHeader ?? existing.AuthHeader,
					});
					applied++;
				}
			}
		}

		return applied;
	}

	private static ModelCost MergeCost(ModelCost existing, ModelCostPatch? patch) =>
		patch is null
			? existing
			: new ModelCost
			{
				Input = patch.Input ?? existing.Input,
				Output = patch.Output ?? existing.Output,
				CacheRead = patch.CacheRead ?? existing.CacheRead,
				CacheWrite = patch.CacheWrite ?? existing.CacheWrite,
				ImageOutput = patch.ImageOutput ?? existing.ImageOutput,
				Tiers = existing.Tiers,
			};

	private static Dictionary<string, string?>? MergeNullableMap(
		Dictionary<string, string?>? existing,
		IReadOnlyDictionary<string, string?>? patch)
	{
		if (patch is not { Count: > 0 }) return existing;
		var merged = existing is null
			? new Dictionary<string, string?>(StringComparer.Ordinal)
			: new Dictionary<string, string?>(existing, StringComparer.Ordinal);
		foreach (var (key, value) in patch) merged[key] = value;
		return merged;
	}

	private static Dictionary<string, int>? MergeIntMap(
		Dictionary<string, int>? existing,
		Dictionary<string, int>? patch)
	{
		if (patch is not { Count: > 0 }) return existing;
		var merged = existing is null
			? new Dictionary<string, int>(StringComparer.Ordinal)
			: new Dictionary<string, int>(existing, StringComparer.Ordinal);
		foreach (var (key, value) in patch) merged[key] = value;
		return merged;
	}

	private static JsonObject? MergeCompat(JsonObject? existing, JsonObject? patch)
	{
		if (patch is null) return existing;
		var merged = existing is null ? new JsonObject() : (JsonObject)existing.DeepClone();
		foreach (var (key, value) in patch)
		{
			// 与 pi 的 mergeCompat 同义：嵌套表逐 key 合并，其余字段覆盖。
			if (key is "openRouterRouting" or "vercelGatewayRouting" or "chatTemplateKwargs" or "chatTemplateArgs" &&
				merged[key] is JsonObject baseObject && value is JsonObject patchObject)
			{
				var nested = (JsonObject)baseObject.DeepClone();
				foreach (var (nestedKey, nestedValue) in patchObject)
				{
					nested[nestedKey] = nestedValue?.DeepClone();
				}

				merged[key] = nested;
				continue;
			}

			merged[key] = value?.DeepClone();
		}

		return merged;
	}

	private static JsonObject? MergeInputLimits(JsonObject? existing, JsonObject? patch)
	{
		if (patch is null) return existing;
		var merged = existing is null ? new JsonObject() : (JsonObject)existing.DeepClone();
		foreach (var (key, value) in patch)
		{
			if (key == "images" && merged["images"] is JsonObject baseImages && value is JsonObject patchImages)
			{
				var images = (JsonObject)baseImages.DeepClone();
				foreach (var (imageKey, imageValue) in patchImages)
				{
					if (imageKey == "resize" && images["resize"] is JsonObject baseResize && imageValue is JsonObject patchResize)
					{
						var resize = (JsonObject)baseResize.DeepClone();
						foreach (var (resizeKey, resizeValue) in patchResize)
						{
							resize[resizeKey] = resizeValue?.DeepClone();
						}

						images["resize"] = resize;
						continue;
					}

					images[imageKey] = imageValue?.DeepClone();
				}

				merged["images"] = images;
				continue;
			}

			merged[key] = value?.DeepClone();
		}

		return merged;
	}

	private static JsonObject? MergeNodes(JsonObject? existing, JsonObject? patch)
	{
		if (patch is null)
		{
			return existing;
		}

		var merged = existing is null ? new JsonObject() : (JsonObject)existing.DeepClone();
		foreach (var (key, value) in patch)
		{
			merged[key] = value?.DeepClone();
		}

		return merged;
	}

	private static VirtualModelDefinition ToVirtualDefinition(string providerId, JsonObject raw)
	{
		var id = raw["id"]?.GetValue<string>()
			?? throw new InvalidOperationException($"A virtual model of provider '{providerId}' in models.json has no id");
		if (raw["virtual"] is not JsonObject settings)
		{
			throw new InvalidOperationException($"Virtual model '{providerId}/{id}' has no virtual settings");
		}

		var target = settings["model"]?.GetValue<string>();
		var (routeSource, routeTimeoutMs) = RouteSource(settings["route"]);
		if (target is null && routeSource is null)
		{
			throw new InvalidOperationException(
				$"Virtual model '{providerId}/{id}' must declare either a target model or a route script");
		}

		var thinking = settings["thinkingLevel"]?.GetValue<string>();
		var levels = StringArray(settings["thinkingLevels"]);
		var input = StringArray(settings["input"] ?? raw["input"]);

		return new VirtualModelDefinition
		{
			Provider = providerId,
			Id = id,
			Name = raw["name"]?.GetValue<string>() is { Length: > 0 } name ? name : id,
			ThinkingLevels = levels.Count > 0 ? levels : [ThinkingLevels.Off],
			Input = input.Count > 0 ? input : ["text", "image"],
			ContextWindow = raw["contextWindow"]?.GetValue<int>() ?? 0,
			MaxTokens = raw["maxTokens"]?.GetValue<int>() ?? 0,
			Route = routeSource is not null
				? VirtualModelScript.Create(providerId, id, routeSource, routeTimeoutMs)
				: VirtualModels.StaticRoute(target!, thinking),
		};
	}

	/// <c>virtual.route</c> 可以是源码字符串，或 <c>{ "code": "...", "timeoutMs": 2000 }</c>。
	private static (string? Source, int? TimeoutMs) RouteSource(JsonNode? node)
	{
		if (node is JsonValue value && value.TryGetValue<string>(out var source) && !string.IsNullOrWhiteSpace(source))
		{
			return (source, null);
		}

		if (node is JsonObject settings)
		{
			var code = settings["code"]?.GetValue<string>() ?? settings["source"]?.GetValue<string>();
			if (code is { Length: > 0 })
			{
				return (code, settings["timeoutMs"]?.GetValue<int>());
			}
		}

		return (null, null);
	}

	private static IReadOnlyList<string> StringArray(JsonNode? node)
	{
		if (node is not JsonArray array)
		{
			return [];
		}

		var values = new List<string>();
		foreach (var item in array)
		{
			if (item?.GetValue<string>() is { Length: > 0 } value)
			{
				values.Add(value);
			}
		}

		return values;
	}

	private static Model ToModel(string providerId, ModelsProviderEntry provider, JsonObject raw)
	{
		var id = raw["id"]?.GetValue<string>()
			?? throw new InvalidOperationException($"A model of provider '{providerId}' in models.json has no id");

		var model = JsonSerializer.Deserialize(raw, ModelsJsonContext.Default.Model) ?? new Model();
		var nonChat = model.Type is ModelType.Image or ModelType.Classifier;
		Model? replaced = null;
		if (nonChat &&
			(string.IsNullOrWhiteSpace(model.Api) ||
				string.IsNullOrWhiteSpace(FirstNonEmpty(model.BaseUrl, provider.BaseUrl))))
		{
			replaced = ModelRegistry.LoadDefault().Get(providerId, id, model.Type);
		}

		if (nonChat && string.IsNullOrWhiteSpace(model.Api) && string.IsNullOrWhiteSpace(replaced?.Api))
		{
			// provider.api 只管 chat 模型；图像与分类器必须各自声明协议，或替换同类型同 id 的内置模型继承它。
			throw new InvalidOperationException(
				$"Provider {providerId}, model {id}: no \"api\" specified. Set it on the {model.Type.ToString().ToLowerInvariant()} model.");
		}

		var api = nonChat
			? FirstNonEmpty(model.Api, replaced?.Api)!
			: FirstNonEmpty(model.Api, provider.Api) ?? "openai-completions";
		if (ModelApiTypes.KindOf(api) is { } apiKind && apiKind != model.Type)
		{
			var kind = apiKind == ModelType.Image ? "an image" : apiKind == ModelType.Classifier ? "a classifier" : "a chat";
			var fix = apiKind == ModelType.Chat
				? "Remove \"type\" or set it to \"chat\""
				: $"Set \"type\": \"{apiKind.ToString().ToLowerInvariant()}\"";
			throw new InvalidOperationException(
				$"Provider {providerId}, model {id}: \"{api}\" is {kind} API. {fix}.");
		}

		var baseUrl = FirstNonEmpty(FirstNonEmpty(model.BaseUrl, provider.BaseUrl), replaced?.BaseUrl) ?? string.Empty;
		if (nonChat && string.IsNullOrEmpty(baseUrl))
		{
			throw new InvalidOperationException(
				$"Provider {providerId}, model {id}: no \"baseUrl\" specified. Set it on the model or the provider.");
		}

		if (model.Type == ModelType.Classifier && model.ContextWindow <= 0)
		{
			throw new InvalidOperationException($"Provider {providerId}, model {id}: invalid contextWindow");
		}

		if (model.Type == ModelType.Image && model.Output is null)
		{
			model = model with { Output = ["image"] };
		}

		return model with
		{
			Id = id,
			Provider = providerId,
			Api = api,
			BaseUrl = baseUrl,
			Name = string.IsNullOrEmpty(model.Name) ? id : model.Name,
			Compat = DeepSeekCompat.ApplyDefaults(MergeNodes(provider.Compat, model.Compat), providerId, baseUrl, id, api),
			Headers = MergeHeaders(provider.Headers is null
				? null
				: provider.Headers.ToDictionary(static pair => pair.Key, static pair => ResolveValue(pair.Value) ?? string.Empty), model.Headers),
			AuthHeader = provider.AuthHeader ?? false,
		};
	}

	private static Dictionary<string, string>? MergeHeaders(
		Dictionary<string, string>? first,
		IReadOnlyDictionary<string, string>? second)
	{
		if (first is null && second is null)
		{
			return null;
		}

		var merged = first is null
			? new Dictionary<string, string>(StringComparer.Ordinal)
			: new Dictionary<string, string>(first, StringComparer.Ordinal);

		foreach (var (name, value) in second ?? new Dictionary<string, string>())
		{
			merged[name] = value;
		}

		return merged;
	}

	private static string? FirstNonEmpty(string? first, string? second) =>
		!string.IsNullOrEmpty(first) ? first : !string.IsNullOrEmpty(second) ? second : null;

	/// 展开配置值里的 <c>$NAME</c>/<c>${NAME}</c>；<c>!command</c> 按凭据命令规则执行。
	/// 请求前的探测与加载配置走同一份解析，界面不需要另写一套。
	public static string? ResolveValue(string? value)
	{
		if (value is { Length: > 1 } && value[0] == '!')
		{
			var command = value[1..].Trim();
			return command.Length == 0 ? null : PiWeft.Ai.Auth.AuthStore.ExecuteCommandKey(command) ?? value;
		}

		return Interpolate(value);
	}

	/// 展开 <c>$NAME</c> 与 <c>${NAME}</c>。以 <c>!command</c> 开头的形式（pi 会在请求时执行 shell 命令）
	/// 在本端口中有意不执行。
	internal static string? Interpolate(string? value)
	{
		if (string.IsNullOrEmpty(value) || !value.Contains('$', StringComparison.Ordinal))
		{
			return value;
		}

		return InterpolationPattern().Replace(value, static match =>
			Environment.GetEnvironmentVariable(match.Groups["name"].Value) ?? string.Empty);
	}

	[System.Text.RegularExpressions.GeneratedRegex(@"\$\{?(?<name>[A-Za-z_][A-Za-z0-9_]*)\}?")]
	private static partial System.Text.RegularExpressions.Regex InterpolationPattern();
}

[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	WriteIndented = true,
	ReadCommentHandling = JsonCommentHandling.Skip,
	AllowTrailingCommas = true)]
[JsonSerializable(typeof(ModelsFile))]
[JsonSerializable(typeof(ModelsProviderEntry))]
[JsonSerializable(typeof(ModelsOverrideEntry))]
[JsonSerializable(typeof(Model))]
[JsonSerializable(typeof(ModelCost))]
internal partial class ModelsJsonContext : JsonSerializerContext
{
	// 保留源生成选项，只替换编码器。
	static ModelsJsonContext()
	{
		Default = new ModelsJsonContext(CreateOptions(Default));
	}

	private static JsonSerializerOptions CreateOptions(ModelsJsonContext defaultContext) =>
		new(defaultContext.GeneratedSerializerOptions!)
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		};
}
