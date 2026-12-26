using System.Text.Json.Nodes;
using PiWeft.Ai.Json;

namespace PiWeft.Ai.Auth;

public sealed record OAuthCredential
{
	public string Type { get; init; } = "oauth";
	public required string Access { get; init; }
	public required string Refresh { get; init; }

	public long Expires { get; init; }

	public string? ClientId { get; init; }
	public IReadOnlyList<string>? Scopes { get; init; }
	public string? AccountId { get; init; }

	/// 账号目录筛选出的聊天/图像模型 ID；缺失表示不按账号目录过滤（旧凭据或 API Key）。
	public IReadOnlyList<string>? AvailableModelIds { get; init; }

	/// 账号目录筛选出的分类器模型 ID；缺失表示不过滤。
	public IReadOnlyList<string>? AvailableClassifierModelIds { get; init; }

	public string? BaseUrl { get; init; }

	public string? EnterpriseUrl { get; init; }

	/// 签发这些令牌的 Radius 网关 origin。旧凭据没有这个字段，按「未记录」放行。
	public string? Gateway { get; init; }

	public DateTimeOffset ExpiresAt => DateTimeOffset.FromUnixTimeSeconds(Expires);
}

public static class OAuthStore
{
	public static string Path(string? agentDir = null) =>
		System.IO.Path.Combine(agentDir ?? AgentPaths.AgentDirectory(), "auth.json");

	public static OAuthCredential? Read(string provider, string? agentDir = null) =>
		ReadCredential(AuthStore.ReadRoot(agentDir)?[provider]);

	/// <summary>是否存在该 provider 的 OAuth 凭据，只读共享缓存且不构造凭据对象。</summary>
	public static bool HasCredential(string provider, string? agentDir = null) =>
		AuthStore.ReadRoot(agentDir)?[provider] is JsonObject entry &&
		Text(entry, "type") == "oauth" &&
		Text(entry, "access") is { Length: > 0 };

	public static async Task<OAuthCredential?> ReadAsync(
		string provider,
		string? agentDir = null,
		CancellationToken cancellationToken = default) =>
		ReadCredential((await AuthStore.ReadRootAsync(agentDir, cancellationToken).ConfigureAwait(false))?[provider]);

	/// 一次读盘取出全部 OAuth 凭据。认证页要显示多个 provider 的状态，
	/// 逐个 Read 会对同一份 auth.json 重复读盘/解析；这里只读一次。
	public static IReadOnlyDictionary<string, OAuthCredential> ReadAll(string? agentDir = null)
	{
		var result = new Dictionary<string, OAuthCredential>(StringComparer.Ordinal);
		if (AuthStore.ReadRoot(agentDir) is not { } root) return result;
		foreach (var (provider, node) in root)
		{
			if (ReadCredential(node) is { } credential) result[provider] = credential;
		}
		return result;
	}

	internal static OAuthCredential? ReadCredential(JsonNode? node)
	{
		if (node is not JsonObject entry || Text(entry, "type") != "oauth" || Text(entry, "access") is not { Length: > 0 } access)
		{
			return null;
		}

		var scopes = entry["scopes"] is JsonArray array
			? array.OfType<JsonValue>()
				.Select(static value => value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null)
				.Where(static value => value is { Length: > 0 })
				.Select(static value => value!)
				.ToList()
			: null;

		return new OAuthCredential
		{
			Access = access,
			Refresh = Text(entry, "refresh") ?? string.Empty,
			Expires = entry["expires"] is JsonValue expires && expires.TryGetValue<long>(out var expiry) ? expiry : 0,
			ClientId = Text(entry, "clientId"),
			Scopes = scopes,
			AccountId = Text(entry, "accountId"),
			AvailableModelIds = IdArray(entry["availableModelIds"]),
			AvailableClassifierModelIds = IdArray(entry["availableClassifierModelIds"]),
			BaseUrl = Text(entry, "baseUrl"),
			EnterpriseUrl = Text(entry, "enterpriseUrl"),
			Gateway = Text(entry, "gateway"),
		};
	}

	// 数组里有非字符串时整项视为缺失，与 pi 一样回退到不过滤，而不是误挡掉所有模型。
	private static List<string>? IdArray(JsonNode? node)
	{
		if (node is not JsonArray array) return null;
		var result = new List<string>(array.Count);
		foreach (var item in array)
		{
			if (item is not JsonValue value || value.GetValueKind() != System.Text.Json.JsonValueKind.String) return null;
			result.Add(value.GetValue<string>());
		}
		return result;
	}

	private static string? Text(JsonObject entry, string key) =>
		entry[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

	public static string? ReadAccessToken(string provider, string? agentDir = null, TimeSpan? skew = null)
	{
		var credential = Read(provider, agentDir);
		if (credential is null)
		{
			return null;
		}

		var expiresAt = credential.ExpiresAt - (skew ?? TimeSpan.FromMinutes(1));
		return expiresAt > DateTimeOffset.UtcNow ? credential.Access : null;
	}

	public static void Save(string provider, OAuthCredential credential, string? agentDir = null)
	{
		lock (AuthFileGate.Gate)
		{
			using var fileLock = AuthFileGate.LockFile(agentDir);
			// 文件存在但解析失败时拒绝覆盖：否则一次 OAuth 登录会把其它供应商的凭据整片抹掉。
			var root = ReadRootForWrite(agentDir);
			var scopes = credential.Scopes is { Count: > 0 }
				? new JsonArray([.. credential.Scopes.Select(static scope => (JsonNode?)JsonValue.Create(scope))])
				: null;
			root[provider] = new JsonObject
			{
				["type"] = "oauth",
				["access"] = credential.Access,
				["refresh"] = credential.Refresh,
				["expires"] = credential.Expires,
				["clientId"] = credential.ClientId,
				["scopes"] = scopes,
				["accountId"] = credential.AccountId,
				["availableModelIds"] = IdArrayNode(credential.AvailableModelIds),
				["availableClassifierModelIds"] = IdArrayNode(credential.AvailableClassifierModelIds),
				["baseUrl"] = credential.BaseUrl,
				["enterpriseUrl"] = credential.EnterpriseUrl,
				["gateway"] = credential.Gateway,
			};
			Write(root, agentDir);
		}
	}

	private static JsonArray? IdArrayNode(IReadOnlyList<string>? ids) =>
		ids is null ? null : new JsonArray([.. ids.Select(static id => (JsonNode?)JsonValue.Create(id))]);

	public static bool RemoveProvider(string provider, string? agentDir = null)
	{
		lock (AuthFileGate.Gate)
		{
			using var fileLock = AuthFileGate.LockFile(agentDir);
			var root = ReadRoot(agentDir);
			if (root is null || !root.Remove(provider))
			{
				return false;
			}

			Write(root, agentDir);
			return true;
		}
	}

	private static JsonObject ReadRootForWrite(string? agentDir)
	{
		var path = Path(agentDir);
		if (!File.Exists(path)) return new JsonObject();
		try
		{
			return JsonNode.Parse(File.ReadAllText(path)) as JsonObject
				?? throw new CodexAuthException($"无法解析 {path}：顶层不是对象；为避免覆盖其它凭据已中止写入");
		}
		catch (System.Text.Json.JsonException exception)
		{
			throw new CodexAuthException($"无法解析 {path}（{exception.Message}）；为避免覆盖其它凭据已中止写入");
		}
	}

	internal static JsonObject? ReadRoot(string? agentDir)
	{
		var path = Path(agentDir);
		if (!File.Exists(path))
		{
			return null;
		}

		try
		{
			return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
		}
		catch (Exception exception) when (exception is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	internal static void Write(JsonObject root, string? agentDir)
	{
		var path = Path(agentDir);
		var directory = System.IO.Path.GetDirectoryName(path);
		if (directory is { Length: > 0 })
		{
			Directory.CreateDirectory(directory);
		}

		var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
		File.WriteAllText(temporary, root.ToJsonString(PiJson.IndentedNodeOptions));
		if (!OperatingSystem.IsWindows())
		{
			File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
		}

		File.Move(temporary, path, overwrite: true);
		AuthStore.InvalidateReadCache();
	}
}
