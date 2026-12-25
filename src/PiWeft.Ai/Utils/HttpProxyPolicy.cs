using System.Net;
using System.Net.Sockets;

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

		if (!IsHttpScheme(uri.Scheme))
		{
			error = HttpProxyParseError.UnsupportedScheme;
			return false;
		}

		var authority = uri.GetLeftPart(UriPartial.Authority);
		if (authority.AsSpan().IndexOfAny([' ', '\\', '\t', '\r', '\n']) >= 0)
		{
			error = HttpProxyParseError.Invalid;
			return false;
		}

		NetworkCredential? credentials = null;
		var sanitized = authority;
		if (uri.UserInfo.Length > 0)
		{
			var prefixEnd = authority.IndexOf("://", StringComparison.Ordinal) + 3;
			var userInfoEnd = authority.LastIndexOf('@');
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

		// C# 15 集合表达式参数：直接带上比较器并导入已有项，省掉逐个 Add。
		HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase), .. entries];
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

	/// <summary>判断目标是否应当直连（非 HTTP(S)、本机回环或命中绕过规则）。仅便利调用；每次调用会重新解析绕过列表，请求热路径请复用 <see cref="HttpProxyPolicy"/>。</summary>
	public static bool ShouldBypass(string? bypass, Uri destination) =>
		!IsHttpScheme(destination.Scheme) || BypassMatcher.Parse(bypass).IsBypassed(destination);

	/// <summary>合并两份绕过列表（通常来自大小写两个环境变量），去首尾空白并去重。</summary>
	public static string? CombineBypass(string? firstValue, string? secondValue)
	{
		var first = firstValue?.Trim();
		var second = secondValue?.Trim();
		if (string.IsNullOrEmpty(first))
		{
			return string.IsNullOrEmpty(second) ? null : second;
		}

		if (string.IsNullOrEmpty(second) || string.Equals(first, second, StringComparison.Ordinal))
		{
			return first;
		}

		return first + "," + second;
	}

	/// <summary>判断主机是否本机回环或未指定地址（包含整个 127.0.0.0/8 与 IPv4 映射地址）。</summary>
	public static bool IsLoopbackHost(string? hostname) => IsLoopbackHost(hostname.AsSpan());

	/// <summary>判断主机是否本机回环或未指定地址；span 版本避免逐主机分配。</summary>
	internal static bool IsLoopbackHost(ReadOnlySpan<char> hostname)
	{
		var host = NormalizeHostSpan(hostname);
		if (host.IsEmpty)
		{
			return false;
		}

		if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
			host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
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

		if (address.AddressFamily == AddressFamily.InterNetwork)
		{
			return address.Equals(IPAddress.Any) || address.GetAddressBytes()[0] == 127;
		}

		return address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6Any);
	}

	/// <summary>新建一个策略对象。</summary>
	public static HttpProxyPolicy Create(ProxyEndpoint proxy, string? configuredBypass, string? inheritedBypass = null) =>
		new(proxy, MergeBypass(configuredBypass, inheritedBypass));

	internal static bool IsHttpScheme(string scheme) =>
		string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
		string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

	internal static ReadOnlySpan<char> NormalizeHostSpan(ReadOnlySpan<char> host)
	{
		host = host.Trim();
		while (host.Length > 0 && host[0] == '[')
		{
			host = host[1..];
		}

		while (host.Length > 0 && host[^1] == ']')
		{
			host = host[..^1];
		}

		while (host.Length > 0 && host[^1] == '.')
		{
			host = host[..^1];
		}

		return host;
	}

	private static List<string> SplitEntries(string? value)
	{
		List<string> entries = [with(capacity: Math.Min((value?.Length ?? 0) / 4 + 1, 32))];
		if (string.IsNullOrWhiteSpace(value))
		{
			return entries;
		}

		HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
		var span = value.AsSpan();
		var index = 0;
		while (index < span.Length)
		{
			while (index < span.Length && IsSeparator(span[index]))
			{
				index++;
			}

			if (index >= span.Length)
			{
				break;
			}

			var start = index;
			while (index < span.Length && !IsSeparator(span[index]))
			{
				index++;
			}

			var entry = span[start..index].Trim();
			if (entry.IsEmpty)
			{
				continue;
			}

			if (entry.Length == 1 && entry[0] == '*')
			{
				return ["*"];
			}

			var text = entry.ToString();
			if (seen.Add(text))
			{
				entries.Add(text);
			}
		}

		return entries;
	}

	private static bool IsSeparator(char value) =>
		value is ',' or ' ' or '\t' or '\r' or '\n';
}

/// <summary>预解析的绕过列表，匹配时不再切分字符串或分配集合。</summary>
internal sealed class BypassMatcher
{
	private readonly record struct Entry(string Host, string Suffix, int? Port);

	public static readonly BypassMatcher MatchAll = new(true, []);

	private static readonly BypassMatcher Empty = new(false, []);

	private readonly Entry[] _entries;
	private readonly bool _matchAll;

	private BypassMatcher(bool matchAll, Entry[] entries)
	{
		_matchAll = matchAll;
		_entries = entries;
	}

	public static BypassMatcher Parse(string? bypass)
	{
		if (string.IsNullOrWhiteSpace(bypass))
		{
			return Empty;
		}

		List<Entry> entries = [with(capacity: Math.Min(bypass.Length / 4 + 1, 32))];
		var span = bypass.AsSpan();
		var index = 0;
		while (index < span.Length)
		{
			while (index < span.Length && IsSeparator(span[index]))
			{
				index++;
			}

			if (index >= span.Length)
			{
				break;
			}

			var start = index;
			while (index < span.Length && !IsSeparator(span[index]))
			{
				index++;
			}

			var token = span[start..index].Trim();
			if (token.IsEmpty)
			{
				continue;
			}

			if (token.Length == 1 && token[0] == '*')
			{
				return MatchAll;
			}

			SplitHostPort(token, out var hostSpan, out var portSpan, out var hasPort);
			int? port = null;
			if (hasPort)
			{
				if (portSpan.IsEmpty || !int.TryParse(portSpan, out var parsedPort))
				{
					continue;
				}

				port = parsedPort;
			}

			if (hostSpan.Length >= 2 && hostSpan[0] == '*' && hostSpan[1] == '.')
			{
				hostSpan = hostSpan[2..];
			}
			else if (!hostSpan.IsEmpty && hostSpan[0] == '.')
			{
				hostSpan = hostSpan[1..];
			}

			while (!hostSpan.IsEmpty && hostSpan[^1] == '.')
			{
				hostSpan = hostSpan[..^1];
			}

			if (hostSpan.IsEmpty)
			{
				continue;
			}

			var host = hostSpan.ToString();
			entries.Add(new Entry(host, "." + host, port));
		}

		return entries.Count == 0 ? Empty : new BypassMatcher(false, [.. entries]);
	}

	public bool IsBypassed(Uri destination)
	{
		if (_matchAll)
		{
			return true;
		}

		var host = HttpProxyRules.NormalizeHostSpan(destination.DnsSafeHost.AsSpan());
		if (host.IsEmpty)
		{
			return false;
		}

		if (HttpProxyRules.IsLoopbackHost(host))
		{
			return true;
		}

		if (_entries.Length == 0)
		{
			return false;
		}

		var https = string.Equals(destination.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
		var port = destination.IsDefaultPort ? (https ? 443 : 80) : destination.Port;
		foreach (var entry in _entries)
		{
			if (entry.Port is { } entryPort && entryPort != port)
			{
				continue;
			}

			if (host.Equals(entry.Host.AsSpan(), StringComparison.OrdinalIgnoreCase) ||
				host.EndsWith(entry.Suffix.AsSpan(), StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}

		return false;
	}

	private static void SplitHostPort(
		ReadOnlySpan<char> entry,
		out ReadOnlySpan<char> host,
		out ReadOnlySpan<char> port,
		out bool hasPort)
	{
		if (entry[0] == '[')
		{
			var close = entry.IndexOf(']');
			if (close > 0)
			{
				var rest = entry[(close + 1)..];
				host = entry[1..close];
				hasPort = rest.StartsWith(':');
				port = hasPort ? rest[1..] : default;
				return;
			}
		}

		var colon = entry.IndexOf(':');
		if (colon > 0 && entry[(colon + 1)..].IndexOf(':') < 0)
		{
			host = entry[..colon];
			port = entry[(colon + 1)..];
			hasPort = true;
			return;
		}

		host = entry;
		port = default;
		hasPort = false;
	}

	private static bool IsSeparator(char value) =>
		value is ',' or ' ' or '\t' or '\r' or '\n';
}

/// <summary>把一条 <see cref="HttpProxyPolicy"/> 暴露成 <see cref="IWebProxy"/>。</summary>
public sealed class PolicyWebProxy(HttpProxyPolicy policy) : IWebProxy
{
	/// <summary>代理认证凭据；来自代理 URL 的用户名密码。</summary>
	public ICredentials? Credentials { get; set; } = policy.Proxy?.Credentials;

	/// <summary>返回目标应使用的代理地址；直连时返回目标本身。</summary>
	public Uri? GetProxy(Uri destination)
	{
		var proxy = policy.Proxy;
		return proxy is null || policy.IsDirect(destination) ? destination : proxy.SanitizedUri;
	}

	/// <summary>目标是否绕开代理直连。</summary>
	public bool IsBypassed(Uri host) => policy.IsDirect(host);
}

/// <summary>解析后的代理策略：一个代理端点加一份预解析的绕过规则。</summary>
public sealed class HttpProxyPolicy
{
	/// <summary>强制所有 HTTP(S) 请求直连、忽略系统与配置代理的策略。</summary>
	public static HttpProxyPolicy Direct { get; } = new(null, "*");

	private readonly BypassMatcher _bypass;

	/// <summary>用代理端点（<see langword="null"/> 表示强制直连）与已合并的绕过列表创建策略。</summary>
	public HttpProxyPolicy(ProxyEndpoint? proxy, string bypass)
	{
		Proxy = proxy;
		Bypass = bypass ?? string.Empty;
		_bypass = proxy is null ? BypassMatcher.MatchAll : BypassMatcher.Parse(Bypass);
	}

	/// <summary>代理端点；为 <see langword="null"/> 表示强制直连。</summary>
	public ProxyEndpoint? Proxy { get; }

	/// <summary>已合并的绕过列表（含回环项）。</summary>
	public string Bypass { get; }

	/// <summary>目标是否直连（强制直连、非 HTTP(S)、本机回环或命中绕过列表）。</summary>
	public bool IsDirect(Uri destination) =>
		Proxy is null || !HttpProxyRules.IsHttpScheme(destination.Scheme) || _bypass.IsBypassed(destination);

	/// <summary>生成供 <c>SocketsHttpHandler.Proxy</c> 使用的代理对象。</summary>
	public IWebProxy CreateWebProxy() => new PolicyWebProxy(this);

	/// <summary>比较两条策略的实际路由是否相同（忽略凭据对象引用差异）。</summary>
	public bool SameAs(HttpProxyPolicy other) =>
		ReferenceEquals(this, other) ||
		(string.Equals(Proxy?.CanonicalUrl, other.Proxy?.CanonicalUrl, StringComparison.Ordinal) &&
			string.Equals(Bypass, other.Bypass, StringComparison.Ordinal));
}
