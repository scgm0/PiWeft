using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.Ai.Auth;
using PiWeft.Ai.Providers.PiMessages;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

[Collection("process-environment")]
public sealed class BillingTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-billing-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir;

	public BillingTests()
	{
		Directory.CreateDirectory(_root);
		_previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
		GC.SuppressFinalize(this);
	}

	private static Model RadiusModel(string id = "deepseek-v4.1-flash") => new()
	{
		Id = id,
		Provider = "radius",
		Api = PiMessagesProvider.ApiId,
		BaseUrl = "https://radius.example.invalid",
		MaxTokens = 4096,
		ContextWindow = 128_000,
	};

	private CodingAgentSession CreateSession(
		Model model,
		Queue<(int Status, string? Pool)> responses,
		RecordingUi? ui = null,
		Func<string, string?>? apiKeyForProvider = null,
		StreamOptions? options = null)
	{
		StreamFn stream = (Model requestModel, IReadOnlyList<Message> _, StreamOptions streamOptions) =>
		{
			var (status, pool) = responses.Dequeue();
			var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (pool is not null) headers["x-radius-credit-pool"] = pool;
			streamOptions.OnResponse?.Invoke(new ProviderResponse { Status = status, Headers = headers }, requestModel);
			return ScriptedSessions.Text(requestModel, "ok");
		};

		return new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			StreamFn = stream,
			Session = SessionManager.Create(_root, Path.Combine(_root, "sessions")),
			Skills = [],
			Settings = new CodingAgentSettings(),
			Tools = [],
			UiHost = ui,
			ApiKeyForProvider = apiKeyForProvider,
			Options = options ?? new StreamOptions(),
		});
	}

	[Fact]
	public async Task RadiusBillingTracksPoolWarnsOncePerTransitionAndIgnoresFailures()
	{
		var responses = new Queue<(int, string?)>([
			(200, "plan"),
			(500, "payg"),
			(200, "payg"),
			(200, "payg"),
			(200, null),
			(200, "payg"),
			(200, "plan"),
			(200, "payg"),
		]);
		var ui = new RecordingUi();
		using var session = CreateSession(RadiusModel(), responses, ui);
		var labels = new List<string?>();
		session.BillingChanged += label => labels.Add(label);

		await session.PromptAsync("one");
		Assert.Equal("(sub)", session.BillingLabel);
		Assert.Empty(ui.Notifications);

		// 非 2xx 不改状态，也不清掉之前记录的 pool。
		await session.PromptAsync("two");
		Assert.Equal("(sub)", session.BillingLabel);
		Assert.Empty(ui.Notifications);

		await session.PromptAsync("three");
		Assert.Equal("(payg)", session.BillingLabel);
		Assert.Equal(
			["Your Radius membership credits have been used up. This model is now using pay-as-you-go credits."],
			ui.Notifications);

		// 持续 payg 不重复警告。
		await session.PromptAsync("four");
		await session.PromptAsync("five");
		Assert.Null(session.BillingLabel);
		Assert.Single(ui.Notifications);

		// 缺头后重新 payg 没有 plan 前态，不警告；再次完整经历 plan→payg 才再警告。
		await session.PromptAsync("six");
		Assert.Equal("(payg)", session.BillingLabel);
		Assert.Single(ui.Notifications);

		await session.PromptAsync("seven");
		await session.PromptAsync("eight");
		Assert.Equal("(payg)", session.BillingLabel);
		Assert.Equal(2, ui.Notifications.Count);
		Assert.Contains("(sub)", labels);
		Assert.Contains("(payg)", labels);
	}

	[Fact]
	public async Task RadiusPoolOnlyAppliesToTheMatchingProviderAndModel()
	{
		var responses = new Queue<(int, string?)>([(200, "plan"), (200, "plan")]);
		using var session = CreateSession(RadiusModel("a"), responses);

		await session.PromptAsync("one");
		Assert.Equal("(sub)", session.BillingLabel);

		session.SetModel(RadiusModel("b"));
		Assert.Null(session.BillingLabel);
		session.SetModel(RadiusModel("a"));
		Assert.Equal("(sub)", session.BillingLabel);

		// 另一个 provider 的 2xx 会清掉记录，与 pi 的 lastPool.delete 一致。
		session.SetModel(ScriptedSessions.Model());
		await session.PromptAsync("two");
		Assert.Null(session.BillingLabel);
		session.SetModel(RadiusModel("a"));
		Assert.Null(session.BillingLabel);
	}

	[Fact]
	public void SubscriptionProvidersUseSubLabelUnlessApiKeyOverridesOAuth()
	{
		var anthropic = new Model
		{
			Id = "claude-opus-5-6",
			Provider = "anthropic",
			Api = "anthropic-messages",
			BaseUrl = "https://api.anthropic.com",
			MaxTokens = 4096,
			ContextWindow = 128_000,
		};

		using var withoutAuth = CreateSession(anthropic, new Queue<(int, string?)>());
		Assert.Null(withoutAuth.BillingLabel);

		OAuthStore.Save("anthropic", new OAuthCredential
		{
			Access = "sk-ant-oat-example",
			Refresh = "refresh",
			Expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
		}, Path.Combine(_root, "agent"));
		using var withAuth = CreateSession(anthropic, new Queue<(int, string?)>());
		Assert.Equal("(sub)", withAuth.BillingLabel);

		using var explicitKey = CreateSession(anthropic, new Queue<(int, string?)>(),
			options: new StreamOptions { ApiKey = "explicit" });
		Assert.Null(explicitKey.BillingLabel);

		using var modelKey = CreateSession(anthropic, new Queue<(int, string?)>(),
			apiKeyForProvider: _ => "from-models-json");
		Assert.Null(modelKey.BillingLabel);

		var kimi = anthropic with { Id = "kimi-for-coding", Provider = "kimi-coding", Api = "openai-completions" };
		using var kimiKey = CreateSession(kimi, new Queue<(int, string?)>(),
			options: new StreamOptions { ApiKey = "api-key" });
		Assert.Equal("(sub)", kimiKey.BillingLabel);
	}

	private sealed class RecordingUi : IUiHost
	{
		public List<string> Notifications { get; } = [];

		public bool HasUi => true;

		public Task<string?> InputAsync(UiInputRequest request, CancellationToken cancellationToken) =>
			Task.FromResult<string?>(null);

		public void Notify(UiNotifyRequest request) => Notifications.Add(request.Message);
	}
}
