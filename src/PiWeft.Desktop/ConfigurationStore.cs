using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiWeft.Desktop;

public enum ConfigFile { Models, Auth, Settings, Mcp, Usage }

public sealed record ConfigurationDocument(ConfigFile File, bool Project, string Path, string Raw, string Revision, string? Error)
{
	public JsonObject Parse() => Error is null
		? ConfigurationStore.ParseObject(Raw.Length == 0 ? "{}" : Raw)
		: throw new ArgumentException(Error);
}

public sealed class ConfigurationConflictException() : IOException(Strings.ConfigConflict);

public sealed class ConfigurationStore
{
	public ConfigurationStore(string agentDir, string cwd)
	{
		AgentDir = agentDir;
		_cwd = cwd;
	}

	// 构造函数参数不能直接被成员初始化捕获（C# 会警告「参数被捕获到封闭类型状态」），
	// 所以显式声明字段。
	private readonly string _cwd;

	public const int MaxBytes = 2 * 1024 * 1024;

	public string AgentDir { get; }

	public string Cwd => _cwd;
	private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
	public static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

	public ConfigurationDocument Read(ConfigFile file, bool project = false)
	{
		var path = ResolvePath(file, project);
		var (raw, revision) = ReadRaw(path);
		string? error = null;
		if (revision != "missing")
		{
			try { Validate(file, ParseObject(raw.Length == 0 ? "{}" : raw)); }
			catch (ArgumentException ex) { error = ex.Message; }
		}
		return new(file, project, path, raw, revision, error);
	}

	private string ResolvePath(ConfigFile file, bool project)
	{
		if (project && file == ConfigFile.Auth) throw new ArgumentException(Strings.ConfigAuthGlobalOnly);
		var name = file switch { ConfigFile.Models => "models.json", ConfigFile.Auth => "auth.json", ConfigFile.Settings => "settings.json", ConfigFile.Usage => "usage-probes.json", _ => "mcp.json" };
		return System.IO.Path.Combine(project ? System.IO.Path.Combine(System.IO.Path.GetFullPath(_cwd), ".pi") : System.IO.Path.GetFullPath(AgentDir), name);
	}

	public ConfigurationDocument Save(ConfigurationDocument document, string raw)
	{
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(raw);
		if (Encoding.UTF8.GetByteCount(raw) > MaxBytes) throw new ArgumentException(Strings.ConfigTooLarge);
		var root = ParseObject(raw);
		Validate(document.File, root);
		return Write(document, root);
	}

	public ConfigurationDocument Save(ConfigurationDocument document, JsonObject root)
	{
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(root);
		Validate(document.File, root);
		return Write(document, root);
	}

	private ConfigurationDocument Write(ConfigurationDocument document, JsonObject root)
	{
		var expectedPath = ResolvePath(document.File, document.Project);
		if (!string.Equals(expectedPath, document.Path, StringComparison.Ordinal)) throw new ArgumentException(Strings.ConfigInvalidPath);
		var formatted = root.ToJsonString(WriteOptions) + "\n";
		if (Encoding.UTF8.GetByteCount(formatted) > MaxBytes) throw new ArgumentException(Strings.ConfigTooLarge);
		Directory.CreateDirectory(System.IO.Path.GetDirectoryName(document.Path)!);

		// Serialize desktop writers and respect pi's proper-lockfile marker. Recheck revision immediately
		// before rename too; never claim that non-cooperating external editors share this lock.
		var lockPath = document.Path + ".desktop-write-lock";
		using var fileLock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
		var temporary = document.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			CheckCurrent();
			var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
			if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
			using (var stream = new FileStream(temporary, options))
			{
				using var payload = new StringStream(formatted, Encoding.UTF8);
				payload.CopyTo(stream);
				stream.Flush(flushToDisk: true);
			}
			CheckCurrent();
			System.IO.File.Move(temporary, document.Path, overwrite: true);
		}
		finally
		{
			if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary);
			fileLock.Dispose();
			System.IO.File.Delete(lockPath);
		}
		return new ConfigurationDocument(document.File, document.Project, document.Path, formatted, HashText(formatted), null);

		void CheckCurrent()
		{
			if (Directory.Exists(document.Path + ".lock") || System.IO.File.Exists(document.Path + ".lock") ||
				ReadRevision(document.Path) != document.Revision) throw new ConfigurationConflictException();
		}
	}

	public static JsonObject ParseObject(string raw)
	{
		try
		{
			return JsonNode.Parse(raw.TrimStart('\uFEFF'), documentOptions: ReadOptions) as JsonObject
				?? throw new ArgumentException(Strings.ConfigObjectRequired);
		}
		catch (JsonException) { throw new ArgumentException(Strings.ConfigInvalidJson); }
	}

	private static (string Raw, string Revision) ReadRaw(string path)
	{
		if (!System.IO.File.Exists(path)) return (string.Empty, "missing");
		using var stream = System.IO.File.OpenRead(path);
		if (stream.Length > MaxBytes) throw new IOException(Strings.ConfigTooLarge);
		using var buffer = new MemoryStream((int)stream.Length);
		Span<byte> chunk = stackalloc byte[8192];
		int count;
		while ((count = stream.Read(chunk)) > 0)
		{
			if (buffer.Length + count > MaxBytes) throw new IOException(Strings.ConfigTooLarge);
			buffer.Write(chunk[..count]);
		}
		var content = buffer.GetBuffer();
		var length = (int)buffer.Length;
		return (Encoding.UTF8.GetString(content, 0, length), Convert.ToHexString(SHA256.HashData(content.AsSpan(0, length))));
	}

	private static string ReadRevision(string path)
	{
		if (!System.IO.File.Exists(path)) return "missing";
		using var stream = System.IO.File.OpenRead(path);
		if (stream.Length > MaxBytes) throw new IOException(Strings.ConfigTooLarge);
		return Convert.ToHexString(SHA256.HashData(stream));
	}

	private static string HashText(string text)
	{
		using var stream = new StringStream(text, Encoding.UTF8);
		return Convert.ToHexString(SHA256.HashData(stream));
	}

	private static void Validate(ConfigFile file, JsonObject root)
	{
		if (file == ConfigFile.Models)
		{
			ValidateModelOverrides(root, "modelOverrides");
			if (root.TryGetPropertyValue("providers", out var providersNode) && providersNode is not JsonObject)
				throw new ArgumentException(Strings.ConfigProvidersRequired);
			if (providersNode is JsonObject providers)
			{
				ReadOnlySpan<string> positiveKeys = ["contextWindow", "maxTokens"];
				foreach (var (name, node) in providers)
				{
					ConfigurationModels.ValidateId(name);
					if (node is not JsonObject provider) throw new ArgumentException(Strings.ConfigProvidersRequired);
					StringFields(provider, "name", "baseUrl", "api", "apiKey", "oauth");
					BoolFields(provider, "authHeader");
					StringMap(provider, "headers");
					ObjectFields(provider, "compat");
					ValidateModelOverrides(provider, "modelOverrides");
					ValidateModelOverrides(provider, "imageModelOverrides");
					ValidateModelOverrides(provider, "classifierModelOverrides");
					if (provider.TryGetPropertyValue("models", out var modelsNode) && modelsNode is not JsonArray)
						throw new ArgumentException(Strings.ConfigModelsRequired);
					if (modelsNode is not JsonArray models) continue;
					var ids = new HashSet<string>(StringComparer.Ordinal);
					foreach (var model in models)
					{
						if (model is not JsonObject obj || obj["id"] is not JsonValue id || !id.TryGetValue<string>(out var text) ||
							string.IsNullOrWhiteSpace(text) || !ids.Add(text)) throw new ArgumentException(Strings.ConfigModelIdRequired);
						StringFields(obj, "name", "api", "baseUrl", "type");
						BoolFields(obj, "reasoning");
						StringArray(obj, "input");
						StringMap(obj, "headers");
						ObjectFields(obj, "compat", "cost", "thinkingLevelMap");
						foreach (var key in positiveKeys)
						{
							if (obj.TryGetPropertyValue(key, out var numberNode) && (numberNode is not JsonValue number || !number.TryGetValue<int>(out var value) || value <= 0))
								throw new ArgumentException(Strings.ConfigPositiveNumber);
						}
					}
				}
			}
		}
		if (file == ConfigFile.Settings)
		{
			StringFields(root, "defaultProvider", "defaultModel", "defaultThinkingLevel", "httpProxy", "httpProxyBypass");
			BoolFields(root, "enableSkillCommands", "httpProxyDirect");
			// defaultTools 是字符串条目数组（纯名字或 +/- 增量）；写错了在加载时提示，不静默忽略。
			StringArray(root, "defaultTools");
			// extensions 同理：显式路径或 +path/-path/!glob，数组里混进对象时不要静默丢弃。
			StringArray(root, "extensions");
			if (root.TryGetPropertyValue("codemode", out var codemode) && codemode is not JsonObject)
				throw new ArgumentException(Strings.ConfigInvalidValue("codemode"));
			ReadOnlySpan<string> sections = ["compaction", "retry"];
			foreach (var section in sections)
			{
				if (!root.TryGetPropertyValue(section, out var node)) continue;
				if (node is not JsonObject settings) throw new ArgumentException(Strings.ConfigInvalidValue(section));
				BoolFields(settings, "enabled");
			}
		}
		if (file == ConfigFile.Auth)
		{
			foreach (var (name, entry) in root)
			{
				if (entry is not JsonObject credential) throw new ArgumentException(Strings.ConfigInvalidValue(name));
				StringFields(credential, "type", "key");
			}
		}
		if (file == ConfigFile.Usage)
		{
			if (root.TryGetPropertyValue("providers", out var providersNode) && providersNode is not JsonObject)
				throw new ArgumentException(Strings.UsageConfigProvidersRequired);
			if (providersNode is JsonObject providers)
			{
				ReadOnlySpan<string> intKeys = ["timeoutSecs", "intervalMinutes"];
				foreach (var (name, node) in providers)
				{
					ConfigurationModels.ValidateId(name);
					if (node is not JsonObject provider) throw new ArgumentException(Strings.UsageConfigProviderInvalid(name));
					StringFields(provider, "template", "apiKey", "baseUrl", "accessToken", "userId", "cookie", "cookiePath", "valuePath", "currencyPath");
					BoolFields(provider, "enabled");
					foreach (var key in intKeys)
						if (provider.TryGetPropertyValue(key, out var numberNode) && (numberNode is not JsonValue number || !number.TryGetValue<int>(out _)))
							throw new ArgumentException(Strings.ConfigInvalidValue(key));
				}
			}
			if (root.ContainsKey("probes") && root["probes"] is not JsonArray) throw new ArgumentException(Strings.UsageConfigProbesRequired);
		}
		if (file == ConfigFile.Mcp)
		{
			if (root.TryGetPropertyValue("mcpServers", out var serversNode) && serversNode is not JsonObject)
				throw new ArgumentException(Strings.ConfigMcpRequired);
			if (serversNode is JsonObject servers)
			{
				var names = new HashSet<string>(StringComparer.Ordinal);
				foreach (var (name, entry) in servers)
				{
					if (!PiWeft.Mcp.McpConfig.IsValidName(name) || !names.Add(PiWeft.Mcp.McpConfig.CanonicalName(name))) throw new ArgumentException(Strings.ConfigMcpName);
					if (entry is not JsonObject server) throw new ArgumentException(Strings.ConfigMcpRequired);
					StringFields(server, "command", "url", "cwd", "description");
					BoolFields(server, "enabled");
					StringArray(server, "args");
					StringMap(server, "env"); StringMap(server, "headers");
				}
			}
		}
	}

	private static void StringFields(JsonObject obj, params ReadOnlySpan<string> keys)
	{
		foreach (var key in keys)
			if (obj.TryGetPropertyValue(key, out var node) && (node is not JsonValue value || !value.TryGetValue<string>(out _)))
				throw new ArgumentException(Strings.ConfigInvalidValue(key));
	}

	private static void BoolFields(JsonObject obj, params ReadOnlySpan<string> keys)
	{
		foreach (var key in keys)
			if (obj.TryGetPropertyValue(key, out var node) && (node is not JsonValue value || !value.TryGetValue<bool>(out _)))
				throw new ArgumentException(Strings.ConfigInvalidValue(key));
	}

	private static void ObjectFields(JsonObject obj, params ReadOnlySpan<string> keys)
	{
		foreach (var key in keys)
		{
			if (!obj.TryGetPropertyValue(key, out var node) || node is null) continue;
			if (node is not JsonObject) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		}
	}

	private static void IntFields(JsonObject obj, params ReadOnlySpan<string> keys)
	{
		foreach (var key in keys)
		{
			if (!obj.TryGetPropertyValue(key, out var node) || node is null) continue;
			if (node is not JsonValue value || !value.TryGetValue<int>(out _)) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		}
	}

	private static void NumberFields(JsonObject obj, params ReadOnlySpan<string> keys)
	{
		foreach (var key in keys)
		{
			if (!obj.TryGetPropertyValue(key, out var node) || node is null) continue;
			if (node is not JsonValue value || !value.TryGetValue<double>(out _)) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		}
	}

	private static void NullableStringMap(JsonObject obj, string key)
	{
		if (!obj.TryGetPropertyValue(key, out var node) || node is null) return;
		if (node is not JsonObject map) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		foreach (var (_, value) in map)
		{
			if (value is null) continue;
			if (value is not JsonValue text || !text.TryGetValue<string>(out _)) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		}
	}

	private static void IntMap(JsonObject obj, string key)
	{
		if (!obj.TryGetPropertyValue(key, out var node) || node is null) return;
		if (node is not JsonObject map) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		foreach (var (_, value) in map)
		{
			if (value is not JsonValue number || !number.TryGetValue<int>(out _)) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		}
	}

	/// 根级与供应商级 modelOverrides 都参与运行时模型反序列化；形状写错会让整份 models.json 失效。
	private static void ValidateModelOverrides(JsonObject owner, string key)
	{
		if (!owner.TryGetPropertyValue(key, out var node) || node is null) return;
		if (node is not JsonObject overrides) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		foreach (var (_, value) in overrides)
		{
			if (value is not JsonObject entry) throw new ArgumentException(Strings.ConfigInvalidValue(key));
			StringFields(entry, "name", "api", "baseUrl", "type");
			BoolFields(entry, "reasoning");
			IntFields(entry, "contextWindow", "maxTokens");
			StringArray(entry, "input");
			StringArray(entry, "output");
			StringMap(entry, "headers");
			ObjectFields(entry, "compat", "inputLimits", "samplingParams");
			NullableStringMap(entry, "thinkingLevelMap");
			IntMap(entry, "promptCache");
			if (entry.TryGetPropertyValue("cost", out var costNode) && costNode is not null)
			{
				if (costNode is not JsonObject cost) throw new ArgumentException(Strings.ConfigInvalidValue("cost"));
				NumberFields(cost, "input", "output", "cacheRead", "cacheWrite", "imageOutput");
			}
		}
	}

	private static void StringArray(JsonObject obj, string key)
	{
		if (!obj.TryGetPropertyValue(key, out var node)) return;
		if (node is not JsonArray array) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		foreach (var item in array)
		{
			if (item is not JsonValue value || !value.TryGetValue<string>(out _))
				throw new ArgumentException(Strings.ConfigInvalidValue(key));
		}
	}

	private static void StringMap(JsonObject obj, string key)
	{
		if (!obj.TryGetPropertyValue(key, out var node)) return;
		if (node is not JsonObject map) throw new ArgumentException(Strings.ConfigInvalidValue(key));
		foreach (var (_, value) in map)
		{
			if (value is not JsonValue text || !text.TryGetValue<string>(out _))
				throw new ArgumentException(Strings.ConfigInvalidValue(key));
		}
	}
}
