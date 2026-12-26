using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using PiWeft.Ai.Auth;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.CodingAgent.Models;

public static class ModelCatalogStore
{
	public const string CatalogBaseUrl = "https://pi.dev";
	private const int MaxResponseBytes = 4 * 1024 * 1024;
	private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
	private static readonly string[] AccountProviders = ["openrouter", "radius", "github-copilot"];

	private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
	{
		PooledConnectionLifetime = TimeSpan.FromMinutes(5),
		AutomaticDecompression = DecompressionMethods.All,
		ConnectTimeout = TimeSpan.FromSeconds(10),
	})
	{
		Timeout = Timeout.InfiniteTimeSpan,
	};

	private sealed class RefreshState
	{
		public int Generation { get; init; }

		public required CancellationTokenSource Cancellation { get; init; }
	}

	// 保护代际表与 models-store.json 的读改写：每个 provider 独立跑网络，落盘时按 provider 合并。
	private static readonly object RefreshGate = new();
	private static readonly Dictionary<string, RefreshState> Refreshes = new(StringComparer.Ordinal);
	private static readonly Dictionary<string, int> Generations = new(StringComparer.Ordinal);

	public static string PathFor(string? agentDir = null) =>
		Path.Combine(agentDir ?? SessionPaths.GetAgentDir(), "models-store.json");

	public static int LoadCached(ModelRegistry registry, string? agentDir = null)
	{
		var root = ReadRoot(agentDir);
		if (root?["providers"] is not JsonObject providers)
		{
			return 0;
		}

		var added = 0;
		foreach (var (providerId, node) in providers)
		{
			if (node?["models"] is not JsonArray models || IsForeignGateway(providerId, node))
			{
				continue;
			}

			var personalized = IsPersonalized(node);
			// 凭证个性化目录直接来自账号；普通 pi.dev 目录必须比内嵌模型数据新才覆盖。
			if (!personalized && !RemoteCatalogIsNewer(node))
			{
				continue;
			}

			if (personalized) IfPersonalized(node, providerId, registry);
			MigrateOpenRouterChatImages(models);

			foreach (var raw in models)
			{
				if (raw is not JsonObject obj)
				{
					continue;
				}

				try
				{
					var model = JsonSerializer.Deserialize(obj, ModelsJsonContext.Default.Model);
					if (model is null || string.IsNullOrEmpty(model.Id))
					{
						continue;
					}

					var template = registry.Resolve(providerId, model.Id, model.Type) ??
						registry.List(providerId).FirstOrDefault(item => item.Type == model.Type) ??
						registry.List(providerId).FirstOrDefault();
					registry.Add(model with
					{
						Provider = providerId,
						Name = string.IsNullOrEmpty(model.Name) ? model.Id : model.Name,
						Api = string.IsNullOrEmpty(model.Api) ? template?.Api ?? "openai-completions" : model.Api,
						BaseUrl = string.IsNullOrEmpty(model.BaseUrl) ? template?.BaseUrl ?? string.Empty : model.BaseUrl,
						Headers = model.Headers ?? template?.Headers,
					});
					added++;
				}
				catch (JsonException)
				{
					// 单条坏数据不影响其它模型。
				}
			}
		}

		return added;
	}

	private static bool IsPersonalized(JsonNode? node) =>
		node?["personalized"] is JsonValue marker &&
		marker.TryGetValue<bool>(out var personalized) &&
		personalized;

	private static bool RemoteCatalogIsNewer(JsonNode? node)
	{
		// 内嵌数据没有清单时间（手改或旧资源）时保持原来的覆盖行为。
		var generatedAt = ModelRegistry.EmbeddedCatalogGeneratedAt;
		if (generatedAt is null)
		{
			return true;
		}

		if (node?["lastModified"] is not JsonValue value || !value.TryGetValue<long>(out var lastModified) ||
			lastModified <= 0)
		{
			return false;
		}

		return lastModified > generatedAt.Value.ToUnixTimeMilliseconds();
	}

	private static bool LastModifiedIsNewer(long lastModified)
	{
		var generatedAt = ModelRegistry.EmbeddedCatalogGeneratedAt;
		return generatedAt is null || lastModified > generatedAt.Value.ToUnixTimeMilliseconds();
	}

	private static void Report(Action<string>? onError, string message)
	{
		if (onError is null) return;
		lock (onError)
		{
			onError(message);
		}
	}

	/// 账号级/过滤后的目录是整份替换，不是叠在内置条目上；否则被账号挡掉的 chat 模型仍留在目录里。
	private static void IfPersonalized(JsonNode node, string providerId, ModelRegistry registry)
	{
		if (!IsPersonalized(node))
		{
			return;
		}

		foreach (var existing in registry.List(providerId).ToList())
		{
			registry.Remove(providerId, existing.Id);
		}
	}

	/// <summary>
	/// pi 1.7 及更早把 OpenRouter 的 chat completions 图像模型存成 <c>openrouter-images</c>；
	/// 这个名字现在指 POST /images。存下的列表里同时没有新名字时，整份旧列表按 chat 图像改回来；
	/// 重命名之后存的列表一定带 <c>openrouter-chat-images</c>，不会被误改。
	/// </summary>
	private static void MigrateOpenRouterChatImages(JsonArray models)
	{
		static string? ApiOf(JsonNode? node) => node?["api"]?.GetValue<string>();

		var nodes = models.OfType<JsonObject>().ToArray();
		if (!nodes.Any(node => ApiOf(node) == "openrouter-images") ||
			nodes.Any(node => ApiOf(node) == "openrouter-chat-images"))
		{
			return;
		}

		foreach (var node in nodes)
		{
			if (ApiOf(node) == "openrouter-images")
			{
				node["api"] = "openrouter-chat-images";
			}
		}
	}

	public static async Task<bool> RefreshAccountCatalogAsync(
		string provider,
		string? agentDir = null,
		HttpMessageHandler? handler = null,
		CancellationToken cancellationToken = default)
	{
		if (provider is not ("openrouter" or "radius" or "github-copilot"))
		{
			return false;
		}

		using var client = handler is null ? null : new HttpClient(handler);
		var http = client ?? SharedClient;
		if (provider == "openrouter")
		{
			var key = await ResolveOpenRouterKeyAsync(agentDir, cancellationToken).ConfigureAwait(false);
			if (key is not { Length: > 0 })
			{
				return false;
			}

			var (generation, state, token) = BeginRefresh(provider, cancellationToken);
			try
			{
				var baseline = ModelRegistry.LoadDefault();
				AddCachedOpenRouterModels(baseline, ReadRoot(agentDir)?["providers"]?["openrouter"] as JsonObject);
				var node = await BuildOpenRouterNodeAsync(http, baseline, key, agentDir, token)
					.ConfigureAwait(false);
				return node is not null && ReplaceProviderNode(provider, generation, agentDir, node);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				return false;
			}
			finally
			{
				EndRefresh(provider, generation, state);
			}
		}

		if (provider == "radius")
		{
			var (generation, state, token) = BeginRefresh(provider, cancellationToken);
			try
			{
				var credential = await ReadRadiusCredentialAsync(agentDir, token).ConfigureAwait(false);
				if (credential is null)
				{
					return false;
				}

				var node = await BuildRadiusNodeAsync(http, credential, token).ConfigureAwait(false);
				return node is not null && ReplaceProviderNode(provider, generation, agentDir, node);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				return false;
			}
			finally
			{
				EndRefresh(provider, generation, state);
			}
		}

		var (copilotGeneration, copilotState, copilotToken) = BeginRefresh(provider, cancellationToken);
		try
		{
			var credential = await ReadGitHubCopilotCredentialAsync(agentDir, copilotToken).ConfigureAwait(false);
			if (credential is null)
			{
				return false;
			}

			var node = await BuildGitHubCopilotNodeAsync(http, credential, copilotToken).ConfigureAwait(false);
			return node is not null && ReplaceProviderNode(provider, copilotGeneration, agentDir, node);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return false;
		}
		finally
		{
			EndRefresh(provider, copilotGeneration, copilotState);
		}
	}

	public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(6);

	/// 是否该刷了：缓存里任意一个 provider 过期、缺时间戳或属于别的 Radius 网关时返回 true。
	/// 节流按 provider 判断，一个刚刷过的供应商不再拖住其它供应商。
	public static bool ShouldRefresh(string? agentDir = null, TimeSpan? interval = null, DateTimeOffset? now = null)
	{
		var root = ReadRoot(agentDir);
		if (root?["providers"] is not JsonObject providers || providers.Count == 0)
		{
			return true;
		}

		var stamp = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
		var window = (long)(interval ?? RefreshInterval).TotalMilliseconds;
		foreach (var (providerId, node) in providers)
		{
			if (IsForeignGateway(providerId, node) || !IsFreshNode(node, window, stamp))
			{
				return true;
			}
		}

		return false;
	}

	/// 单个 provider 是否需要刷新；没有缓存、缺字段、时间戳在未来或属于别的网关都视为该刷。
	public static bool ShouldRefreshProvider(
		string provider,
		string? agentDir = null,
		TimeSpan? interval = null,
		DateTimeOffset? now = null)
	{
		var node = ReadRoot(agentDir)?["providers"]?[provider];
		if (node is null)
		{
			return true;
		}

		if (IsForeignGateway(provider, node))
		{
			return true;
		}

		var stamp = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
		var window = (long)(interval ?? RefreshInterval).TotalMilliseconds;
		return !IsFreshNode(node, window, stamp);
	}

	private static bool IsFreshNode(JsonNode? node, long windowMs, long nowMs)
	{
		if (node is not JsonObject obj)
		{
			return false;
		}

		if (obj["checkedAt"] is not JsonValue checkedValue || !checkedValue.TryGetValue<long>(out var checkedAt) || checkedAt <= 0)
		{
			return false;
		}

		if (checkedAt > nowMs)
		{
			return false;
		}

		// 普通 pi.dev 目录缺少 lastModified 时不能拿来判断新旧，下次必须重拉；
		// 账号个性化目录只有 checkedAt，按 checkedAt 节流。
		if (!IsPersonalized(obj) &&
			(obj["lastModified"] is not JsonValue modifiedValue || !modifiedValue.TryGetValue<long>(out _)))
		{
			return false;
		}

		return nowMs - checkedAt < windowMs;
	}

	/// 取消某个 provider 正在进行的刷新并让其结果作废（退出登录、切换账号时调用）。
	public static void CancelProviderRefresh(string provider)
	{
		CancellationTokenSource? cancellation = null;
		lock (RefreshGate)
		{
			if (Refreshes.Remove(provider, out var state))
			{
				cancellation = state.Cancellation;
			}
		}

		if (cancellation is not null)
		{
			try
			{
				cancellation.Cancel();
			}
			catch (ObjectDisposedException)
			{
			}
		}
	}

	/// 最近一次成功认证目录刷新里网关给的推荐默认模型；没有记录或来自别的网关时返回 null。
	public static string? RecommendedModelId(string provider, string? agentDir = null)
	{
		var node = ReadRoot(agentDir)?["providers"]?[provider];
		if (node is null || IsForeignGateway(provider, node))
		{
			return null;
		}

		return node["defaultModel"] is JsonValue value &&
			value.TryGetValue<string>(out var id) && id.Length > 0
				? id
				: null;
	}

	public sealed record RefreshOutcome(int Updated, int Failed, int NotModified)
	{
		public bool NothingToDo => Updated == 0 && Failed == 0 && NotModified == 0;
	}

	/// 刷新模型目录。传 <paramref name="providers"/> 时只刷新这些 provider；未传时刷新全部。
	/// 每个 provider 独立节流、并发执行，并用代际号丢弃被后发刷新取代的结果。
	public static async Task<RefreshOutcome> RefreshAllAsync(
		string? agentDir = null,
		Action<string>? onError = null,
		HttpMessageHandler? handler = null,
		bool force = false,
		CancellationToken cancellationToken = default,
		IReadOnlyCollection<string>? providers = null)
	{
		// 离线模式：目录刷新是「自动/批量」网络操作，直接跳过；缓存的目录仍然可用。
		if (PiEnvironment.Offline)
		{
			return new RefreshOutcome(0, 0, 0);
		}

		var selected = providers is null ? null : new HashSet<string>(providers, StringComparer.Ordinal);
		if (selected is { Count: 0 })
		{
			return new RefreshOutcome(0, 0, 0);
		}

		if (selected is null && !force && !ShouldRefresh(agentDir))
		{
			return new RefreshOutcome(0, 0, 0);
		}

		var registry = ModelCatalogOverlay.CreateRegistry();
		var catalogProviders = registry.Providers
			.Where(static id => id is not ("radius" or "openrouter" or "github-copilot"))
			.Where(id => selected is null || selected.Contains(id))
			.OrderBy(static id => id, StringComparer.Ordinal)
			.Select(id => id)
			.ToList();
		foreach (var account in AccountProviders)
		{
			if (registry.Providers.Contains(account, StringComparer.Ordinal) &&
				(selected is null || selected.Contains(account)))
			{
				catalogProviders.Add(account);
			}
		}

		using var client = handler is null ? null : new HttpClient(handler);
		var http = client ?? SharedClient;
		var results = await Task.WhenAll(catalogProviders.Select(providerId =>
			RefreshProviderAsync(http, providerId, agentDir, onError, force, cancellationToken))).ConfigureAwait(false);

		var updated = 0;
		var failed = 0;
		var notModified = 0;
		foreach (var result in results)
		{
			updated += result.Updated;
			failed += result.Failed;
			notModified += result.NotModified;
		}

		return new RefreshOutcome(updated, failed, notModified);
	}

	private readonly record struct Counters(int Updated, int Failed, int NotModified)
	{
		public static readonly Counters None = new(0, 0, 0);
	}

	private static Task<Counters> RefreshProviderAsync(
		HttpClient http,
		string providerId,
		string? agentDir,
		Action<string>? onError,
		bool force,
		CancellationToken cancellationToken)
	{
		if (providerId == "radius")
		{
			return RefreshRadiusProviderAsync(http, agentDir, force, cancellationToken);
		}

		if (providerId == "github-copilot")
		{
			return RefreshAccountOrRemoteProviderAsync(http, providerId, agentDir, onError, force, cancellationToken);
		}

		if (providerId == "openrouter")
		{
			return RefreshOpenRouterProviderAsync(http, agentDir, onError, force, cancellationToken);
		}

		return RefreshRemoteProviderAsync(http, providerId, agentDir, onError, force, cancellationToken);
	}

	private static async Task<Counters> RefreshOpenRouterProviderAsync(
		HttpClient http,
		string? agentDir,
		Action<string>? onError,
		bool force,
		CancellationToken cancellationToken)
	{
		if (!force && !ShouldRefreshProvider("openrouter", agentDir))
		{
			return Counters.None;
		}

		var key = await ResolveOpenRouterKeyAsync(agentDir, cancellationToken).ConfigureAwait(false);
		if (key is not { Length: > 0 })
		{
			return await RefreshRemoteProviderAsync(http, "openrouter", agentDir, onError, force, cancellationToken)
				.ConfigureAwait(false);
		}

		var (generation, state, token) = BeginRefresh("openrouter", cancellationToken);
		try
		{
			var cached = ReadRoot(agentDir)?["providers"]?["openrouter"] as JsonObject;
			var fetch = await FetchRemoteCatalogAsync(http, "openrouter", cached, generation, token, cancellationToken)
				.ConfigureAwait(false);
			if (fetch.Kind == RemoteFetchKind.Discarded)
			{
				return Counters.None;
			}

			if (fetch.Kind == RemoteFetchKind.Failed)
			{
				var touched = TouchProvider(agentDir, "openrouter", generation, node =>
					node["checkedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
				if (touched) Report(onError, $"openrouter: {fetch.Error}");
				return touched ? new Counters(0, 1, 0) : Counters.None;
			}

			if (!IsCurrentRefresh("openrouter", generation))
			{
				return Counters.None;
			}

			var baseline = ModelRegistry.LoadDefault();
			if (fetch.Kind is RemoteFetchKind.NotFound or RemoteFetchKind.NotModified)
			{
				// 远程目录 304/404 时旧缓存仍是当前可用目录，不能让账号过滤把远程独有模型删掉。
				AddCachedOpenRouterModels(baseline, cached);
			}

			if (fetch.Kind == RemoteFetchKind.Ok && fetch.Models is not null && LastModifiedIsNewer(fetch.LastModified))
			{
				AddCatalogModels(baseline, "openrouter", fetch.Models);
			}

			var node = await BuildOpenRouterNodeAsync(http, baseline, key, agentDir, token).ConfigureAwait(false);
			if (node is null)
			{
				Report(onError, "openrouter: invalid model list response");
				return new Counters(0, 1, 0);
			}

			if (fetch.Kind == RemoteFetchKind.Ok)
			{
				node["lastModified"] = fetch.LastModified;
				node["etag"] = fetch.ETag;
			}
			else if (fetch.Kind == RemoteFetchKind.NotModified && cached is not null)
			{
				if (cached["lastModified"] is { } lastModified) node["lastModified"] = lastModified.DeepClone();
				if (cached["etag"] is { } etag) node["etag"] = etag.DeepClone();
			}

			return ReplaceProviderNode("openrouter", generation, agentDir, node)
				? new Counters(1, 0, 0)
				: Counters.None;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return Counters.None;
		}
		finally
		{
			EndRefresh("openrouter", generation, state);
		}
	}

	private static async Task<Counters> RefreshAccountOrRemoteProviderAsync(
		HttpClient http,
		string providerId,
		string? agentDir,
		Action<string>? onError,
		bool force,
		CancellationToken cancellationToken)
	{
		if (providerId == "openrouter")
		{
			return await RefreshOpenRouterProviderAsync(http, agentDir, onError, force, cancellationToken).ConfigureAwait(false);
		}

		var credential = await ReadGitHubCopilotCredentialAsync(agentDir, cancellationToken).ConfigureAwait(false);
		if (credential is null)
		{
			return await RefreshRemoteProviderAsync(http, providerId, agentDir, onError, force, cancellationToken)
				.ConfigureAwait(false);
		}

		if (!force && !ShouldRefreshProvider(providerId, agentDir))
		{
			return Counters.None;
		}

		var (generation, state, token) = BeginRefresh(providerId, cancellationToken);
		try
		{
			credential = await ReadGitHubCopilotCredentialAsync(agentDir, token).ConfigureAwait(false);
			if (credential is null)
			{
				return Counters.None;
			}

			var node = await BuildGitHubCopilotNodeAsync(http, credential, token).ConfigureAwait(false);
			return node is not null && ReplaceProviderNode(providerId, generation, agentDir, node)
				? new Counters(1, 0, 0)
				: Counters.None;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return Counters.None;
		}
		finally
		{
			EndRefresh(providerId, generation, state);
		}
	}

	private static async Task<Counters> RefreshRadiusProviderAsync(
		HttpClient http,
		string? agentDir,
		bool force,
		CancellationToken cancellationToken)
	{
		if (!force && !ShouldRefreshProvider("radius", agentDir))
		{
			return Counters.None;
		}

		var (generation, state, token) = BeginRefresh("radius", cancellationToken);
		try
		{
			var credential = await ReadRadiusCredentialAsync(agentDir, token).ConfigureAwait(false);
			if (credential is null)
			{
				return Counters.None;
			}

			var node = await BuildRadiusNodeAsync(http, credential, token).ConfigureAwait(false);
			return node is not null && ReplaceProviderNode("radius", generation, agentDir, node)
				? new Counters(1, 0, 0)
				: Counters.None;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return Counters.None;
		}
		finally
		{
			EndRefresh("radius", generation, state);
		}
	}

	private static async Task<Counters> RefreshRemoteProviderAsync(
		HttpClient http,
		string providerId,
		string? agentDir,
		Action<string>? onError,
		bool force,
		CancellationToken cancellationToken)
	{
		if (!force && !ShouldRefreshProvider(providerId, agentDir))
		{
			return Counters.None;
		}

		var (generation, state, token) = BeginRefresh(providerId, cancellationToken);
		try
		{
			var cached = ReadRoot(agentDir)?["providers"]?[providerId] as JsonObject;
			var fetch = await FetchRemoteCatalogAsync(http, providerId, cached, generation, token, cancellationToken)
				.ConfigureAwait(false);
			switch (fetch.Kind)
			{
				case RemoteFetchKind.Discarded:
					return Counters.None;
				case RemoteFetchKind.NotFound:
					// 404/501 也算「已检查」：保留旧模型与 lastModified，这样重启加载缓存时不会因时间戳被清零而丢掉模型。
					TouchProvider(agentDir, providerId, generation, node =>
					{
						node["checkedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
						node["etag"] = null;
					});
					return Counters.None;
				case RemoteFetchKind.NotModified:
					if (!TouchProvider(agentDir, providerId, generation, node =>
						node["checkedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
					{
						return Counters.None;
					}

					return new Counters(0, 0, 1);
				case RemoteFetchKind.Failed:
					// 失败保留旧缓存与 ETag，只把 checkedAt 推进到这次检查，避免每次启动都撞同一个故障。
					var touched = TouchProvider(agentDir, providerId, generation, node =>
						node["checkedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
					if (touched) Report(onError, $"{providerId}: {fetch.Error}");
					return touched ? new Counters(0, 1, 0) : Counters.None;
				default:
					var node = new JsonObject
					{
						["models"] = fetch.Models ?? new JsonArray(),
						// 服务端没给 Last-Modified 时留 0，不把「现在」当成资源修改时间。
						["lastModified"] = fetch.LastModified,
						["checkedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
						["etag"] = fetch.ETag,
					};
					return ReplaceProviderNode(providerId, generation, agentDir, node)
						? new Counters(1, 0, 0)
						: Counters.None;
			}
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return Counters.None;
		}
		finally
		{
			EndRefresh(providerId, generation, state);
		}
	}

	private enum RemoteFetchKind
	{
		Ok,
		NotModified,
		NotFound,
		Failed,
		Discarded,
	}

	private readonly record struct RemoteCatalogFetch(
		RemoteFetchKind Kind,
		JsonArray? Models = null,
		long LastModified = 0,
		string? ETag = null,
		string? Error = null);

	private static async Task<RemoteCatalogFetch> FetchRemoteCatalogAsync(
		HttpClient http,
		string providerId,
		JsonObject? cached,
		int generation,
		CancellationToken token,
		CancellationToken callerToken)
	{
		var url = $"{CatalogBaseUrl}/api/models/providers/{Uri.EscapeDataString(providerId)}?types=chat,image,classifier";
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		request.Headers.TryAddWithoutValidation("accept", "application/json");
		request.Headers.TryAddWithoutValidation("user-agent", "PiWeft/0.1.0");

		// 只有缓存确实带着模型时才发校验器，304 不能让目录覆盖变空。
		if (cached?["models"] is JsonArray { Count: > 0 } &&
			cached["etag"] is JsonValue etag && etag.TryGetValue<string>(out var tag) && !string.IsNullOrWhiteSpace(tag))
		{
			request.Headers.TryAddWithoutValidation("if-none-match", tag);
		}

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(RequestTimeout);
		try
		{
			using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
				.ConfigureAwait(false);
			if (!IsCurrentRefresh(providerId, generation))
			{
				return new RemoteCatalogFetch(RemoteFetchKind.Discarded);
			}

			if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
			{
				return new RemoteCatalogFetch(RemoteFetchKind.NotFound);
			}

			if (response.StatusCode == HttpStatusCode.NotModified)
			{
				return new RemoteCatalogFetch(RemoteFetchKind.NotModified);
			}

			if (!response.IsSuccessStatusCode)
			{
				return new RemoteCatalogFetch(RemoteFetchKind.Failed, Error: $"HTTP {(int)response.StatusCode}");
			}

			var body = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
			if (!IsCurrentRefresh(providerId, generation))
			{
				return new RemoteCatalogFetch(RemoteFetchKind.Discarded);
			}

			var models = ParseProviderCatalog(body);
			if (models is null)
			{
				return new RemoteCatalogFetch(RemoteFetchKind.Failed, Error: "invalid catalog payload");
			}

			return new RemoteCatalogFetch(
				RemoteFetchKind.Ok,
				models,
				response.Content.Headers.LastModified?.ToUnixTimeMilliseconds() ?? 0,
				response.Headers.ETag?.Tag);
		}
		catch (OperationCanceledException)
		{
			if (callerToken.IsCancellationRequested)
			{
				throw;
			}

			if (!IsCurrentRefresh(providerId, generation))
			{
				return new RemoteCatalogFetch(RemoteFetchKind.Discarded);
			}

			return timeout.IsCancellationRequested
				? new RemoteCatalogFetch(RemoteFetchKind.Failed, Error: "timeout")
				: new RemoteCatalogFetch(RemoteFetchKind.Discarded);
		}
		catch (HttpRequestException exception)
		{
			if (!IsCurrentRefresh(providerId, generation))
			{
				return new RemoteCatalogFetch(RemoteFetchKind.Discarded);
			}

			return new RemoteCatalogFetch(RemoteFetchKind.Failed, Error: exception.Message);
		}
	}

	private static (int Generation, RefreshState State, CancellationToken Token) BeginRefresh(
		string provider,
		CancellationToken callerToken)
	{
		CancellationTokenSource? previous = null;
		RefreshState current;
		int generation;
		lock (RefreshGate)
		{
			generation = Generations.TryGetValue(provider, out var last) ? last + 1 : 1;
			Generations[provider] = generation;
			previous = Refreshes.TryGetValue(provider, out var existing) ? existing.Cancellation : null;
			current = new RefreshState
			{
				Generation = generation,
				Cancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken),
			};
			Refreshes[provider] = current;
		}

		if (previous is not null)
		{
			try
			{
				previous.Cancel();
			}
			catch (ObjectDisposedException)
			{
			}
		}

		return (generation, current, current.Cancellation.Token);
	}

	private static void EndRefresh(string provider, int generation, RefreshState state)
	{
		lock (RefreshGate)
		{
			if (Refreshes.TryGetValue(provider, out var current) && current.Generation == generation &&
				ReferenceEquals(current, state))
			{
				Refreshes.Remove(provider);
			}
		}

		state.Cancellation.Dispose();
	}

	private static bool IsCurrentRefresh(string provider, int generation)
	{
		lock (RefreshGate)
		{
			return Refreshes.TryGetValue(provider, out var state) &&
				state.Generation == generation &&
				!state.Cancellation.IsCancellationRequested;
		}
	}

	private static bool ReplaceProviderNode(string provider, int generation, string? agentDir, JsonObject node)
	{
		lock (RefreshGate)
		{
			if (!IsCurrentRefreshLocked(provider, generation))
			{
				return false;
			}

			var root = ReadRoot(agentDir) ?? new JsonObject();
			var providers = root["providers"] as JsonObject ?? new JsonObject();
			root["providers"] = providers;
			providers[provider] = node.DeepClone();
			WriteRoot(root, agentDir);
			return true;
		}
	}

	/// 只改指定 provider 的节点；节点不存在时新建空模型数组。用于推进 checkedAt 或 404 标记。
	private static bool TouchProvider(
		string? agentDir,
		string provider,
		int generation,
		Action<JsonObject>? node)
	{
		lock (RefreshGate)
		{
			if (!IsCurrentRefreshLocked(provider, generation))
			{
				return false;
			}

			var root = ReadRoot(agentDir) ?? new JsonObject();
			var providers = root["providers"] as JsonObject ?? new JsonObject();
			root["providers"] = providers;
			var entry = providers[provider] as JsonObject ?? new JsonObject { ["models"] = new JsonArray() };
			node?.Invoke(entry);
			providers[provider] = entry;
			WriteRoot(root, agentDir);
			return true;
		}
	}

	private static bool IsCurrentRefreshLocked(string provider, int generation) =>
		Refreshes.TryGetValue(provider, out var state) &&
		state.Generation == generation &&
		!state.Cancellation.IsCancellationRequested;

	private static async Task<string?> ResolveOpenRouterKeyAsync(
		string? agentDir,
		CancellationToken cancellationToken)
	{
		var oauth = await OAuthStore.ReadAsync("openrouter", agentDir, cancellationToken).ConfigureAwait(false);
		if (oauth?.Access is { Length: > 0 } access)
		{
			return access;
		}

		var stored = await AuthStore.ReadApiKeyAsync("openrouter", agentDir, cancellationToken).ConfigureAwait(false);
		if (stored is { Length: > 0 })
		{
			return stored;
		}

		return Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") is { Length: > 0 } env ? env : null;
	}

	private static async Task<OAuthCredential?> ReadRadiusCredentialAsync(
		string? agentDir,
		CancellationToken cancellationToken)
	{
		var credential = await OAuthStore.ReadAsync("radius", agentDir, cancellationToken).ConfigureAwait(false);
		// 换过网关就不再拿旧网关的令牌去问新网关。
		return credential is not null && RadiusOAuth.IsCurrentGateway(credential) ? credential : null;
	}

	private static async Task<OAuthCredential?> ReadGitHubCopilotCredentialAsync(
		string? agentDir,
		CancellationToken cancellationToken) =>
		await OAuthStore.ReadAsync("github-copilot", agentDir, cancellationToken).ConfigureAwait(false);

	private static async Task<JsonObject?> BuildOpenRouterNodeAsync(
		HttpClient http,
		ModelRegistry baseline,
		string key,
		string? agentDir,
		CancellationToken cancellationToken)
	{
		var baseUrl = ModelsFileLoader.Read(ModelsFileLoader.UserPath(agentDir))?.Providers?["openrouter"]?.BaseUrl;
		if (string.IsNullOrWhiteSpace(baseUrl))
		{
			baseUrl = baseline.List("openrouter").FirstOrDefault()?.BaseUrl;
		}
		baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? "https://openrouter.ai/api/v1" : baseUrl.TrimEnd('/');

		using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models/user");
		request.Headers.TryAddWithoutValidation("accept", "application/json");
		request.Headers.TryAddWithoutValidation("authorization", $"Bearer {key}");
		try
		{
			using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
			Dictionary<string, JsonObject>? allowed = null;
			if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
			{
				if (!response.IsSuccessStatusCode)
				{
					return null;
				}

				var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
				if (body.Length == 0 || JsonNode.Parse(body.AsSpan())?["data"] is not JsonArray data)
				{
					return null;
				}

				allowed = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
				foreach (var item in data)
				{
					if (item is JsonObject entry && entry["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var id))
					{
						allowed[id] = entry;
					}
				}
			}

			// 401/403/404 时原样返回目录，例如 models.json 配的代理不提供 /models/user。
			var models = new JsonArray();
			var known = new HashSet<string>(StringComparer.Ordinal);
			foreach (var model in baseline.List("openrouter"))
			{
				known.Add(model.Id);
				var serialized = JsonSerializer.SerializeToNode(model, ModelsJsonContext.Default.Model) as JsonObject;
				if (serialized is null)
				{
					continue;
				}

				if (model.Type != ModelType.Chat || allowed is null)
				{
					models.Add((JsonNode)serialized);
					continue;
				}

				if (!allowed.TryGetValue(model.Id, out var entry))
				{
					continue;
				}

				ApplyOpenRouterUserLimits(serialized, entry);
				models.Add((JsonNode)serialized);
			}

			// 账号清单里出现但本地目录没有的新模型也要保留，否则 personalized 替换会直接丢掉它们。
			if (allowed is not null)
			{
				foreach (var (id, entry) in allowed)
				{
					if (known.Contains(id))
					{
						continue;
					}

					var serialized = new JsonObject
					{
						["id"] = id,
						["name"] = entry["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var name) && name.Length > 0
							? name
							: id,
						["provider"] = "openrouter",
						["api"] = "openai-completions",
						["baseUrl"] = baseUrl,
						["type"] = "chat",
					};
					ApplyOpenRouterUserLimits(serialized, entry);
					models.Add((JsonNode)serialized);
				}
			}

			return new JsonObject
			{
				["models"] = models,
				["personalized"] = true,
				["checkedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			};
		}
		catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException)
		{
			return null;
		}
	}

	private static void AddCachedOpenRouterModels(ModelRegistry baseline, JsonObject? cached)
	{
		if (cached?["models"] is not JsonArray { Count: > 0 } cachedModels)
		{
			return;
		}

		MigrateOpenRouterChatImages(cachedModels);
		AddCatalogModels(baseline, "openrouter", cachedModels);
	}

	private static void ApplyOpenRouterUserLimits(JsonObject model, JsonObject entry)
	{
		// /models/user 只给当前 key 的限额与价格；缺失项保留目录值。
		var contextWindow = IntOf(entry["top_provider"]?["context_length"]) ?? IntOf(entry["context_length"]);
		if (contextWindow is > 0)
		{
			model["contextWindow"] = contextWindow;
		}

		var maxTokens = IntOf(entry["top_provider"]?["max_completion_tokens"]);
		if (maxTokens is > 0)
		{
			model["maxTokens"] = maxTokens.Value;
		}

		if (entry["pricing"] is JsonObject pricing)
		{
			model["cost"] = new JsonObject
			{
				["input"] = Price(pricing["prompt"]),
				["output"] = Price(pricing["completion"]),
				["cacheRead"] = Price(pricing["input_cache_read"]),
				["cacheWrite"] = Price(pricing["input_cache_write"]),
			};
		}
	}

	private static void AddCatalogModels(ModelRegistry registry, string providerId, JsonArray models)
	{
		foreach (var raw in models)
		{
			if (raw is not JsonObject obj)
			{
				continue;
			}

			try
			{
				var model = JsonSerializer.Deserialize(obj, ModelsJsonContext.Default.Model);
				if (model is not null && !string.IsNullOrEmpty(model.Id))
				{
					registry.Add(model with { Provider = providerId });
				}
			}
			catch (JsonException)
			{
				// 单条坏数据不影响其它模型。
			}
		}
	}

	/// 缓存里的 Radius 模型来自另一个网关时不可用：baseUrl 与令牌都绑定那个网关。
	private static bool IsForeignGateway(string providerId, JsonNode? node) =>
		providerId == "radius" &&
		node?["gateway"] is JsonValue value &&
		value.TryGetValue<string>(out var gateway) &&
		gateway.Length > 0 &&
		!string.Equals(gateway, RadiusOAuth.GatewayOrigin, StringComparison.Ordinal);

	private static async Task<JsonObject?> BuildRadiusNodeAsync(
		HttpClient http,
		OAuthCredential credential,
		CancellationToken cancellationToken)
	{
		var gateway = (Environment.GetEnvironmentVariable("PI_RADIUS_GATEWAY") is { Length: > 0 } value
			? value
			: "https://radius.pi.dev").TrimEnd('/');
		using var request = new HttpRequestMessage(HttpMethod.Get, $"{gateway}/v1/config");
		request.Headers.TryAddWithoutValidation("accept", "application/json");
		request.Headers.TryAddWithoutValidation("authorization", $"Bearer {credential.Access}");
		try
		{
			using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				return null;
			}

			var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
			var json = body.Length == 0 ? null : JsonNode.Parse(body.AsSpan()) as JsonObject;
			if (json?["models"] is not JsonArray models ||
				json["baseUrl"] is not JsonValue baseUrlValue ||
				!baseUrlValue.TryGetValue<string>(out var baseUrl) ||
				baseUrl.Length == 0)
			{
				return null;
			}

			var items = new JsonArray();
			AddRadiusModels(items, models, "pi-messages", "chat", baseUrl, null);
			AddRadiusModels(items, json["decision"] as JsonArray, "pi-decision", "classifier", baseUrl, null);
			AddRadiusModels(items, json["images"] as JsonArray, "pi-image", "image", baseUrl, new JsonArray("image"));

			var node = new JsonObject
			{
				["models"] = items,
				["personalized"] = true,
				["gateway"] = RadiusOAuth.GatewayOrigin,
				["checkedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			};
			if (json["defaultModel"] is JsonValue defaultModelValue &&
				defaultModelValue.TryGetValue<string>(out var defaultModel) && defaultModel.Length > 0)
			{
				node["defaultModel"] = defaultModel;
			}

			return node;
		}
		catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException)
		{
			return null;
		}
	}

	private static void AddRadiusModels(
		JsonArray items,
		JsonArray? models,
		string api,
		string type,
		string baseUrl,
		JsonArray? defaultOutput)
	{
		if (models is null)
		{
			return;
		}

		foreach (var item in models)
		{
			if (item is not JsonObject model || model["id"]?.GetValue<string>() is not { Length: > 0 })
			{
				continue;
			}

			var copy = (JsonObject)model.DeepClone();
			copy["provider"] = "radius";
			copy["api"] = api;
			copy["baseUrl"] = baseUrl;
			copy["type"] = type;
			if (defaultOutput is not null && copy["output"] is null)
			{
				copy["output"] = defaultOutput.DeepClone();
			}

			items.Add((JsonNode)copy);
		}
	}

	private static async Task<JsonObject?> BuildGitHubCopilotNodeAsync(
		HttpClient http,
		OAuthCredential credential,
		CancellationToken token)
	{
		var baseUrl = credential.BaseUrl ?? "https://api.individual.githubcopilot.com";
		using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
		request.Headers.TryAddWithoutValidation("accept", "application/json");
		request.Headers.TryAddWithoutValidation("authorization", $"Bearer {credential.Access}");
		request.Headers.TryAddWithoutValidation("user-agent", "GitHubCopilotChat/0.35.0");
		request.Headers.TryAddWithoutValidation("editor-version", "vscode/1.107.0");
		request.Headers.TryAddWithoutValidation("editor-plugin-version", "copilot-chat/0.35.0");
		request.Headers.TryAddWithoutValidation("copilot-integration-id", "vscode-chat");
		request.Headers.TryAddWithoutValidation("x-github-api-version", "2026-06-01");
		try
		{
			using var response = await http.SendAsync(request, token).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				return null;
			}

			var body = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
			if (body.Length == 0 || (JsonNode.Parse(body.AsSpan()) as JsonObject)?["data"] is not JsonArray data)
			{
				return null;
			}

			var registry = ModelCatalogOverlay.CreateRegistry();
			var items = new JsonArray();
			foreach (var item in data)
			{
				if (item is not JsonObject model || model["id"] is not JsonValue idValue ||
					!idValue.TryGetValue<string>(out var id) || id.Length == 0)
				{
					continue;
				}

				// /models 里也可能有 decisions 等非 chat 条目；模板只能从 chat 模型里找，不能按同名取到分类器/图像模板。
				if (model["capabilities"] is JsonObject capabilities &&
					capabilities["type"] is JsonValue typeValue &&
					typeValue.TryGetValue<string>(out var entryType) &&
					!string.Equals(entryType, "chat", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				var template = registry.Get("github-copilot", id, ModelType.Chat) ??
					registry.List("github-copilot").FirstOrDefault(static candidate => candidate.Type == ModelType.Chat);
				items.Add((JsonNode)new JsonObject
				{
					["id"] = id,
					["name"] = model["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var name) && name.Length > 0
						? name
						: template?.Name ?? id,
					["api"] = template?.Api ?? "openai-completions",
					["provider"] = "github-copilot",
					["baseUrl"] = baseUrl,
					["reasoning"] = template?.Reasoning ?? false,
					["input"] = template?.Input is { Count: > 0 } input
						? new JsonArray([.. input.Select(static value => (JsonNode?)JsonValue.Create(value))])
						: new JsonArray("text"),
					["contextWindow"] = template?.ContextWindow ?? 128000,
					["maxTokens"] = template?.MaxTokens ?? 16384,
					["headers"] = template?.Headers is { Count: > 0 } headers
						? new JsonObject(headers.Select(static pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value)))
						: null,
					["type"] = "chat",
				});
			}

			// 非 chat 模型不在账号的 /models 清单里，保持目录里的分类器/图像模型。
			foreach (var model in registry.List("github-copilot"))
			{
				if (model.Type == ModelType.Chat)
				{
					continue;
				}

				var serialized = JsonSerializer.SerializeToNode(model, ModelsJsonContext.Default.Model);
				if (serialized is not null)
				{
					items.Add(serialized);
				}
			}

			return new JsonObject
			{
				["models"] = items,
				["personalized"] = true,
				["checkedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			};
		}
		catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException)
		{
			return null;
		}
	}

	private static int? IntOf(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

	private static double Price(JsonNode? node)
	{
		double perToken;
		if (node is JsonValue value && value.TryGetValue<double>(out var number))
		{
			perToken = number;
		}
		else if (node is JsonValue textValue && textValue.TryGetValue<string>(out var text))
		{
			if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out perToken))
			{
				return 0;
			}
		}
		else
		{
			return 0;
		}

		if (!double.IsFinite(perToken) || perToken < 0)
		{
			return 0;
		}

		return Math.Round(perToken * 1_000_000, 6);
	}

	private static JsonArray? ParseProviderCatalog(string body)
	{
		JsonNode? node;
		try
		{
			node = JsonNode.Parse(body);
		}
		catch (JsonException)
		{
			return null;
		}

		IEnumerable<JsonNode?>? entries = node switch
		{
			JsonArray array => array,
			JsonObject obj when obj["data"] is JsonArray data => data,
			JsonObject obj when obj["models"] is JsonArray models => models,
			JsonObject obj => obj.Select(static pair => pair.Value),
			_ => null,
		};

		if (entries is null)
		{
			return null;
		}

		var result = new JsonArray();
		foreach (var entry in entries)
		{
			if (entry is JsonObject obj && obj["id"] is JsonValue id && id.GetValueKind() == JsonValueKind.String)
			{
				result.Add(obj.DeepClone());
			}
		}

		return result;
	}

	private static async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
	{
		await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
		using var buffer = new MemoryStream();
		var chunk = new byte[16 * 1024];
		int read;
		while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
		{
			var remaining = MaxResponseBytes - (int)buffer.Length;
			if (remaining <= 0)
			{
				break;
			}

			buffer.Write(chunk, 0, Math.Min(read, remaining));
		}

		// GetBuffer 直接用底层数组，省掉 4 MB 上限的 ToArray 拷贝。
		return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
	}

	private static JsonObject? ReadRoot(string? agentDir)
	{
		var path = PathFor(agentDir);
		if (!File.Exists(path))
		{
			return null;
		}

		try
		{
			return JsonNode.Parse(PiJson.StripBom(File.ReadAllText(path))) as JsonObject;
		}
		catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	private static void WriteRoot(JsonObject root, string? agentDir)
	{
		var path = PathFor(agentDir);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
		File.WriteAllText(temporary, root.ToJsonString(PiJson.IndentedNodeOptions));
		File.Move(temporary, path, overwrite: true);
	}
}
