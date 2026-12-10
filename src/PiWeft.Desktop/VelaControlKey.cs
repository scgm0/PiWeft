using System.Text.Json;

namespace PiWeft.Desktop;

/// OpenDesign（内部叫 Vela / AMR）的额度接口挂在控制面 amr-api，只认 `vela login`
/// 写进 `~/.amr/config.json` 的 `ck-` 控制键；推理网关的 `sk-amr-` key 在那边返回 401。
/// 这里按 vela 自己的规则定位登录态：`$AMR_HOME/config.json`（默认 `~/.amr`），
/// profile 取 `AMR_PROFILE` / `VELA_PROFILE`，默认 `prod`。登录未完成（`pendingLogin`）时
/// 不借，避免读到上一次登录残留的键。
/// 只在 OpenDesign 探针（每轮询一次）里读，不做缓存：重新登录后立刻生效比省这一次小文件读更值。
internal static class VelaControlKey
{
	/// 候选表里 OpenDesign 余额探针的模板 id。
	public const string TemplateId = "opendesign-wallet";

	public const string ControlKeyPrefix = "ck-";

	private const string FileName = "config.json";
	private const string DefaultProfile = "prod";
	private const long MaxBytes = 1024 * 1024;

	private static readonly string[] ProfileEnvNames = ["AMR_PROFILE", "VELA_PROFILE"];
	private static readonly string[] KnownProfiles = ["prod", "test", "feature-test", "local"];

	public static string? TryRead(string? configPath = null, string? profile = null)
	{
		var path = configPath ?? ResolvePath();
		if (path.Length == 0) return null;
		try
		{
			// 用流解析而不是先 ReadAllBytes：文件很小，但每次轮询都会走这里，省掉一份字节副本。
			// JsonDocument 比 JsonNode 树省内存；超限文件不解包。
			using var stream = File.OpenRead(path);
			if (stream.Length is 0 or > MaxBytes) return null;
			using var document = JsonDocument.Parse(stream);
			if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
			if (!document.RootElement.TryGetProperty("profiles", out var profiles) ||
				profiles.ValueKind != JsonValueKind.Object) return null;
			if (!profiles.TryGetProperty(profile ?? ResolveProfile(), out var entry) ||
				entry.ValueKind != JsonValueKind.Object) return null;
			// pendingLogin 只在真的有值为真时算「登录未完成」；写成 false 或省略都当已完成。
			if (entry.TryGetProperty("pendingLogin", out var pending) &&
				pending.ValueKind is not (JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined)) return null;
			return entry.TryGetProperty("controlKey", out var key) && key.ValueKind == JsonValueKind.String
				? Sanitize(key.GetString())
				: null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
			or NotSupportedException)
		{
			return null;
		}
	}

	/// 只接受 `ck-` 开头的单行值，并在长度上设上限：形状不对时当没有，免得把无关文件里的
	/// 字段当凭据发出去。
	private static string? Sanitize(string? key)
	{
		var trimmed = key?.Trim();
		if (trimmed is not { Length: > 3 and <= 256 }) return null;
		if (!trimmed.StartsWith(ControlKeyPrefix, StringComparison.Ordinal)) return null;
		return trimmed.Any(char.IsControl) ? null : trimmed;
	}

	private static string ResolvePath()
	{
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (home.Length == 0) return string.Empty;
		var amrHome = (Environment.GetEnvironmentVariable("AMR_HOME") ?? string.Empty).Trim();
		if (amrHome.Length == 0) return Path.Combine(home, ".amr", FileName);
		if (amrHome == "~") return Path.Combine(home, FileName);
		if (amrHome.StartsWith("~/", StringComparison.Ordinal)) return Path.Combine(home, amrHome[2..], FileName);
		return Path.Combine(amrHome, FileName);
	}

	private static string ResolveProfile()
	{
		foreach (var name in ProfileEnvNames)
		{
			var value = (Environment.GetEnvironmentVariable(name) ?? string.Empty).Trim();
			if (KnownProfiles.Contains(value, StringComparer.Ordinal)) return value;
		}
		return DefaultProfile;
	}
}