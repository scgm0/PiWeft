using System.Collections.Frozen;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Security;
using PiWeft.CodingAgent.Session;

namespace PiWeft.CodingAgent.Settings;

/// <summary>会话内提示开关，对应 <c>settings.notices.*</c>。</summary>
public sealed record NoticeSettings
{
	public bool CacheMisses { get; init; }

	public bool CacheWarming { get; init; }

	public bool CompactionCosts { get; init; }

	public bool ReasoningDrops { get; init; }
}

public sealed record ImagesSettings
{
	public const int DefaultMaxRequestBytes = 8 * 1024 * 1024;

	public const int MinMaxRequestBytes = 256 * 1024;

	public const int MaxMaxRequestBytes = 256 * 1024 * 1024;

	/// 对应 <c>settings.images.autoResize</c>：进上下文前按模型 <c>inputLimits.images.resize</c>
	/// 缩放转码。关掉后仍做格式归一（AVIF/HEIC 转 PNG），尺寸与编码原样发送。
	public bool AutoResize { get; init; } = true;

	/// 对应 <c>settings.images.blockImages</c>：禁止任何图片进入模型上下文。
	public bool BlockImages { get; init; }

	/// 对应 <c>settings.images.maxRequestBytes</c>：一次请求里图片 base64 的合计上限。
	/// 超了就从最旧的开始写到 <c>&lt;agentDir&gt;/attachments</c>，上下文只留路径。
	public int MaxRequestBytes { get; init; } = DefaultMaxRequestBytes;
}

public sealed record CompactionModelOverride
{
	public int? ReserveTokens { get; init; }

	public int? KeepRecentTokens { get; init; }
}

public sealed record CompactionSettings
{
	public bool Enabled { get; init; } = true;

	public int ReserveTokens { get; init; } = 16384;

	public int KeepRecentTokens { get; init; } = 20000;

	/// 按 <c>provider/modelId</c> 覆盖压缩 token 预算。
	public IReadOnlyDictionary<string, CompactionModelOverride> ModelOverrides { get; init; } =
		new Dictionary<string, CompactionModelOverride>(StringComparer.Ordinal);

	public CompactionSettings ForModel(Model model)
	{
		if (!ModelOverrides.TryGetValue($"{model.Provider}/{model.Id}", out var value))
		{
			return this;
		}

		return this with
		{
			ReserveTokens = value.ReserveTokens ?? ReserveTokens,
			KeepRecentTokens = value.KeepRecentTokens ?? KeepRecentTokens,
		};
	}
}

public sealed record BranchSummarySettings
{
	public int ReserveTokens { get; init; } = 16384;

	public bool SkipPrompt { get; init; }
}

/// 本端口读取的 pi <c>settings.json</c> 子集。未知键忽略，完整的 pi 设置文件也能正常加载。
public sealed record CodingAgentSettings
{
	// 写文件用的选项只读，第一次序列化后会缓存元数据；保存频繁，不能每次 new。
	private static readonly JsonSerializerOptions WriteOptions = new()
	{
		WriteIndented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	private static readonly JsonSerializerOptions WriteOptionsIgnoreNull = new()
	{
		WriteIndented = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	public string? DefaultProvider { get; init; }

	public string? DefaultModel { get; init; }

	public string? DefaultThinkingLevel { get; init; }

	public IReadOnlyDictionary<string, string> ModelThinkingLevels { get; init; } =
		new Dictionary<string, string>(StringComparer.Ordinal);

	public IReadOnlyList<string> EnabledModels { get; init; } = [];

	public string SteeringMode { get; init; } = "one-at-a-time";

	public string FollowUpMode { get; init; } = "one-at-a-time";

	public string CacheWarming { get; init; } = "idle";

	/// <summary><c>settings.notices</c>：四类会话内提示，对应 pi 1.6.1。</summary>
	public NoticeSettings Notices { get; init; } = new();

	/// <c>settings.thinkingBudgets</c>：思考级别的自定义 token 预算。
	public IReadOnlyDictionary<string, int> ThinkingBudgets { get; init; } =
		new Dictionary<string, int>(StringComparer.Ordinal);

	public ImagesSettings Images { get; init; } = new();

	/// 浏览器工具的参数，对应 <c>settings.browser</c>。空值→自动探测。
	public BrowserSettings Browser { get; init; } = new();

	/// 桌面操作工具的参数，对应 <c>settings.computer</c>。
	public ComputerSettings Computer { get; init; } = new();

	/// <summary>上下文折叠策略，对应 <c>settings.contextFold</c>。</summary>
	public ContextFoldSettings ContextFold { get; init; } = new();

	/// 偏好的传输方式：<c>auto</c> / <c>sse</c> / <c>websocket</c> / <c>websocket-cached</c>。
	/// 目前只有 Codex 的 responses 实现会读它（其它 provider 一律走 HTTP）。
	public string Transport { get; init; } = "auto";

	public CompactionSettings Compaction { get; init; } = new();

	public BranchSummarySettings BranchSummary { get; init; } = new();

	public RetryPolicy Retry { get; init; } = new();

	public CodemodeSettings Codemode { get; init; } = new();

	/// <summary>子代理的配额与默认值，对应 <c>settings.subagents</c>。</summary>
	public SubagentsSettings Subagents { get; init; } = new();

	/// <summary>目标模式的默认值，对应 <c>settings.goal</c>。</summary>
	public GoalSettings Goal { get; init; } = new();

	/// 工具调用安全门，对应 <c>settings.security</c>。默认 <c>off</c>，全部放行；
	/// 只从全局设置读取，见 <see cref="SecurityConfig.Load"/>。
	public SecurityConfig Security { get; init; } = SecurityConfig.Off;

	public bool EnableSkillCommands { get; init; } = true;

	public IReadOnlyList<PackageDeclaration> Packages { get; init; } = [];

	public IReadOnlyList<string> Skills { get; init; } = [];

	public IReadOnlyList<string> Prompts { get; init; } = [];

	public IReadOnlyList<string> Themes { get; init; } = [];

	public IReadOnlyList<string> Extensions { get; init; } = [];

	/// 当前生效的扩展过滤规则。加载时构建一次，避免每次判断都重新分配。
	public ExtensionRules ExtensionRules { get; init; } = ExtensionRules.Empty;

	/// 判断一个扩展路径是否启用。没有匹配规则时返回 <see langword="true"/>。
	public bool IsExtensionEnabled(string path) => ExtensionRules.IsEnabled(path);

	/// 判断一个内置扩展是否启用。
	public bool IsBuiltinExtensionEnabled(string name) => ExtensionRules.IsBuiltinEnabled(name);

	/// 项目信任的默认决策：<c>always</c>、<c>never</c> 或 <c>ask</c>。
	/// 默认 <c>ask</c>（与 pi 一致）：交互场景弹卡询问，RPC/print 等无 UI 场景按不受信处理。
	public string DefaultProjectTrust { get; init; } = "ask";

	public int? TimeoutMs { get; init; }

	public const int DefaultHttpIdleTimeoutMs = 300_000;

	/// 响应体空闲超时（毫秒），默认 300 秒；<c>0</c> 表示关闭。
	/// 连续这么久没有收到任何字节就让这一轮失败，交给自动重试。长流不受总时长限制。
	public int HttpIdleTimeoutMs { get; init; } = DefaultHttpIdleTimeoutMs;

	/// pi 的 <c>settings.httpProxy</c>：设置 <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c>。
	/// 只读全局设置：项目配置能把流量导到任意代理，等于让仓库劫持用户请求。
	public string? HttpProxy { get; init; }

	/// 本端口扩展键 <c>settings.httpProxyBypass</c>：合并进 <c>NO_PROXY</c> 的绕过列表。
	/// 与 <see cref="HttpProxy"/> 一样只读全局设置，项目配置不能改。
	public string? HttpProxyBypass { get; init; }

	/// 本端口扩展键 <c>settings.httpProxyDirect</c>：强制直连，忽略代理地址与系统代理环境变量。
	/// 与 <see cref="HttpProxy"/> 一样只读全局设置。
	public bool HttpProxyDirect { get; init; }

	public string? ShellPath { get; init; }

	public string? ShellCommandPrefix { get; init; }

	/// 命令退出后收掉整个容器，对应 <c>settings.shellKillContainerOnExit</c>。
	/// 默认关：命令留下的后台进程活过这次调用，与 pi 只杀超时/中断的 shell 一致；
	/// 打开后每次调用都是干净的进程边界，`dotnet build` 的 MSBuild 节点不会活过工具调用。
	public bool ShellKillContainerOnExit { get; init; }

	public string? SessionDir { get; init; }

	public string SessionShareDestination { get; init; } = "auto";

	/// 默认启用的工具名（可带前缀 <c>+</c> / <c>-</c>），对应 pi 的 <c>defaultTools</c>。
	/// 为空时使用 <see cref="DefaultToolNames"/>。
	public IReadOnlyList<string> DefaultTools { get; init; } = [];

	public bool DefaultToolsConfigured { get; init; }

	/// 未配置 <c>defaultTools</c> 时的默认工具集，与 pi 一致（<c>read</c>/<c>bash</c>/<c>edit</c>/<c>write</c>）。
	/// pi 默认关闭的 <c>grep</c>/<c>find</c>/<c>ls</c>、内置扩展 <c>codemode</c>/<c>tool_search</c>
	/// 以及 PiDeck 原生 <c>todo</c>/<c>ask_question</c> 需要 <c>--tools</c> 或 <c>defaultTools</c> 显式开启；
	/// MCP 的 deferred 工具由会话自动打开 <c>tool_search</c>。
	public static readonly string[] DefaultToolNames = ["read", "bash", "edit", "write"];

	/// <summary>默认工具集的不变集合，避免会话构造时反复建立哈希表。</summary>
	public static FrozenSet<string> DefaultToolNameSet { get; } = [with(StringComparer.Ordinal), .. DefaultToolNames];

	/// Desktop（PiDeck 兼容界面）的默认工具集：在 pi 默认集上保留界面依赖的
	/// <c>todo</c>/<c>ask_question</c> 与查找 MCP 工具用的 <c>tool_search</c>。
	/// CLI 不使用这一个，必须与 pi 的默认工具面保持一致。
	public static readonly string[] DesktopDefaultToolNames = [.. DefaultToolNames, "todo", "ask_question", "tool_search"];

	/// <summary>Desktop 默认工具集的不变集合。</summary>
	public static FrozenSet<string> DesktopDefaultToolNameSet { get; } = [with(StringComparer.Ordinal), .. DesktopDefaultToolNames];

	public static string GlobalPath(string? agentDir = null) =>
		Path.Combine(agentDir ?? SessionPaths.GetAgentDir(), "settings.json");

	public static string ProjectPath(string cwd) =>
		Path.Combine(Path.GetFullPath(cwd), SessionPaths.ConfigDirName, "settings.json");

	public static CodingAgentSettings Load(string cwd, string? agentDir = null, bool includeProject = true)
	{
		var resolvedAgentDir = agentDir ?? SessionPaths.GetAgentDir();
		var global = ReadFile(GlobalPath(resolvedAgentDir));
		// 不受信时只取全局设置，项目里的 .pi/settings.json 不参与。
		var project = includeProject ? ReadFile(ProjectPath(cwd)) : null;
		var merged = Merge(global, project);

		// extensions 的相对路径按声明作用域解析（pi 的 getBaseDirForScope）：用户级是 agentDir，
		// 项目级是 <cwd>/.pi。不能拿 cwd 当用户级路径的基准，不可信仓库里放个同名文件就能顶替全局扩展。
		var declared = project?.Extensions ?? global?.Extensions;
		var projectBaseDirectory = Path.GetDirectoryName(ProjectPath(cwd))!;
		var baseDirectory = project?.Extensions is not null
			? projectBaseDirectory
			: resolvedAgentDir;
		var globalFilters = ResolveExtensionFilters(global?.Extensions, resolvedAgentDir);
		var projectFilters = ResolveExtensionFilters(project?.Extensions, projectBaseDirectory);

		// 安全门只认全局设置，而且要读原始 JSON：档位表与会话覆盖都不是扁平字段。
		return merged with
		{
			Extensions = ResolveExtensionPaths(declared, baseDirectory),
			ExtensionRules = globalFilters.Count == 0 && projectFilters.Count == 0
				? ExtensionRules.Empty
				: new ExtensionRules(globalFilters, projectFilters),
			Security = SecurityConfig.Load(resolvedAgentDir),
		};
	}

	private static IReadOnlyList<string> ResolveExtensionPaths(IReadOnlyList<string>? paths, string baseDirectory)
	{
		if (paths is not { Count: > 0 })
		{
			return [];
		}

		var resolved = new List<string>(paths.Count);
		foreach (var raw in paths)
		{
			var value = raw.Trim();
			if (value.Length == 0 || ExtensionRules.IsRule(value))
			{
				continue;
			}

			// builtin: 是虚拟标识符，不是文件路径；原样交给扩展发现。
			if (value.StartsWith("builtin:", StringComparison.Ordinal))
			{
				resolved.Add(value);
				continue;
			}

			var expanded = UserPath.ExpandTilde(value);
			try
			{
				resolved.Add(Path.IsPathRooted(expanded)
					? Path.GetFullPath(expanded)
					: Path.GetFullPath(Path.Combine(baseDirectory, expanded)));
			}
			catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
			{
				// 坏路径原样保留：加载期报「不存在」，不让整个设置读取失败。
				resolved.Add(expanded);
			}
		}

		return resolved;
	}

	/// <c>+</c>/<c>-</c>/<c>!</c> 规则按声明层各自的基准目录展开成绝对路径；
	/// 显式路径只是来源声明，不参与过滤。
	private static IReadOnlyList<string> ResolveExtensionFilters(
		IReadOnlyList<string>? entries,
		string baseDirectory)
	{
		if (entries is not { Count: > 0 })
		{
			return [];
		}

		var filters = new List<string>(entries.Count);
		foreach (var raw in entries)
		{
			var value = raw.Trim();
			if (value.Length < 2 || value[0] is not ('+' or '-' or '!'))
			{
				continue;
			}

			var body = value[1..].Trim();
			if (body.Length == 0)
			{
				continue;
			}

			filters.Add(value[0] + (value[0] == '!'
				? ExtensionRules.ResolvePattern(body, baseDirectory)
				: ExtensionRules.ResolveExact(body, baseDirectory)));
		}

		return filters;
	}

	/// 只读**全局**设置里的 <c>httpProxy</c>。启动期就要把代理装进环境变量，而完整的
	/// <see cref="Load"/> 会连带读项目设置与安全门；这里只解析一次全局文件，省掉两次多余读取。
	public static string? GlobalHttpProxy(string? agentDir = null) =>
		NormalizeHttpProxy(ReadFile(GlobalPath(agentDir))?.HttpProxy);

	/// 只读**全局**设置里的 <c>httpProxyBypass</c>。绕过列表同样不能由项目层决定。
	public static string? GlobalHttpProxyBypass(string? agentDir = null) =>
		NormalizeHttpProxy(ReadFile(GlobalPath(agentDir))?.HttpProxyBypass);

	/// 只读**全局**设置里的 <c>httpProxyDirect</c>。强制直连不能由项目层开启。
	public static bool GlobalHttpProxyDirect(string? agentDir = null) =>
		ReadFile(GlobalPath(agentDir))?.HttpProxyDirect ?? false;

	/// <summary>一次读取全局 <c>settings.json</c>，返回代理相关的三个键；启动与设置页不必重复读盘。</summary>
	public static HttpProxySettingsSnapshot LoadHttpProxySettings(string? agentDir = null)
	{
		var file = ReadFile(GlobalPath(agentDir));
		return new HttpProxySettingsSnapshot
		{
			Proxy = NormalizeHttpProxy(file?.HttpProxy),
			Bypass = NormalizeHttpProxy(file?.HttpProxyBypass),
			Direct = file?.HttpProxyDirect ?? false,
		};
	}

	/// 只读**全局**设置里的 <c>defaultProjectTrust</c>。项目设置不能参与这个决策，
	/// 否则一个项目可以用自己的 settings.json 把自己标成可信。
	public static string GlobalDefaultProjectTrust(string? agentDir = null) =>
		ReadFile(GlobalPath(agentDir))?.DefaultProjectTrust ?? "ask";

	/// 把默认模型写进**全局**设置文件（<c>&lt;agentDir&gt;/settings.json</c>）。
	/// 只改 <c>defaultProvider</c> 与 <c>defaultModel</c> 两个键，其它字段（含本端口未建模的键）原样保留；
	/// 用户的配置文件不能被我们覆盖掉。
	public static void SetDefaultModel(string provider, string model, string? agentDir = null)
	{
		var path = GlobalPath(agentDir);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);

		var root = ReadExistingObject(path);
		root["defaultProvider"] = provider;
		root["defaultModel"] = model;

		File.WriteAllText(
			path,
			root.ToJsonString(WriteOptions));
	}

	/// 把某个模型的默认思考级别写进**全局**设置（<c>modelThinkingLevels</c>，键 <c>provider/modelId</c>）。
	/// pi 用同一张表在新建会话（<c>findInitialModel</c>）与切换模型时解析默认档位：桌面在用户点选档位时记账，
	/// 「本次的选择」就成了这个模型下一次的默认，不必再手改 settings.json。其它字段原样保留。
	public static void SetModelThinkingLevel(string provider, string model, string level, string? agentDir = null)
	{
		if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(level))
		{
			return;
		}

		var path = GlobalPath(agentDir);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);

		var root = ReadExistingObject(path);
		// 损坏的 modelThinkingLevels（不是对象）直接换掉：保留它只会让整张表失效。
		var levels = root["modelThinkingLevels"] as JsonObject ?? new JsonObject();
		levels[$"{provider.Trim()}/{model.Trim()}"] = level.Trim();
		root["modelThinkingLevels"] = levels;

		File.WriteAllText(
			path,
			root.ToJsonString(WriteOptions));
	}

	/// 读取 settings 里的 <c>npmCommand</c>（默认 <c>["npm"]</c>）。该键只在包管理时使用，
	/// 因此不进入建模的设置字段，避免保存时把用户没动过的值写回文件。
	public static IReadOnlyList<string> NpmCommand(string settingsPath)
	{
		var root = File.Exists(settingsPath) ? ReadExistingObject(settingsPath) : null;
		if (root?["npmCommand"] is not JsonArray array || array.Count == 0)
		{
			return ["npm"];
		}

		var command = new List<string>(array.Count);
		foreach (var node in array)
		{
			if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { Length: > 0 } text)
			{
				command.Add(text);
			}
		}

		return command.Count > 0 ? command : ["npm"];
	}

	/// 把包来源加入某份 settings 的 <c>packages</c> 数组。保留文件里其它键，写入是原子的；
	/// 已经声明过时返回 <c>false</c>（不重复追加）。
	public static bool AddPackage(string settingsPath, string source)
	{
		var root = ReadExistingObject(settingsPath);
		var existing = root["packages"] as JsonArray;
		if (existing is not null)
		{
			foreach (var node in existing)
			{
				if (PackageSourceOf(node) is { } declared &&
					string.Equals(declared, source, StringComparison.Ordinal))
				{
					return false;
				}
			}
		}

		var count = existing?.Count ?? 0;
		var items = new JsonNode?[count + 1];
		for (var index = 0; index < count; index++)
		{
			items[index] = existing![index]?.DeepClone();
		}

		items[count] = JsonValue.Create(source);
		root["packages"] = new JsonArray(items);
		WriteAtomically(settingsPath, root);
		return true;
	}

	public static bool RemovePackage(string settingsPath, string source)
	{
		if (!File.Exists(settingsPath))
		{
			return false;
		}

		var root = ReadExistingObject(settingsPath);
		if (root["packages"] is not JsonArray existing)
		{
			return false;
		}

		var kept = new List<JsonNode?>(existing.Count);
		var removed = false;
		foreach (var node in existing)
		{
			if (PackageSourceOf(node) is { } declared &&
				string.Equals(declared, source, StringComparison.Ordinal))
			{
				removed = true;
				continue;
			}

			kept.Add(node?.DeepClone());
		}

		if (!removed)
		{
			return false;
		}

		if (kept.Count == 0)
		{
			root.Remove("packages");
		}
		else
		{
			root["packages"] = new JsonArray([.. kept]);
		}

		WriteAtomically(settingsPath, root);
		return true;
	}

	private static void WriteAtomically(string path, JsonObject root)
	{
		var directory = Path.GetDirectoryName(path);
		if (directory is { Length: > 0 })
		{
			Directory.CreateDirectory(directory);
		}

		var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
		var json = root.ToJsonString(WriteOptions);

		try
		{
			File.WriteAllText(temporary, json);
			if (!OperatingSystem.IsWindows())
			{
				File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
			}

			File.Move(temporary, path, overwrite: true);
		}
		finally
		{
			// 失败时不要留下 .tmp 垃圾；成功时 Move 已经把它搬走了。
			if (File.Exists(temporary))
			{
				try
				{
					File.Delete(temporary);
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
				{
					// 清理失败不影响主流程的错误上报。
				}
			}
		}
	}

	/// 把设置写入项目文件。**保留文件里本端口未建模的键**（例如 <c>$schema</c> 与上游新增项），
	/// 只覆盖认识的字段，否则一次保存就会抹掉用户的其它配置。
	public static void SaveProject(string cwd, CodingAgentSettings settings)
	{
		var path = ProjectPath(cwd);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);

		var root = ReadExistingObject(path);
		// 加载后的 Extensions 是**按作用域解析过的绝对路径**（用户级根在 ~/.pi/agent）：
		// 原样写进项目的 .pi/settings.json 等于把 home 路径提交进仓库，还会让用户级声明失效。
		MergeInto(root, ToFile(settings) with { Extensions = null });

		File.WriteAllText(
			path,
			root.ToJsonString(WriteOptionsIgnoreNull));
	}

	private static JsonObject ReadExistingObject(string path)
	{
		if (!File.Exists(path))
		{
			return new JsonObject();
		}

		try
		{
			return JsonNode.Parse(PiJson.StripBom(File.ReadAllText(path))) as JsonObject ?? new JsonObject();
		}
		catch (Exception ex) when (ex is JsonException or IOException)
		{
			// 文件坏了就以它为基础重建，不让整个操作失败。
			return new JsonObject();
		}
	}

	private static void MergeInto(JsonObject root, SettingsFile file)
	{
		Write(root, "defaultProvider", file.DefaultProvider);
		Write(root, "defaultModel", file.DefaultModel);
		Write(root, "defaultThinkingLevel", file.DefaultThinkingLevel);
		Write(root, "modelThinkingLevels", file.ModelThinkingLevels);
		Write(root, "enabledModels", file.EnabledModels);
		Write(root, "steeringMode", file.SteeringMode);
		Write(root, "followUpMode", file.FollowUpMode);
		Write(root, "cacheWarming", file.CacheWarming);
		// 旧键在读取时迁移到 notices.*；保存时删掉，避免两边各写一份。
		root.Remove("showCacheMissNotices");
		if (file.Notices is { } notices)
		{
			var section = root["notices"] as JsonObject ?? new JsonObject();
			section["cacheMisses"] = notices.CacheMisses;
			section["cacheWarming"] = notices.CacheWarming;
			section["compactionCosts"] = notices.CompactionCosts;
			section["reasoningDrops"] = notices.ReasoningDrops;
			root["notices"] = section;
		}
		if (file.ThinkingBudgets is { Count: > 0 } thinkingBudgets)
		{
			var levels = new JsonObject();
			foreach (var (level, tokens) in thinkingBudgets)
			{
				levels[level] = tokens;
			}

			root["thinkingBudgets"] = levels;
		}

		if (file.Images is { } imageSettings && (imageSettings.AutoResize is not null || imageSettings.BlockImages is not null || imageSettings.MaxRequestBytes is not null))
		{
			var images = root["images"] as JsonObject ?? [];
			SetBool(images, "autoResize", imageSettings.AutoResize);
			SetBool(images, "blockImages", imageSettings.BlockImages);
			SetOrClear(images, "maxRequestBytes", imageSettings.MaxRequestBytes is { } maxRequestBytes ? JsonValue.Create(maxRequestBytes) : null);
			root["images"] = images;
		}
		else if (root["images"] is JsonObject images)
		{
			// 只移除本端口建模的键，图片主题等上游键保持不动。
			images.Remove("autoResize");
			images.Remove("blockImages");
			if (images.Count == 0)
			{
				root.Remove("images");
			}
		}

		// browser 整块按写侧形状落盘：没配的键删掉，未建模的键（上游新增项）保持不动。
		if (root["browser"] is not JsonObject browser)
		{
			browser = [];
		}

		SetOrClear(browser, "executablePath", NullIfBlank(file.Browser?.ExecutablePath) is { } executablePath ? JsonValue.Create(executablePath) : null);
		SetOrClear(browser, "userDataDir", NullIfBlank(file.Browser?.UserDataDir) is { } userDataDir ? JsonValue.Create(userDataDir) : null);
		SetOrClear(browser, "headless", file.Browser?.Headless is { } headless ? JsonValue.Create(headless) : null);
		SetOrClear(browser, "viewportWidth", file.Browser?.ViewportWidth is { } viewportWidth ? JsonValue.Create(viewportWidth) : null);
		SetOrClear(browser, "viewportHeight", file.Browser?.ViewportHeight is { } viewportHeight ? JsonValue.Create(viewportHeight) : null);
		SetOrClear(browser, "maxSnapshotElements", file.Browser?.MaxSnapshotElements is { } maxSnapshotElements ? JsonValue.Create(maxSnapshotElements) : null);
		SetOrClear(browser, "maxSnapshotChars", file.Browser?.MaxSnapshotChars is { } maxSnapshotChars ? JsonValue.Create(maxSnapshotChars) : null);
		SetOrClear(browser, "maxNameChars", file.Browser?.MaxNameChars is { } maxNameChars ? JsonValue.Create(maxNameChars) : null);
		SetOrClear(browser, "navigateTimeoutMs", file.Browser?.NavigateTimeoutMs is { } navigateTimeoutMs ? JsonValue.Create(navigateTimeoutMs) : null);
		SetOrClear(browser, "actionTimeoutMs", file.Browser?.ActionTimeoutMs is { } actionTimeoutMs ? JsonValue.Create(actionTimeoutMs) : null);
		SetOrClear(browser, "screenshotQuality", file.Browser?.ScreenshotQuality is { } screenshotQuality ? JsonValue.Create(screenshotQuality) : null);
		SetOrClear(browser, "screenshotMaxPngBytes", file.Browser?.ScreenshotMaxPngBytes is { } screenshotMaxPngBytes ? JsonValue.Create(screenshotMaxPngBytes) : null);
		SetOrClear(browser, "launchTimeoutMs", file.Browser?.LaunchTimeoutMs is { } launchTimeoutMs ? JsonValue.Create(launchTimeoutMs) : null);
		// computer 同样按写侧形状落盘：没配的键删掉，未建模的键保持不动。
		if (root["computer"] is not JsonObject computer)
		{
			computer = [];
		}

		SetOrClear(computer, "maxLongEdge", file.Computer?.MaxLongEdge is { } maxLongEdge ? JsonValue.Create(maxLongEdge) : null);
		SetOrClear(computer, "settleMs", file.Computer?.SettleMs is { } settleMs ? JsonValue.Create(settleMs) : null);
		SetOrClear(computer, "screenshotMaxPngBytes", file.Computer?.ScreenshotMaxPngBytes is { } computerMaxPngBytes ? JsonValue.Create(computerMaxPngBytes) : null);
		SetOrClear(computer, "screenshotQuality", file.Computer?.ScreenshotQuality is { } computerQuality ? JsonValue.Create(computerQuality) : null);
		SetOrClear(computer, "actionTimeoutMs", file.Computer?.ActionTimeoutMs is { } computerActionTimeoutMs ? JsonValue.Create(computerActionTimeoutMs) : null);
		SetOrClear(computer, "treeMaxNodes", file.Computer?.TreeMaxNodes is { } treeMaxNodes ? JsonValue.Create(treeMaxNodes) : null);
		SetOrClear(computer, "treeMaxDepth", file.Computer?.TreeMaxDepth is { } treeMaxDepth ? JsonValue.Create(treeMaxDepth) : null);
		SetOrClear(computer, "treePerAppNodes", file.Computer?.TreePerAppNodes is { } treePerAppNodes ? JsonValue.Create(treePerAppNodes) : null);
		SetOrClear(computer, "treeMaxChars", file.Computer?.TreeMaxChars is { } treeMaxChars ? JsonValue.Create(treeMaxChars) : null);
		SetOrClear(computer, "treeBudgetMs", file.Computer?.TreeBudgetMs is { } treeBudgetMs ? JsonValue.Create(treeBudgetMs) : null);

		if (browser.Count == 0)
		{
			root.Remove("browser");
		}
		else
		{
			root["browser"] = browser;
		}

		Write(root, "transport", file.Transport);
		if (file.SteeringMode is not null)
		{
			// 写入新键后旧键没有存在意义；留着会让下一次合并看到两份互相矛盾的档位。
			root.Remove("queueMode");
		}

		if (file.Transport is not null)
		{
			root.Remove("websockets");
		}
		Write(root, "enableSkillCommands", file.EnableSkillCommands);
		Write(root, "defaultProjectTrust", file.DefaultProjectTrust);
		Write(root, "timeoutMs", file.TimeoutMs);
		WriteTimeout(root, "httpIdleTimeoutMs", file.HttpIdleTimeoutMs);
		// 关着不写：null 表示不改这个键，配置文件里不留一份「本端口认为的默认值」。
		Write(root, "shellKillContainerOnExit", file.ShellKillContainerOnExit);
		WritePackages(root, file.Packages);
		Write(root, "skills", file.Skills);
		Write(root, "prompts", file.Prompts);
		Write(root, "themes", file.Themes);
		Write(root, "extensions", file.Extensions);

		if (file.Compaction is { } compaction)
		{
			var target = root["compaction"] as JsonObject ?? new JsonObject();
			Write(target, "enabled", compaction.Enabled);
			Write(target, "reserveTokens", compaction.ReserveTokens);
			Write(target, "keepRecentTokens", compaction.KeepRecentTokens);
			if (compaction.ModelOverrides is { Count: > 0 } overrides)
			{
				var nodes = new JsonObject();
				foreach (var (modelId, value) in overrides)
				{
					var node = new JsonObject();
					Write(node, "reserveTokens", value.ReserveTokens);
					Write(node, "keepRecentTokens", value.KeepRecentTokens);
					nodes[modelId] = node;
				}

				target["modelOverrides"] = nodes;
			}

			root["compaction"] = target;
		}

		if (file.BranchSummary is { } branchSummary)
		{
			var target = root["branchSummary"] as JsonObject ?? new JsonObject();
			Write(target, "reserveTokens", branchSummary.ReserveTokens);
			Write(target, "skipPrompt", branchSummary.SkipPrompt);
			root["branchSummary"] = target;
		}

		if (file.Retry is { } retry)
		{
			// 只写本端口建模的子键，retry.provider 之类的上游键保持不动。
			var target = root["retry"] as JsonObject ?? new JsonObject();
			Write(target, "enabled", retry.Enabled);
			Write(target, "maxRetries", retry.MaxRetries);
			Write(target, "baseDelayMs", retry.BaseDelayMs);
			Write(target, "maxAgentDelayMs", retry.MaxAgentDelayMs);

			if (retry.Provider is { } provider)
			{
				var providerTarget = target["provider"] as JsonObject ?? new JsonObject();
				Write(providerTarget, "timeoutMs", provider.TimeoutMs);
				Write(providerTarget, "maxRetries", provider.MaxRetries);
				Write(providerTarget, "maxRetryDelayMs", provider.MaxRetryDelayMs);
				target["provider"] = providerTarget;
			}

			root["retry"] = target;
		}

		if (file.Codemode is { } codemode)
		{
			var target = root["codemode"] as JsonObject ?? new JsonObject();
			Write(target, "mode", codemode.Mode);
			Write(target, "inlineBudget", codemode.InlineBudget);
			Write(target, "autoEnable", codemode.AutoEnable);
			root["codemode"] = target;
		}

		if (file.Subagents is { } subagents)
		{
			var target = root["subagents"] as JsonObject ?? new JsonObject();
			Write(target, "maxActive", subagents.MaxActive);
			Write(target, "maxSpawns", subagents.MaxSpawns);
			Write(target, "maxWriters", subagents.MaxWriters);
			Write(target, "runTimeoutMinutes", subagents.RunTimeoutMinutes);
			Write(target, "maxTokens", subagents.MaxTokens);
			Write(target, "verifyTimeoutSeconds", subagents.VerifyTimeoutSeconds);
			Write(target, "openTabs", subagents.OpenTabs);
			Write(target, "team", subagents.Team);
			root["subagents"] = target;
		}

		if (file.Goal is { } goal)
		{
			var target = root["goal"] as JsonObject ?? new JsonObject();
			Write(target, "maxRounds", goal.MaxRounds);
			Write(target, "maxTokens", goal.MaxTokens);
			root["goal"] = target;
		}
	}

	// 用具体类型的重载写值：泛型的 JsonValue.Create<T> 在 AOT 下需要运行时代码生成。
	private static void Write(JsonObject root, string name, string? value)
	{
		if (value is not null)
		{
			root[name] = JsonValue.Create(value);
		}
	}

	private static void Write(JsonObject root, string name, bool? value)
	{
		if (value is not null)
		{
			root[name] = JsonValue.Create(value.Value);
		}
	}

	/// 写入或移除一个布尔键：null 表示「本端口不改这个键」，文件里已有的值保持不动。
	private static void SetBool(JsonObject node, string name, bool? value)
	{
		if (value is bool flag)
		{
			node[name] = JsonValue.Create(flag);
		}
		else
		{
			node.Remove(name);
		}
	}

	private static void Write(JsonObject root, string name, IReadOnlyDictionary<string, string>? values)
	{
		if (values is null)
		{
			return;
		}

		var node = new JsonObject();
		foreach (var (key, value) in values)
		{
			node[key] = value;
		}

		root[name] = node;
	}

	private static void SetOrClear(JsonObject section, string name, JsonNode? value)
	{
		if (value is null)
		{
			section.Remove(name);
		}
		else
		{
			section[name] = value;
		}
	}

	private static void Write(JsonObject root, string name, int? value)
	{
		if (value is not null)
		{
			root[name] = JsonValue.Create(value.Value);
		}
	}

	/// 空字符串与空白串都当作「没配置」：设置页里清空输入框就该回到自动探测。
	private static string? NullIfBlank(string? value) =>
		string.IsNullOrWhiteSpace(value) ? null : value.Trim();

	/// 数字配置的读侧：非正数当没配，越界夹到范围内。
	/// 设置页写入前已经校验过，这里兜住手改配置文件的情况——一个手误不该让工具卡死或吐出一次几十万 token 的快照。
	private static int Clamp(int? project, int? global, int fallback, int min, int max) =>
		Math.Clamp(Positive(project) ?? Positive(global) ?? fallback, min, max);

	private static int? Positive(int? value) => value is > 0 ? value : null;

	/// 写侧只保留偏离默认的键；全部等于默认时返回 <see langword="null"/>，整个 browser 块都不写。
	public static BrowserFile? ToBrowserFile(BrowserSettings settings)
	{
		var file = new BrowserFile
		{
			ExecutablePath = NullIfBlank(settings.ExecutablePath),
			UserDataDir = NullIfBlank(settings.UserDataDir),
			Headless = settings.Headless ? null : false,
			ViewportWidth = Diff(settings.ViewportWidth, BrowserSettings.DefaultViewportWidth),
			ViewportHeight = Diff(settings.ViewportHeight, BrowserSettings.DefaultViewportHeight),
			MaxSnapshotElements = Diff(settings.MaxSnapshotElements, BrowserSettings.DefaultMaxSnapshotElements),
			MaxSnapshotChars = Diff(settings.MaxSnapshotChars, BrowserSettings.DefaultMaxSnapshotChars),
			MaxNameChars = Diff(settings.MaxNameChars, BrowserSettings.DefaultMaxNameChars),
			NavigateTimeoutMs = Diff(settings.NavigateTimeoutMs, BrowserSettings.DefaultNavigateTimeoutMs),
			ActionTimeoutMs = Diff(settings.ActionTimeoutMs, BrowserSettings.DefaultActionTimeoutMs),
			ScreenshotQuality = Diff(settings.ScreenshotQuality, BrowserSettings.DefaultScreenshotQuality),
			ScreenshotMaxPngBytes = Diff(settings.ScreenshotMaxPngBytes, BrowserSettings.DefaultScreenshotMaxPngBytes),
			LaunchTimeoutMs = Diff(settings.LaunchTimeoutMs, BrowserSettings.DefaultLaunchTimeoutMs),
			IsolatedSessions = settings.IsolatedSessions ? true : null,
		};

		return file == new BrowserFile() ? null : file;
	}

	/// 写侧只保留偏离默认的键；全部等于默认时返回 <see langword="null"/>，整个 computer 块都不写。
	public static ComputerFile? ToComputerFile(ComputerSettings settings)
	{
		var file = new ComputerFile
		{
			MaxLongEdge = Diff(settings.MaxLongEdge, ComputerSettings.DefaultMaxLongEdge),
			SettleMs = Diff(settings.SettleMs, ComputerSettings.DefaultSettleMs),
			ScreenshotMaxPngBytes = Diff(settings.ScreenshotMaxPngBytes, ComputerSettings.DefaultScreenshotMaxPngBytes),
			ScreenshotQuality = Diff(settings.ScreenshotQuality, ComputerSettings.DefaultScreenshotQuality),
			ActionTimeoutMs = Diff(settings.ActionTimeoutMs, ComputerSettings.DefaultActionTimeoutMs),
			TreeMaxNodes = Diff(settings.TreeMaxNodes, ComputerSettings.DefaultTreeMaxNodes),
			TreeMaxDepth = Diff(settings.TreeMaxDepth, ComputerSettings.DefaultTreeMaxDepth),
			TreePerAppNodes = Diff(settings.TreePerAppNodes, ComputerSettings.DefaultTreePerAppNodes),
			TreeMaxChars = Diff(settings.TreeMaxChars, ComputerSettings.DefaultTreeMaxChars),
			TreeBudgetMs = Diff(settings.TreeBudgetMs, ComputerSettings.DefaultTreeBudgetMs),
		};

		return file == new ComputerFile() ? null : file;
	}

	private static int? Diff(int value, int fallback) => value == fallback ? null : value;

	private static void Write(JsonObject root, string name, List<string>? values)
	{
		if (values is null)
		{
			return;
		}

		// 用数组构造器，不用 JsonArray.Add<T>：泛型 Add 在 AOT 下会触发 IL2026/IL3050。
		var nodes = new JsonNode?[values.Count];
		for (var index = 0; index < values.Count; index++)
		{
			nodes[index] = JsonValue.Create(values[index]);
		}

		root[name] = new JsonArray(nodes);
	}

	private static int NormalizeIdleTimeout(int value) => value < 0 ? 300_000 : value;

	private static string NormalizeTransport(string? value) => value?.Trim().ToLowerInvariant() switch
	{
		"sse" => "sse",
		"websocket" => "websocket",
		"websocket-cached" => "websocket-cached",
		_ => "auto",
	};

	private static string? NormalizeHttpProxy(string? value) =>
		string.IsNullOrWhiteSpace(value) ? null : value.Trim();

	private static void WriteTimeout(JsonObject root, string name, int? value)
	{
		if (value is not { } timeout)
		{
			return;
		}

		// 0 按 pi 的写法落成 "disabled"：数字 0 在 pi 的 schema 里是合法值（等于关闭），
		// 但 "disabled" 更直白，且两边解析结果一致。
		root[name] = timeout == 0 ? JsonValue.Create("disabled") : JsonValue.Create(timeout);
	}

	internal static SettingsFile? ReadFile(string path)
	{
		if (!File.Exists(path))
		{
			return null;
		}

		try
		{
			return Normalize(JsonSerializer.Deserialize(PiJson.StripBom(File.ReadAllText(path)), CodingAgentJsonContext.Default.SettingsFile));
		}
		catch (JsonException)
		{
			return null;
		}
		catch (IOException)
		{
			return null;
		}
	}

	/// 旧版设置键在内存里迁移到当前形状（pi 的 <c>SettingsManager.migrateSettings</c> 同义）：
	/// <c>queueMode</c> → <c>steeringMode</c>、<c>websockets</c> → <c>transport</c>、
	/// <c>retry.maxDelayMs</c> → <c>retry.provider.maxRetryDelayMs</c>。
	/// 只在加载时改内存，不主动重写文件；下一次保存会自然写成新形状。
	internal static SettingsFile? Normalize(SettingsFile? file)
	{
		if (file is null)
		{
			return null;
		}

		var steering = file.SteeringMode ?? file.QueueMode;
		var transport = file.Transport ?? (file.WebSockets is { } websockets ? (websockets ? "websocket" : "sse") : null);

		var retry = file.Retry;
		if (retry is not null && retry.MaxDelayMs is { } legacyDelay && retry.Provider?.MaxRetryDelayMs is null)
		{
			retry = retry with
			{
				MaxDelayMs = null,
				Provider = (retry.Provider ?? new RetryProviderFile()) with { MaxRetryDelayMs = legacyDelay },
			};
		}

		return file with
		{
			SteeringMode = steering,
			Transport = transport,
			QueueMode = null,
			WebSockets = null,
			Retry = retry,
		};
	}

	private static ContextFoldSettings MergeContextFold(ContextFoldFile? global, ContextFoldFile? project)
	{
		var defaults = new ContextFoldSettings();
		return new ContextFoldSettings
		{
			TiersEnabled = project?.TiersEnabled ?? global?.TiersEnabled ?? defaults.TiersEnabled,
			BlockOpsEnabled = project?.BlockOpsEnabled ?? global?.BlockOpsEnabled ?? defaults.BlockOpsEnabled,
			LeanPrompts = project?.LeanPrompts ?? global?.LeanPrompts ?? defaults.LeanPrompts,
			Tier2Trigger = project?.Tier2Trigger ?? global?.Tier2Trigger ?? defaults.Tier2Trigger,
			Tier3Trigger = project?.Tier3Trigger ?? global?.Tier3Trigger ?? defaults.Tier3Trigger,
			Tier2GrowthMultiplier = project?.Tier2GrowthMultiplier ?? global?.Tier2GrowthMultiplier ?? defaults.Tier2GrowthMultiplier,
			PreserveRecentMessages = project?.PreserveRecentMessages ?? global?.PreserveRecentMessages ?? defaults.PreserveRecentMessages,
			PreserveRecentTokens = project?.PreserveRecentTokens ?? global?.PreserveRecentTokens ?? defaults.PreserveRecentTokens,
			MinCompressRange = project?.MinCompressRange ?? global?.MinCompressRange ?? defaults.MinCompressRange,
			MaxSummaryLength = project?.MaxSummaryLength ?? global?.MaxSummaryLength ?? defaults.MaxSummaryLength,
			MinSummaryLength = project?.MinSummaryLength ?? global?.MinSummaryLength ?? defaults.MinSummaryLength,
			GrowthFloor = project?.GrowthFloor ?? global?.GrowthFloor ?? defaults.GrowthFloor,
			GrowthCap = project?.GrowthCap ?? global?.GrowthCap ?? defaults.GrowthCap,
			MinGrowthFloor = project?.MinGrowthFloor ?? global?.MinGrowthFloor ?? defaults.MinGrowthFloor,
			GrowthRatio = project?.GrowthRatio ?? global?.GrowthRatio ?? defaults.GrowthRatio,
			MinGrowthRatio = project?.MinGrowthRatio ?? global?.MinGrowthRatio ?? defaults.MinGrowthRatio,
			MinContextLimitPct = project?.MinContextLimitPct ?? global?.MinContextLimitPct ?? defaults.MinContextLimitPct,
			MaxContextLimitPct = project?.MaxContextLimitPct ?? global?.MaxContextLimitPct ?? defaults.MaxContextLimitPct,
			EmergencyThresholdPct = project?.EmergencyThresholdPct ?? global?.EmergencyThresholdPct ?? defaults.EmergencyThresholdPct,
			TruncateThreshold = project?.TruncateThreshold ?? global?.TruncateThreshold ?? defaults.TruncateThreshold,
			PromotionThreshold = project?.PromotionThreshold ?? global?.PromotionThreshold ?? defaults.PromotionThreshold,
			PreserveAnchorMessages = project?.PreserveAnchorMessages ?? global?.PreserveAnchorMessages ?? defaults.PreserveAnchorMessages,
			PreserveAnchorTokens = project?.PreserveAnchorTokens ?? global?.PreserveAnchorTokens ?? defaults.PreserveAnchorTokens,
			AuditConstraints = project?.AuditConstraints ?? global?.AuditConstraints ?? defaults.AuditConstraints,
			CcrEnabled = project?.CcrEnabled ?? global?.CcrEnabled ?? defaults.CcrEnabled,
			CcrMinToolTokens = project?.CcrMinToolTokens ?? global?.CcrMinToolTokens ?? defaults.CcrMinToolTokens,
			CcrMaxHeadChars = project?.CcrMaxHeadChars ?? global?.CcrMaxHeadChars ?? defaults.CcrMaxHeadChars,
			DeterministicFoldEnabled = project?.DeterministicFoldEnabled ?? global?.DeterministicFoldEnabled ?? defaults.DeterministicFoldEnabled,
			DeterministicFoldMinToolTokens = project?.DeterministicFoldMinToolTokens ?? global?.DeterministicFoldMinToolTokens ?? defaults.DeterministicFoldMinToolTokens,
			ProtectedTools = project?.ProtectedTools is { } projectTools
				? [.. projectTools]
				: global?.ProtectedTools is { } globalTools ? [.. globalTools] : defaults.ProtectedTools,
			ProtectedLatestTools = project?.ProtectedLatestTools is { } projectLatest
				? [.. projectLatest]
				: global?.ProtectedLatestTools is { } globalLatest ? [.. globalLatest] : defaults.ProtectedLatestTools,
			NeverPreserveRecentTools = project?.NeverPreserveRecentTools is { } projectNever
				? [.. projectNever]
				: global?.NeverPreserveRecentTools is { } globalNever ? [.. globalNever] : defaults.NeverPreserveRecentTools,
			PreserveRecentTools = project?.PreserveRecentTools is { } projectPreserve
				? [.. projectPreserve]
				: global?.PreserveRecentTools is { } globalPreserve ? [.. globalPreserve] : defaults.PreserveRecentTools,
			ModelOverrides = MergeContextFoldOverrides(global?.ModelOverrides, project?.ModelOverrides),
		};
	}

	private static IReadOnlyDictionary<string, ContextFoldModelOverride> MergeContextFoldOverrides(
		Dictionary<string, ContextFoldModelOverrideFile>? global,
		Dictionary<string, ContextFoldModelOverrideFile>? project)
	{
		var result = new Dictionary<string, ContextFoldModelOverride>(StringComparer.Ordinal);
		foreach (var source in new[] { global, project })
		{
			if (source is null)
			{
				continue;
			}

			foreach (var (modelId, value) in source)
			{
				result.TryGetValue(modelId, out var existing);
				result[modelId] = new ContextFoldModelOverride
				{
					TiersEnabled = value.TiersEnabled ?? existing?.TiersEnabled,
					BlockOpsEnabled = value.BlockOpsEnabled ?? existing?.BlockOpsEnabled,
					LeanPrompts = value.LeanPrompts ?? existing?.LeanPrompts,
					Tier2Trigger = value.Tier2Trigger ?? existing?.Tier2Trigger,
					Tier3Trigger = value.Tier3Trigger ?? existing?.Tier3Trigger,
					Tier2GrowthMultiplier = value.Tier2GrowthMultiplier ?? existing?.Tier2GrowthMultiplier,
					PreserveRecentMessages = value.PreserveRecentMessages ?? existing?.PreserveRecentMessages,
					PreserveRecentTokens = value.PreserveRecentTokens ?? existing?.PreserveRecentTokens,
					MinCompressRange = value.MinCompressRange ?? existing?.MinCompressRange,
					MaxSummaryLength = value.MaxSummaryLength ?? existing?.MaxSummaryLength,
					MinSummaryLength = value.MinSummaryLength ?? existing?.MinSummaryLength,
					GrowthFloor = value.GrowthFloor ?? existing?.GrowthFloor,
					GrowthCap = value.GrowthCap ?? existing?.GrowthCap,
					MinGrowthFloor = value.MinGrowthFloor ?? existing?.MinGrowthFloor,
					GrowthRatio = value.GrowthRatio ?? existing?.GrowthRatio,
					MinGrowthRatio = value.MinGrowthRatio ?? existing?.MinGrowthRatio,
					MinContextLimitPct = value.MinContextLimitPct ?? existing?.MinContextLimitPct,
					MaxContextLimitPct = value.MaxContextLimitPct ?? existing?.MaxContextLimitPct,
					EmergencyThresholdPct = value.EmergencyThresholdPct ?? existing?.EmergencyThresholdPct,
					TruncateThreshold = value.TruncateThreshold ?? existing?.TruncateThreshold,
					PromotionThreshold = value.PromotionThreshold ?? existing?.PromotionThreshold,
					PreserveAnchorMessages = value.PreserveAnchorMessages ?? existing?.PreserveAnchorMessages,
					PreserveAnchorTokens = value.PreserveAnchorTokens ?? existing?.PreserveAnchorTokens,
					AuditConstraints = value.AuditConstraints ?? existing?.AuditConstraints,
					CcrEnabled = value.CcrEnabled ?? existing?.CcrEnabled,
					CcrMinToolTokens = value.CcrMinToolTokens ?? existing?.CcrMinToolTokens,
					CcrMaxHeadChars = value.CcrMaxHeadChars ?? existing?.CcrMaxHeadChars,
					DeterministicFoldEnabled = value.DeterministicFoldEnabled ?? existing?.DeterministicFoldEnabled,
					DeterministicFoldMinToolTokens = value.DeterministicFoldMinToolTokens ?? existing?.DeterministicFoldMinToolTokens,
					ProtectedTools = value.ProtectedTools is { } protectedTools ? [.. protectedTools] : existing?.ProtectedTools,
					ProtectedLatestTools = value.ProtectedLatestTools is { } protectedLatest ? [.. protectedLatest] : existing?.ProtectedLatestTools,
					NeverPreserveRecentTools = value.NeverPreserveRecentTools is { } neverPreserve ? [.. neverPreserve] : existing?.NeverPreserveRecentTools,
					PreserveRecentTools = value.PreserveRecentTools is { } preserveRecent ? [.. preserveRecent] : existing?.PreserveRecentTools,
				};
			}
		}

		return result;
	}

	private static NoticeSettings MergeNotices(SettingsFile? global, SettingsFile? project) => new()
	{
		CacheMisses = NoticeValue(global, project, static notices => notices.CacheMisses),
		CacheWarming = NoticeValue(global, project, static notices => notices.CacheWarming),
		CompactionCosts = NoticeValue(global, project, static notices => notices.CompactionCosts),
		ReasoningDrops = NoticeValue(global, project, static notices => notices.ReasoningDrops),
	};

	/// 每个文件先看 notices.<key>，再看旧 showCacheMissNotices；项目层覆盖全局层。
	/// 这样项目里显式关闭（旧键 false）能压过全局的新键 true，和 pi 的逐文件迁移一致。
	private static bool NoticeValue(SettingsFile? global, SettingsFile? project, Func<NoticesFile, bool?> read) =>
		(project?.Notices is { } projectNotices ? read(projectNotices) : null) ??
		project?.ShowCacheMissNotices ??
		(global?.Notices is { } globalNotices ? read(globalNotices) : null) ??
		global?.ShowCacheMissNotices ??
		false;

	internal static CodingAgentSettings Merge(SettingsFile? global, SettingsFile? project) => new()
	{
		DefaultProvider = project?.DefaultProvider ?? global?.DefaultProvider,
		DefaultModel = project?.DefaultModel ?? global?.DefaultModel,
		DefaultThinkingLevel = project?.DefaultThinkingLevel ?? global?.DefaultThinkingLevel,
		ModelThinkingLevels = MergeDictionary(global?.ModelThinkingLevels, project?.ModelThinkingLevels),
		EnabledModels = project?.EnabledModels is { Count: > 0 } projectEnabled
			? [.. projectEnabled]
			: global?.EnabledModels is { Count: > 0 } globalEnabled ? [.. globalEnabled] : [],
		SteeringMode = project?.SteeringMode ?? global?.SteeringMode ?? "one-at-a-time",
		FollowUpMode = project?.FollowUpMode ?? global?.FollowUpMode ?? "one-at-a-time",
		CacheWarming = project?.CacheWarming ?? global?.CacheWarming ?? "idle",
		Notices = MergeNotices(global, project),
		ThinkingBudgets = MergeIntDictionary(global?.ThinkingBudgets, project?.ThinkingBudgets),
		Images = new ImagesSettings
		{
			AutoResize = project?.Images?.AutoResize ?? global?.Images?.AutoResize ?? true,
			BlockImages = project?.Images?.BlockImages ?? global?.Images?.BlockImages ?? false,
			MaxRequestBytes = Clamp(project?.Images?.MaxRequestBytes, global?.Images?.MaxRequestBytes, ImagesSettings.DefaultMaxRequestBytes, ImagesSettings.MinMaxRequestBytes, ImagesSettings.MaxMaxRequestBytes),
		},
		ContextFold = MergeContextFold(global?.ContextFold, project?.ContextFold),
		// 每个键都按「项目 > 全局 > 默认」取值；越界的数字夹到范围内，
		// 非正数当没配。设置页写进来的值已经校验过，这里兜住手改配置文件的情况。
		Browser = new BrowserSettings
		{
			ExecutablePath = NullIfBlank(project?.Browser?.ExecutablePath) ?? NullIfBlank(global?.Browser?.ExecutablePath),
			UserDataDir = NullIfBlank(project?.Browser?.UserDataDir) ?? NullIfBlank(global?.Browser?.UserDataDir),
			Headless = project?.Browser?.Headless ?? global?.Browser?.Headless ?? true,
			ViewportWidth = Clamp(project?.Browser?.ViewportWidth, global?.Browser?.ViewportWidth, BrowserSettings.DefaultViewportWidth, BrowserSettings.MinViewportWidth, BrowserSettings.MaxViewportWidth),
			ViewportHeight = Clamp(project?.Browser?.ViewportHeight, global?.Browser?.ViewportHeight, BrowserSettings.DefaultViewportHeight, BrowserSettings.MinViewportHeight, BrowserSettings.MaxViewportHeight),
			MaxSnapshotElements = Clamp(project?.Browser?.MaxSnapshotElements, global?.Browser?.MaxSnapshotElements, BrowserSettings.DefaultMaxSnapshotElements, BrowserSettings.MinMaxSnapshotElements, BrowserSettings.MaxMaxSnapshotElements),
			MaxSnapshotChars = Clamp(project?.Browser?.MaxSnapshotChars, global?.Browser?.MaxSnapshotChars, BrowserSettings.DefaultMaxSnapshotChars, BrowserSettings.MinMaxSnapshotChars, BrowserSettings.MaxMaxSnapshotChars),
			MaxNameChars = Clamp(project?.Browser?.MaxNameChars, global?.Browser?.MaxNameChars, BrowserSettings.DefaultMaxNameChars, BrowserSettings.MinMaxNameChars, BrowserSettings.MaxMaxNameChars),
			NavigateTimeoutMs = Clamp(project?.Browser?.NavigateTimeoutMs, global?.Browser?.NavigateTimeoutMs, BrowserSettings.DefaultNavigateTimeoutMs, BrowserSettings.MinNavigateTimeoutMs, BrowserSettings.MaxNavigateTimeoutMs),
			ActionTimeoutMs = Clamp(project?.Browser?.ActionTimeoutMs, global?.Browser?.ActionTimeoutMs, BrowserSettings.DefaultActionTimeoutMs, BrowserSettings.MinActionTimeoutMs, BrowserSettings.MaxActionTimeoutMs),
			ScreenshotQuality = Clamp(project?.Browser?.ScreenshotQuality, global?.Browser?.ScreenshotQuality, BrowserSettings.DefaultScreenshotQuality, BrowserSettings.MinScreenshotQuality, BrowserSettings.MaxScreenshotQuality),
			ScreenshotMaxPngBytes = Clamp(project?.Browser?.ScreenshotMaxPngBytes, global?.Browser?.ScreenshotMaxPngBytes, BrowserSettings.DefaultScreenshotMaxPngBytes, BrowserSettings.MinScreenshotMaxPngBytes, BrowserSettings.MaxScreenshotMaxPngBytes),
			LaunchTimeoutMs = Clamp(project?.Browser?.LaunchTimeoutMs, global?.Browser?.LaunchTimeoutMs, BrowserSettings.DefaultLaunchTimeoutMs, BrowserSettings.MinLaunchTimeoutMs, BrowserSettings.MaxLaunchTimeoutMs),
			IsolatedSessions = project?.Browser?.IsolatedSessions ?? global?.Browser?.IsolatedSessions ?? false,
		},
		Computer = new ComputerSettings
		{
			MaxLongEdge = Clamp(project?.Computer?.MaxLongEdge, global?.Computer?.MaxLongEdge, ComputerSettings.DefaultMaxLongEdge, ComputerSettings.MinMaxLongEdge, ComputerSettings.MaxMaxLongEdge),
			SettleMs = Clamp(project?.Computer?.SettleMs, global?.Computer?.SettleMs, ComputerSettings.DefaultSettleMs, ComputerSettings.MinSettleMs, ComputerSettings.MaxSettleMs),
			ScreenshotMaxPngBytes = Clamp(project?.Computer?.ScreenshotMaxPngBytes, global?.Computer?.ScreenshotMaxPngBytes, ComputerSettings.DefaultScreenshotMaxPngBytes, ComputerSettings.MinScreenshotMaxPngBytes, ComputerSettings.MaxScreenshotMaxPngBytes),
			ScreenshotQuality = Clamp(project?.Computer?.ScreenshotQuality, global?.Computer?.ScreenshotQuality, ComputerSettings.DefaultScreenshotQuality, ComputerSettings.MinScreenshotQuality, ComputerSettings.MaxScreenshotQuality),
			ActionTimeoutMs = Clamp(project?.Computer?.ActionTimeoutMs, global?.Computer?.ActionTimeoutMs, ComputerSettings.DefaultActionTimeoutMs, ComputerSettings.MinActionTimeoutMs, ComputerSettings.MaxActionTimeoutMs),
			TreeMaxNodes = Clamp(project?.Computer?.TreeMaxNodes, global?.Computer?.TreeMaxNodes, ComputerSettings.DefaultTreeMaxNodes, ComputerSettings.MinTreeMaxNodes, ComputerSettings.MaxTreeMaxNodes),
			TreeMaxDepth = Clamp(project?.Computer?.TreeMaxDepth, global?.Computer?.TreeMaxDepth, ComputerSettings.DefaultTreeMaxDepth, ComputerSettings.MinTreeMaxDepth, ComputerSettings.MaxTreeMaxDepth),
			TreePerAppNodes = Clamp(project?.Computer?.TreePerAppNodes, global?.Computer?.TreePerAppNodes, ComputerSettings.DefaultTreePerAppNodes, ComputerSettings.MinTreePerAppNodes, ComputerSettings.MaxTreePerAppNodes),
			TreeMaxChars = Clamp(project?.Computer?.TreeMaxChars, global?.Computer?.TreeMaxChars, ComputerSettings.DefaultTreeMaxChars, ComputerSettings.MinTreeMaxChars, ComputerSettings.MaxTreeMaxChars),
			TreeBudgetMs = Clamp(project?.Computer?.TreeBudgetMs, global?.Computer?.TreeBudgetMs, ComputerSettings.DefaultTreeBudgetMs, ComputerSettings.MinTreeBudgetMs, ComputerSettings.MaxTreeBudgetMs),
		},
		Transport = NormalizeTransport(project?.Transport ?? global?.Transport),
		Compaction = new CompactionSettings
		{
			Enabled = project?.Compaction?.Enabled ?? global?.Compaction?.Enabled ?? true,
			ReserveTokens = project?.Compaction?.ReserveTokens ?? global?.Compaction?.ReserveTokens ?? 16384,
			KeepRecentTokens = project?.Compaction?.KeepRecentTokens ?? global?.Compaction?.KeepRecentTokens ?? 20000,
			ModelOverrides = MergeCompactionOverrides(global?.Compaction?.ModelOverrides, project?.Compaction?.ModelOverrides),
		},
		BranchSummary = new BranchSummarySettings
		{
			ReserveTokens = project?.BranchSummary?.ReserveTokens ?? global?.BranchSummary?.ReserveTokens ?? 16384,
			SkipPrompt = project?.BranchSummary?.SkipPrompt ?? global?.BranchSummary?.SkipPrompt ?? false,
		},
		EnableSkillCommands = project?.EnableSkillCommands ?? global?.EnableSkillCommands ?? true,
		Packages = MergePackages(global?.Packages, project?.Packages),
		Skills = MergeLists(global?.Skills, project?.Skills),
		Prompts = MergeLists(global?.Prompts, project?.Prompts),
		Themes = MergeLists(global?.Themes, project?.Themes),
		// pi 的 deep merge 对数组是覆盖：项目声明了 extensions 就不再叠加用户级列表，
		// 否则「项目里关掉某扩展」无法通过空数组表达。
		Extensions = project?.Extensions ?? global?.Extensions ?? [],
		DefaultProjectTrust = project?.DefaultProjectTrust ?? global?.DefaultProjectTrust ?? "ask",
		// pi 把请求超时放在 retry.provider.timeoutMs；timeoutMs 是本端口早期写在根上的键，
		// 仍然读它以免已有配置失效，但新写入只写 pi 的形状。
		TimeoutMs = project?.TimeoutMs
			?? project?.Retry?.Provider?.TimeoutMs
			?? global?.TimeoutMs
			?? global?.Retry?.Provider?.TimeoutMs,
		HttpIdleTimeoutMs = NormalizeIdleTimeout(
			project?.HttpIdleTimeoutMs ?? global?.HttpIdleTimeoutMs ?? DefaultHttpIdleTimeoutMs),
		HttpProxy = NormalizeHttpProxy(global?.HttpProxy),
		HttpProxyBypass = NormalizeHttpProxy(global?.HttpProxyBypass),
		HttpProxyDirect = global?.HttpProxyDirect ?? false,
		ShellPath = project?.ShellPath ?? global?.ShellPath,
		ShellCommandPrefix = project?.ShellCommandPrefix ?? global?.ShellCommandPrefix,
		SessionDir = project?.SessionDir ?? global?.SessionDir,
		SessionShareDestination = project?.SessionShareDestination ?? global?.SessionShareDestination ?? "auto",
		DefaultTools = MergeTools(global?.DefaultTools, project?.DefaultTools),
		DefaultToolsConfigured = project?.DefaultTools is not null || global?.DefaultTools is not null,
		Codemode = new CodemodeSettings
		{
			Mode = NormalizeCodemodeMode(project?.Codemode?.Mode ?? global?.Codemode?.Mode),
			InlineBudget = NormalizeCodemodeBudget(project?.Codemode?.InlineBudget ?? global?.Codemode?.InlineBudget),
			AutoEnable = project?.Codemode?.AutoEnable ?? global?.Codemode?.AutoEnable ?? true,
		},
		Goal = new GoalSettings
		{
			MaxRounds = NormalizeRange(
				project?.Goal?.MaxRounds ?? global?.Goal?.MaxRounds,
				1, 512, PiWeft.CodingAgent.GoalMode.DefaultMaxRounds),
			MaxTokens = NormalizeRange(
				project?.Goal?.MaxTokens ?? global?.Goal?.MaxTokens,
				0, 10_000_000, 0),
		},
		ShellKillContainerOnExit = project?.ShellKillContainerOnExit ?? global?.ShellKillContainerOnExit ?? false,
		Subagents = new SubagentsSettings
		{
			MaxActive = NormalizeRange(project?.Subagents?.MaxActive ?? global?.Subagents?.MaxActive, 1, 32, 4),
			MaxSpawns = NormalizeRange(project?.Subagents?.MaxSpawns ?? global?.Subagents?.MaxSpawns, 1, 512, 32),
			MaxWriters = NormalizeRange(project?.Subagents?.MaxWriters ?? global?.Subagents?.MaxWriters, 0, 16, 0),
			RunTimeoutMinutes = NormalizeRange(project?.Subagents?.RunTimeoutMinutes ?? global?.Subagents?.RunTimeoutMinutes, 1, 1440, 30),
			MaxTokens = NormalizeRange(project?.Subagents?.MaxTokens ?? global?.Subagents?.MaxTokens, 0, 10_000_000, 0),
			VerifyTimeoutSeconds = NormalizeRange(project?.Subagents?.VerifyTimeoutSeconds ?? global?.Subagents?.VerifyTimeoutSeconds, 1, 86_400, 600),
			OpenTabs = project?.Subagents?.OpenTabs ?? global?.Subagents?.OpenTabs ?? false,
			Team = project?.Subagents?.Team ?? global?.Subagents?.Team ?? false,
		},
		// 安全门只认全局设置：项目里的 .pi/settings.json 可以随仓库一起分发，
		// 让它能改自己的安全等级等于让仓库关掉用户的防护。
		Retry = new RetryPolicy(
			Enabled: project?.Retry?.Enabled ?? global?.Retry?.Enabled ?? true,
			MaxRetries: project?.Retry?.MaxRetries ?? global?.Retry?.MaxRetries ?? 3,
			BaseDelayMs: project?.Retry?.BaseDelayMs ?? global?.Retry?.BaseDelayMs ?? 2000,
			MaxAgentDelayMs: project?.Retry?.MaxAgentDelayMs ?? global?.Retry?.MaxAgentDelayMs
				?? RetryClassifier.DefaultMaxAgentDelayMs),
	};

	private static IReadOnlyDictionary<string, string> MergeDictionary(
		IReadOnlyDictionary<string, string>? global,
		IReadOnlyDictionary<string, string>? project)
	{
		var merged = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var (key, value) in global ?? new Dictionary<string, string>())
		{
			merged[key] = value;
		}

		foreach (var (key, value) in project ?? new Dictionary<string, string>())
		{
			merged[key] = value;
		}

		return merged;
	}

	/// defaultTools 的跨层合并：项目只含 +/− 时叠加到用户列表；出现纯名字时整体替换。
	/// 空列表是合法的“全部禁用”，不能回退到默认值；两层都未配置时返回 <c>null</c>
	/// （表示使用 <see cref="DefaultToolNames"/>），设置界面据此区分「继承」与「显式空选择」。
	public static IReadOnlyList<string>? MergeDefaultToolEntries(IReadOnlyList<string>? global, IReadOnlyList<string>? project)
	{
		if (project is null)
		{
			return global is null ? null : [.. global];
		}

		if (project.Count == 0)
		{
			return [];
		}

		var hasPlain = project.Any(static entry => entry.Length > 0 && entry[0] is not ('+' or '-'));
		if (hasPlain)
		{
			return [.. project];
		}

		var merged = new List<string>(global?.Count ?? 0 + project.Count);
		if (global is not null)
		{
			merged.AddRange(global);
		}

		merged.AddRange(project);
		return merged;
	}

	private static IReadOnlyList<string> MergeTools(List<string>? global, List<string>? project) =>
		MergeDefaultToolEntries(global, project) ?? [];

	private static IReadOnlyDictionary<string, int> MergeIntDictionary(
		Dictionary<string, int>? global,
		Dictionary<string, int>? project)
	{
		var result = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var source in new[] { global, project })
		{
			if (source is null)
			{
				continue;
			}

			foreach (var (key, value) in source)
			{
				if (value > 0)
				{
					result[key] = value;
				}
			}
		}

		return result;
	}

	private static IReadOnlyDictionary<string, CompactionModelOverride> MergeCompactionOverrides(
		Dictionary<string, CompactionModelOverrideFile>? global,
		Dictionary<string, CompactionModelOverrideFile>? project)
	{
		var result = new Dictionary<string, CompactionModelOverride>(StringComparer.Ordinal);
		foreach (var source in new[] { global, project })
		{
			if (source is null)
			{
				continue;
			}

			foreach (var (modelId, value) in source)
			{
				result.TryGetValue(modelId, out var existing);
				result[modelId] = new CompactionModelOverride
				{
					ReserveTokens = value.ReserveTokens ?? existing?.ReserveTokens,
					KeepRecentTokens = value.KeepRecentTokens ?? existing?.KeepRecentTokens,
				};
			}
		}

		return result;
	}

	private static IReadOnlyList<PackageDeclaration> MergePackages(
		IReadOnlyList<PackageDeclaration>? global,
		IReadOnlyList<PackageDeclaration>? project)
	{
		var merged = new List<PackageDeclaration>();
		var indexBySource = new Dictionary<string, int>(StringComparer.Ordinal);

		void Add(PackageDeclaration package)
		{
			if (indexBySource.TryGetValue(package.Source, out var index))
			{
				merged[index] = package;
			}
			else
			{
				indexBySource[package.Source] = merged.Count;
				merged.Add(package);
			}
		}

		foreach (var package in global ?? [])
		{
			Add(package);
		}

		foreach (var package in project ?? [])
		{
			Add(package);
		}

		return merged;
	}

	private static void WritePackages(JsonObject root, List<PackageDeclaration>? packages)
	{
		if (packages is null)
		{
			return;
		}

		var nodes = new JsonNode?[packages.Count];
		for (var index = 0; index < packages.Count; index++)
		{
			var package = packages[index];
			if (package.Autoload && package.Extensions is null && package.Skills is null &&
				package.Prompts is null && package.Themes is null)
			{
				nodes[index] = JsonValue.Create(package.Source);
				continue;
			}

			var node = new JsonObject { ["source"] = package.Source };
			if (!package.Autoload) node["autoload"] = false;
			AddList(node, "extensions", package.Extensions);
			AddList(node, "skills", package.Skills);
			AddList(node, "prompts", package.Prompts);
			AddList(node, "themes", package.Themes);
			nodes[index] = node;
		}

		root["packages"] = new JsonArray(nodes);
	}

	private static void AddList(JsonObject node, string name, List<string>? values)
	{
		if (values is null) return;
		var items = new JsonNode?[values.Count];
		for (var index = 0; index < values.Count; index++) items[index] = JsonValue.Create(values[index]);
		node[name] = new JsonArray(items);
	}

	private static string? PackageSourceOf(JsonNode? node) => node switch
	{
		JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
		JsonObject obj when obj["source"] is JsonValue source && source.GetValueKind() == JsonValueKind.String =>
			source.GetValue<string>(),
		_ => null,
	};

	private static IReadOnlyList<string> MergeLists(List<string>? global, List<string>? project)
	{
		if (global is null or { Count: 0 })
		{
			return project is null or { Count: 0 } ? [] : [.. project];
		}

		if (project is null or { Count: 0 })
		{
			return [.. global];
		}

		var merged = new List<string>(global.Count + project.Count);
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in global)
		{
			if (seen.Add(item))
			{
				merged.Add(item);
			}
		}

		foreach (var item in project)
		{
			if (seen.Add(item))
			{
				merged.Add(item);
			}
		}

		return merged;
	}

	internal static SettingsFile ToFile(CodingAgentSettings settings) => new()
	{
		DefaultProvider = settings.DefaultProvider,
		DefaultModel = settings.DefaultModel,
		DefaultThinkingLevel = settings.DefaultThinkingLevel,
		ModelThinkingLevels = settings.ModelThinkingLevels.Count > 0
			? new Dictionary<string, string>(settings.ModelThinkingLevels, StringComparer.Ordinal)
			: null,
		EnabledModels = List(settings.EnabledModels),
		SteeringMode = settings.SteeringMode,
		FollowUpMode = settings.FollowUpMode,
		CacheWarming = settings.CacheWarming,
		Notices = new NoticesFile
		{
			CacheMisses = settings.Notices.CacheMisses,
			CacheWarming = settings.Notices.CacheWarming,
			CompactionCosts = settings.Notices.CompactionCosts,
			ReasoningDrops = settings.Notices.ReasoningDrops,
		},
		ThinkingBudgets = settings.ThinkingBudgets.Count > 0
			? new Dictionary<string, int>(settings.ThinkingBudgets, StringComparer.Ordinal)
			: null,
		// 只写改过的键：默认档（自动缩放开、不拦图）不写 images，让配置里看不出「本端口认为的默认值」。
		Images = settings.Images is { AutoResize: true, BlockImages: false, MaxRequestBytes: ImagesSettings.DefaultMaxRequestBytes }
			? null
			: new ImagesFile
			{
				AutoResize = settings.Images.AutoResize ? null : false,
				BlockImages = settings.Images.BlockImages ? true : null,
				MaxRequestBytes = settings.Images.MaxRequestBytes == ImagesSettings.DefaultMaxRequestBytes
					? null
					: settings.Images.MaxRequestBytes,
			},
		// 与 images 同一条规则：只写偏离默认的值。没配过 browser 的文件不该多出一个键，
		// 也不该出现一份「本端口认为的默认值」清单。
		Browser = ToBrowserFile(settings.Browser),
		Computer = ToComputerFile(settings.Computer),
		// 只写用户真正改过的值：默认形状每次保存都追加 transport / httpIdleTimeoutMs，
		// 会把配置文件写成一份「本端口认为的默认值」清单，也让人 diff 不出自己改了什么。
		Transport = settings.Transport == "auto" ? null : settings.Transport,
		HttpIdleTimeoutMs = settings.HttpIdleTimeoutMs == DefaultHttpIdleTimeoutMs
			? null
			: settings.HttpIdleTimeoutMs,
		Compaction = new CompactionFile
		{
			Enabled = settings.Compaction.Enabled,
			ReserveTokens = settings.Compaction.ReserveTokens,
			KeepRecentTokens = settings.Compaction.KeepRecentTokens,
			ModelOverrides = settings.Compaction.ModelOverrides.Count > 0
				? settings.Compaction.ModelOverrides.ToDictionary(
					static pair => pair.Key,
					static pair => new CompactionModelOverrideFile
					{
						ReserveTokens = pair.Value.ReserveTokens,
						KeepRecentTokens = pair.Value.KeepRecentTokens,
					},
					StringComparer.Ordinal)
				: null,
		},
		BranchSummary = new BranchSummaryFile
		{
			ReserveTokens = settings.BranchSummary.ReserveTokens,
			SkipPrompt = settings.BranchSummary.SkipPrompt,
		},
		EnableSkillCommands = settings.EnableSkillCommands,
		Packages = settings.Packages.Count > 0 ? [.. settings.Packages] : null,
		Skills = List(settings.Skills),
		Prompts = List(settings.Prompts),
		Themes = List(settings.Themes),
		Extensions = List(settings.Extensions),
		DefaultProjectTrust = settings.DefaultProjectTrust,
		ShellPath = settings.ShellPath,
		ShellCommandPrefix = settings.ShellCommandPrefix,
		SessionDir = settings.SessionDir,
		SessionShareDestination = settings.SessionShareDestination,
		DefaultTools = settings.DefaultToolsConfigured ? [.. settings.DefaultTools] : null,
		Codemode = new CodemodeFile
		{
			Mode = settings.Codemode.Mode,
			InlineBudget = settings.Codemode.InlineBudget,
			AutoEnable = settings.Codemode.AutoEnable,
		},
		Goal = new GoalFile
		{
			MaxRounds = settings.Goal.MaxRounds,
			MaxTokens = settings.Goal.MaxTokens,
		},
		// 默认关等于默认行为，不往配置文件里写这个键。null 表示不改键，所以 SaveProject 表达不了
		// 「项目层显式 false」；项目层的显式值由设置页直接写 JSON，见 ConfigurationView。
		ShellKillContainerOnExit = settings.ShellKillContainerOnExit ? true : null,
		Subagents = new SubagentsFile
		{
			MaxActive = settings.Subagents.MaxActive,
			MaxSpawns = settings.Subagents.MaxSpawns,
			MaxWriters = settings.Subagents.MaxWriters,
			RunTimeoutMinutes = settings.Subagents.RunTimeoutMinutes,
			MaxTokens = settings.Subagents.MaxTokens,
			VerifyTimeoutSeconds = settings.Subagents.VerifyTimeoutSeconds,
			OpenTabs = settings.Subagents.OpenTabs,
			Team = settings.Subagents.Team,
		},
		Retry = new RetryFile
		{
			Enabled = settings.Retry.Enabled,
			MaxRetries = settings.Retry.MaxRetries,
			BaseDelayMs = settings.Retry.BaseDelayMs,
			MaxAgentDelayMs = settings.Retry.MaxAgentDelayMs,
			Provider = settings.TimeoutMs is { } timeoutMs
				? new RetryProviderFile { TimeoutMs = timeoutMs }
				: null,
		},
	};

	private static List<string>? List(IReadOnlyList<string> values) => values.Count > 0 ? [.. values] : null;

	private static string NormalizeCodemodeMode(string? value) =>
		string.Equals(value, "only", StringComparison.OrdinalIgnoreCase) ? "only" : "on";

	private static int NormalizeCodemodeBudget(int? value) => value is >= 0 ? value.Value : CodemodeSettings.DefaultInlineBudget;

	private static int NormalizeRange(int? value, int min, int max, int fallback) =>
		value is { } number && number >= min && number <= max ? number : fallback;

	/// <summary>把 <c>settings.subagents</c> 换算成 hub 的配额。</summary>
	public static Subagents.SubagentLimits ToLimits(SubagentsSettings settings) => new()
	{
		MaxActive = settings.MaxActive,
		MaxSpawns = settings.MaxSpawns,
		MaxWriters = settings.MaxWriters,
		Team = settings.Team,
		RunTimeout = TimeSpan.FromMinutes(settings.RunTimeoutMinutes),
		MaxTokens = settings.MaxTokens,
		VerifyTimeout = TimeSpan.FromSeconds(settings.VerifyTimeoutSeconds),
	};



}

public sealed record CodemodeSettings
{
	public const int DefaultInlineBudget = 0;

	public string Mode { get; init; } = "on";

	public int InlineBudget { get; init; } = DefaultInlineBudget;

	public bool AutoEnable { get; init; } = true;
}

/// 子代理的配额与默认值，对应 <c>settings.subagents</c>。
/// 只影响本进程里的委派：并发、每回合启动数、单次运行的时限与 token 上限。
/// <summary>目标模式的默认值，对应 <c>settings.goal</c>。</summary>
public sealed record GoalSettings
{
	/// <summary>新建目标的轮次上限；达到后目标条提供「再加 10 轮」。</summary>
	public int MaxRounds { get; init; } = PiWeft.CodingAgent.GoalMode.DefaultMaxRounds;

	/// <summary>新建目标的 token 预算；0 表示不限。达到后目标阻塞，恢复不会自动加预算。</summary>
	public int MaxTokens { get; init; }
}

public sealed record SubagentsSettings
{
	/// <summary>同时活跃的子代理数量上限；超了直接拒绝，不排队。</summary>
	public int MaxActive { get; init; } = 4;

	/// <summary>每个用户回合最多启动多少个子代理；防止回报触发的连锁委派无限扩张。</summary>
	public int MaxSpawns { get; init; } = 32;

	/// <summary>同一工作目录同时活跃的写子代理上限；0 表示不限。</summary>
	public int MaxWriters { get; init; }

	/// <summary>单次运行的时限（分钟）；到点先提醒收尾，再到点停 run。</summary>
	public int RunTimeoutMinutes { get; init; } = 30;

	/// <summary>单次运行的 token 上限；0 表示不限制。子代理没写自己的上限时用这个。</summary>
	public int MaxTokens { get; init; }

	/// <summary>每条验证命令的时限（秒）。</summary>
	public int VerifyTimeoutSeconds { get; init; } = 600;

	/// <summary>
	/// 启动子代理时是否顺带开一个后台标签。默认关：子代理在 hub 里跑，
	/// 卡片行按需打开活的转录，标签栏不被并行委派占满。
	/// </summary>
	public bool OpenTabs { get; init; }

	/// <summary>是否启用共享任务板。默认关：普通委派不需要第二套待办。</summary>
	public bool Team { get; init; }
}

/// <summary>全局 settings.json 里与网络代理相关的三个键。</summary>
public sealed record HttpProxySettingsSnapshot
{
	/// <summary>全局 <c>httpProxy</c>，已去掉首尾空白。</summary>
	public string? Proxy { get; init; }

	/// <summary>全局 <c>httpProxyBypass</c>，已去掉首尾空白。</summary>
	public string? Bypass { get; init; }

	/// <summary>全局 <c>httpProxyDirect</c>，为真时强制直连。</summary>
	public bool Direct { get; init; }
}

public sealed record SettingsFile
{
	public string? DefaultProvider { get; init; }

	public string? DefaultModel { get; init; }

	public string? DefaultThinkingLevel { get; init; }

	public Dictionary<string, string>? ModelThinkingLevels { get; init; }

	public List<string>? EnabledModels { get; init; }

	public string? SteeringMode { get; init; }

	public string? FollowUpMode { get; init; }

	public string? CacheWarming { get; init; }

	/// 旧键，只用于迁移到 <see cref="Notices"/>。
	public bool? ShowCacheMissNotices { get; init; }

	public NoticesFile? Notices { get; init; }

	public Dictionary<string, int>? ThinkingBudgets { get; init; }

	public ImagesFile? Images { get; init; }

	public BrowserFile? Browser { get; init; }

	public ComputerFile? Computer { get; init; }

	public ContextFoldFile? ContextFold { get; init; }

	public string? Transport { get; init; }

	public string? QueueMode { get; init; }

	[JsonPropertyName("websockets")]
	public bool? WebSockets { get; init; }

	public CompactionFile? Compaction { get; init; }

	public BranchSummaryFile? BranchSummary { get; init; }

	public bool? EnableSkillCommands { get; init; }

	[JsonConverter(typeof(PackageDeclarationListJsonConverter))]
	public List<PackageDeclaration>? Packages { get; init; }

	[JsonConverter(typeof(FlexibleStringListJsonConverter))]
	public List<string>? Skills { get; init; }

	public List<string>? Prompts { get; init; }

	public List<string>? Themes { get; init; }

	public List<string>? Extensions { get; init; }

	public string? DefaultProjectTrust { get; init; }

	public int? TimeoutMs { get; init; }

	[JsonConverter(typeof(TimeoutMsJsonConverter))]
	public int? HttpIdleTimeoutMs { get; init; }

	public string? HttpProxy { get; init; }

	public string? HttpProxyBypass { get; init; }

	public bool? HttpProxyDirect { get; init; }

	public string? ShellPath { get; init; }

	public string? ShellCommandPrefix { get; init; }

	public bool? ShellKillContainerOnExit { get; init; }

	public string? SessionDir { get; init; }

	public string SessionShareDestination { get; init; } = "auto";

	public List<string>? DefaultTools { get; init; }

	public RetryFile? Retry { get; init; }

	public CodemodeFile? Codemode { get; init; }

	public SubagentsFile? Subagents { get; init; }

	public GoalFile? Goal { get; init; }
}

/// <summary><c>settings.subagents</c> 的写侧形状；字段与 <see cref="SubagentsSettings"/> 对齐。</summary>
/// <summary><c>settings.goal</c> 的写侧形状；字段与 <see cref="GoalSettings"/> 对齐。</summary>
public sealed record GoalFile
{
	public int? MaxRounds { get; init; }

	public int? MaxTokens { get; init; }
}

public sealed record SubagentsFile
{
	public int? MaxActive { get; init; }

	public int? MaxSpawns { get; init; }

	public int? MaxWriters { get; init; }

	public int? RunTimeoutMinutes { get; init; }

	public int? MaxTokens { get; init; }

	public int? VerifyTimeoutSeconds { get; init; }

	public bool? OpenTabs { get; init; }

	public bool? Team { get; init; }
}


public sealed record CodemodeFile
{
	public string? Mode { get; init; }

	public int? InlineBudget { get; init; }

	public bool? AutoEnable { get; init; }
}

public sealed record RetryFile
{
	public bool? Enabled { get; init; }

	public int? MaxRetries { get; init; }

	public int? BaseDelayMs { get; init; }

	public int? MaxAgentDelayMs { get; init; }

	public int? MaxDelayMs { get; init; }

	public RetryProviderFile? Provider { get; init; }
}

public sealed record RetryProviderFile
{
	public int? TimeoutMs { get; init; }

	public int? MaxRetries { get; init; }

	public int? MaxRetryDelayMs { get; init; }
}

public sealed record BranchSummaryFile
{
	public int? ReserveTokens { get; init; }

	public bool? SkipPrompt { get; init; }
}

public sealed record CompactionFile
{
	public bool? Enabled { get; init; }

	public int? ReserveTokens { get; init; }

	public int? KeepRecentTokens { get; init; }

	public Dictionary<string, CompactionModelOverrideFile>? ModelOverrides { get; init; }
}

public sealed record NoticesFile
{
	public bool? CacheMisses { get; init; }

	public bool? CacheWarming { get; init; }

	public bool? CompactionCosts { get; init; }

	public bool? ReasoningDrops { get; init; }
}

public sealed record ImagesFile
{
	public bool? AutoResize { get; init; }

	public bool? BlockImages { get; init; }

	public int? MaxRequestBytes { get; init; }
}

/// 生效值：<c>settings.browser</c> 的每个键都可配，默认值与 <c>BrowserOptions</c> 一致。
/// <para>可执行文件为空时由 <c>ChromeLocator</c> 探测。</para>
public sealed record BrowserSettings
{
	public const int DefaultViewportWidth = 1280;

	public const int DefaultViewportHeight = 800;

	public const int DefaultMaxSnapshotElements = 2_000;

	public const int DefaultMaxSnapshotChars = 48_000;

	public const int DefaultMaxNameChars = 200;

	public const int DefaultNavigateTimeoutMs = 30_000;

	public const int DefaultActionTimeoutMs = 20_000;

	public const int DefaultScreenshotQuality = 90;

	public const int DefaultScreenshotMaxPngBytes = 512 * 1024;

	public const int DefaultLaunchTimeoutMs = 20_000;

	public const int MinViewportWidth = 320;

	public const int MaxViewportWidth = 7_680;

	public const int MinViewportHeight = 240;

	public const int MaxViewportHeight = 4_320;

	public const int MinMaxSnapshotElements = 1;

	public const int MaxMaxSnapshotElements = 100_000;

	public const int MinMaxSnapshotChars = 1_000;

	public const int MaxMaxSnapshotChars = 1_000_000;

	public const int MinMaxNameChars = 16;

	public const int MaxMaxNameChars = 4_000;

	public const int MinNavigateTimeoutMs = 1_000;

	public const int MaxNavigateTimeoutMs = 600_000;

	public const int MinActionTimeoutMs = 500;

	public const int MaxActionTimeoutMs = 600_000;

	public const int MinLaunchTimeoutMs = 1_000;

	public const int MaxLaunchTimeoutMs = 600_000;

	public const int MinScreenshotQuality = 1;

	public const int MaxScreenshotQuality = 100;

	public const int MinScreenshotMaxPngBytes = 16 * 1024;

	public const int MaxScreenshotMaxPngBytes = 64 * 1024 * 1024;

	public string? ExecutablePath { get; init; }

	public string? UserDataDir { get; init; }

	public bool Headless { get; init; } = true;

	public int ViewportWidth { get; init; } = DefaultViewportWidth;

	public int ViewportHeight { get; init; } = DefaultViewportHeight;

	public int MaxSnapshotElements { get; init; } = DefaultMaxSnapshotElements;

	public int MaxSnapshotChars { get; init; } = DefaultMaxSnapshotChars;

	public int MaxNameChars { get; init; } = DefaultMaxNameChars;

	public int NavigateTimeoutMs { get; init; } = DefaultNavigateTimeoutMs;

	public int ActionTimeoutMs { get; init; } = DefaultActionTimeoutMs;

	public int ScreenshotQuality { get; init; } = DefaultScreenshotQuality;

	public int ScreenshotMaxPngBytes { get; init; } = DefaultScreenshotMaxPngBytes;

	public int LaunchTimeoutMs { get; init; } = DefaultLaunchTimeoutMs;

	/// <summary>
	/// 每个会话用独立的 profile 子目录。默认关：共享一个浏览器、各占一个标签页，
	/// 登录态跨会话保留。打开后同一份配置也能同时跑两套登录态，代价是 profile 不复用、占磁盘。
	/// </summary>
	public bool IsolatedSessions { get; init; }
}

/// <summary><c>settings.browser</c> 的写侧形状：全部可空，null 表示没配、用默认或继承。</summary>
public sealed record BrowserFile
{
	public string? ExecutablePath { get; init; }

	public string? UserDataDir { get; init; }

	public bool? Headless { get; init; }

	public int? ViewportWidth { get; init; }

	public int? ViewportHeight { get; init; }

	public int? MaxSnapshotElements { get; init; }

	public int? MaxSnapshotChars { get; init; }

	public int? MaxNameChars { get; init; }

	public int? NavigateTimeoutMs { get; init; }

	public int? ActionTimeoutMs { get; init; }

	public int? ScreenshotQuality { get; init; }

	public int? ScreenshotMaxPngBytes { get; init; }

	public int? LaunchTimeoutMs { get; init; }

	public bool? IsolatedSessions { get; init; }
}

/// 桌面操作工具的参数，对应 <c>settings.computer</c>。默认值与 <c>ComputerOptions</c> 一致，改一处要同步另一边。
public sealed record ComputerSettings
{
	public const int DefaultMaxLongEdge = 1_600;

	public const int DefaultSettleMs = 120;

	public const int DefaultScreenshotMaxPngBytes = 512 * 1024;

	public const int DefaultScreenshotQuality = 90;

	public const int DefaultActionTimeoutMs = 20_000;

	public const int DefaultTreeMaxNodes = 800;

	public const int DefaultTreeMaxDepth = 12;

	public const int DefaultTreePerAppNodes = 200;

	public const int DefaultTreeMaxChars = 48_000;

	public const int DefaultTreeBudgetMs = 6_000;

	public const int MinMaxLongEdge = 320;

	public const int MaxMaxLongEdge = 7_680;

	public const int MinScreenshotMaxPngBytes = 16 * 1024;

	public const int MaxScreenshotMaxPngBytes = 64 * 1024 * 1024;

	public const int MinScreenshotQuality = 1;

	public const int MaxScreenshotQuality = 100;

	public const int MinSettleMs = 0;

	public const int MaxSettleMs = 5_000;

	public const int MinActionTimeoutMs = 500;

	public const int MaxActionTimeoutMs = 600_000;

	public const int MinTreeMaxNodes = 1;

	public const int MaxTreeMaxNodes = 100_000;

	public const int MinTreeMaxDepth = 1;

	public const int MaxTreeMaxDepth = 64;

	public const int MinTreePerAppNodes = 1;

	public const int MaxTreePerAppNodes = 100_000;

	public const int MinTreeMaxChars = 1_000;

	public const int MaxTreeMaxChars = 1_000_000;

	public const int MinTreeBudgetMs = 1_000;

	public const int MaxTreeBudgetMs = 60_000;

	/// <summary>截图长边上限，实际还会跟模型声明的图片上限取较小值。</summary>
	public int MaxLongEdge { get; init; } = DefaultMaxLongEdge;

	/// <summary>动作之后等界面稳定的毫秒数。</summary>
	public int SettleMs { get; init; } = DefaultSettleMs;

	/// <summary>PNG 超过这个字节数就改发 JPEG。</summary>
	public int ScreenshotMaxPngBytes { get; init; } = DefaultScreenshotMaxPngBytes;

	/// <summary>回退到 JPEG 时的质量。</summary>
	public int ScreenshotQuality { get; init; } = DefaultScreenshotQuality;

	/// <summary>一次动作的总预算。</summary>
	public int ActionTimeoutMs { get; init; } = DefaultActionTimeoutMs;

	/// <summary>无障碍树最多输出多少个节点。</summary>
	public int TreeMaxNodes { get; init; } = DefaultTreeMaxNodes;

	/// <summary>无障碍树相对应用根最多往下走几层。</summary>
	public int TreeMaxDepth { get; init; } = DefaultTreeMaxDepth;

	/// <summary>单个应用最多输出多少节点。</summary>
	public int TreePerAppNodes { get; init; } = DefaultTreePerAppNodes;

	/// <summary>树文本的字符上限。</summary>
	public int TreeMaxChars { get; init; } = DefaultTreeMaxChars;

	/// <summary>整棵树抓取的时间上限。</summary>
	public int TreeBudgetMs { get; init; } = DefaultTreeBudgetMs;
}

/// <summary><c>settings.computer</c> 的写侧形状：全部可空，null 表示没配、用默认或继承。</summary>
public sealed record ComputerFile
{
	public int? MaxLongEdge { get; init; }

	public int? SettleMs { get; init; }

	public int? ScreenshotMaxPngBytes { get; init; }

	public int? ScreenshotQuality { get; init; }

	public int? ActionTimeoutMs { get; init; }

	public int? TreeMaxNodes { get; init; }

	public int? TreeMaxDepth { get; init; }

	public int? TreePerAppNodes { get; init; }

	public int? TreeMaxChars { get; init; }

	public int? TreeBudgetMs { get; init; }
}

public sealed record CompactionModelOverrideFile
{
	public int? ReserveTokens { get; init; }

	public int? KeepRecentTokens { get; init; }
}

[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	WriteIndented = true,
	ReadCommentHandling = JsonCommentHandling.Skip,
	AllowTrailingCommas = true)]
[JsonSerializable(typeof(SettingsFile))]
internal partial class CodingAgentJsonContext : JsonSerializerContext
{
	// 保留源生成选项，只替换编码器。
	static CodingAgentJsonContext()
	{
		Default = new CodingAgentJsonContext(CreateOptions(Default));
	}

	private static JsonSerializerOptions CreateOptions(CodingAgentJsonContext defaultContext) =>
		new(defaultContext.GeneratedSerializerOptions!)
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		};
}
