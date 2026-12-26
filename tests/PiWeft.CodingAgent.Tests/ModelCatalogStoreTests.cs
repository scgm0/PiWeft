using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text;
using PiWeft.Ai;
using PiWeft.Ai.Auth;
using PiWeft.CodingAgent.Models;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public sealed class ModelCatalogStoreTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-catalog-" + Guid.NewGuid().ToString("N")[..8]);

	public ModelCatalogStoreTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}


	[Fact]
	public async Task RefreshAllWritesACacheThatCanBeLoadedOffline()
	{
		var handler = new FakeCatalogHandler("""{"data":[{"id":"remote-only","name":"Remote Only","api":"openai-completions","contextWindow":128000,"maxTokens":4096}]}""");

		Assert.True(ModelCatalogStore.ShouldRefresh(_root), "没有缓存时必须该刷");

		var outcome = await ModelCatalogStore.RefreshAllAsync(_root, handler: handler);

		Assert.True(outcome.Updated > 0);
		Assert.Equal(0, outcome.Failed);
		Assert.True(File.Exists(Path.Combine(_root, "models-store.json")));

		// 刷新窗口内不再重复全量拉取；显式 force 才绕过节流。
		Assert.False(ModelCatalogStore.ShouldRefresh(_root));
		var throttled = await ModelCatalogStore.RefreshAllAsync(_root, handler: handler);
		Assert.True(throttled.NothingToDo, "节流窗口内不该发任何请求");
		Assert.True((await ModelCatalogStore.RefreshAllAsync(_root, handler: handler, force: true)).Updated > 0);

		// 时间戳缺失 = 没有节流依据，放行，不要永不刷新。
		var undated = Path.Combine(_root, "undated");
		Directory.CreateDirectory(undated);
		File.WriteAllText(Path.Combine(undated, "models-store.json"),
			"""{"providers":{"anthropic":{"models":[{"id":"x"}],"checkedAt":0,"etag":null,"lastModified":0}}}""");
		Assert.True(ModelCatalogStore.ShouldRefresh(undated));

		var registry = ModelRegistry.LoadDefault();
		Assert.True(ModelCatalogStore.LoadCached(registry, _root) > 0);
		Assert.NotNull(registry.Resolve("anthropic", "remote-only"));
	}

	[Fact]
	public async Task OpenRouterAccountCatalogUsesKeySpecificModels()
	{
		OAuthStore.Save("openrouter", new OAuthCredential { Access = "key", Refresh = "", Expires = long.MaxValue }, _root);
		var handler = new FakeCatalogHandler(
			"""{"data":[{"id":"openrouter/auto","name":"Auto","context_length":200000,"top_provider":{"max_completion_tokens":8192},"pricing":{"prompt":"0.000001","completion":"0.000002","input_cache_read":"0.0000001"},"architecture":{"input_modalities":["text","image"]},"supported_parameters":["reasoning"]}]}""");

		Assert.True(await ModelCatalogStore.RefreshAccountCatalogAsync("openrouter", _root, handler));

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		var model = registry.Resolve("openrouter", "openrouter/auto")!;
		Assert.Equal(200000, model.ContextWindow);
		Assert.Equal(8192, model.MaxTokens);
		Assert.Contains("image", model.Input);
		Assert.Equal(1, model.Cost.Input);
		Assert.Equal(2, model.Cost.Output);
		Assert.True(model.Reasoning);
	}

	[Fact]
	public async Task RadiusAccountCatalogReplacesProviderModels()
	{
		OAuthStore.Save("radius", new OAuthCredential
		{
			Access = "token",
			Refresh = "refresh",
			Expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
		}, _root);
		var handler = new FakeCatalogHandler(
			"""{"baseUrl":"https://gateway.example/v1","defaultModel":"custom","models":[{"id":"custom","name":"Custom","reasoning":true,"input":["text"],"cost":{"input":1,"output":2,"cacheRead":0,"cacheWrite":0},"contextWindow":64000,"maxTokens":4096}],"decision":[{"id":"judge","name":"Judge","input":["text"],"cost":{"input":1,"output":1,"cacheRead":0,"cacheWrite":0},"contextWindow":32000}],"images":[{"id":"pic","name":"Picture","input":["text"],"output":["image"],"cost":{"input":1,"output":2,"cacheRead":0,"cacheWrite":0,"imageOutput":10}}]}""");

		Assert.True(await ModelCatalogStore.RefreshAccountCatalogAsync("radius", _root, handler));

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		var model = registry.Resolve("radius", "custom")!;
		Assert.Equal("pi-messages", model.Api);
		Assert.Equal("https://gateway.example/v1", model.BaseUrl);
		Assert.Equal(64000, model.ContextWindow);
		var classifier = registry.Get("radius", "judge", ModelType.Classifier)!;
		Assert.Equal("pi-decision", classifier.Api);
		var image = registry.Get("radius", "pic", ModelType.Image)!;
		Assert.Equal("pi-image", image.Api);
		Assert.Equal(10, image.Cost.ImageOutput);
		Assert.Equal("custom", ModelCatalogStore.RecommendedModelId("radius", _root));
	}

	[Fact]
	public async Task OpenRouterAccountCatalogKeepsNonChatModelsWhenFilteringChat()
	{
		OAuthStore.Save("openrouter", new OAuthCredential { Access = "key", Refresh = "", Expires = long.MaxValue }, _root);
		var handler = new FakeCatalogHandler("""{"data":[{"id":"openrouter/auto"}]}""");

		Assert.True(await ModelCatalogStore.RefreshAccountCatalogAsync("openrouter", _root, handler));

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		Assert.NotNull(registry.Resolve("openrouter", "openrouter/auto"));
		Assert.Null(registry.Resolve("openrouter", "anthropic/claude-sonnet-5"));
		Assert.NotNull(registry.Get("openrouter", "google/gemini-3-pro-image", ModelType.Image));
	}

	[Fact]
	public void LoadCached_SkipsRadiusModelsFromAnotherGateway()
	{
		File.WriteAllText(Path.Combine(_root, "models-store.json"), """
			{
				"providers": {
					"radius": {
						"gateway": "https://other.example",
						"checkedAt": 1,
						"models": [
							{ "id": "foreign", "name": "Foreign", "api": "pi-messages", "baseUrl": "https://other.example/v1" }
						]
					}
				}
			}
			""");

		var registry = ModelRegistry.LoadDefault();
		Assert.Equal(0, ModelCatalogStore.LoadCached(registry, _root));
		Assert.Null(registry.Resolve("radius", "foreign"));
		// 别的网关的时间戳不能抑制当前网关的刷新。
		Assert.True(ModelCatalogStore.ShouldRefresh(_root));
	}

	[Fact]
	public async Task ScopedRefreshOnlyFetchesRequestedProviderAndThrottlesPerProvider()
	{
		var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		File.WriteAllText(Path.Combine(_root, "models-store.json"),
			"{\"providers\":{\"anthropic\":{\"lastModified\":4102444800000,\"checkedAt\":" + now + ",\"models\":[]}}}");
		var handler = new RecordingCatalogHandler();

		var throttled = await ModelCatalogStore.RefreshAllAsync(_root, handler: handler, providers: ["anthropic"]);
		Assert.True(throttled.NothingToDo);
		Assert.Empty(handler.Paths);
		Assert.False(ModelCatalogStore.ShouldRefreshProvider("anthropic", _root));

		var scoped = await ModelCatalogStore.RefreshAllAsync(_root, handler: handler, providers: ["openai"]);
		Assert.Equal(1, scoped.Updated);
		Assert.Single(handler.Paths);
		Assert.Contains("/api/models/providers/openai", handler.Paths[0]);

		var cached = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "models-store.json")))!;
		Assert.NotNull(cached["providers"]!["openai"]);
		Assert.Equal(now, (long)cached["providers"]!["anthropic"]!["checkedAt"]!);
	}

	[Fact]
	public async Task OpenRouterAccountRefreshFiltersNewerRemoteCatalogWithUserList()
	{
		OAuthStore.Save("openrouter", new OAuthCredential { Access = "key", Refresh = "", Expires = long.MaxValue }, _root);
		var handler = new RoutingCatalogHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/models/user", StringComparison.Ordinal)
			? """{"data":[{"id":"allowed-model"}]}"""
			: """{"data":[{"id":"allowed-model","name":"Allowed","api":"openai-completions"},{"id":"blocked-model","name":"Blocked","api":"openai-completions"}]}""");

		var outcome = await ModelCatalogStore.RefreshAllAsync(_root, handler: handler, force: true, providers: ["openrouter"]);
		Assert.Equal(1, outcome.Updated);

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		Assert.NotNull(registry.Resolve("openrouter", "allowed-model"));
		Assert.Null(registry.Resolve("openrouter", "blocked-model"));
		Assert.NotNull(registry.Get("openrouter", "google/gemini-3-pro-image", ModelType.Image));
	}

	[Fact]
	public async Task GenerationDiscardsStaleRefreshAfterNewerRefreshStarts()
	{
		var handler = new BlockingCatalogHandler();
		var stale = ModelCatalogStore.RefreshAllAsync(_root, handler: handler, force: true, providers: ["anthropic"]);
		await handler.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

		var fresh = await ModelCatalogStore.RefreshAllAsync(_root, handler: handler, force: true, providers: ["anthropic"]);
		Assert.Equal(1, fresh.Updated);
		handler.Release();
		var staleOutcome = await stale;
		Assert.Equal(0, staleOutcome.Updated);

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		Assert.NotNull(registry.Resolve("anthropic", "fresh-only"));
		Assert.Null(registry.Resolve("anthropic", "stale-only"));
	}

	[Fact]
	public void LoadCachedRejectsRemoteCatalogOlderThanEmbeddedDataButKeepsPersonalized()
	{
		File.WriteAllText(Path.Combine(_root, "models-store.json"),
			"""{"providers":{"anthropic":{"lastModified":1,"checkedAt":1,"models":[{"id":"stale-remote"}]},"radius":{"personalized":true,"checkedAt":1,"models":[{"id":"personalized-only","api":"pi-messages","baseUrl":"https://radius.example/v1"}]}}}""");

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);

		Assert.Null(registry.Resolve("anthropic", "stale-remote"));
		Assert.NotNull(registry.Resolve("anthropic", "claude-opus-5-6"));
		Assert.Equal("pi-messages", registry.Resolve("radius", "personalized-only")!.Api);
	}

	[Fact]
	public async Task OpenRouterAccountCatalogAcceptsNumericPricing()
	{
		OAuthStore.Save("openrouter", new OAuthCredential { Access = "key", Refresh = "", Expires = long.MaxValue }, _root);
		var handler = new FakeCatalogHandler("""{"data":[{"id":"openrouter/auto","pricing":{"prompt":0.000001,"completion":0.000002}}]}""");

		Assert.True(await ModelCatalogStore.RefreshAccountCatalogAsync("openrouter", _root, handler));

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		var model = registry.Resolve("openrouter", "openrouter/auto")!;
		Assert.Equal(1, model.Cost.Input);
		Assert.Equal(2, model.Cost.Output);
	}

	[Fact]
	public async Task OpenRouterRefreshNotFoundKeepsCachedRemoteModels()
	{
		OAuthStore.Save("openrouter", new OAuthCredential { Access = "key", Refresh = "", Expires = long.MaxValue }, _root);
		File.WriteAllText(Path.Combine(_root, "models-store.json"),
			"""{"providers":{"openrouter":{"personalized":true,"checkedAt":1,"lastModified":4102444800000,"models":[{"id":"remote-only","name":"Remote","api":"openai-completions"}]}}}""");
		var handler = new OpenRouterNotFoundHandler();

		var outcome = await ModelCatalogStore.RefreshAllAsync(_root, handler: handler, force: true, providers: ["openrouter"]);
		Assert.Equal(1, outcome.Updated);

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		Assert.NotNull(registry.Resolve("openrouter", "remote-only"));
		Assert.Null(registry.Resolve("openrouter", "blocked-model"));
	}

	[Fact]
	public async Task OpenRouterAccountRefreshSupersededReturnsFalse()
	{
		OAuthStore.Save("openrouter", new OAuthCredential { Access = "key", Refresh = "", Expires = long.MaxValue }, _root);
		var handler = new BlockingOpenRouterUserHandler();
		var stale = ModelCatalogStore.RefreshAccountCatalogAsync("openrouter", _root, handler);
		await handler.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

		Assert.True(await ModelCatalogStore.RefreshAccountCatalogAsync("openrouter", _root, handler));
		handler.Release();
		Assert.False(await stale);

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		Assert.NotNull(registry.Resolve("openrouter", "openrouter/auto"));
		Assert.Null(registry.Resolve("openrouter", "stale-only"));
	}

	[Fact]
	public async Task OpenRouterAccountRefreshKeepsCachedAndNewlyListedModels()
	{
		OAuthStore.Save("openrouter", new OAuthCredential { Access = "key", Refresh = "", Expires = long.MaxValue }, _root);
		File.WriteAllText(Path.Combine(_root, "models-store.json"),
			"""{"providers":{"openrouter":{"personalized":true,"checkedAt":1,"models":[{"id":"cached-remote","name":"Cached","provider":"openrouter","api":"openai-completions","baseUrl":"https://openrouter.ai/api/v1","type":"chat","contextWindow":1000,"maxTokens":100}]}}}""");
		var handler = new FakeCatalogHandler("""{"data":[{"id":"cached-remote","name":"Cached Updated","context_length":2000,"top_provider":{"max_completion_tokens":300},"pricing":{"prompt":"0.000001"}},{"id":"new-remote","name":"New Remote","context_length":4096,"pricing":{"completion":0.000002}}]}""");

		Assert.True(await ModelCatalogStore.RefreshAccountCatalogAsync("openrouter", _root, handler));

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		var cached = registry.Resolve("openrouter", "cached-remote")!;
		Assert.Equal(2000, cached.ContextWindow);
		Assert.Equal(300, cached.MaxTokens);
		Assert.Equal(1, cached.Cost.Input);
		var added = registry.Resolve("openrouter", "new-remote")!;
		Assert.Equal("New Remote", added.Name);
		Assert.Equal(4096, added.ContextWindow);
		Assert.Equal(2, added.Cost.Output);
	}

	[Fact]
	public async Task RemoteNotFoundKeepsCachedModelsLoadableAfterRestart()
	{
		File.WriteAllText(Path.Combine(_root, "models-store.json"),
			"""{"providers":{"anthropic":{"models":[{"id":"old-remote","name":"Old","provider":"anthropic","api":"anthropic-messages","type":"chat","baseUrl":"https://api.anthropic.com","contextWindow":1000}],"lastModified":4102444800000,"checkedAt":1}}}""");
		var handler = new NotFoundCatalogHandler();

		var outcome = await ModelCatalogStore.RefreshAllAsync(_root, handler: handler, force: true, providers: ["anthropic"]);
		Assert.Equal(0, outcome.Updated);

		var registry = ModelRegistry.LoadDefault();
		Assert.True(ModelCatalogStore.LoadCached(registry, _root) > 0);
		Assert.NotNull(registry.Resolve("anthropic", "old-remote"));
		var node = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "models-store.json")))!["providers"]!["anthropic"]!;
		Assert.Equal(4102444800000, (long)node["lastModified"]!);
		Assert.Null(node["etag"]);
	}

	[Fact]
	public async Task CopilotCatalogSkipsNonChatEntriesAndUsesChatTemplate()
	{
		OAuthStore.Save("github-copilot", new OAuthCredential { Access = "access", Refresh = "refresh", Expires = long.MaxValue }, _root);
		var handler = new CopilotModelsHandler("""{"data":[{"id":"claude-opus-5-6","name":"Opus","capabilities":{"type":"chat"}},{"id":"fake-decisions","name":"Decisions","capabilities":{"type":"decisions"}}]}""");

		Assert.True(await ModelCatalogStore.RefreshAccountCatalogAsync("github-copilot", _root, handler));

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);
		var chat = registry.Get("github-copilot", "claude-opus-5-6", ModelType.Chat)!;
		Assert.Equal("claude-opus-5-6", chat.Id);
		Assert.Equal(ModelType.Chat, chat.Type);
		Assert.Null(registry.Resolve("github-copilot", "fake-decisions"));
	}

	private sealed class NotFoundCatalogHandler : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
		}
	}

	private sealed class CopilotModelsHandler(string modelsBody) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("/models", StringComparison.Ordinal))
			{
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent(modelsBody, Encoding.UTF8, "application/json"),
				});
			}

			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
		}
	}

	private sealed class OpenRouterNotFoundHandler : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (request.RequestUri!.AbsolutePath.EndsWith("/models/user", StringComparison.Ordinal))
			{
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent("""{"data":[{"id":"remote-only"}]}""", Encoding.UTF8, "application/json"),
				});
			}

			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
		}
	}

	private sealed class BlockingOpenRouterUserHandler : HttpMessageHandler
	{
		private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _calls;
		public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public void Release() => _release.TrySetResult();

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var call = Interlocked.Increment(ref _calls);
			if (call == 1)
			{
				FirstStarted.TrySetResult();
				await _release.Task.ConfigureAwait(false);
				return Response("stale-only");
			}

			return Response("openrouter/auto");
		}

		private static HttpResponseMessage Response(string id) => new(HttpStatusCode.OK)
		{
			Content = new StringContent($"{{\"data\":[{{\"id\":\"{id}\"}}]}}", Encoding.UTF8, "application/json"),
		};
	}

	private sealed class RoutingCatalogHandler(Func<HttpRequestMessage, string> bodyFor) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var body = bodyFor(request);
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json")
				{
					Headers = { LastModified = DateTimeOffset.FromUnixTimeMilliseconds(4102444800000) },
				},
			});
		}
	}

	private sealed class RecordingCatalogHandler : HttpMessageHandler
	{
		private readonly object _gate = new();
		private readonly List<string> _paths = [];
		public IReadOnlyList<string> Paths { get { lock (_gate) return [.. _paths]; } }

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			lock (_gate) _paths.Add(request.RequestUri!.PathAndQuery);
			cancellationToken.ThrowIfCancellationRequested();
			var body = """{"data":[{"id":"remote-model","name":"Remote","api":"openai-completions"}]}""";
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json")
				{
					Headers = { LastModified = DateTimeOffset.FromUnixTimeMilliseconds(4102444800000) },
				},
			});
		}
	}

	private sealed class BlockingCatalogHandler : HttpMessageHandler
	{
		private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _calls;
		public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public void Release() => _release.TrySetResult();

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var call = Interlocked.Increment(ref _calls);
			if (call == 1)
			{
				FirstStarted.TrySetResult();
				// 故意忽略取消：验证不是靠取消、而是靠代际检查丢弃过期响应。
				await _release.Task.ConfigureAwait(false);
				return Response("stale-only");
			}

			return Response("fresh-only");
		}

		private static HttpResponseMessage Response(string id) => new(HttpStatusCode.OK)
		{
			Content = new StringContent(
				$"{{\"data\":[{{\"id\":\"{id}\",\"name\":\"{id}\",\"api\":\"anthropic-messages\"}}]}}",
				Encoding.UTF8, "application/json")
			{
				Headers = { LastModified = DateTimeOffset.FromUnixTimeMilliseconds(4102444800000) },
			},
		};
	}

	private sealed class FakeCatalogHandler(string body) : HttpMessageHandler
	{
		private readonly object _gate = new();
		private readonly List<string?> _ifNoneMatch = [];
		public IReadOnlyList<string?> IfNoneMatch { get { lock (_gate) return [.. _ifNoneMatch]; } }

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			lock (_gate) _ifNoneMatch.Add(request.Headers.IfNoneMatch.ToString());
			cancellationToken.ThrowIfCancellationRequested();
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json")
				{
					Headers = { LastModified = DateTimeOffset.FromUnixTimeMilliseconds(4102444800000) },
				},
				Headers = { ETag = new EntityTagHeaderValue("\"etag-1\"") },
			});
		}
	}

	private sealed class ConditionalCatalogHandler(string body) : HttpMessageHandler
	{
		private readonly object _gate = new();
		private readonly List<string?> _ifNoneMatch = [];
		private int _notModifiedCount;
		public IReadOnlyList<string?> IfNoneMatch { get { lock (_gate) return [.. _ifNoneMatch]; } }
		public int NotModifiedCount => Volatile.Read(ref _notModifiedCount);

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var sent = request.Headers.IfNoneMatch.ToString();
			lock (_gate) _ifNoneMatch.Add(sent);
			cancellationToken.ThrowIfCancellationRequested();
			if (sent.Contains("\"etag-1\"", StringComparison.Ordinal))
			{
				Interlocked.Increment(ref _notModifiedCount);
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
			}

			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json")
				{
					Headers = { LastModified = DateTimeOffset.FromUnixTimeMilliseconds(4102444800000) },
				},
				Headers = { ETag = new EntityTagHeaderValue("\"etag-1\"") },
			});
		}
	}
	/// 条件请求：第二次刷新必须把上次拿到的 ETag 带回去；服务端 304 时不重新传输、
	/// 不覆盖缓存里的模型，但 checkedAt 要推进（否则节流窗口永远推不动，每次启动都全量拉一遍）。
	[Fact]
	public async Task ConditionalRequestAvoidsReDownloadingUnchangedCatalog()
	{
		const string body = """{"data":[{"id":"remote-only","name":"Remote Only","api":"openai-completions","contextWindow":128000,"maxTokens":4096}]}""";
		var first = new ConditionalCatalogHandler(body);
		await ModelCatalogStore.RefreshAllAsync(_root, handler: first, force: true);
		Assert.All(first.IfNoneMatch, sent => Assert.True(string.IsNullOrEmpty(sent)));

		var cached = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "models-store.json")))!;
		var anthropic = cached["providers"]!["anthropic"]!.AsObject();
		Assert.Equal("\"etag-1\"", (string?)anthropic["etag"]);
		var before = (long)anthropic["checkedAt"]!;

		var second = new ConditionalCatalogHandler(body);
		var outcome = await ModelCatalogStore.RefreshAllAsync(_root, handler: second, force: true);

		Assert.Contains("\"etag-1\"", second.IfNoneMatch);
		Assert.True(second.NotModifiedCount > 0, "带 ETag 的请求应当命中 304");
		Assert.Equal(0, outcome.Updated);
		Assert.True(outcome.NotModified > 0);

		var after = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "models-store.json")))!
			["providers"]!["anthropic"]!.AsObject();
		Assert.True((long)after["checkedAt"]! > before, "304 也要推进 checkedAt，否则节流永不生效");
		Assert.Equal("remote-only", (string?)after["models"]!.AsArray()[0]!["id"]);
	}

	[Fact]
	public void CachedOpenRouterChatImageModelsAreMigratedToTheRenamedApi()
	{
		// pi 1.7 存的 chat 图像模型叫 openrouter-images；这个名字现在指 POST /images。
		File.WriteAllText(
			Path.Combine(_root, "models-store.json"),
			"""
			{"providers":{"openrouter":{"lastModified":4102444800000,"models":[
			  {"id":"openai/gpt-image-2","name":"GPT Image 2","provider":"openrouter","api":"openrouter-images","type":"image","baseUrl":"https://openrouter.ai/api/v1"}
			]}}}
			""");

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);

		Assert.Equal("openrouter-chat-images", registry.Resolve("openrouter", "openai/gpt-image-2")!.Api);
	}

	[Fact]
	public void CachedOpenRouterImagesEndpointModelsAreKept()
	{
		// 重命名后存的列表带 openrouter-chat-images，其中的 openrouter-images 是真正的 /images 模型。
		File.WriteAllText(
			Path.Combine(_root, "models-store.json"),
			"""
			{"providers":{"openrouter":{"lastModified":4102444800000,"models":[
			  {"id":"chat-image","name":"Chat","provider":"openrouter","api":"openrouter-chat-images","type":"image"},
			  {"id":"endpoint-image","name":"Endpoint","provider":"openrouter","api":"openrouter-images","type":"image"}
			]}}}
			""");

		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, _root);

		Assert.Equal("openrouter-chat-images", registry.Resolve("openrouter", "chat-image")!.Api);
		Assert.Equal("openrouter-images", registry.Resolve("openrouter", "endpoint-image")!.Api);
	}

	[Fact]
	public void CachedRemoteModelsOverrideBuiltInsAndSurviveOffline()
	{
		File.WriteAllText(
			Path.Combine(_root, "models-store.json"),
			"""
			{"providers":{"anthropic":{"lastModified":4102444800000,"models":[{"id":"claude-sonnet-4-5","name":"Remote Sonnet","provider":"anthropic","api":"anthropic-messages","contextWindow":123456,"maxTokens":4096}]}}}
			""");

		var registry = ModelRegistry.LoadDefault();
		var loaded = ModelCatalogStore.LoadCached(registry, _root);
		var model = registry.Resolve("anthropic", "claude-sonnet-4-5")!;

		Assert.True(loaded > 0);
		Assert.Equal("Remote Sonnet", model.Name);
		Assert.Equal(123456, model.ContextWindow);
	}
}
