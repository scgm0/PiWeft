using PiWeft.Ai;

namespace PiWeft.CodingAgent;

/// 进程级环境开关，对应 pi 的 <c>PI_OFFLINE</c> 与 <c>settings.httpProxy</c>。
/// 代理必须早于首个模型请求生效；<see cref="HttpProxyRuntime"/> 会把策略装进
/// <c>HttpClient.DefaultProxy</c>，所以保存设置后调用 <see cref="ApplyHttpProxy"/> 也能即时生效。
public static class PiEnvironment
{
	public const string OfflineVariable = "PI_OFFLINE";

	/// 模型专用代理标记：置位时 agent shell 不继承模型请求的代理变量（与 PiDeck 一致）。
	public const string ProxyScopeVariable = "PIDECK_PI_PROXY_SCOPE";

	/// <see cref="ProxyScopeVariable"/> 的模型专用取值。
	public const string ProxyScopeModelOnly = "model-only";

	/// 离线模式：只在启动期设置，之后不变。离线时跳过「自动/批量」网络操作
	/// （模型目录刷新、包更新、启动期目录拉取），用户显式发起的登录、安装与对话请求照常。
	public static bool Offline { get; internal set; } = IsTruthy(Environment.GetEnvironmentVariable(OfflineVariable));

	private static bool _proxyInjected;
	private static bool _injectedDirect;
	private static string? _injectedProxy;
	private static string? _injectedAllProxy;
	private static string? _injectedNoProxy;
	private static string? _beforeHttpProxy;
	private static string? _beforeHttpsProxy;
	private static string? _beforeHttpProxyLower;
	private static string? _beforeHttpsProxyLower;
	private static string? _beforeAllProxy;
	private static string? _beforeAllProxyLower;
	private static string? _beforeNoProxy;
	private static string? _beforeNoProxyLower;
	private static string? _beforeScope;

	public static void Configure(bool offlineArgument = false)
	{
		// 每次按「参数 + 环境变量」重新求值，不 OR 旧值：进程内重置（测试、宿主重启）
		// 需要能关掉；真正进入离线时下面会把环境变量写成 1，所以重复调用仍然是幂等的。
		Offline = offlineArgument || IsTruthy(Environment.GetEnvironmentVariable(OfflineVariable));
		if (Offline)
		{
			Environment.SetEnvironmentVariable(OfflineVariable, "1");
		}
	}

	internal static void ResetForTests()
	{
		Offline = IsTruthy(Environment.GetEnvironmentVariable(OfflineVariable));
	}

	/// 把 <c>settings.httpProxy</c> / <c>httpProxyBypass</c> / <c>httpProxyDirect</c> 应用到环境变量与默认代理。
	/// <paramref name="httpProxyDirect"/> 为真时忽略代理地址与绕过列表，屏蔽 HTTP(S)/ALL_PROXY 与 NO_PROXY
	/// 并让默认代理全部直连；否则合法地址会覆盖 <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c>（大小写各一份），
	/// 并把绕过列表合并系统环境值与固定回环项后写入 <c>NO_PROXY</c>。清空地址会还原本进程注入前的环境值；
	/// 从未注入时保留用户已有环境变量（pi 的语义）。返回非空字符串表示地址被拒绝的原因（不含凭据）。
	public static string? ApplyHttpProxy(string? httpProxy, string? httpProxyBypass = null, bool httpProxyDirect = false)
	{
		if (httpProxyDirect)
		{
			if (_proxyInjected && _injectedDirect && HttpProxyRuntime.Current is { Proxy: null })
			{
				return null;
			}

			// 必须先抓原始默认代理再改环境变量，否则 DefaultProxy getter 会按注入后的环境缓存快照。
			HttpProxyRuntime.CaptureFallback();
			RestoreInjectedEnvironment();
			CaptureBeforeEnvironment();
			SetDirectEnvironment();
			_injectedProxy = string.Empty;
			_injectedAllProxy = string.Empty;
			_injectedNoProxy = "*";
			_injectedDirect = true;
			_proxyInjected = true;
			HttpProxyRuntime.Install(HttpProxyPolicy.Direct);
			return null;
		}

		var raw = httpProxy?.Trim();
		if (string.IsNullOrEmpty(raw))
		{
			ClearInjectedProxy();
			return null;
		}

		if (!HttpProxyRules.TryParse(raw, out var endpoint, out var parseError))
		{
			ClearInjectedProxy();
			return parseError == HttpProxyParseError.UnsupportedScheme
				? "settings.httpProxy 只支持 http:// 或 https:// 代理，不支持 SOCKS/PAC，已停用配置的代理。"
				: "settings.httpProxy 无效：请输入 http:// 或 https:// 开头的代理地址，已停用配置的代理。";
		}

		// 已注入时基线保留在 _before*；否则直接从当前环境读取，不先还原再读。
		var inheritedNoProxy = _proxyInjected
			? HttpProxyRules.CombineBypass(_beforeNoProxy, _beforeNoProxyLower)
			: HttpProxyRules.CombineBypass(
				Environment.GetEnvironmentVariable("NO_PROXY"),
				Environment.GetEnvironmentVariable("no_proxy"));
		var desiredBypass = HttpProxyRules.MergeBypass(httpProxyBypass, inheritedNoProxy);
		if (_proxyInjected && !_injectedDirect &&
			HttpProxyRuntime.Current is { } current &&
			string.Equals(current.Proxy?.CanonicalUrl, endpoint!.CanonicalUrl, StringComparison.Ordinal) &&
			string.Equals(current.Bypass, desiredBypass, StringComparison.Ordinal))
		{
			// 设置页保存后会再触发一次配置重载；策略与注入值都没变时不要先还原环境再写回。
			return null;
		}

		HttpProxyRuntime.CaptureFallback();
		RestoreInjectedEnvironment();
		CaptureBeforeEnvironment();
		var mergedBypass = HttpProxyRules.MergeBypass(
			httpProxyBypass,
			HttpProxyRules.CombineBypass(_beforeNoProxy, _beforeNoProxyLower));
		var policy = new HttpProxyPolicy(endpoint!, mergedBypass);

		var proxyUrl = endpoint!.CanonicalUrl;
		Environment.SetEnvironmentVariable("HTTP_PROXY", proxyUrl);
		Environment.SetEnvironmentVariable("HTTPS_PROXY", proxyUrl);
		Environment.SetEnvironmentVariable("http_proxy", proxyUrl);
		Environment.SetEnvironmentVariable("https_proxy", proxyUrl);
		Environment.SetEnvironmentVariable("NO_PROXY", mergedBypass);
		Environment.SetEnvironmentVariable("no_proxy", mergedBypass);
		Environment.SetEnvironmentVariable(ProxyScopeVariable, ProxyScopeModelOnly);

		_injectedProxy = proxyUrl;
		_injectedAllProxy = null;
		_injectedNoProxy = mergedBypass;
		_injectedDirect = false;
		_proxyInjected = true;
		HttpProxyRuntime.Install(policy);
		return null;
	}

	private static void SetDirectEnvironment()
	{
		Environment.SetEnvironmentVariable("HTTP_PROXY", string.Empty);
		Environment.SetEnvironmentVariable("HTTPS_PROXY", string.Empty);
		Environment.SetEnvironmentVariable("http_proxy", string.Empty);
		Environment.SetEnvironmentVariable("https_proxy", string.Empty);
		Environment.SetEnvironmentVariable("ALL_PROXY", string.Empty);
		Environment.SetEnvironmentVariable("all_proxy", string.Empty);
		Environment.SetEnvironmentVariable("NO_PROXY", "*");
		Environment.SetEnvironmentVariable("no_proxy", "*");
		Environment.SetEnvironmentVariable(ProxyScopeVariable, ProxyScopeModelOnly);
	}

	private static void ClearInjectedProxy()
	{
		RestoreInjectedEnvironment();
		HttpProxyRuntime.Clear();
	}

	/// 只恢复本进程注入且仍等于注入值的变量；用户中途自己改过的值不动。
	private static void RestoreInjectedEnvironment()
	{
		if (!_proxyInjected)
		{
			return;
		}

		RestoreIfInjected("HTTP_PROXY", _injectedProxy, _beforeHttpProxy);
		RestoreIfInjected("HTTPS_PROXY", _injectedProxy, _beforeHttpsProxy);
		RestoreIfInjected("http_proxy", _injectedProxy, _beforeHttpProxyLower);
		RestoreIfInjected("https_proxy", _injectedProxy, _beforeHttpsProxyLower);
		RestoreIfInjected("ALL_PROXY", _injectedAllProxy, _beforeAllProxy);
		RestoreIfInjected("all_proxy", _injectedAllProxy, _beforeAllProxyLower);
		RestoreIfInjected("NO_PROXY", _injectedNoProxy, _beforeNoProxy);
		RestoreIfInjected("no_proxy", _injectedNoProxy, _beforeNoProxyLower);
		RestoreIfInjected(ProxyScopeVariable, ProxyScopeModelOnly, _beforeScope);

		_proxyInjected = false;
		_injectedDirect = false;
		_injectedProxy = null;
		_injectedAllProxy = null;
		_injectedNoProxy = null;
	}

	private static void CaptureBeforeEnvironment()
	{
		_beforeHttpProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
		_beforeHttpsProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
		_beforeHttpProxyLower = Environment.GetEnvironmentVariable("http_proxy");
		_beforeHttpsProxyLower = Environment.GetEnvironmentVariable("https_proxy");
		_beforeAllProxy = Environment.GetEnvironmentVariable("ALL_PROXY");
		_beforeAllProxyLower = Environment.GetEnvironmentVariable("all_proxy");
		_beforeNoProxy = Environment.GetEnvironmentVariable("NO_PROXY");
		_beforeNoProxyLower = Environment.GetEnvironmentVariable("no_proxy");
		_beforeScope = Environment.GetEnvironmentVariable(ProxyScopeVariable);
	}

	private static void RestoreIfInjected(string name, string? injected, string? before)
	{
		if (injected is null)
		{
			return;
		}

		var current = Environment.GetEnvironmentVariable(name);
		var unchanged = injected.Length == 0
			? string.IsNullOrEmpty(current)
			: string.Equals(current, injected, StringComparison.Ordinal);
		if (unchanged)
		{
			Environment.SetEnvironmentVariable(name, before);
		}
	}

	internal static void ResetHttpProxyForTests()
	{
		_proxyInjected = false;
		_injectedDirect = false;
		_injectedProxy = null;
		_injectedAllProxy = null;
		_injectedNoProxy = null;
		_beforeHttpProxy = null;
		_beforeHttpsProxy = null;
		_beforeHttpProxyLower = null;
		_beforeHttpsProxyLower = null;
		_beforeAllProxy = null;
		_beforeAllProxyLower = null;
		_beforeNoProxy = null;
		_beforeNoProxyLower = null;
		_beforeScope = null;
		HttpProxyRuntime.ResetForTests();
	}

	private static bool IsTruthy(string? value) =>
		value is not null &&
		(value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
			value.Equals("yes", StringComparison.OrdinalIgnoreCase));
}
