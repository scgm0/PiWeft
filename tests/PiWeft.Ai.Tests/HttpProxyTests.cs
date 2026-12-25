using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PiWeft.Ai.Providers;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 网络代理策略、连接测试与共享客户端切换代理。
[Collection("process-environment")]
public sealed class HttpProxyTests
{
	[Fact]
	public void TryParseNormalizesMissingSchemeAndPreservesCredentials()
	{
		Assert.True(HttpProxyRules.TryParse(" 127.0.0.1:7890 ", out var plain, out var error));
		Assert.Equal(HttpProxyParseError.None, error);
		Assert.Equal("http://127.0.0.1:7890", plain!.CanonicalUrl);
		Assert.Equal("http://127.0.0.1:7890/", plain.SanitizedUri.ToString());

		Assert.True(HttpProxyRules.TryParse("http://user:p%40ss@proxy.local:8080/some/path", out var authenticated, out _));
		Assert.Equal("http://user:p%40ss@proxy.local:8080", authenticated!.CanonicalUrl);
		Assert.True(authenticated.Credentials is not null);
		Assert.Equal("user", authenticated.Credentials!.UserName);
		Assert.Equal("p@ss", authenticated.Credentials.Password);
		Assert.Equal("http://proxy.local:8080/", authenticated.SanitizedUri.ToString());
		Assert.DoesNotContain("p%40ss", authenticated.SanitizedUri.ToString(), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("socks5://127.0.0.1:1080", "", HttpProxyParseError.UnsupportedScheme)]
	[InlineData("ftp://proxy.local:21", "", HttpProxyParseError.UnsupportedScheme)]
	[InlineData("not a url", "not a url", HttpProxyParseError.Invalid)]
	[InlineData("http://", "http://", HttpProxyParseError.Invalid)]
	public void TryParseRejectsUnsupportedOrMalformedAddresses(string input, string _, HttpProxyParseError expected)
	{
		Assert.False(HttpProxyRules.TryParse(input, out var endpoint, out var error));
		Assert.Null(endpoint);
		Assert.Equal(expected, error);
	}

	[Fact]
	public void MergeBypassDeduplicatesAndAlwaysAddsLoopback()
	{
		var merged = HttpProxyRules.MergeBypass("example.com, *.corp:443", "corp.local, EXAMPLE.COM");
		Assert.Equal("example.com,*.corp:443,corp.local,localhost,127.0.0.1,::1,[::1]", merged);
		Assert.Equal("*", HttpProxyRules.MergeBypass("*", "anything.local"));
		Assert.Equal("*", HttpProxyRules.MergeBypass("example.com", "*"));
		Assert.Equal("example.com,.corp", HttpProxyRules.NormalizeBypass(" example.com , .corp , EXAMPLE.com "));
		Assert.Null(HttpProxyRules.NormalizeBypass("   "));
	}

	[Fact]
	public void BypassMatchingCoversDomainsPortsLoopbackAndWildcard()
	{
		Assert.True(HttpProxyRules.TryParse("http://proxy.local:8080", out var endpoint, out _));
		var policy = HttpProxyRules.Create(endpoint!, "example.com, internal.local:8080, *.wild.test, 10.0.0.0/8");
		Assert.True(policy.IsDirect(new Uri("https://example.com/")));
		Assert.True(policy.IsDirect(new Uri("https://api.example.com/")));
		Assert.False(policy.IsDirect(new Uri("https://notexample.com/")));
		Assert.True(policy.IsDirect(new Uri("http://internal.local:8080/")));
		Assert.False(policy.IsDirect(new Uri("http://internal.local/")));
		Assert.True(policy.IsDirect(new Uri("https://internal.local:8080/")));
		Assert.True(policy.IsDirect(new Uri("https://a.wild.test/")));
		Assert.False(policy.IsDirect(new Uri("https://10.0.0.1/")));
		Assert.True(policy.IsDirect(new Uri("http://localhost:9000/")));
		Assert.True(policy.IsDirect(new Uri("http://127.9.8.7:9000/")));
		Assert.True(policy.IsDirect(new Uri("http://[::1]:9000/")));
		Assert.True(policy.IsDirect(new Uri("http://0.0.0.0:9000/")));
		Assert.True(policy.IsDirect(new Uri("ftp://example.org/")));
		Assert.False(policy.IsDirect(new Uri("https://api.openai.com/")));
		Assert.True(HttpProxyRules.IsLoopbackHost("localhost"));
		Assert.True(HttpProxyRules.IsLoopbackHost("sub.localhost"));
		Assert.True(HttpProxyRules.IsLoopbackHost("127.0.0.1"));
		Assert.True(HttpProxyRules.IsLoopbackHost("::ffff:127.0.0.1"));
		Assert.False(HttpProxyRules.IsLoopbackHost("192.168.1.1"));

		var all = HttpProxyRules.MergeBypass("*", null);
		var allPolicy = HttpProxyRules.Create(endpoint!, "*");
		Assert.Equal("*", all);
		Assert.True(allPolicy.IsDirect(new Uri("https://api.openai.com/")));
	}

	[Fact]
	public async Task ProbeConnectsThroughConfiguredProxyAndReportsStatus()
	{
		await using var proxy = new FakeProxy();

		var result = await HttpProxyProbe.TestAsync(
			proxy.Url, "example.com", "http://probe-target.invalid/status", timeoutMs: 5000);

		Assert.True(result.Success);
		Assert.Equal(200, result.StatusCode);
		Assert.Equal(HttpProxyProbeFailure.None, result.Failure);
		Assert.False(result.Bypassed);
		Assert.Contains(proxy.Requests,
			line => line.StartsWith("GET http://probe-target.invalid/status HTTP/1.1", StringComparison.Ordinal));
	}

	[Fact]
	public async Task ProbeReportsBypassedTargetWithoutTouchingProxy()
	{
		await using var proxy = new FakeProxy();

		var result = await HttpProxyProbe.TestAsync(
			proxy.Url, "probe-target.invalid", "http://probe-target.invalid/status", timeoutMs: 5000);

		Assert.False(result.Success);
		Assert.True(result.Bypassed);
		Assert.Equal(HttpProxyProbeFailure.Bypassed, result.Failure);
		Assert.Empty(proxy.Requests);
	}

	[Fact]
	public async Task ProbeClassifiesInvalidAddressesAndUnreachableProxy()
	{
		var unsupported = await HttpProxyProbe.TestAsync("socks5://127.0.0.1:1080");
		Assert.Equal(HttpProxyProbeFailure.UnsupportedProxyScheme, unsupported.Failure);

		var invalid = await HttpProxyProbe.TestAsync("not a url");
		Assert.Equal(HttpProxyProbeFailure.InvalidProxy, invalid.Failure);

		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		var refused = await HttpProxyProbe.TestAsync(
			$"http://127.0.0.1:{port}", null, "http://probe-target.invalid/", timeoutMs: 2000);
		Assert.False(refused.Success);
		Assert.Equal(HttpProxyProbeFailure.ConnectionRefused, refused.Failure);
	}

	[Fact]
	public async Task SharedHttpClientRebuildsPoolWhenProxyPolicyChanges()
	{
		await using var first = new FakeProxy();
		await using var second = new FakeProxy();
		try
		{
			Install(first.Url);
			using (var response = await SharedHttpClient.Instance.GetAsync("http://switch-target.invalid/first"))
			{
				Assert.True(response.IsSuccessStatusCode);
			}

			await WaitForRequestAsync(first, "switch-target.invalid/first");

			Install(second.Url);
			using (var response = await SharedHttpClient.Instance.GetAsync("http://switch-target.invalid/second"))
			{
				Assert.True(response.IsSuccessStatusCode);
			}

			await WaitForRequestAsync(second, "switch-target.invalid/second");
			Assert.DoesNotContain(first.Requests,
				line => line.Contains("switch-target.invalid/second", StringComparison.Ordinal));
		}
		finally
		{
			HttpProxyRuntime.ResetForTests();
		}
	}

	[Fact]
	public void ClearRestoresDefaultProxyAndBumpsVersion()
	{
		var original = HttpClient.DefaultProxy;
		var before = HttpProxyRuntime.Version;
		try
		{
			Assert.True(HttpProxyRules.TryParse("http://127.0.0.1:7890", out var endpoint, out _));
			HttpProxyRuntime.Install(HttpProxyRules.Create(endpoint!, null));
			Assert.NotNull(HttpProxyRuntime.Current);
			Assert.IsType<PolicyWebProxy>(HttpClient.DefaultProxy);
			Assert.True(HttpProxyRuntime.Version > before);

			var installed = HttpProxyRuntime.Version;
			HttpProxyRuntime.Clear();
			Assert.Null(HttpProxyRuntime.Current);
			Assert.Same(original, HttpClient.DefaultProxy);
			Assert.True(HttpProxyRuntime.Version > installed);
		}
		finally
		{
			HttpProxyRuntime.ResetForTests();
		}
	}

	private static void Install(string proxyUrl)
	{
		Assert.True(HttpProxyRules.TryParse(proxyUrl, out var endpoint, out _));
		HttpProxyRuntime.Install(HttpProxyRules.Create(endpoint!, null));
	}

	private static async Task WaitForRequestAsync(FakeProxy proxy, string fragment)
	{
		for (var attempt = 0; attempt < 100; attempt++)
		{
			if (proxy.Requests.Any(line => line.Contains(fragment, StringComparison.Ordinal)))
			{
				return;
			}

			await Task.Delay(20);
		}

		Assert.Fail($"未在代理 {proxy.Url} 上看到请求：{fragment}");
	}

	private sealed class FakeProxy : IAsyncDisposable
	{
		private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
		private readonly CancellationTokenSource _cts = new();

		public FakeProxy()
		{
			_listener.Start();
			_ = AcceptLoopAsync();
		}

		public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

		public ConcurrentQueue<string> Requests { get; } = new();

		public async ValueTask DisposeAsync()
		{
			await _cts.CancelAsync();
			_listener.Stop();
			_cts.Dispose();
		}

		private async Task AcceptLoopAsync()
		{
			while (!_cts.IsCancellationRequested)
			{
				TcpClient client;
				try
				{
					client = await _listener.AcceptTcpClientAsync(_cts.Token);
				}
				catch (Exception)
				{
					break;
				}

				_ = Task.Run(() => HandleAsync(client));
			}
		}

		private async Task HandleAsync(TcpClient client)
		{
			using (client)
			{
				try
				{
					using var stream = client.GetStream();
					using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
					var requestLine = await reader.ReadLineAsync();
					if (requestLine is { Length: > 0 })
					{
						Requests.Enqueue(requestLine);
					}

					while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
					{
					}

					var body = Encoding.ASCII.GetBytes(
						"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
					await stream.WriteAsync(body);
					await stream.FlushAsync();
				}
				catch (Exception)
				{
					// 测试服务器：客户端提前断开时直接结束当前连接。
				}
			}
		}
	}
}
