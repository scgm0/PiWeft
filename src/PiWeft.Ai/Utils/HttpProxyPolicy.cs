using System.Net;

namespace PiWeft.Ai;

/// <summary>代理地址解析失败的原因。</summary>
public enum HttpProxyParseError
{
	/// <summary>不是地址解析失败（空值或成功）。</summary>
	None,

	/// <summary>URL 语法无效。</summary>
	Invalid,

	/// <summary>协议不是 http:// 或 https://（例如 SOCKS 或 PAC）。</summary>
	UnsupportedScheme,
}

/// <summary>解析后的代理端点，环境变量与连接测试共用。</summary>
public sealed record ProxyEndpoint
{
	/// <summary>带凭据的规范地址，用于写入代理环境变量。</summary>
	public required string CanonicalUrl { get; init; }

	/// <summary>不带凭据的地址，用于建立连接与错误文案。</summary>
	public required Uri SanitizedUri { get; init; }

	/// <summary>URL 里的用户名密码；没有凭据时为 <see langword="null"/>。</summary>
	public NetworkCredential? Credentials { get; init; }
}

/// <summary>网络代理 URL 与 NO_PROXY 规则的纯逻辑部分。</summary>
public static class HttpProxyRules
{
	/// <summary>所有生效策略都会合并的本机回环绕过项。</summary>
	public const string DefaultLoopbackBypass = "localhost,127.0.0.1,::1,[::1]";

	private static readonly string[] LoopbackEntries = ["localhost", "127.0.0.1", "::1", "[::1]"];

	/// <summary>解析并规范化代理地址；缺少协议时补 <c>http://</c>。</summary>
	public static bool TryParse(string? value, out ProxyEndpoint? endpoint, out HttpProxyParseError error)
	{
		endpoint = null;
		error = HttpProxyParseError.None;
		var raw = value?.Trim();
		if (string.IsNullOrEmpty(raw))
		{
			return false;
		}

		if (!raw.Contains("://", StringComparison.Ordinal))
		{
			raw = "http://" + raw;
		}

		if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
		{
			error = HttpProxyParseError.Invalid;
			return false;
		}

		if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
			!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
		{
			error = HttpProxyParseError.UnsupportedScheme;
			return false;
		}

		var authority = uri.GetLeftPart(UriPartial.Authority);
		if (authority.IndexOfAny([' ', '\\', '\t', '\r', '\n']) >= 0)
		{
			error = HttpProxyParseError.Invalid;
			return false;
		}

		NetworkCredential? credentials = null;
		var sanitized = authority;
		if (uri.UserInfo.Length > 0)
		{
			var prefixEnd = authority.IndexOf("://", StringComparison.Ordinal) + 3;
			var userInfoEnd = authority.IndexOf('@', prefixEnd);
			if (userInfoEnd > prefixEnd)
			{
				sanitized = authority[..prefixEnd] + authority[(userInfoEnd + 1)..];
			}

			var userInfo = uri.UserInfo;
			var separator = userInfo.IndexOf(':');
			var user = separator >= 0 ? userInfo[..separator] : userInfo;
			var password = separator >= 0 ? userInfo[(separator + 1)..] : string.Empty;
			try
			{
				credentials = new NetworkCredential(Uri.UnescapeDataString(user), Uri.UnescapeDataString(password));
			}
			catch (UriFormatException)
			{
				error = HttpProxyParseError.Invalid;
				return false;
			}
		}

		if (!Uri.TryCreate(sanitized, UriKind.Absolute, out var sanitizedUri))
		{
			error = HttpProxyParseError.Invalid;
			return false;
		}

		endpoint = new ProxyEndpoint
		{
			CanonicalUrl = authority,
			SanitizedUri = sanitizedUri,
			Credentials = credentials,
		};
		return true;
	}

	/// <summary>规范化单个绕过列表输入（仅去空白、分隔符、去重），不自动追加回环项。</summary>
	public static string? NormalizeBypass(string? value)
	{
		var entries = SplitEntries(value);
		return entries.Count == 0 ? null : string.Join(',', entries);
	}

	/// <summary>合并配置绕过项、系统环境值与固定回环项；出现 <c>*</c> 时结果为 <c>*</c>。</summary>
	public static string MergeBypass(string? configured, string? inherited)
	{
		var entries = SplitEntries(configured);
		if (entries.Contains("*"))
		{
			return "*";
		}

		var seen = new HashSet<string>(entries, StringComparer.OrdinalIgnoreCase);
		foreach (var entry in SplitEntries(inherited))
		{
			if (entry == "*")
			{
				return "*";
			}

			if (seen.Add(entry))
			{
				entries.Add(entry);
			}
		}

		foreach (var entry in LoopbackEntries)
		{
			if (seen.Add(entry))
			{
				entries.Add(entry);
			}
		}

		return string.Join(',', entries);
	}

	/// <summary>判断目标是否应当直连（非 HTTP(S)、本机回环或命中绕过规则）。</summary>
	public static bool ShouldBypass(string? bypass, Uri destination)
	{
		if (!string.Equals(destination.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
			!string.Equals(destination.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		var host = NormalizeHost(destination.DnsSafeHost);
		if (IsLoopbackHost(host))
		{
			return true;
		}

		var port = destination.IsDefaultPort
			? (string.Equals(destination.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80)
			: destination.Port;
		var entries = bypass ?? string.Empty;
		foreach (var raw in entries.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			var entry = raw.Trim().ToLowerInvariant();
			if (entry.Length == 0)
			{
				continue;
			}

			if (entry == "*")
			{
				return true;
			}

			var (entryHost, entryPort) = SplitHostPort(entry);
			if (entryPort is not null)
			{
				if (!int.TryParse(entryPort, out var parsedPort) || parsedPort != port)
				{
					continue;
				}
			}

			var candidate = entryHost;
			if (candidate.StartsWith("*.", StringComparison.Ordinal))
			{
				candidate = candidate[2..];
			}
			else if (candidate.StartsWith('.'))
			{
				candidate = candidate[1..];
			}

			candidate = candidate.TrimEnd('.');
			if (candidate.Length == 0)
			{
				continue;
			}

			if (string.Equals(host, candidate, StringComparison.Ordinal) ||
				host.EndsWith("." + candidate, StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>判断主机是否本机回环或未指定地址（包含整个 127.0.0.0/8 与 IPv4 映射地址）。</summary>
	public static bool IsLoopbackHost(string? hostname)
	{
		var host = NormalizeHost(hostname);
		if (host.Length == 0)
		{
			return false;
		}

		if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal))
		{
			return true;
		}

		if (!IPAddress.TryParse(host, out var address))
		{
			return false;
		}

		if (address.IsIPv4MappedToIPv6)
		{
			address = address.MapToIPv4();
		}

		if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
		{
			return address.Equals(IPAddress.Any) || address.GetAddressBytes()[0] == 127;
		}

		return address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6Any);
	}

	/// <summary>新建一个策略对象。</summary>
	public static HttpProxyPolicy Create(ProxyEndpoint proxy, string? configuredBypass, string? inheritedBypass = null) =>
		new()
		{
			Proxy = proxy,
			Bypass = MergeBypass(configuredBypass, inheritedBypass),
		};

	private static List<string> SplitEntries(string? value)
	{
		var entries = new List<string>();
		if (string.IsNullOrWhiteSpace(value))
		{
			return entries;
		}

		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var raw in value.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			var entry = raw.Trim();
			if (entry.Length == 0)
			{
				continue;
			}

			if (entry == "*")
			{
				return ["*"];
			}

			if (seen.Add(entry))
			{
				entries.Add(entry);
			}
		}

		return entries;
	}

	private static string NormalizeHost(string? hostname) =>
		(hostname ?? string.Empty).Trim().TrimStart('[').TrimEnd(']').TrimEnd('.').ToLowerInvariant();

	private static (string Host, string? Port) SplitHostPort(string entry)
	{
		if (entry.StartsWith('['))
		{
			var close = entry.IndexOf(']');
			if (close > 0)
			{
				var rest = entry[(close + 1)..];
				return rest.StartsWith(':') ? (entry[1..close], rest[1..]) : (entry[1..close], null);
			}
		}

		var colon = entry.IndexOf(':');
		if (colon > 0 && entry.IndexOf(':', colon + 1) < 0)
		{
			return (entry[..colon], entry[(colon + 1)..]);
		}

		return (entry, null);
	}
}

/// <summary>把一条 <see cref="HttpProxyPolicy"/> 暴露成 <see cref="IWebProxy"/>。</summary>
public sealed class PolicyWebProxy(HttpProxyPolicy policy) : IWebProxy
{
	/// <summary>代理认证凭据；来自代理 URL 的用户名密码。</summary>
	public ICredentials? Credentials { get; set; } = policy.Proxy.Credentials;

	/// <summary>返回目标应使用的代理地址；直连时返回目标本身。</summary>
	public Uri? GetProxy(Uri destination) =>
		policy.IsDirect(destination) ? destination : policy.Proxy.SanitizedUri;

	/// <summary>目标是否绕开代理直连。</summary>
	public bool IsBypassed(Uri host) => policy.IsDirect(host);
}

/// <summary>解析后的代理策略：一个代理端点加一份绕过规则。</summary>
public sealed record HttpProxyPolicy
{
	/// <summary>代理端点。</summary>
	public required ProxyEndpoint Proxy { get; init; }

	/// <summary>已合并的绕过列表（含回环项）。</summary>
	public required string Bypass { get; init; }

	/// <summary>目标是否直连（非 HTTP(S)、本机回环或命中绕过列表）。</summary>
	public bool IsDirect(Uri destination) => HttpProxyRules.ShouldBypass(Bypass, destination);

	/// <summary>生成供 <c>SocketsHttpHandler.Proxy</c> 使用的代理对象。</summary>
	public IWebProxy CreateWebProxy() => new PolicyWebProxy(this);

	/// <summary>比较两条策略的实际路由是否相同（忽略凭据对象引用差异）。</summary>
	public bool SameAs(HttpProxyPolicy other) =>
		string.Equals(Proxy.CanonicalUrl, other.Proxy.CanonicalUrl, StringComparison.Ordinal) &&
		string.Equals(Bypass, other.Bypass, StringComparison.Ordinal);
}
