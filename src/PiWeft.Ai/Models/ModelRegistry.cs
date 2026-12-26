using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using PiWeft.Ai.Json;

namespace PiWeft.Ai;

/// provider 模型的目录。默认注册表加载上游 pi 版本固定的模型目录，
/// 以内嵌资源 <c>Resources/models.json</c> 的形式存在，因此离线与 NativeAOT 环境都能用。
public sealed class ModelRegistry
{
	/// 内嵌目录的资源名后缀；在线目录更新用它校验兜底基线。
	public const string EmbeddedCatalogResourceSuffix = "Resources.models.json";

	private const string EmbeddedCatalogMetaResourceSuffix = "Resources.models.meta.json";

	private readonly Dictionary<string, Model> _byKey = new(StringComparer.Ordinal);
	private readonly Dictionary<string, List<Model>> _byProvider = new(StringComparer.Ordinal);
	private readonly Dictionary<string, VirtualModelDefinition> _virtual = new(StringComparer.Ordinal);

	// 目录在启动时填好，之后基本只读；桌面每次打开模型选择器都会问一遍 List/ChatModels/FindById。
	// 缓存成不可变快照：Add/Remove 清空，旧引用继续指向旧快照（语义不变）。
	private volatile IReadOnlyList<Model>? _allCache;
	private readonly ConcurrentDictionary<string, IReadOnlyList<Model>> _providerCache = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<ModelType, IReadOnlyList<Model>> _typeCache = new();
	private readonly ConcurrentDictionary<string, IReadOnlyList<Model>> _idCache = new(StringComparer.Ordinal);

	private int _cacheVersion;

	private void InvalidateCaches()
	{
		// 版本号在清空之前推进：并发读可能在清空后把旧快照写回，版本校验会挡住。
		Interlocked.Increment(ref _cacheVersion);
		// 目录加载期会逐个 Add，缓存还没建起来；直接跳过，省掉 1800 次清空。
		if (_allCache is null && _providerCache.IsEmpty && _typeCache.IsEmpty && _idCache.IsEmpty)
		{
			return;
		}

		_allCache = null;
		_providerCache.Clear();
		_typeCache.Clear();
		_idCache.Clear();
	}

	public int Count => _byKey.Count;

	public IReadOnlyCollection<string> Providers => _byProvider.Keys;

	public ModelRegistry()
	{
	}

	public void Add(Model model)
	{
		ArgumentNullException.ThrowIfNull(model);
		var key = Key(model.Provider, model.Id, model.Type);
		if (!VirtualModels.IsVirtual(model) && model.Type == ModelType.Chat)
		{
			_virtual.Remove(Key(model.Provider, model.Id, ModelType.Chat));
		}

		_byKey[key] = model;
		if (!_byProvider.TryGetValue(model.Provider, out var list))
		{
			list = [];
			_byProvider[model.Provider] = list;
		}

		// 同 id 的不同类型共存（chat 与 classifier/image 可同名）；只有同类型同 id 才覆盖。
		list.RemoveAll(m => string.Equals(m.Id, model.Id, StringComparison.Ordinal) && m.Type == model.Type);
		list.Add(model);
		InvalidateCaches();
	}

	/// 按 id 找模型；同名时优先对话模型，没有才回落到唯一的非对话模型。
	public Model? Get(string provider, string id)
	{
		if (_byKey.TryGetValue(Key(provider, id, ModelType.Chat), out var chat))
		{
			return chat;
		}

		Model? fallback = null;
		if (_byKey.TryGetValue(Key(provider, id, ModelType.Image), out var image))
		{
			fallback = image;
		}

		if (_byKey.TryGetValue(Key(provider, id, ModelType.Classifier), out var classifier))
		{
			return fallback is null ? classifier : null;
		}

		return fallback;
	}

	/// 按 provider、id 与类型精确定位模型。
	public Model? Get(string provider, string id, ModelType type) =>
		_byKey.TryGetValue(Key(provider, id, type), out var model) ? model : null;

	public void AddVirtual(VirtualModelDefinition definition)
	{
		ArgumentNullException.ThrowIfNull(definition);
		var key = Key(definition.Provider, definition.Id, ModelType.Chat);
		if (_byKey.TryGetValue(key, out var existing) && !VirtualModels.IsVirtual(existing))
		{
			throw new InvalidOperationException(
				$"Virtual model {definition.Provider}/{definition.Id} conflicts with a physical model.");
		}

		_virtual[key] = definition;
		Add(VirtualModels.CreateCatalogModel(definition));
	}

	public VirtualModelDefinition? Virtual(string provider, string id) =>
		_virtual.TryGetValue(Key(provider, id, ModelType.Chat), out var definition) ? definition : null;

	public bool RemoveVirtual(string provider, string id)
	{
		var key = Key(provider, id, ModelType.Chat);
		if (!_virtual.Remove(key))
		{
			return false;
		}

		return Remove(provider, id);
	}

	public bool Remove(string provider, string id)
	{
		_virtual.Remove(Key(provider, id, ModelType.Chat));
		var removed = _byKey.Remove(Key(provider, id, ModelType.Chat)) |
			_byKey.Remove(Key(provider, id, ModelType.Image)) |
			_byKey.Remove(Key(provider, id, ModelType.Classifier));
		if (!removed)
		{
			return false;
		}

		if (_byProvider.TryGetValue(provider, out var list))
		{
			list.RemoveAll(model => string.Equals(model.Id, id, StringComparison.Ordinal));
			if (list.Count == 0)
			{
				_byProvider.Remove(provider);
			}
		}

		InvalidateCaches();
		return true;
	}

	/// 按类型移除模型；覆盖把 chat 改成 image 时旧类型条目要一起清掉。
	public bool Remove(string provider, string id, ModelType type)
	{
		if (type == ModelType.Chat)
		{
			_virtual.Remove(Key(provider, id, ModelType.Chat));
		}

		if (!_byKey.Remove(Key(provider, id, type)))
		{
			return false;
		}

		if (_byProvider.TryGetValue(provider, out var list))
		{
			list.RemoveAll(model => string.Equals(model.Id, id, StringComparison.Ordinal) && model.Type == type);
			if (list.Count == 0)
			{
				_byProvider.Remove(provider);
			}
		}

		InvalidateCaches();
		return true;
	}

	public IReadOnlyList<Model> List(string? provider = null)
	{
		if (provider is null)
		{
			if (_allCache is { } cached) return cached;
			var version = Volatile.Read(ref _cacheVersion);
			var built = new List<Model>(_byKey.Values);
			// 构建期间目录可能被改：版本不一致就不写回缓存，下次重算。
			if (Volatile.Read(ref _cacheVersion) == version) _allCache = built;
			return built;
		}

		if (_providerCache.TryGetValue(provider, out var providerCached)) return providerCached;
		var providerVersion = Volatile.Read(ref _cacheVersion);
		var list = _byProvider.TryGetValue(provider, out var models) ? new List<Model>(models) : [];
		if (Volatile.Read(ref _cacheVersion) == providerVersion) _providerCache.TryAdd(provider, list);
		return list;
	}

	public IReadOnlyList<Model> ChatModels(string? provider = null) => OfType(provider, ModelType.Chat);

	public IReadOnlyList<Model> ImageModels(string? provider = null) => OfType(provider, ModelType.Image);

	public IReadOnlyList<Model> ClassifierModels(string? provider = null) => OfType(provider, ModelType.Classifier);

	private IReadOnlyList<Model> OfType(string? provider, ModelType type)
	{
		if (provider is not null)
		{
			// 按 provider 过滤是选择器的小集合查询，缓存的是全量按类型表之外的另一维，直接算。
			return [.. List(provider).Where(model => model.Type == type)];
		}

		if (_typeCache.TryGetValue(type, out var cached)) return cached;
		var version = Volatile.Read(ref _cacheVersion);
		var built = new List<Model>();
		foreach (var model in _byKey.Values)
		{
			if (model.Type == type) built.Add(model);
		}

		if (Volatile.Read(ref _cacheVersion) == version) _typeCache.TryAdd(type, built);
		return built;
	}

	public Model? Resolve(string providerOrModel, string? modelId = null, ModelType? type = null)
	{
		if (modelId is not null)
		{
			return type is { } requestedType ? Get(providerOrModel, modelId, requestedType) : Get(providerOrModel, modelId);
		}

		if (type is { } explicitType)
		{
			var slashIndex = providerOrModel.IndexOf('/');
			if (slashIndex > 0 && Get(providerOrModel[..slashIndex], providerOrModel[(slashIndex + 1)..], explicitType) is { } qualifiedTyped)
			{
				return qualifiedTyped;
			}

			var typed = FindById(providerOrModel, explicitType);
			return typed.Count == 1 ? typed[0] : null;
		}

		// "provider/id" 直接解析：同名时对话模型优先，否则唯一的非对话模型。
		var slash = providerOrModel.IndexOf('/');
		if (slash > 0 && Get(providerOrModel[..slash], providerOrModel[(slash + 1)..]) is { } qualified)
		{
			return qualified;
		}

		var chats = FindById(providerOrModel, ModelType.Chat);
		if (chats.Count > 0)
		{
			return chats.Count == 1 ? chats[0] : null;
		}

		var all = FindById(providerOrModel);
		return all.Count == 1 ? all[0] : null;
	}

	public IReadOnlyList<Model> FindById(string modelId) => FindById(modelId, type: null);

	public IReadOnlyList<Model> FindById(string modelId, ModelType? type)
	{
		var cacheKey = type is { } requestedType ? $"{modelId}\u0000{(int)requestedType}" : modelId;
		if (_idCache.TryGetValue(cacheKey, out var cached)) return cached;
		var version = Volatile.Read(ref _cacheVersion);
		var matches = new List<Model>();
		foreach (var candidate in _byKey.Values)
		{
			if (string.Equals(candidate.Id, modelId, StringComparison.Ordinal) &&
				(type is { } expectedType ? candidate.Type == expectedType : true))
			{
				matches.Add(candidate);
			}
		}

		if (Volatile.Read(ref _cacheVersion) == version) _idCache.TryAdd(cacheKey, matches);
		return matches;
	}

	/// 内部复合键：对话模型保持 <c>provider/id</c>，其他类型加类型后缀，让同名不同类共存。
	private static string Key(string provider, string id, ModelType type) =>
		type == ModelType.Chat ? $"{provider}/{id}" : $"{provider}/{id}\u0000{(int)type}";

	/// 打开内嵌模型目录。调用方负责释放。
	public static Stream OpenEmbeddedCatalog()
	{
		var assembly = typeof(ModelRegistry).Assembly;
		var name = Array.Find(assembly.GetManifestResourceNames(), n => n.EndsWith(EmbeddedCatalogResourceSuffix, StringComparison.Ordinal))
			?? throw new InvalidOperationException($"embedded model catalog '{EmbeddedCatalogResourceSuffix}' is missing");

		return assembly.GetManifestResourceStream(name)
			?? throw new InvalidOperationException($"embedded model catalog '{name}' could not be opened");
	}

	// 内嵌目录解析一次就好：每次 LoadDefault 都反序列化 1800 多个模型要 25 ms、4 MiB，
	// 而 Model 是不可变记录，共享解析结果不会让注册表之间互相影响。
	private static readonly Lazy<IReadOnlyDictionary<string, List<Model>>> EmbeddedProviders =
		new(LoadEmbeddedProviders);

	/// 内嵌目录已解析的 provider 分组；在线目录的状态检查复用同一份，不重复反序列化。
	internal static IReadOnlyDictionary<string, List<Model>> EmbeddedCatalogProviders => EmbeddedProviders.Value;

	/// 内嵌目录数据清单里的生成时间；用来拒绝比内置数据更旧的远程目录缓存。
	internal static DateTimeOffset? EmbeddedCatalogGeneratedAt => EmbeddedMeta.Value;

	private static readonly Lazy<DateTimeOffset?> EmbeddedMeta = new(LoadEmbeddedGeneratedAt);

	private static DateTimeOffset? LoadEmbeddedGeneratedAt()
	{
		var assembly = typeof(ModelRegistry).Assembly;
		var name = Array.Find(assembly.GetManifestResourceNames(),
			n => n.EndsWith(EmbeddedCatalogMetaResourceSuffix, StringComparison.Ordinal));
		if (name is null)
		{
			return null;
		}

		try
		{
			using var stream = assembly.GetManifestResourceStream(name);
			if (stream is null)
			{
				return null;
			}

			using var document = JsonDocument.Parse(stream);
			if (document.RootElement.TryGetProperty("generatedAt", out var value) &&
				value.ValueKind == JsonValueKind.String &&
				DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
					DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
			{
				return parsed;
			}
		}
		catch (Exception exception) when (exception is JsonException or IOException or FormatException)
		{
			// 元数据损坏时退化为不按时间过滤缓存，不影响目录本身可用。
		}

		return null;
	}

	/// 读取内嵌模型目录的新注册表。
	public static ModelRegistry LoadDefault()
	{
		var registry = new ModelRegistry();
		registry.AddCatalog(EmbeddedProviders.Value);
		return registry;
	}

	private static IReadOnlyDictionary<string, List<Model>> LoadEmbeddedProviders()
	{
		using var stream = OpenEmbeddedCatalog();
		var providers = JsonSerializer.Deserialize(stream, PiJsonContext.Default.DictionaryStringListModel)
			?? throw new JsonException("model catalog was empty");
		foreach (var (providerId, models) in providers)
		{
			if (models is null)
			{
				throw new JsonException($"model catalog provider '{providerId}' has no models array");
			}

			for (var index = 0; index < models.Count; index++)
			{
				var model = models[index];
				if (model is null) continue;
				var normalized = string.Equals(model.Provider, providerId, StringComparison.Ordinal)
					? model
					: model with { Provider = providerId };
				models[index] = SanitizeCost(normalized);
			}
		}

		return providers;
	}

	/// 合并一份 <c>provider → 模型</c> 目录，格式与内嵌 <c>models.json</c> 相同。
	/// 条目缺 id 时整份拒绝：在线目录是一个文件，缺字段通常意味着下载被截断，
	/// 半份目录比没有目录更难排查。provider 以分组键为准。
	/// <returns>合入的模型数。</returns>
	public int AddCatalog(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream);
		var providers = JsonSerializer.Deserialize(stream, PiJsonContext.Default.DictionaryStringListModel)
			?? throw new JsonException("model catalog was empty");
		return AddCatalog(providers);
	}

	/// 合并已解析的 provider 目录。覆盖层读取时已经解析过一次，用它复用结果，
	/// 不再为同一份 JSON 付第二次反序列化成本。
	/// <returns>合入的模型数。</returns>
	public int AddCatalog(IReadOnlyDictionary<string, List<Model>> providers)
	{
		ArgumentNullException.ThrowIfNull(providers);
		var incoming = new List<Model>();
		foreach (var (providerId, models) in providers)
		{
			if (string.IsNullOrWhiteSpace(providerId))
			{
				throw new JsonException("model catalog has an empty provider id");
			}

			if (models is null)
			{
				throw new JsonException($"model catalog provider '{providerId}' has no models array");
			}

			foreach (var model in models)
			{
				if (model is null)
				{
					throw new JsonException($"model catalog entry of '{providerId}' is null");
				}

				if (string.IsNullOrWhiteSpace(model.Id))
				{
					throw new JsonException($"model catalog entry of '{providerId}' has an empty id");
				}

				// OpenRouter 对 openrouter/auto 之类的路由模型报 -1 作为「价格取决于它选中的模型」的
				// 占位值；pi 把负价一律当 0（否则界面会显示 -$1,000,000/1M）。
				var normalized = string.Equals(model.Provider, providerId, StringComparison.Ordinal)
					? model
					: model with { Provider = providerId };
				incoming.Add(SanitizeCost(normalized));
			}
		}

		if (incoming.Count == 0)
		{
			throw new JsonException("model catalog has no models");
		}

		// 空注册表批量装目录时没有重名要清：直接填表并最后清一次缓存，省掉 1800 次
		// RemoveAll/InvalidateCaches。非空注册表仍走 Add，保持逐条覆盖语义。
		if (_byKey.Count == 0)
		{
			foreach (var model in incoming)
			{
				var key = Key(model.Provider, model.Id, model.Type);
				if (!_byProvider.TryGetValue(model.Provider, out var list))
				{
					list = [];
					_byProvider[model.Provider] = list;
				}

				// 同类型同 id 重复时后者覆盖前者；不同类型同名各留一条。
				if (_byKey.ContainsKey(key))
				{
					list.RemoveAll(candidate => string.Equals(candidate.Id, model.Id, StringComparison.Ordinal) && candidate.Type == model.Type);
				}

				_byKey[key] = model;
				list.Add(model);
			}

			InvalidateCaches();
			return incoming.Count;
		}

		foreach (var model in incoming)
		{
			Add(model);
		}

		return incoming.Count;
	}

	internal static Model SanitizeCost(Model model)
	{
		var cost = model.Cost;
		if (cost.Input >= 0 && cost.Output >= 0 && cost.CacheRead >= 0 && cost.CacheWrite >= 0)
		{
			return model;
		}

		return model with
		{
			Cost = cost with
			{
				Input = Math.Max(0, cost.Input),
				Output = Math.Max(0, cost.Output),
				CacheRead = Math.Max(0, cost.CacheRead),
				CacheWrite = Math.Max(0, cost.CacheWrite),
			},
		};
	}

}
