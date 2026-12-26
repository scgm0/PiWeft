using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai.Auth;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class GitHubCopilotOAuthTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-copilot-auth-" + Guid.NewGuid().ToString("N")[..8]);

	public GitHubCopilotOAuthTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
		GC.SuppressFinalize(this);
	}

	[Fact]
	public async Task CompleteLoginRecordsAccountChatAndClassifierModels()
	{
		var handler = new FakeCopilotHandler("""
			{"data":[
			  {"id":"picker-model","model_picker_enabled":true,"capabilities":{"type":"chat","supports":{"tool_calls":true}},"policy":{"state":"enabled"}},
			  {"id":"classifier-model","model_picker_enabled":false,"capabilities":{"type":"decisions","supports":{}},"policy":{"state":"enabled"}},
			  {"id":"classifier-disabled","model_picker_enabled":false,"capabilities":{"type":"decisions"},"policy":{"state":"disabled"}},
			  {"id":"no-tools","model_picker_enabled":true,"capabilities":{"type":"chat","supports":{"tool_calls":false}},"policy":{"state":"enabled"}},
			  {"id":"disabled-picker","model_picker_enabled":true,"capabilities":{"type":"chat"},"policy":{"state":"disabled"}}
			]}
			""");
		using var http = new HttpClient(handler);
		var credential = await GitHubCopilotOAuth.CompleteLoginAsync(http, "github.com", "github-token", _root, CancellationToken.None);

		Assert.Equal(["picker-model"], credential.AvailableModelIds);
		Assert.Equal(["classifier-model"], credential.AvailableClassifierModelIds);
		var saved = OAuthStore.Read("github-copilot", _root);
		Assert.NotNull(saved);
		Assert.Equal(["picker-model"], saved!.AvailableModelIds);
		Assert.Equal(["classifier-model"], saved.AvailableClassifierModelIds);
		Assert.Single(handler.ModelRequests);
	}

	[Fact]
	public async Task LoginEnablesUnconfiguredBuiltInModelsAndAddsThemToAvailableList()
	{
		var handler = new FakeCopilotHandler("""
			{"data":[
			  {"id":"claude-opus-5.6","model_picker_enabled":false,"capabilities":{"type":"chat"},"policy":{"state":"unconfigured"}},
			  {"id":"policy-enabled","model_picker_enabled":false,"capabilities":{"type":"chat"},"policy":{"state":"enabled"}},
			  {"id":"unknown-unconfigured","model_picker_enabled":false,"capabilities":{"type":"chat"},"policy":{"state":"unconfigured"}}
			]}
			""");
		using var http = new HttpClient(handler);
		var credential = await GitHubCopilotOAuth.CompleteLoginAsync(http, "github.com", "github-token", _root, CancellationToken.None);

		// 全部 picker 关闭时 individual 端点回退到 policy.state=enabled，并启用目录里已知的 unconfigured 模型。
		Assert.Equal(["policy-enabled", "claude-opus-5.6"], credential.AvailableModelIds);
		Assert.Equal(["claude-opus-5.6"], handler.PolicyModelIds);
		Assert.Equal("""{"state":"enabled"}""", handler.LastPolicyBody);
		Assert.Equal("chat-policy", handler.LastPolicyIntent);
		Assert.Equal("chat-policy", handler.LastPolicyInteractionType);
	}

	[Fact]
	public async Task RefreshReplacesAccountModelLists()
	{
		var handler = new FakeCopilotHandler("""
			{"data":[{"id":"refreshed-model","model_picker_enabled":true,"capabilities":{"type":"chat"},"policy":{"state":"enabled"}}]}
			""");
		using var http = new HttpClient(handler);
		var credential = await GitHubCopilotOAuth.RefreshCoreAsync(
			http,
			new OAuthCredential
			{
				Access = "old-token",
				Refresh = "github-refresh",
				AvailableModelIds = ["stale-model"],
				AvailableClassifierModelIds = ["stale-classifier"],
			},
			CancellationToken.None);

		Assert.NotEqual("old-token", credential.Access);
		Assert.Equal(["refreshed-model"], credential.AvailableModelIds);
		Assert.Empty(credential.AvailableClassifierModelIds!);
		Assert.Single(handler.ModelRequests);
	}

	[Fact]
	public async Task RefreshPreservesModelListsWhenCatalogFetchFails()
	{
		var handler = new FailingCatalogCopilotHandler();
		using var http = new HttpClient(handler);
		var refreshed = await GitHubCopilotOAuth.RefreshCoreAsync(
			http,
			new OAuthCredential
			{
				Access = "old-token",
				Refresh = "github-refresh",
				AvailableModelIds = ["old-chat"],
				AvailableClassifierModelIds = ["old-classifier"],
			},
			CancellationToken.None);

		Assert.NotEqual("old-token", refreshed.Access);
		Assert.Equal(["old-chat"], refreshed.AvailableModelIds);
		Assert.Equal(["old-classifier"], refreshed.AvailableClassifierModelIds);
	}

	[Fact]
	public async Task CompleteLoginSavesCredentialWhenCatalogFetchFails()
	{
		var handler = new FailingCatalogCopilotHandler();
		using var http = new HttpClient(handler);
		var credential = await GitHubCopilotOAuth.CompleteLoginAsync(http, "github.com", "github-token", _root, CancellationToken.None);

		Assert.StartsWith("tid=test", credential.Access, StringComparison.Ordinal);
		Assert.Null(credential.AvailableModelIds);
		Assert.Null(credential.AvailableClassifierModelIds);
		Assert.NotNull(OAuthStore.Read("github-copilot", _root));
	}

	[Fact]
	public async Task PolicyRetryAfterBeyondBudgetDoesNotHangLogin()
	{
		var handler = new RetryAfterCopilotHandler();
		using var http = new HttpClient(handler);
		var login = GitHubCopilotOAuth.CompleteLoginAsync(http, "github.com", "github-token", _root, CancellationToken.None);

		var credential = await login.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.Empty(credential.AvailableModelIds ?? []);
		Assert.Equal(1, handler.PolicyRequests);
	}

	[Fact]
	public void ParseCatalogUsesPolicyFallbackOnlyForIndividualEndpoint()
	{
		const string body = """
			{"data":[{"id":"claude-opus-5.6","model_picker_enabled":false,"capabilities":{"type":"chat"},"policy":{"state":"unconfigured"}}]}
			""";
		Assert.Empty(GitHubCopilotOAuth.ParseCatalog(body, allowPolicyFallback: false).PolicyModelIds);
		Assert.Equal(["claude-opus-5.6"], GitHubCopilotOAuth.ParseCatalog(body, allowPolicyFallback: true).PolicyModelIds);
	}

	private sealed class FailingCatalogCopilotHandler : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var path = request.RequestUri!.AbsolutePath;
			if (path == "/copilot_internal/v2/token")
			{
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent("""{"token":"tid=test;exp=4102444800;proxy-ep=proxy.individual.githubcopilot.com;","expires_at":4102444800}""", Encoding.UTF8, "application/json"),
				});
			}

			if (path.EndsWith("/models", StringComparison.Ordinal))
			{
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
				{
					Content = new StringContent("boom", Encoding.UTF8, "text/plain"),
				});
			}

			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
		}
	}

	private sealed class RetryAfterCopilotHandler : HttpMessageHandler
	{
		private int _policyRequests;
		public int PolicyRequests => Volatile.Read(ref _policyRequests);

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var path = request.RequestUri!.AbsolutePath;
			if (path == "/copilot_internal/v2/token")
			{
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent("""{"token":"tid=test;exp=4102444800;proxy-ep=proxy.individual.githubcopilot.com;","expires_at":4102444800}""", Encoding.UTF8, "application/json"),
				});
			}

			if (path.EndsWith("/models", StringComparison.Ordinal))
			{
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent("""{"data":[{"id":"claude-opus-5.6","model_picker_enabled":false,"capabilities":{"type":"chat"},"policy":{"state":"unconfigured"}}]}""", Encoding.UTF8, "application/json"),
				});
			}

			if (path.EndsWith("/policy", StringComparison.Ordinal))
			{
				Interlocked.Increment(ref _policyRequests);
				var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
				response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
				return Task.FromResult(response);
			}

			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
		}
	}

	private sealed class FakeCopilotHandler(string modelsBody) : HttpMessageHandler
	{
		private readonly Lock _gate = new();
		private readonly List<string> _modelRequests = [];
		private readonly List<string> _policyModelIds = [];
		public IReadOnlyList<string> ModelRequests { get { lock (_gate) return [.. _modelRequests]; } }
		public IReadOnlyList<string> PolicyModelIds { get { lock (_gate) return [.. _policyModelIds]; } }
		public string? LastPolicyBody { get; private set; }
		public string? LastPolicyIntent { get; private set; }
		public string? LastPolicyInteractionType { get; private set; }

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var path = request.RequestUri!.AbsolutePath;
			if (path == "/copilot_internal/v2/token")
			{
				return Json("""{"token":"tid=test;exp=4102444800;proxy-ep=proxy.individual.githubcopilot.com;","expires_at":4102444800}""");
			}

			if (path.EndsWith("/models", StringComparison.Ordinal))
			{
				lock (_gate) _modelRequests.Add(path);
				return Json(modelsBody);
			}

			if (path.EndsWith("/policy", StringComparison.Ordinal))
			{
				var id = path.Split('/')[^2];
				lock (_gate) _policyModelIds.Add(id);
				LastPolicyBody = await request.Content!.ReadAsStringAsync(cancellationToken);
				LastPolicyIntent = request.Headers.TryGetValues("openai-intent", out var intent) ? intent.FirstOrDefault() : null;
				LastPolicyInteractionType = request.Headers.TryGetValues("x-interaction-type", out var interaction)
					? interaction.FirstOrDefault()
					: null;
				return new HttpResponseMessage(HttpStatusCode.OK);
			}

			return new HttpResponseMessage(HttpStatusCode.NotFound);
		}

		private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
		{
			Content = new StringContent(body, Encoding.UTF8, "application/json"),
		};
	}
}
