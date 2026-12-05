namespace PiWeft.BrowserUser;

/// <summary>
/// 页面地址的收敛规则，与 Anthropic 的 browser toolset 同义：没写 scheme 的按 https 处理，
/// 其余只认 http/https。用 <see cref="Uri"/> 判而不是字符串前缀——
/// <c>javascript:</c>、<c>file:</c>、<c>chrome:</c> 这类前缀判会漏（大小写、空白、嵌套）。
/// </summary>
public static class BrowserUrl
{
	public static string Normalize(string raw)
	{
		ArgumentNullException.ThrowIfNull(raw);
		var value = raw.Trim();
		if (value.Length == 0)
		{
			throw new BrowserException("URL 为空。");
		}

		if (TryAbsolute(value) is { } parsed)
		{
			// "localhost:8080" 会被 Uri 当成 scheme=localhost：带端口又没写 :// 的按裸地址处理。
			if (parsed.Scheme is "http" or "https" || value.Contains("://", StringComparison.Ordinal))
			{
				return EnsureScheme(parsed, raw);
			}
		}

		// 裸主机名与 host:port 补上 https 再解析。
		if (TryAbsolute("https://" + value) is { } direct)
		{
			return EnsureScheme(direct, raw);
		}

		throw new BrowserException($"URL 解析失败：{raw}");
	}

	private static Uri? TryAbsolute(string value) =>
		Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;

	private static string EnsureScheme(Uri uri, string raw) => uri.Scheme switch
	{
		"http" or "https" => uri.AbsoluteUri,
		_ => throw new BrowserException($"只支持 http/https，收到 {uri.Scheme}:（{raw}）"),
	};
}
