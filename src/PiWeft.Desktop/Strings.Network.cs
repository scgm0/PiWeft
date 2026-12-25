using PiWeft.Ai;

namespace PiWeft.Desktop;

public static partial class Strings
{
	public const string SettingsNetworkProxy = "网络代理";
	public const string SettingsNetworkProxyGroup = "HTTP 代理";
	public const string SettingsNetworkProxyHint =
		"配置模型请求与 PiWeft 自身 HTTP 请求的代理策略。保存后对后续请求生效；agent 的 bash/powershell 命令不继承这些代理变量。";
	public const string SettingsNetworkProxyMode = "代理模式";
	public const string SettingsNetworkProxyModeHint =
		"跟随系统环境使用系统 HTTP(S)_PROXY 与 NO_PROXY；自定义代理使用下方地址与绕过列表；强制直连忽略并屏蔽系统与配置的代理。";
	public const string SettingsNetworkProxyModeSystem = "跟随系统环境";
	public const string SettingsNetworkProxyModeCustom = "自定义代理";
	public const string SettingsNetworkProxyModeDirect = "强制直连";
	public const string SettingsNetworkProxyUrl = "代理地址";
	public const string SettingsNetworkProxyUrlHint =
		"支持 http:// 与 https://，可带用户名密码。写入全局 settings.json 的 httpProxy；不支持 SOCKS/PAC。";
	public const string SettingsNetworkProxyUrlPlaceholder = "http://127.0.0.1:7890";
	public const string SettingsNetworkProxyBypass = "绕过地址（NO_PROXY）";
	public const string SettingsNetworkProxyBypassHint =
		"自定义代理时生效。逗号分隔的主机或域名后缀：example.com 同时匹配其子域名；支持 :port 与 *；CIDR 网段不生效。本机回环地址始终直连。写入 settings.json 的 httpProxyBypass。";
	public const string SettingsNetworkProxyBypassPlaceholder = "localhost,127.0.0.1,::1";
	public const string SettingsNetworkProxyTest = "测试代理";
	public const string SettingsNetworkProxyTesting = "正在测试代理…";
	public const string SettingsNetworkProxyTestHint =
		"用当前填写的地址经代理访问 https://api.openai.com/v1/models；任何 HTTP 响应都说明代理可达，不需要 API Key。测试不要求先保存。";
	public const string SettingsNetworkProxySave = "保存";
	public const string SettingsNetworkProxyClear = "清除";
	public const string SettingsNetworkProxySaved = "已保存并应用到后续请求。";
	public const string SettingsNetworkProxyDirectSaved = "已保存，后续请求将强制直连。";
	public const string SettingsNetworkProxySystemSaved = "已保存，后续请求跟随系统环境代理。";
	public const string SettingsNetworkProxyCleared = "已清除代理配置，后续请求跟随系统环境。";
	public const string SettingsNetworkProxyGlobalOnly = "代理模式、地址与绕过列表只保存在全局 settings.json；项目 .pi/settings.json 里的同名键会被忽略。";
	public const string SettingsNetworkProxySaveFailed = "保存失败：";
	public const string SettingsNetworkProxyUrlRequired = "自定义代理模式下请填写代理地址。";
	public const string SettingsNetworkProxyProbeBypassed = "测试目标被绕过规则直连，没有经过代理。";
	public const string SettingsNetworkProxyProbeInvalid = "代理地址无效：请输入 http:// 或 https:// 开头的地址。";
	public const string SettingsNetworkProxyProbeUnsupportedScheme = "不支持该代理协议：只支持 http:// 或 https://，SOCKS/PAC 不可用。";
	public const string SettingsNetworkProxyProbeInvalidTarget = "测试目标地址无效。";
	public const string SettingsNetworkProxyProbeTimeout = "连接超时，请检查代理地址与网络。";
	public const string SettingsNetworkProxyProbeRefused = "连接被拒绝，请检查代理是否正在运行。";
	public const string SettingsNetworkProxyProbeHostNotFound = "找不到主机，请检查代理地址。";
	public const string SettingsNetworkProxyProbeTls = "TLS 握手失败，请检查代理与证书。";
	public const string SettingsNetworkProxyProbeTunnel = "代理无法建立到目标地址的隧道。";
	public const string SettingsNetworkProxyProbeAuth = "代理要求认证：请检查地址里的用户名和密码。";
	public const string SettingsNetworkProxyProbeFailed = "代理请求失败。";

	public static string SettingsNetworkProxyProbeSuccess(int status, long elapsedMs) =>
		$"连接成功 · HTTP {status} · {elapsedMs} ms";

	public static string SettingsNetworkProxyProbeMessage(HttpProxyProbeResult result) => result.Failure switch
	{
		HttpProxyProbeFailure.InvalidProxy => SettingsNetworkProxyProbeInvalid,
		HttpProxyProbeFailure.UnsupportedProxyScheme => SettingsNetworkProxyProbeUnsupportedScheme,
		HttpProxyProbeFailure.Bypassed => SettingsNetworkProxyProbeBypassed,
		HttpProxyProbeFailure.InvalidTarget => SettingsNetworkProxyProbeInvalidTarget,
		HttpProxyProbeFailure.Timeout => SettingsNetworkProxyProbeTimeout,
		HttpProxyProbeFailure.ConnectionRefused => SettingsNetworkProxyProbeRefused,
		HttpProxyProbeFailure.HostNotFound => SettingsNetworkProxyProbeHostNotFound,
		HttpProxyProbeFailure.TlsError => SettingsNetworkProxyProbeTls,
		HttpProxyProbeFailure.ProxyTunnelError => SettingsNetworkProxyProbeTunnel,
		HttpProxyProbeFailure.ProxyAuthenticationRequired => SettingsNetworkProxyProbeAuth,
		HttpProxyProbeFailure.RequestFailed => SettingsNetworkProxyProbeFailed,
		_ => SettingsNetworkProxyProbeSuccess(result.StatusCode ?? 0, (long)result.Elapsed.TotalMilliseconds),
	};

	public static string SettingsNetworkProxyParseMessage(HttpProxyParseError error) =>
		error == HttpProxyParseError.UnsupportedScheme
			? SettingsNetworkProxyProbeUnsupportedScheme
			: SettingsNetworkProxyProbeInvalid;
}
