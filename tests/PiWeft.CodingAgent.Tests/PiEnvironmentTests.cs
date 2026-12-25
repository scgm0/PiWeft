using System.Net;
using PiWeft.Ai;
using PiWeft.CodingAgent.Models;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// <c>--offline</c> / <c>PI_OFFLINE</c> 与 <c>settings.httpProxy</c> / <c>httpProxyBypass</c> / <c>httpProxyDirect</c>。
/// 代理通过 <see cref="HttpProxyRuntime"/> 更新 <see cref="HttpClient.DefaultProxy"/>，保存后可即时生效。
[Collection("process-environment")]
public class PiEnvironmentTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-env-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _offlineEnv = Environment.GetEnvironmentVariable(PiEnvironment.OfflineVariable);
	private readonly string? _httpProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
	private readonly string? _httpsProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
	private readonly string? _httpProxyLower = Environment.GetEnvironmentVariable("http_proxy");
	private readonly string? _httpsProxyLower = Environment.GetEnvironmentVariable("https_proxy");
	private readonly string? _allProxy = Environment.GetEnvironmentVariable("ALL_PROXY");
	private readonly string? _allProxyLower = Environment.GetEnvironmentVariable("all_proxy");
	private readonly string? _noProxy = Environment.GetEnvironmentVariable("NO_PROXY");
	private readonly string? _noProxyLower = Environment.GetEnvironmentVariable("no_proxy");
	private readonly string? _scope = Environment.GetEnvironmentVariable(PiEnvironment.ProxyScopeVariable);
	private readonly bool _offline = PiEnvironment.Offline;
	// 测试会清空代理环境变量再首次读取 DefaultProxy；先固定宿主默认值，Dispose 时还原，避免污染同进程其它测试。
	private readonly IWebProxy _defaultProxy = HttpClient.DefaultProxy;

	public void Dispose()
	{
		Environment.SetEnvironmentVariable(PiEnvironment.OfflineVariable, _offlineEnv);
		Environment.SetEnvironmentVariable("HTTP_PROXY", _httpProxy);
		Environment.SetEnvironmentVariable("HTTPS_PROXY", _httpsProxy);
		Environment.SetEnvironmentVariable("http_proxy", _httpProxyLower);
		Environment.SetEnvironmentVariable("https_proxy", _httpsProxyLower);
		Environment.SetEnvironmentVariable("ALL_PROXY", _allProxy);
		Environment.SetEnvironmentVariable("all_proxy", _allProxyLower);
		Environment.SetEnvironmentVariable("NO_PROXY", _noProxy);
		Environment.SetEnvironmentVariable("no_proxy", _noProxyLower);
		Environment.SetEnvironmentVariable(PiEnvironment.ProxyScopeVariable, _scope);
		PiEnvironment.Offline = _offline;
		PiEnvironment.ResetHttpProxyForTests();
		HttpClient.DefaultProxy = _defaultProxy;

		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private string AgentDir => Path.Combine(_root, "agent");
	private string Project => Path.Combine(_root, "project");

	private void WriteGlobal(string json)
	{
		Directory.CreateDirectory(AgentDir);
		File.WriteAllText(Path.Combine(AgentDir, "settings.json"), json);
	}

	private static void ClearProxyEnvironment()
	{
		foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy", "ALL_PROXY", "all_proxy", "NO_PROXY", "no_proxy", PiEnvironment.ProxyScopeVariable })
		{
			Environment.SetEnvironmentVariable(name, null);
		}
	}

	[Theory]
	[InlineData("1", true)]
	[InlineData("true", true)]
	[InlineData("YES", true)]
	[InlineData("0", false)]
	[InlineData("", false)]
	public void OfflineFollowsTheEnvironmentFlag(string value, bool expected)
	{
		Environment.SetEnvironmentVariable(PiEnvironment.OfflineVariable, value);
		PiEnvironment.Offline = false;

		PiEnvironment.Configure();

		Assert.Equal(expected, PiEnvironment.Offline);
	}

	[Fact]
	public void OfflineArgumentEnablesOfflineAndExportsTheEnvironmentVariable()
	{
		Environment.SetEnvironmentVariable(PiEnvironment.OfflineVariable, null);
		PiEnvironment.Offline = false;

		PiEnvironment.Configure(offlineArgument: true);

		Assert.True(PiEnvironment.Offline);
		Assert.Equal("1", Environment.GetEnvironmentVariable(PiEnvironment.OfflineVariable));
	}

	[Fact]
	public void ConfigureStaysOfflineWhenTheEnvironmentFlagIsSet()
	{
		Environment.SetEnvironmentVariable(PiEnvironment.OfflineVariable, "1");

		PiEnvironment.Configure();

		Assert.True(PiEnvironment.Offline);
	}

	[Fact]
	public void ConfigureCanReturnToOnlineWhenTheFlagIsCleared()
	{
		PiEnvironment.Configure(offlineArgument: true);
		Assert.True(PiEnvironment.Offline);

		Environment.SetEnvironmentVariable(PiEnvironment.OfflineVariable, null);
		PiEnvironment.Configure();

		Assert.False(PiEnvironment.Offline);
	}

	[Fact]
	public void ApplyHttpProxySetsBothEnvironmentVariables()
	{
		ClearProxyEnvironment();

		Assert.Null(PiEnvironment.ApplyHttpProxy("  http://proxy.local:8080 "));

		Assert.Equal("http://proxy.local:8080", Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.Equal("http://proxy.local:8080", Environment.GetEnvironmentVariable("HTTPS_PROXY"));
		Assert.Equal("http://proxy.local:8080", Environment.GetEnvironmentVariable("http_proxy"));
		Assert.Equal("http://proxy.local:8080", Environment.GetEnvironmentVariable("https_proxy"));
		Assert.Equal(PiEnvironment.ProxyScopeModelOnly, Environment.GetEnvironmentVariable(PiEnvironment.ProxyScopeVariable));
	}

	[Fact]
	public void ApplyHttpProxyMergesBypassWithSystemEnvironmentAndLoopback()
	{
		ClearProxyEnvironment();
		Environment.SetEnvironmentVariable("NO_PROXY", "corp.local");
		Environment.SetEnvironmentVariable("no_proxy", "internal.local");

		PiEnvironment.ApplyHttpProxy("proxy.local:8080", "example.com, .corp.local");

		var bypass = Environment.GetEnvironmentVariable("NO_PROXY");
		Assert.Equal(bypass, Environment.GetEnvironmentVariable("no_proxy"));
		Assert.NotNull(bypass);
		var entries = bypass!.Split(',');
		Assert.Contains("corp.local", entries);
		Assert.Contains("internal.local", entries);
		Assert.Contains("example.com", entries);
		Assert.Contains(".corp.local", entries);
		Assert.Contains("localhost", entries);
		Assert.Contains("127.0.0.1", entries);
		Assert.Contains("::1", entries);
		Assert.Contains("[::1]", entries);
	}

	[Fact]
	public void ApplyHttpProxyLeavesEnvironmentAloneWhenUnset()
	{
		Environment.SetEnvironmentVariable("HTTP_PROXY", "http://existing:1");
		Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://existing:1");

		PiEnvironment.ApplyHttpProxy("   ");

		Assert.Equal("http://existing:1", Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.Equal("http://existing:1", Environment.GetEnvironmentVariable("HTTPS_PROXY"));
	}

	[Fact]
	public void ReplacingAndClearingProxyRestoresOriginalEnvironment()
	{
		ClearProxyEnvironment();
		Environment.SetEnvironmentVariable("NO_PROXY", "corp.local");

		PiEnvironment.ApplyHttpProxy("http://first.local:8080", "example.com");
		Assert.Equal("http://first.local:8080", Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.NotNull(HttpProxyRuntime.Current);
		var firstPolicy = HttpProxyRuntime.Current;
		var version = HttpProxyRuntime.Version;

		// 相同配置重放（设置页保存后宿主会再次应用）不应重建策略或改写环境。
		Assert.Null(PiEnvironment.ApplyHttpProxy("http://first.local:8080", "example.com"));
		Assert.Same(firstPolicy, HttpProxyRuntime.Current);
		Assert.Equal(version, HttpProxyRuntime.Version);

		PiEnvironment.ApplyHttpProxy("http://second.local:9090");
		Assert.Equal("http://second.local:9090", Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.Equal("http://second.local:9090", Environment.GetEnvironmentVariable("HTTPS_PROXY"));
		var merged = Environment.GetEnvironmentVariable("NO_PROXY")!;
		Assert.DoesNotContain("example.com", merged);

		PiEnvironment.ApplyHttpProxy(null);
		Assert.Null(Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.Null(Environment.GetEnvironmentVariable("HTTPS_PROXY"));
		Assert.Null(Environment.GetEnvironmentVariable("http_proxy"));
		Assert.Null(Environment.GetEnvironmentVariable("https_proxy"));
		Assert.Equal("corp.local", Environment.GetEnvironmentVariable("NO_PROXY"));
		Assert.Null(Environment.GetEnvironmentVariable(PiEnvironment.ProxyScopeVariable));
		Assert.Null(HttpProxyRuntime.Current);
	}

	[Fact]
	public void InvalidProxyAddressIsRejectedAndClearsPreviousPolicy()
	{
		ClearProxyEnvironment();

		Assert.Null(PiEnvironment.ApplyHttpProxy("http://ok.local:8080"));
		var warning = PiEnvironment.ApplyHttpProxy("socks5://user:secret@127.0.0.1:1080");

		Assert.NotNull(warning);
		Assert.DoesNotContain("secret", warning, StringComparison.OrdinalIgnoreCase);
		Assert.Null(Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.Null(HttpProxyRuntime.Current);

		var invalid = PiEnvironment.ApplyHttpProxy("http://");
		Assert.NotNull(invalid);
		Assert.Null(HttpProxyRuntime.Current);
	}

	[Fact]
	public void DirectModeBlocksInheritedAndConfiguredProxyAndRestoresOnClear()
	{
		ClearProxyEnvironment();
		Environment.SetEnvironmentVariable("HTTP_PROXY", "http://system:8080");
		Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://system:8080");
		Environment.SetEnvironmentVariable("ALL_PROXY", "socks5://system:1080");
		Environment.SetEnvironmentVariable("NO_PROXY", "corp.local");

		Assert.Null(PiEnvironment.ApplyHttpProxy("http://configured.local:9090", "example.com", httpProxyDirect: true));

		Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HTTP_PROXY")));
		Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HTTPS_PROXY")));
		Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("http_proxy")));
		Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("https_proxy")));
		Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ALL_PROXY")));
		Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("all_proxy")));
		Assert.Equal("*", Environment.GetEnvironmentVariable("NO_PROXY"));
		Assert.Equal("*", Environment.GetEnvironmentVariable("no_proxy"));
		Assert.Equal(PiEnvironment.ProxyScopeModelOnly, Environment.GetEnvironmentVariable(PiEnvironment.ProxyScopeVariable));
		var policy = HttpProxyRuntime.Current;
		Assert.NotNull(policy);
		Assert.Null(policy!.Proxy);
		var webProxy = Assert.IsType<PolicyWebProxy>(HttpClient.DefaultProxy);
		Assert.Equal(new Uri("https://api.openai.com/v1"), webProxy.GetProxy(new Uri("https://api.openai.com/v1")));
		Assert.True(webProxy.IsBypassed(new Uri("https://api.openai.com/")));

		PiEnvironment.ApplyHttpProxy(null);

		Assert.Equal("http://system:8080", Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.Equal("http://system:8080", Environment.GetEnvironmentVariable("HTTPS_PROXY"));
		Assert.Null(Environment.GetEnvironmentVariable("http_proxy"));
		Assert.Null(Environment.GetEnvironmentVariable("https_proxy"));
		Assert.Equal("socks5://system:1080", Environment.GetEnvironmentVariable("ALL_PROXY"));
		Assert.Null(Environment.GetEnvironmentVariable("all_proxy"));
		Assert.Equal("corp.local", Environment.GetEnvironmentVariable("NO_PROXY"));
		Assert.Null(Environment.GetEnvironmentVariable("no_proxy"));
		Assert.Null(Environment.GetEnvironmentVariable(PiEnvironment.ProxyScopeVariable));
		Assert.Null(HttpProxyRuntime.Current);
	}

	[Fact]
	public void SwitchingBetweenDirectAndProxyReappliesEnvironment()
	{
		ClearProxyEnvironment();
		Environment.SetEnvironmentVariable("ALL_PROXY", "http://all-system:1");

		PiEnvironment.ApplyHttpProxy("http://configured.local:8080", null, httpProxyDirect: true);
		Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ALL_PROXY")));

		PiEnvironment.ApplyHttpProxy("http://configured.local:8080", null, httpProxyDirect: false);
		Assert.Equal("http://all-system:1", Environment.GetEnvironmentVariable("ALL_PROXY"));
		Assert.Equal("http://configured.local:8080", Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.Equal("http://configured.local:8080", Environment.GetEnvironmentVariable("HTTPS_PROXY"));

		PiEnvironment.ApplyHttpProxy(null, null, httpProxyDirect: true);
		Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HTTP_PROXY")));
		Assert.Equal("*", Environment.GetEnvironmentVariable("NO_PROXY"));

		PiEnvironment.ApplyHttpProxy(null);
		Assert.Equal("http://all-system:1", Environment.GetEnvironmentVariable("ALL_PROXY"));
		Assert.Null(Environment.GetEnvironmentVariable("HTTP_PROXY"));
		Assert.Null(HttpProxyRuntime.Current);
	}

	[Fact]
	public void ClearingRestoresCapturedDefaultProxyRatherThanInjectedSnapshot()
	{
		ClearProxyEnvironment();
		var original = HttpClient.DefaultProxy;
		var baseline = new StubProxy();
		HttpClient.DefaultProxy = baseline;
		try
		{
			PiEnvironment.ApplyHttpProxy("http://first.local:8080", "example.com");
			Assert.IsType<PolicyWebProxy>(HttpClient.DefaultProxy);
			PiEnvironment.ApplyHttpProxy(null);
			Assert.Same(baseline, HttpClient.DefaultProxy);

			PiEnvironment.ApplyHttpProxy(null, null, httpProxyDirect: true);
			Assert.IsType<PolicyWebProxy>(HttpClient.DefaultProxy);
			PiEnvironment.ApplyHttpProxy("http://first.local:8080", null, httpProxyDirect: false);
			Assert.IsType<PolicyWebProxy>(HttpClient.DefaultProxy);
			PiEnvironment.ApplyHttpProxy(null);
			Assert.Same(baseline, HttpClient.DefaultProxy);
		}
		finally
		{
			HttpClient.DefaultProxy = original;
		}
	}

	[Fact]
	public void DefaultProxyPolicyHonorsBypassAndLoopback()
	{
		ClearProxyEnvironment();
		PiEnvironment.ApplyHttpProxy("http://user:pass@proxy.local:8080", "example.com");

		var policy = HttpProxyRuntime.Current;
		Assert.NotNull(policy);
		var webProxy = policy!.CreateWebProxy();
		Assert.Equal(new Uri("http://proxy.local:8080/"), webProxy.GetProxy(new Uri("https://api.openai.com/v1")));
		Assert.Equal(new Uri("https://api.example.com/"), webProxy.GetProxy(new Uri("https://api.example.com/")));
		Assert.Equal(new Uri("http://127.0.0.1:9000/"), webProxy.GetProxy(new Uri("http://127.0.0.1:9000/")));
		Assert.True(webProxy.IsBypassed(new Uri("http://localhost:9000/")));
		Assert.False(webProxy.IsBypassed(new Uri("https://api.openai.com/")));
		var credentials = Assert.IsType<NetworkCredential>(webProxy.Credentials);
		Assert.Equal("user", credentials.UserName);
		Assert.Equal("pass", credentials.Password);
	}

	[Fact]
	public void HttpProxyIsGlobalOnly()
	{
		WriteGlobal("""{"httpProxy":"http://global:8080","httpProxyBypass":"example.com","httpProxyDirect":true}""");
		var projectDir = Path.Combine(Project, ".pi");
		Directory.CreateDirectory(projectDir);
		File.WriteAllText(Path.Combine(projectDir, "settings.json"),
			"""{"httpProxy":"http://project:9090","httpProxyBypass":"evil.test","httpProxyDirect":false}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir);
		Assert.Equal("http://global:8080", settings.HttpProxy);
		Assert.Equal("example.com", settings.HttpProxyBypass);
		Assert.True(settings.HttpProxyDirect);
		Assert.Equal("http://global:8080", CodingAgentSettings.GlobalHttpProxy(AgentDir));
		Assert.Equal("example.com", CodingAgentSettings.GlobalHttpProxyBypass(AgentDir));
		Assert.True(CodingAgentSettings.GlobalHttpProxyDirect(AgentDir));
		var snapshot = CodingAgentSettings.LoadHttpProxySettings(AgentDir);
		Assert.Equal("http://global:8080", snapshot.Proxy);
		Assert.Equal("example.com", snapshot.Bypass);
		Assert.True(snapshot.Direct);

		WriteGlobal("""{"httpProxyDirect":false}""");
		File.WriteAllText(Path.Combine(projectDir, "settings.json"), """{"httpProxyDirect":true}""");
		Assert.False(CodingAgentSettings.Load(Project, AgentDir).HttpProxyDirect);
		Assert.False(CodingAgentSettings.GlobalHttpProxyDirect(AgentDir));
	}

	[Fact]
	public void NullDirectFlagDoesNotDropOtherGlobalSettings()
	{
		WriteGlobal("""{"defaultModel":"keep-me","httpProxyDirect":null}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir);

		Assert.Equal("keep-me", settings.DefaultModel);
		Assert.False(settings.HttpProxyDirect);
		Assert.False(CodingAgentSettings.LoadHttpProxySettings(AgentDir).Direct);
	}

	[Fact]
	public async Task ModelCatalogRefreshIsSkippedOffline()
	{
		PiEnvironment.Offline = true;
		var calls = 0;

		var outcome = await ModelCatalogStore.RefreshAllAsync(
			agentDir: AgentDir,
			force: true,
			handler: new CountingHandler(() => calls++));

		Assert.True(outcome.NothingToDo);
		Assert.Equal(0, calls);
	}

	private sealed class StubProxy : IWebProxy
	{
		public ICredentials? Credentials { get; set; }

		public Uri? GetProxy(Uri destination) => null;

		public bool IsBypassed(Uri host) => true;
	}

	private sealed class CountingHandler(Action onRequest) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			onRequest();
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent("{}"),
			});
		}
	}
}
