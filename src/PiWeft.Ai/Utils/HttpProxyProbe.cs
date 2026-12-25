using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;

namespace PiWeft.Ai;

/// <summary>代理连接测试的失败分类，界面据此给出本地化文案。</summary>
public enum HttpProxyProbeFailure
{
	/// <summary>成功。</summary>
	None,

	/// <summary>代理地址无法解析或格式无效。</summary>
	InvalidProxy,

	/// <summary>代理协议不是 http/https。</summary>
	UnsupportedProxyScheme,

	/// <summary>测试目标被绕过规则直连，没有经过代理。</summary>
	Bypassed,

	/// <summary>测试目标地址无效。</summary>
	InvalidTarget,

	/// <summary>连接超时。</summary>
	Timeout,

	/// <summary>连接被拒绝。</summary>
	ConnectionRefused,

	/// <summary>找不到主机。</summary>
	HostNotFound,

	/// <summary>TLS 握手或证书错误。</summary>
	TlsError,

	/// <summary>代理隧道建立失败。</summary>
	ProxyTunnelError,

	/// <summary>代理要求认证或认证失败。</summary>
	ProxyAuthenticationRequired,

	/// <summary>其它请求失败。</summary>
	RequestFailed,
}

/// <summary>一次代理连接测试的结果。</summary>
public sealed record HttpProxyProbeResult(
	bool Success,
	bool Bypassed,
	int? StatusCode,
	TimeSpan Elapsed,
	HttpProxyProbeFailure Failure);

/// <summary>
/// 用给定代理发一次不依赖全局代理状态的 GET 请求，验证代理是否可达。
/// </summary>
public static class HttpProxyProbe
{
	/// <summary>默认测试目标：任何 HTTP 状态码都代表经代理到达。</summary>
	public const string DefaultTargetUrl = "https://api.openai.com/v1/models";

	/// <summary>默认超时毫秒数。</summary>
	public const int DefaultTimeoutMs = 8000;

	/// <summary>通过 <paramref name="proxyUrl"/> 测试到 <paramref name="targetUrl"/> 的一次请求。</summary>
	public static async Task<HttpProxyProbeResult> TestAsync(
		string? proxyUrl,
		string? bypass = null,
		string targetUrl = DefaultTargetUrl,
		int timeoutMs = DefaultTimeoutMs,
		CancellationToken cancellationToken = default)
	{
		var started = Stopwatch.GetTimestamp();
		if (!HttpProxyRules.TryParse(proxyUrl, out var endpoint, out var parseError))
		{
			return Failed(parseError == HttpProxyParseError.UnsupportedScheme
				? HttpProxyProbeFailure.UnsupportedProxyScheme
				: HttpProxyProbeFailure.InvalidProxy, started);
		}

		if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target) ||
			(!string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
				!string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
		{
			return Failed(HttpProxyProbeFailure.InvalidTarget, started);
		}

		var inheritedBypass = HttpProxyRules.CombineBypass(
			Environment.GetEnvironmentVariable("NO_PROXY"),
			Environment.GetEnvironmentVariable("no_proxy"));
		var policy = HttpProxyRules.Create(endpoint!, bypass, inheritedBypass);
		if (policy.IsDirect(target))
		{
			return new HttpProxyProbeResult(false, true, null, Stopwatch.GetElapsedTime(started), HttpProxyProbeFailure.Bypassed);
		}

		var timeout = TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs));
		using var handler = new SocketsHttpHandler
		{
			Proxy = policy.CreateWebProxy(),
			UseProxy = true,
			AllowAutoRedirect = false,
			AutomaticDecompression = DecompressionMethods.None,
			ConnectTimeout = timeout,
		};
		using var client = new HttpClient(handler, disposeHandler: false) { Timeout = timeout };
		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, target);
			using var response = await client
				.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
				.ConfigureAwait(false);
			var status = (int)response.StatusCode;
			if (status == 407)
			{
				return new HttpProxyProbeResult(false, false, status, Stopwatch.GetElapsedTime(started),
					HttpProxyProbeFailure.ProxyAuthenticationRequired);
			}

			return new HttpProxyProbeResult(true, false, status, Stopwatch.GetElapsedTime(started), HttpProxyProbeFailure.None);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return Failed(HttpProxyProbeFailure.Timeout, started);
		}
		catch (OperationCanceledException)
		{
			return Failed(HttpProxyProbeFailure.RequestFailed, started);
		}
		catch (HttpRequestException exception)
		{
			return Failed(Classify(exception), started);
		}
		catch (Exception exception) when (exception is IOException or SocketException or AuthenticationException)
		{
			return Failed(Classify(exception), started);
		}
	}

	private static HttpProxyProbeFailure Classify(Exception exception)
	{
		if (exception is AuthenticationException)
		{
			return HttpProxyProbeFailure.TlsError;
		}

		if (exception is SocketException socket)
		{
			return socket.SocketErrorCode switch
			{
				SocketError.ConnectionRefused => HttpProxyProbeFailure.ConnectionRefused,
				SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => HttpProxyProbeFailure.HostNotFound,
				SocketError.TimedOut => HttpProxyProbeFailure.Timeout,
				_ => HttpProxyProbeFailure.RequestFailed,
			};
		}

		if (exception is HttpRequestException request)
		{
			if (request.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
			{
				return HttpProxyProbeFailure.ProxyAuthenticationRequired;
			}

			switch (request.HttpRequestError)
			{
				case HttpRequestError.NameResolutionError:
					return HttpProxyProbeFailure.HostNotFound;
				case HttpRequestError.SecureConnectionError:
					return HttpProxyProbeFailure.TlsError;
				case HttpRequestError.ProxyTunnelError:
					return HttpProxyProbeFailure.ProxyTunnelError;
				case HttpRequestError.ConnectionError:
					if (request.InnerException is SocketException inner)
					{
						var failure = Classify(inner);
						if (failure != HttpProxyProbeFailure.RequestFailed)
						{
							return failure;
						}
					}

					return HttpProxyProbeFailure.ConnectionRefused;
			}

			if (request.InnerException is not null)
			{
				var inner = Classify(request.InnerException);
				if (inner != HttpProxyProbeFailure.RequestFailed)
				{
					return inner;
				}
			}
		}

		return HttpProxyProbeFailure.RequestFailed;
	}

	private static HttpProxyProbeResult Failed(HttpProxyProbeFailure failure, long started) =>
		new(false, false, null, Stopwatch.GetElapsedTime(started), failure);
}
