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
	private static string? _injectedProxy;
	private static string? _injectedNoProxy;
	private static string? _beforeHttpProxy;
	private static string? _beforeHttpsProxy;
	private static string? _beforeHttpProxyLower;
	private static string? _beforeHttpsProxyLower;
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

	/// 把 <c>settings.httpProxy</c> / <c>httpProxyBypass</c> 应用到环境变量与默认代理。
	/// 合法地址会覆盖 <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c>（大小写各一份），并把绕过列表合并
	/// 系统环境值与固定回环项后写入 <c>NO_PROXY</c>。清空地址会还原本进程注入前的环境值；
	/// 从未注入时保留用户已有环境变量（pi 的语义）。返回非空字符串表示地址被拒绝的原因（不含凭据）。
	public static string? ApplyHttpProxy(string? httpProxy, string? httpProxyBypass = null)
	{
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

		if (!_proxyInjected)
		{
			CaptureBeforeEnvironment();
		}

		var inheritedNoProxy = CombineNoProxy(_beforeNoProxy, _beforeNoProxyLower);
		var mergedBypass = HttpProxyRules.MergeBypass(httpProxyBypass, inheritedNoProxy);
		var policy = new HttpProxyPolicy
		{
			Proxy = endpoint!,
			Bypass = mergedBypass,
		};

		var proxyUrl = endpoint!.CanonicalUrl;
		Environment.SetEnvironmentVariable("HTTP_PROXY", proxyUrl);
		Environment.SetEnvironmentVariable("HTTPS_PROXY", proxyUrl);
		Environment.SetEnvironmentVariable("http_proxy", proxyUrl);
		Environment.SetEnvironmentVariable("https_proxy", proxyUrl);
		Environment.SetEnvironmentVariable("NO_PROXY", mergedBypass);
		Environment.SetEnvironmentVariable("no_proxy", mergedBypass);
		Environment.SetEnvironmentVariable(ProxyScopeVariable, ProxyScopeModelOnly);

		_injectedProxy = proxyUrl;
		_injectedNoProxy = mergedBypass;
		_proxyInjected = true;
		HttpProxyRuntime.Install(policy);
		return null;
	}

	/// 只恢复本进程注入且仍等于注入值的变量；用户中途自己改过的值不动。
	private static void ClearInjectedProxy()
	{
		if (!_proxyInjected)
		{
			HttpProxyRuntime.Clear();
			return;
		}

		RestoreIfInjected("HTTP_PROXY", _injectedProxy, _beforeHttpProxy);
		RestoreIfInjected("HTTPS_PROXY", _injectedProxy, _beforeHttpsProxy);
		RestoreIfInjected("http_proxy", _injectedProxy, _beforeHttpProxyLower);
		RestoreIfInjected("https_proxy", _injectedProxy, _beforeHttpsProxyLower);
		RestoreIfInjected("NO_PROXY", _injectedNoProxy, _beforeNoProxy);
		RestoreIfInjected("no_proxy", _injectedNoProxy, _beforeNoProxyLower);
		RestoreIfInjected(ProxyScopeVariable, ProxyScopeModelOnly, _beforeScope);

		_proxyInjected = false;
		_injectedProxy = null;
		_injectedNoProxy = null;
		HttpProxyRuntime.Clear();
	}

	private static void CaptureBeforeEnvironment()
	{
		_beforeHttpProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
		_beforeHttpsProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
		_beforeHttpProxyLower = Environment.GetEnvironmentVariable("http_proxy");
		_beforeHttpsProxyLower = Environment.GetEnvironmentVariable("https_proxy");
		_beforeNoProxy = Environment.GetEnvironmentVariable("NO_PROXY");
		_beforeNoProxyLower = Environment.GetEnvironmentVariable("no_proxy");
		_beforeScope = Environment.GetEnvironmentVariable(ProxyScopeVariable);
	}

	private static void RestoreIfInjected(string name, string? injected, string? before)
	{
		var current = Environment.GetEnvironmentVariable(name);
		if (injected is not null && string.Equals(current, injected, StringComparison.Ordinal))
		{
			Environment.SetEnvironmentVariable(name, before);
		}
	}

	private static string? CombineNoProxy(string? upper, string? lower)
	{
		var first = upper?.Trim();
		var second = lower?.Trim();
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

	internal static void ResetHttpProxyForTests()
	{
		_proxyInjected = false;
		_injectedProxy = null;
		_injectedNoProxy = null;
		_beforeHttpProxy = null;
		_beforeHttpsProxy = null;
		_beforeHttpProxyLower = null;
		_beforeHttpsProxyLower = null;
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
