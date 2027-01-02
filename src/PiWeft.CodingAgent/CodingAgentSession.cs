using System.Collections.Frozen;
using System.Text;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.Imaging;
using PiWeft.Ai.Json;
using PiWeft.Ai.Auth;
using PiWeft.Ai.Providers;
using PiWeft.Ai.Utils;
using PiWeft.CodingAgent.Compatibility;
using PiWeft.CodingAgent.Compaction;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Prompts;
using PiWeft.CodingAgent.Resources;
using PiWeft.CodingAgent.Security;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Models;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Subagents;
using PiWeft.CodingAgent.Tools;
using PiWeft.CodingAgent.Workspaces;
using PiWeft.JavaScript;

// 本类型上也有 `Tools` 属性，因此给 shell 运行器起别名。
using ShellRunner = PiWeft.CodingAgent.Tools.ShellRunner;

// `PiWeft.Agent` 同时是命名空间，因此给运行时类型起别名。
using AgentRuntime = PiWeft.Agent.Agent;

// 会话上也有 `Tools` 属性，因此给 todo 工具工厂起别名。
using TodoToolFactory = PiWeft.CodingAgent.Tools.TodoTool;
using ToolSearchToolFactory = PiWeft.CodingAgent.Tools.ToolSearchTool;
using AskQuestionToolFactory = PiWeft.CodingAgent.Tools.AskQuestionTool;

// `PiWeft.JavaScript` 里也有 CodeModeTool（沙箱侧类型），这里只用工具工厂。
using CodeModeToolFactory = PiWeft.CodingAgent.Tools.CodeModeTool;
using JsCodeModeTool = PiWeft.JavaScript.CodeModeTool;

namespace PiWeft.CodingAgent;

public sealed record CodingAgentSessionOptions
{
	/// 是否按 pi 约定发现并加载扩展（全局 + 受信任项目的 <c>extensions/</c>）。
	/// 默认开：没有扩展目录时开销只是几次目录存在性检查。
	public bool LoadExtensions { get; init; } = true;

	/// <c>session_start</c> 的 reason：startup / reload / new / resume / fork（与 pi 同词汇）。
	public string SessionStartReason { get; init; } = "startup";

	/// 会话替换时告诉扩展上一个会话文件，扩展据此清理旧状态。
	public string? PreviousSessionFile { get; init; }

	public ExtensionHost? Extensions { get; init; }

	public IReadOnlyList<string> ExtensionPaths { get; init; } = [];

	public bool DiscoverExtensions { get; init; } = true;

	public IReadOnlyDictionary<string, string?> FlagValues { get; init; } =
		new Dictionary<string, string?>(StringComparer.Ordinal);

	public required string Cwd { get; init; }

	public required Model Model { get; init; }

	public required StreamFn StreamFn { get; init; }

	public ModelRegistry? Registry { get; init; }

	public Func<string, string?>? ApiKeyForProvider { get; init; }

	public ImagesGateway? Images { get; init; }

	public ClassifiersGateway? Classifiers { get; init; }

	/// 会话文件记录了 <c>model_change</c> 时优先恢复它（pi 的 <c>findInitialModel</c> 同义）；
	/// 显式 <c>--model</c> 由调用方关掉这个开关，模型已不存在时自动回退到 <see cref="Model"/>。
	public bool RestoreRecordedModel { get; init; }

	/// 思考级别。为 <c>null</c> 时沿用会话记录（恢复会话时就是上次的），没有记录则用
	/// pi 的默认值 <see cref="ThinkingLevels.Medium"/>（模型不支持时按 pi 的规则收敛）。
	/// 与 pi 一致：显式指定 > 会话记录 > 默认值。
	public string? ThinkingLevel { get; init; }

	public IReadOnlyList<AgentTool>? Tools { get; init; }

	public IReadOnlyList<AgentTool> ExtraTools { get; init; } = [];

	public SessionManager? Session { get; init; }

	public bool Persist { get; init; } = true;

	public bool RecordInitialThinkingLevel { get; init; }

	/// 用户显式关掉 tool_search 时，deferred 工具不会自动把它补回来。
	public bool ToolSearchExplicitlyDisabled { get; init; }

	public CodingAgentSettings Settings { get; init; } = new();

	public IReadOnlyList<string>? ExtraGuidelines { get; init; }

	public string? CustomSystemPrompt { get; init; }

	public string? AppendSystemPrompt { get; init; }

	public bool NoContextFiles { get; init; }

	public IUiHost? UiHost { get; init; }

	/// 宿主提供的关联会话能力；为 null 时不注册 start_session / send_to_session / list_linked_sessions。
	public ILinkedSessionHost? LinkedSessionHost { get; init; }

	/// 本会话是关联子会话时，指向开出它的父会话。
	public CodingAgentSession? LinkedParent { get; init; }

	/// 父会话的展示标题（子会话的系统提示用）。
	public string? LinkedParentTitle { get; init; }

	/// 宿主提供的子代理能力；为 null 时不注册 delegate 系列工具。
	public ISubagentHost? SubagentHost { get; init; }

	/// 宿主提供的会话级隔离副本能力；为 null 时不注册 enter_worktree / exit_worktree。
	public ISessionWorktreeHost? WorktreeHost { get; init; }

	/// 本会话的委派深度。顶层为 0，子代理会话为 1。
	public int SubagentDepth { get; init; }

	/// 深度上限：达到上限的会话不再注册委派工具。默认 1，只允许一层委派。
	public int MaxSubagentDepth { get; init; } = 1;

	/// 子代理的配额与默认值；省略时按 <see cref="Settings.Subagents"/> 换算。
	public Subagents.SubagentLimits? SubagentLimits { get; init; }

	/// <summary>建会话时直接进入计划模式；子代理用它继承父会话的只读边界。</summary>
	public bool InitialPlanMode { get; init; }

	/// 子代理角色目录；省略时按 cwd 发现。子会话由宿主传入父会话的目录，避免重复扫描。
	public Subagents.SubagentCatalog? Agents { get; init; }

	/// 本会话是子代理会话时，指向开出它的父会话；子会话关闭时用它更新父会话里的状态。
	public CodingAgentSession? SubagentParent { get; init; }

	/// 项目是否受信任。为 false 时不加载项目级技能与提示词模板（<c>&lt;cwd&gt;/.pi/skills</c>、
	/// <c>.agents/skills</c> 等），用户级目录照常加载。上下文文件不受影响，与 pi 一致。
	public bool ProjectTrusted { get; init; } = true;

	public StreamOptions Options { get; init; } = new();

	public IReadOnlyList<Skills.Skill>? Skills { get; init; }

	public IReadOnlyList<PromptTemplate>? PromptTemplates { get; init; }

	public ResourceSnapshot? Resources { get; init; }

	public Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>>? BeforeToolCall { get; init; }

	public Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>>? AfterToolCall { get; init; }

	/// 扩展的 <c>cache_warming_decision</c> 处理器：返回 <c>warm</c>/<c>stop</c> 覆盖 pi 的决策，
	/// <c>null</c> 或抛异常时沿用原决策。
	public Func<CacheWarmingDecisionEvent, CancellationToken, Task<string?>>? DecideCacheWarming { get; init; }
}

/// 一个编码代理会话：分章节的系统提示词、内置工具、仅追加的会话文件与代理循环。
/// 已落盘的消息是权威记录，每次请求发送的都是当前分支的投影。
public sealed partial class CodingAgentSession : IDisposable
{
	private readonly AgentRuntime _agent;
	private CacheWarmer? _cacheWarmer;

	private IReadOnlyList<BuiltinTool> _promptTools = [];

	private SystemPromptOptions _systemPromptSections = null!;

	private SystemMessage? _refreshedSystemPrompt;

	/// 扩展 <c>before_agent_start</c> 为本轮改写的提示词。只在本轮生效：下一轮仍从
	/// <see cref="_refreshedSystemPrompt"/> 重新算，否则每轮都在上一轮结果上追加，提示词会无限变长。
	private SystemMessage? _extensionSystemPrompt;

	/// 扩展 <c>before_agent_start</c> 就地改写的章节（与当前集合比对后的差量）。
	/// 与本轮变化的章节一起发成中段 system，开头提示词因此不变。
	private Dictionary<string, string?>? _extensionSections;

	/// 会话级每轮可能变化的章节（plan/goal/agent_team/mcp_servers/context_fold）。
	/// 不放进开头 system：任一章节变了，前缀缓存都会整段失效。
	private Dictionary<string, string?>? _dynamicSections;

	/// 首次声明给模型的工具全集。首条 system 的 ToolsAdded 冻结成它，工具增删改成中段 system 的差量。
	private IReadOnlyList<PiWeft.Ai.Tool>? _initialTools;

	/// 当前声明给模型的工具（已转成线上的 Tool）。每轮请求要用它算差量，转一次就够。
	private IReadOnlyList<PiWeft.Ai.Tool> _promptDeclarations = [];

	/// 当前声明按名字索引，算差量时查一份就够。
	private Dictionary<string, PiWeft.Ai.Tool> _promptDeclarationsByName = new(StringComparer.Ordinal);

	/// 两组章节的签名，只在章节更新时重算；每轮请求只比较字符串。
	private string _dynamicSignature = string.Empty;
	private string _extensionSignature = string.Empty;

	private IReadOnlyList<Message>? _projectedCache;
	private IReadOnlyList<string?>? _projectedIdsCache;
	private long _projectedCacheRevision = -1;
	private SystemMessage? _projectedCachePrompt;
	private SystemMessage? _projectedCacheHead;

	// 投影里 system 消息的扫描结果，按投影实例缓存：head、章节补丁、工具回放共用。
	private IReadOnlyList<Message>? _scanProjected;
	private List<SystemMessage> _scanSystems = [];
	private SystemMessage? _scanSnapshot;

	// head 的 token 估算按实例缓存。
	private SystemMessage? _headTokensSource;
	private long _headTokens;
	private string _projectedCacheDynamic = string.Empty;
	private string _projectedCacheExtension = string.Empty;

	// 回放声明按 revision 与提示词实例缓存：差量要扫全历史，不必每轮重扫。
	private long _replayedToolsRevision = -1;
	private SystemMessage? _replayedToolsPrompt;

	/// 回放过的声明。比对的不是名字：同名但 schema 换了的工具必须重新声明，
	/// 否则模型一直拿旧参数定义（MCP 重连、设置开关都会触发）。
	private Dictionary<string, PiWeft.Ai.Tool> _replayedTools = new(StringComparer.Ordinal);
	private FoldEngine? _contextFold;

	private PiWeft.BrowserUser.BrowserSession? _browser;
	// 子代理继承父会话的浏览器，释放时不能把父会话还在用的标签页一起带走。
	private bool _ownsBrowser;

	private PiWeft.ComputerUse.ComputerSession? _computer;
	private readonly IDisposable _persistence;
	private readonly IDisposable _cacheWarmLifecycle;
	private readonly IDisposable _modeLifecycle;
	private readonly IDisposable _extensionLifecycle;

	// 写少读多：订阅/退订用写时复制，Emit 每帧只读一次数组快照，不在流式热路径上加锁或复制。
	// 订阅可能在会话跑一轮时发生（子代理在工具调用里挂父级监听），工具也能在后台线程推 update。
	private volatile ListenerRegistration[] _listeners = [];
	private readonly Lock _listenerGate = new();

	/// 一条会话事件订阅。外部订阅默认隔离异常：渲染回调报错不该让整轮会话失败，
	/// 也不该让后面的监听器（含落盘）收不到事件。
	private sealed record ListenerRegistration(
		Func<AgentEvent, ValueTask> Original,
		Func<AgentEvent, ValueTask> Effective,
		bool IsolateErrors);

	private int _retryAttempt;
	private AssistantMessage? _routeFailed;
	private int _dsmlLeakNudges;
	private string? _dsmlNudgeEntryId;

	private CancellationTokenSource? _retryAbort;

	private readonly Lock _abortGate = new();
	private CancellationTokenSource? _runAbort;
	// AbortAsync 等这个完成，而不是每 10ms 轮询 IsRunning：收尾卡在不可取消的 await 上时轮询永远不返回。
	private TaskCompletionSource? _runCompletion;
	private readonly Lock _compactionGate = new();
	private volatile bool _isCompacting;

	private bool? _autoRetryOverride;
	private bool _overflowRecoveryAttempted;
	private readonly StreamFn _streamFn;
	private readonly StreamFn _routedStreamFn;
	private readonly StreamFn _directStreamFn;
	private static readonly Lazy<ModelRegistry> FallbackModelRegistry = new(() => ModelCatalogOverlay.CreateRegistry());

	private readonly ModelRegistry? _registry;
	private readonly Func<string, string?>? _apiKeyForProvider;
	private readonly ImagesGateway? _images;
	private readonly ClassifiersGateway? _classifiers;
	private StreamOptions _streamOptions;
	private readonly PiDeckModelTrace? _modelTrace;
	private bool _disposed;
	private readonly Lock _statisticsGate = new();
	private readonly Lock _goalTokensGate = new();
	private long _goalTokensRevision = -1;
	private long _goalBranchTokens;
	private SessionManager? _goalTokensSession;

	private readonly IReadOnlyList<Skills.Skill>? _explicitSkills;
	private readonly IReadOnlyList<PromptTemplate>? _explicitTemplates;
	private readonly SessionStatisticsCache _statistics = new();
	private long _todoRevision = -1;
	private TodoState _todo = TodoState.Empty;

	private bool _planModeFromMarker;
	private bool _todoWidgetPublished;
	private IReadOnlyList<Message>? _contextMessages;
	private IReadOnlyList<Message>? _imageCountSource;
	private int _imageCount;
	private (long Tokens, int? LastUsageIndex) _contextTokens;
	private bool _contextAnchorValid = true;
	private long _contextAnchorRevision = -1;
	// 会话文件不存系统提示，估算要单独把它与中段章节加回去，否则压缩阈值偏晚。
	private bool _committingDynamicSystem;

	/// 第一次请求时冻结的提示词。会话里没有落盘的 head 时，它就是请求最前面那一份。
	private SystemMessage? _frozenHead;

	private long _promptOverheadTokens;
	private long _promptOverheadRevision = -1;
	private SystemMessage? _promptOverheadSource;
	private string _promptOverheadDynamic = string.Empty;
	private string _promptOverheadExtension = string.Empty;
	// 逐条估算的增量缓存：上下文估算在长会话里要 100+ 毫秒，而投影几乎只是往后追加。
	private IReadOnlyList<Message>? _estimateSource;
	private long[] _estimateValues = [];
	private long _estimateTotal;
	private int _estimateCount;

	private IReadOnlyList<BuiltinTool> _fullTools = [];
	// tool_search 的检索索引：工具集不变时复用。每次查询都重新分词 500 个工具的 schema
	// 要 ~10 ms、3 MB；缓存后只剩查询词与打分。
	private IReadOnlyList<(AgentTool Tool, CodeModeSearch.IndexedDocument Indexed)>? _toolSearchIndex;
	// 仍在连接、脚本可以按名字等待的 MCP 命名空间；由宿主在连接状态变化时更新。
	private IReadOnlyList<CodeModeNamespace> _pendingCodemodeNamespaces = [];
	// 扩展用 pi.registerPendingNamespace 声明的命名空间，随扩展加载重建。
	private IReadOnlyList<CodeModeNamespace> _extensionPendingNamespaces = [];
	/// 工具名查表：守卫与 codemode 嵌套调用在每次工具调用前都要问一次，别线性扫整张表。
	private FrozenDictionary<string, AgentTool> _toolsByName = FrozenDictionary<string, AgentTool>.Empty;
	private FrozenDictionary<string, AgentTool> _callableByName = FrozenDictionary<string, AgentTool>.Empty;
	private FrozenDictionary<string, IReadOnlyList<string>> _guidelinesByName =
		FrozenDictionary<string, IReadOnlyList<string>>.Empty;

	private readonly Lazy<AgentTool>? _toolSearch;
	private readonly bool _toolSearchExplicitlyDisabled;
	private bool _autoAddedToolSearch;

	// 会话级的读记录：read 记下文件当时的长度与修改时间，edit/write 在它之后才发现
	// 文件被外部改过就拒绝覆盖。跨会话不共享，因为别的会话改了同一文件正是要拦的情况。
	private readonly FileReadState _fileReadState = new();

	private const string ToolLoadEntryType = "tool-load";

	private readonly Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>>? _userBeforeToolCall;

	private readonly Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>>? _userAfterToolCall;

	/// 进程内 JS 扩展宿主。默认按 pi 约定发现全局与项目扩展；传 <c>extensions: null</c> 关闭，
	/// 测试与一次性会话用。
	public ExtensionHost? Extensions { get; private set; }

	public IReadOnlyDictionary<string, ExtensionFlag> ExtensionFlags =>
		Extensions?.Flags ?? new Dictionary<string, ExtensionFlag>();

	public IReadOnlyList<string> UnknownExtensionFlags => Extensions?.UnknownFlags ?? [];

	public IReadOnlyList<string> ExtensionFlagErrors => Extensions?.FlagErrors ?? [];

	private readonly List<string> _warnings = [];

	/// 启动期的非致命问题：会话记录的模型已不存在，回退到哪个模型。
	/// 不写会话，桌面与 CLI 各报一次；静默换模型会让用户以为在用旧模型。
	public IReadOnlyList<string> Warnings => _warnings;

	private bool _shutdownDispatched;

	private readonly List<ExtensionDiagnostic> _unreportedExtensionDiagnostics = [];
	private readonly Lock _diagnosticGate = new();
	private ExtensionHost? _diagnosticHost;
	private readonly HashSet<ExtensionHost> _usageHookedHosts = [];
	private readonly Func<JsonNode, Model, JsonNode?>? _userOnPayload;
	private readonly Action<ProviderResponse, Model>? _userOnResponse;
	private readonly Action<JsonNode, Model>? _userOnProviderStreamEvent;
	// 上游最近一次有数据流过的时间（Stopwatch 刻度）：请求发出、响应头、读到响应体字节都会刷新。
	private long _lastProviderActivity;

	/// 取走尚未上报的扩展诊断：加载期没有客户端订阅，只能在会话启动或替换后补发一次。
	public IReadOnlyList<ExtensionDiagnostic> TakeUnreportedExtensionDiagnostics()
	{
		lock (_diagnosticGate)
		{
			var pending = _unreportedExtensionDiagnostics.ToArray();
			_unreportedExtensionDiagnostics.Clear();
			return pending;
		}
	}

	/// 订阅宿主的诊断。传入时宿主可能已经 Load 了一轮（注入的宿主），
	/// 已有诊断也要按「有没有收听者」补发或排队。
	private void OnExtensionUsage(ExtensionUsageRecord record)
	{
		var entry = Session.AppendUsage(record.Kind, record.Provider, record.Model, record.Usage, record.Note);
		EmitEntryAppended(entry.Id);
	}

	private void AttachExtensionDiagnostics(ExtensionHost host)
	{
		if (ReferenceEquals(_diagnosticHost, host))
		{
			return;
		}

		if (_diagnosticHost is { } previous)
		{
			previous.Reported -= OnExtensionDiagnostic;
		}

		_diagnosticHost = host;
		host.Reported += OnExtensionDiagnostic;
		// pi 1.8 的 pi.appendUsage()：用量写成 usage 条目，计入统计，不进模型上下文。
		// reload 后是新宿主；同一个宿主只接一次。
		if (_usageHookedHosts.Add(host))
		{
			host.UsageAppended += OnExtensionUsage;
			// 扩展顶层代码在订阅前就可能记过用量。
			foreach (var record in host.TakePendingUsage())
			{
				OnExtensionUsage(record);
			}
		}

		// 扩展线程可能同时在追加诊断：先取快照再枚举。
		foreach (var diagnostic in host.Diagnostics.ToArray())
		{
			PublishExtensionDiagnostic(diagnostic);
		}
	}

	private void OnExtensionDiagnostic(ExtensionDiagnostic diagnostic) => PublishExtensionDiagnostic(diagnostic);

	private void PublishExtensionDiagnostic(ExtensionDiagnostic diagnostic)
	{
		if (_listeners.Length == 0)
		{
			lock (_diagnosticGate)
			{
				_unreportedExtensionDiagnostics.Add(diagnostic);
			}

			return;
		}

		Emit(new ExtensionErrorEvent
		{
			ExtensionPath = diagnostic.ExtensionPath,
			Event = diagnostic.Event,
			Error = diagnostic.Message,
		});
	}

	private bool _ownsExtensions = true;

	private IReadOnlyList<BuiltinTool> _builtinTools = [];

	private CodingAgentSessionOptions? _sessionOptions;

	// 子会话只弱引用父会话：父标签关掉、子标签还开着时，不能让子会话把整份父会话留住。
	private readonly WeakReference<CodingAgentSession>? _subagentParent;

	public CodingAgentSession(CodingAgentSessionOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		Cwd = Path.GetFullPath(options.Cwd);
		Settings = options.Settings;
		// 安全门跟着会话走：档位可以按会话文件路径覆盖，界面改档也直接落在这里。
		// PiDeck 注入 PIDECK_SECURITY_CONFIG 时以它的快照为准（切 customPiPath 后策略不丢）。
		Security = PiDeckSecuritySnapshot.Load() ?? options.Settings.Security;
		UiHost = options.UiHost;
		ProjectTrusted = options.ProjectTrusted;
		_subagentParent = options.SubagentParent is { } subagentParent
			? new WeakReference<CodingAgentSession>(subagentParent)
			: null;
		_images = options.Images;
		_classifiers = options.Classifiers;
		Session = options.Session
			?? (options.Persist ? SessionManager.Create(Cwd) : SessionManager.InMemory(Cwd));
		WorktreeHost = options.WorktreeHost;
		// 先恢复副本记录：后面的资源、工具与提示词都按恢复后的当前目录构建。
		RestoreWorktreeState();
		Linked = options.LinkedSessionHost is { } linkedHost
			? new LinkedSessionHub(this, linkedHost, options.LinkedParent, options.LinkedParentTitle)
			: null;

		// 没有宿主就不扫角色目录：CLI、测试与子代理会话不会为这个功能付启动成本。
		Subagents = options.SubagentHost is { } subagentHost
			&& options.SubagentDepth < options.MaxSubagentDepth
			&& Settings.IsBuiltinExtensionEnabled(ExtensionRules.SubagentBuiltin)
				? new SubagentHub(
					this,
					subagentHost,
					options.Agents ?? SubagentCatalog.Discover(
						WorkingDirectory,
						agentDir: null,
						includeProject: options.ProjectTrusted),
					options.SubagentDepth,
					options.SubagentLimits ?? CodingAgentSettings.ToLimits(Settings.Subagents))
				: null;

		_explicitSkills = options.Skills;
		_explicitTemplates = options.PromptTemplates;
		Resources = options.Resources ?? ResourceResolver.Resolve(WorkingDirectory, agentDir: null, includeProject: options.ProjectTrusted, settings: options.Settings);
		if (options.Skills is not null || options.PromptTemplates is not null)
		{
			// CLI 的 --no-skills / --no-prompt-templates 以显式空列表表达，优先于自动发现。
			Resources = Resources with
			{
				Skills = options.Skills ?? Resources.Skills,
				Templates = options.PromptTemplates ?? Resources.Templates,
			};
		}

		// 子代理提示词模板只在确实能委派的会话里出现；--no-prompt-templates 的显式空列表
		// 仍然优先，不会把内置模板塞回去。子会话会继承父会话的 Resources，这里要反向裁掉。
		if (options.PromptTemplates is null)
		{
			if (Subagents is not null)
			{
				Resources = Resources with
				{
					Templates = Prompts.PromptTemplates.WithSubagentBuiltins(Resources.Templates),
				};
			}
			else if (Resources.Templates.Any(static template => template.Origin.Scope == ResourceScope.Builtin))
			{
				Resources = Resources with
				{
					Templates = [.. Resources.Templates.Where(static template => template.Origin.Scope != ResourceScope.Builtin)],
				};
			}
		}

		// 内置工具的提示词元数据以名称索引：命令行/桌面会传入已经过滤的 AgentTool 列表，
		// 这里按名称把短 snippet 与 guidelines 重新挂回去，保证提示词与 pi/PiDeck 一致。
		var defaults = BuiltinTools.Create(WorkingDirectory, () => _agent?.Model, () => Settings.Images.AutoResize);
		var defaultsByName = new Dictionary<string, BuiltinTool>(defaults.Count, StringComparer.Ordinal);
		foreach (var tool in defaults)
		{
			defaultsByName[tool.Tool.Name] = tool;
		}

		List<BuiltinTool> builtins;
		if (options.Tools is null)
		{
			// 与 pi 一致：没显式给工具列表时只启用 read/bash/edit/write。
			// 目录里的 grep/find/ls/powershell/codemode/tool_search/todo/ask_question 需要显式开启。
			var presets = PiWeft.CodingAgent.Settings.CodingAgentSettings.DefaultToolNameSet;
			builtins = [with(capacity: options.ExtraTools.Count + presets.Count)];
			foreach (var tool in defaults)
			{
				if (presets.Contains(tool.Tool.Name)) builtins.Add(tool);
			}

			foreach (var tool in options.ExtraTools)
			{
				builtins.Add(new BuiltinTool(tool, tool.Description, []));
			}
		}
		else
		{
			builtins = [with(capacity: options.Tools.Count + options.ExtraTools.Count)];
			foreach (var tool in options.Tools)
			{
				builtins.Add(defaultsByName.TryGetValue(tool.Name, out var described)
					? described with { Tool = tool }
					: new BuiltinTool(tool, tool.Description, []));
			}

			foreach (var tool in options.ExtraTools)
			{
				builtins.Add(new BuiltinTool(tool, tool.Description, []));
			}
		}

		// submit_plan 只服务顶层会话的计划模式：子代理没有评审人，注册它只会多一轮空等。
		// 不放进 DefaultToolNames，避免改变 pi 的默认工具面与提示词比对。
		if (options.SubagentParent is null &&
			builtins.All(tool => !string.Equals(tool.Tool.Name, PlanSubmitTool.Name, StringComparison.Ordinal)))
		{
			builtins.Add(PlanSubmitTool.Create(static () => null));
		}

		// tool_search 与 codemode 一样需要会话上下文：目录里是占位，这里换成绑定实现。
		_toolSearchExplicitlyDisabled = options.ToolSearchExplicitlyDisabled;
		_toolSearch = Settings.IsBuiltinExtensionEnabled(ExtensionRules.ToolSearchBuiltin)
			? new Lazy<AgentTool>(CreateToolSearchTool)
			: null;

		// builtin:browser-user：所有会话共享一个浏览器进程，各占一个标签页；首次调用工具时才启动 Chrome。
		// 默认关：它会起外部浏览器进程、走网络，页面内容也是不可信输入。
		builtins.RemoveAll(static tool =>
			string.Equals(tool.Tool.Name, BrowserTools.ReadName, StringComparison.Ordinal) ||
			string.Equals(tool.Tool.Name, BrowserTools.ActName, StringComparison.Ordinal));
		if (Settings.IsBuiltinExtensionEnabled(ExtensionRules.BrowserBuiltin))
		{
			builtins.Add(BrowserTools.Create(
				EnsureBrowser,
				() => _agent?.Model,
				() => Settings.Images.AutoResize));
			builtins.Add(BrowserTools.CreateAct(EnsureBrowser));
		}

		// builtin:computer-user：截屏与整台桌面的输入注入，同样首次调用才建后端。默认关：
		// 它会接管用户正在看的屏幕，误点一次就可能改掉真实文档。
		builtins.RemoveAll(static tool =>
			string.Equals(tool.Tool.Name, ComputerTools.ReadName, StringComparison.Ordinal) ||
			string.Equals(tool.Tool.Name, ComputerTools.ActName, StringComparison.Ordinal));
		if (Settings.IsBuiltinExtensionEnabled(ExtensionRules.ComputerBuiltin))
		{
			builtins.Add(ComputerTools.Create(
				EnsureComputer,
				() => _agent?.Model,
				() => Settings.Images.AutoResize));
			builtins.Add(ComputerTools.CreateAct(EnsureComputer, () => _agent?.Model, () => Settings.Images.AutoResize));
		}

		// builtin:context-fold：上下文折叠层与四个基础工具；blockOpsEnabled 再加三个块操作。
		// 由扩展开关整体启停；停用后即使调用方传入也不加载。
		if (Settings.IsBuiltinExtensionEnabled(ExtensionRules.ContextFoldBuiltin))
		{
			_contextFold = new FoldEngine(() => Session, CurrentFoldConfig, () => ProjectWithIds());
			if (UsesExternalBillionContextProxy(options.Model))
			{
				_warnings.Add("内置上下文折叠与外部的 billion-context 代理同时启用，会双重压缩；请二选一：去掉 +builtin:context-fold，或把模型 baseUrl 改回直连。");
			}

			var initialFold = Settings.ContextFold.ForModel(options.Model);
			foreach (var tool in ContextFoldTools.Create(() => _contextFold, () => WorkingDirectory, () => PlanModeEnabled, initialFold.BlockOpsEnabled, initialFold.LeanPrompts, initialFold.CcrEnabled, initialFold.DeterministicFoldEnabled, BuildFoldHandoffExtras))
			{
				if (builtins.All(existing => !string.Equals(existing.Tool.Name, tool.Tool.Name, StringComparison.Ordinal)))
				{
					builtins.Add(tool);
				}
			}
		}
		else
		{
			builtins.RemoveAll(static tool => IsContextFoldTool(tool.Tool.Name));
		}

		// 把占位的 todo 工具换成绑定到本会话的版本，使其能读写当前分支的 PiDeck 兼容快照。
		// 切换会话（SwitchSession/ForkAt）时闭包会读到新的 Session，无需重建工具。
		for (var index = 0; index < builtins.Count; index++)
		{
			if (builtins[index].Tool.Name == TodoToolFactory.Name)
			{
				builtins[index] = TodoToolFactory.Create(() => Session, PublishTodoWidget);
			}
			else if (builtins[index].Tool.Name == AskQuestionToolFactory.Name)
			{
				builtins[index] = AskQuestionToolFactory.Create(() => this);
			}
			else if (builtins[index].Tool.Name == PlanSubmitTool.Name)
			{
				builtins[index] = PlanSubmitTool.Create(() => this);
			}
			else if (LinkedSessionsTool.IsName(builtins[index].Tool.Name))
			{
				builtins[index] = LinkedSessionsTool.Bind(builtins[index].Tool.Name, () => this);
			}
			else if (_toolSearch is { } toolSearch && builtins[index].Tool.Name == ToolSearchToolFactory.Name)
			{
				builtins[index] = new BuiltinTool(toolSearch.Value, ToolSearchToolFactory.Snippet, []);
			}
			else if (builtins[index].Tool.Name == "bash")
			{
				// bash 需要会话上下文来注入 PI_* 环境变量与 settings 的 shell 配置。
				builtins[index] = builtins[index] with { Tool = PiWeft.CodingAgent.Tools.BashTool.Create(WorkingDirectory, BashEnvironment) };
			}
			else if (builtins[index].Tool.Name == "powershell")
			{
				// PowerShell 与 bash 一样要注入会话上下文（PI_*）与 shell 配置。
				builtins[index] = builtins[index] with { Tool = PowerShellTool.Create(WorkingDirectory, BashEnvironment) };
			}
			else if (builtins[index].Tool.Name == "read")
			{
				// read 需要模型能力来判断是否给出非 vision 提示；图片识别本身按 magic bytes。
				builtins[index] = builtins[index] with { Tool = FileTools.Read(WorkingDirectory, () => _agent?.Model, () => Settings.Images.AutoResize, _fileReadState) };
			}
			else if (builtins[index].Tool.Name == "edit")
			{
				builtins[index] = builtins[index] with { Tool = FileTools.Edit(WorkingDirectory, _fileReadState) };
			}
			else if (builtins[index].Tool.Name == "write")
			{
				builtins[index] = builtins[index] with { Tool = FileTools.Write(WorkingDirectory, _fileReadState) };
			}
			else if (builtins[index].Tool.Name == "grep")
			{
				builtins[index] = builtins[index] with { Tool = SearchTools.Grep(WorkingDirectory) };
			}
			else if (builtins[index].Tool.Name == "find")
			{
				builtins[index] = builtins[index] with { Tool = SearchTools.Find(WorkingDirectory) };
			}
			else if (builtins[index].Tool.Name == "ls")
			{
				builtins[index] = builtins[index] with { Tool = SearchTools.Ls(WorkingDirectory) };
			}
		}

		// builtin:codemode / builtin:tool-search 停用时，即使调用方把目录里的占位也传进来，
		// 也不能让它们复活。
		if (!Settings.IsBuiltinExtensionEnabled(ExtensionRules.CodemodeBuiltin))
		{
			builtins.RemoveAll(static tool => string.Equals(tool.Tool.Name, CodeModeToolFactory.Name, StringComparison.Ordinal));
		}

		if (_toolSearch is null)
		{
			builtins.RemoveAll(static tool => string.Equals(tool.Tool.Name, ToolSearchToolFactory.Name, StringComparison.Ordinal));
		}

		if (_contextFold is null)
		{
			builtins.RemoveAll(static tool => IsContextFoldTool(tool.Tool.Name));
		}

		// MCP 与扩展的 deferred 工具只能靠 tool_search 发现（pi 的 MCP 扩展会自动激活它）；
		// 默认集不再带 tool_search，看到 deferred 工具时在这里补回。
		AppendToolSearchIfDeferred(builtins);

		// 关联会话工具跟宿主能力走，不属于 pi 的内置工具集（与 PiDeck 的扩展工具同义）：
		// 有宿主时无论 --tools 怎么配置都补齐，避免用户自定义 defaultTools 时关联会话静默消失。
		if (Linked is not null)
		{
			foreach (var name in LinkedSessionsTool.Names)
			{
				if (!builtins.Any(tool => string.Equals(tool.Tool.Name, name, StringComparison.Ordinal)))
				{
					builtins.Add(LinkedSessionsTool.Bind(name, () => this));
				}
			}
		}

		// 委派工具同样跟宿主能力与深度走：子代理会话拿到的是 0 个工具，递归默认停在第一层。
		if (Subagents is { } subagents)
		{
			// 一次建齐：Bind(name) 会为每个名字重建全部工具与参数 schema。
			foreach (var tool in SubagentTools.Create(subagents))
			{
				if (!builtins.Any(existing => string.Equals(existing.Tool.Name, tool.Tool.Name, StringComparison.Ordinal)))
				{
					builtins.Add(tool);
				}
			}

			if (subagents.Team is { } team)
			{
				foreach (var tool in TeamTools.Create(team, "lead", () => Session.SessionId))
				{
					if (!builtins.Any(existing => string.Equals(existing.Tool.Name, tool.Tool.Name, StringComparison.Ordinal)))
					{
						builtins.Add(tool);
					}
				}
			}
		}
		else
		{
			// 调用方手工传入的委派工具在没有 hub 时不能复活。
			builtins.RemoveAll(static tool => SubagentTools.IsName(tool.Tool.Name));
		}

		// 会话级副本工具跟宿主能力走：子代理没有自己的副本入口，只继承父会话的当前目录。
		if (WorktreeHost is not null && options.SubagentParent is null)
		{
			foreach (var tool in WorktreeTools.Create(this))
			{
				if (builtins.All(existing => !string.Equals(existing.Tool.Name, tool.Tool.Name, StringComparison.Ordinal)))
				{
					builtins.Add(tool);
				}
			}
		}
		else
		{
			builtins.RemoveAll(static tool => WorktreeTools.IsName(tool.Tool.Name));
		}

		// 系统提示词只在运行时构造，不写进会话文件：真实 pi 读回时会把 role:system 当成历史，污染上下文。
		_systemPromptSections = new SystemPromptOptions
		{
			Cwd = WorkingDirectory,
			ExtraGuidelines = options.ExtraGuidelines ?? SystemPrompt.BaselineGuidelines,
			CustomPrompt = options.CustomSystemPrompt ?? SystemPromptFiles.LoadSystem(WorkingDirectory, options.ProjectTrusted),
			Addendum = ResolveAddendum(
				SystemPromptFiles.LoadAppend(WorkingDirectory, options.ProjectTrusted),
				options.AppendSystemPrompt),
			Skills = Skills.Skills.FormatForPrompt(DiscoveredSkills),
			ProjectContext = options.NoContextFiles ? null : ContextFiles.Load(WorkingDirectory),
			Model = options.Model,
		};

		// 有 exposure: codemode 的工具时自动启用 codemode（pi 的 autoEnableCodemode 行为）。
		// 内置扩展开关优先：关掉 codemode 后即使工具声明了 codemode exposure 也不补工具。
		if (Settings.IsBuiltinExtensionEnabled(ExtensionRules.CodemodeBuiltin)
			&& Settings.Codemode.AutoEnable
			&& builtins.Any(static tool => string.Equals(tool.Tool.Exposure, ToolExposure.Codemode, StringComparison.Ordinal))
			&& builtins.TrueForAll(static tool => !string.Equals(tool.Tool.Name, CodeModeToolFactory.Name, StringComparison.Ordinal)))
		{
			builtins.Add(CodeModeToolFactory.CreatePlaceholder());
		}

		// 扩展工具并表要在内置工具集定稿之后、代理建立之前：早了会被 _fullTools 覆盖，
		// 晚了 ApplyTools 还没有 _agent 可用。
		// 不把父会话留在 options 里：这个字段会跟会话一样长命。
		_sessionOptions = options with { SubagentParent = null };
		_builtinTools = builtins;
		_fullTools = builtins;
		_toolSearchIndex = null;
		LoadExtensions(options);
		// 提示词按并表后的工具集构造：扩展注册的工具也要出现在给模型的声明里，
		// 否则工具能被执行、模型却不知道它存在。
		_refreshedSystemPrompt = SystemPrompt.Build(SectionsFor(_fullTools, out _dynamicSections));
		_dynamicSignature = DynamicSignature(_dynamicSections);
		_userBeforeToolCall = options.BeforeToolCall;
		_userAfterToolCall = options.AfterToolCall;

		_streamFn = options.StreamFn;
		_registry = options.Registry;
		_apiKeyForProvider = options.ApiKeyForProvider;
		_routedStreamFn = StreamWithVirtualRouting;
		_directStreamFn = StreamDirectWithVirtualRouting;
		// PiDeck 注入快照端点时把请求体与响应状态推回去（「模型」视图的数据源）。
		_modelTrace = PiDeckModelTrace.FromEnvironment(Session.SessionId);
		// 先让 PiDeck 的快照挂上自己的钩子，再把它们接在扩展派发前面：覆盖掉就等于丢快照。
		var attached = _modelTrace?.Attach(options.Options) ?? options.Options;
		_userOnPayload = attached.OnPayload;
		_userOnResponse = attached.OnResponse;
		_userOnProviderStreamEvent = attached.OnProviderStreamEvent;
		// 流事件与请求体钩子只给真在听的人挂：请求体钩子非空时提供方会把整份请求解析成 DOM，
		// 没有监听者时这次解析纯属浪费；流事件空回调则让每个 delta 多一次 JsonNode 解析。
		var extensionStreamEvents = Extensions is { } streamExtensions &&
			streamExtensions.ListensTo("provider_stream_event");
		var extensionPayloadEvents = Extensions is { } payloadExtensions &&
			payloadExtensions.ListensTo("before_provider_request");
		_streamOptions = attached with
		{
			OnPayload = _userOnPayload is null && !extensionPayloadEvents ? null : OnProviderPayload,
			// 计费追踪依赖每个 2xx 响应头，因此即使没有宿主动手或扩展监听也要挂回调。
			OnResponse = OnProviderResponse,
			OnProviderActivity = RecordProviderActivity,
			OnProviderStreamEvent = _userOnProviderStreamEvent is null && !extensionStreamEvents
				? null
				: (data, model) =>
				{
					_userOnProviderStreamEvent?.Invoke(data, model);
					if (extensionStreamEvents)
					{
						DispatchProviderStreamEvent(data, model);
					}
				},
			TimeoutMs = options.Options.TimeoutMs ?? options.Settings.TimeoutMs,
			IdleTimeoutMs = options.Options.IdleTimeoutMs ??
				(options.Settings.HttpIdleTimeoutMs > 0 ? options.Settings.HttpIdleTimeoutMs : null),
			Transport = options.Options.Transport ?? options.Settings.Transport,
			ThinkingBudgets = options.Options.ThinkingBudgets ??
				(options.Settings.ThinkingBudgets.Count > 0 ? options.Settings.ThinkingBudgets : null),
		};

		_cacheWarmer = new CacheWarmer(
			_directStreamFn,
			() => Settings.CacheWarming,
			usage => Session.AppendUsage("cache_warm", _agent!.Model.Provider, _agent.Model.Id, usage, "prompt cache warm"),
			options.DecideCacheWarming,
			PushCacheWarmingStatus);

		// 恢复会话时，会话文件里记录的模型与思考级别优先于默认值（显式传入的仍然最优先）。
		// 模型这一条对齐 pi 的 findInitialModel：宿主的默认模型只是没有记录时的兜底。
		// BuildSessionContext() 会走一遍分支并投影消息，这里只调一次：
		// 长会话开场时多走一遍分支是看得见的时间（分支部建要遍历整条链）。
		var recorded = Session.Entries.Count > 0 ? Session.BuildSessionContext() : null;
		var initialModel = options.Model;
		if (options.RestoreRecordedModel && recorded?.Model is { } recordedModel &&
			options.Registry is { } registry)
		{
			// 模型可能已被删除或改名：存在性校验不过就回退到宿主解析出的模型。
			if (registry.Get(recordedModel.Provider, recordedModel.ModelId) is { } known)
			{
				initialModel = known;
			}
			else
			{
				_warnings.Add(
					$"Could not restore model {recordedModel.Provider}/{recordedModel.ModelId}. Using {initialModel.Provider}/{initialModel.Id}");
			}
		}

		var requestedThinkingLevel = options.ThinkingLevel
			?? (recorded?.ThinkingLevelRecorded == true ? recorded.ThinkingLevel : null)
			?? DefaultThinkingLevel(initialModel);

		_agent = new AgentRuntime(new AgentOptions
		{
			Model = initialModel,
			ThinkingLevel = ThinkingLevelResolver.Clamp(initialModel, requestedThinkingLevel),
			StreamFn = _routedStreamFn,
			// 用 _fullTools，不用局部的 builtins：扩展工具在 LoadExtensions 里并入了 _fullTools，
			// 用局部变量会丢掉它们，工具能执行但不出现在声明里。
			Tools = [.. _fullTools.Select(static builtin => builtin.Tool)],
			ConvertToLlm = CodingMessages.ConvertToLlm,
			TransformContext = TransformContextAsync,
			BeforeToolCall = GuardedBeforeToolCallAsync,
			// 工具结果的图片也要过一遍限制（MCP/扩展/截图工具）；用户钩子先跑，再归一化它的输出。
			AfterToolCall = NormalizeToolResultImagesAsync,
			MissingToolError = toolCall => FindDirectCallError(toolCall.Name),
			PrepareNextTurn = PrepareNextTurnAsync,
			FinishTurn = FinishTurnAsync,
			WillRetry = ShouldRetryAssistant,
			NormalizeQueuedMessage = NormalizeQueuedMessageAsync,
			Options = _streamOptions,
		});

		// 恢复会话模型后按最终模型重建一次折叠工具：构造早期只有默认模型，
		// 会话文件记录的模型可能命中不同的 modelOverrides。
		ReplaceContextFoldTools();
		// codemode 的重绑与提示词重建统一交给 ApplyTools：它读 _fullTools，
		// 构造期的扩展工具与 /reload 后的新工具都能进脚本描述。
		// 扩展工具在 LoadExtensions 里并入 _fullTools；初始的 AgentOptions.Tools 还没应用
		// exposure/default 过滤，统一走一次 ApplyTools。
		ApplyTools();

		_agent.SteeringMode = ParseQueueMode(options.Settings.SteeringMode);
		_agent.FollowUpMode = ParseQueueMode(options.Settings.FollowUpMode);

		// 恢复会话：代理从分支投影出发，使其自身状态与文件一致。
		_agent.SetMessages(Session.BuildProjectedMessages());

		// CLI 保留上游启动行为；桌面仅浏览时不追加元数据。
		if (options.RecordInitialThinkingLevel)
		{
			Session.AppendThinkingLevelChange(_agent.ThinkingLevel);
		}

		_persistence = _agent.Subscribe(PersistAsync);
		_cacheWarmLifecycle = _agent.Subscribe(CacheWarmLifecycleAsync);
		_modeLifecycle = _agent.Subscribe(ModeLifecycleAsync);
		_extensionLifecycle = _agent.Subscribe(ExtensionLifecycleAsync);
		// PiDeck 注入 PIDECK_AUTO_SESSION_TITLE=1 时给空白会话自动命名。
		InitializeAutoTitle();
		PublishTodoWidget(CurrentTodo());
		// 计划/目标模式的状态跟着分支走：执行态续接进度，目标只恢复为暂停。
		RestoreModeState();
		// 任务板开关跟会话文件走：全局设置只是默认值，/team 与卡片改过的按最后一条恢复。
		RestoreTeamMode();
		if (options.InitialPlanMode && !PlanModeEnabled)
		{
			// SetPlanMode 同时过滤工具、加 plan_mode 章节并落一条计划条目；
			// 子会话因此和父会话一样停在只读边界上。
			SetPlanMode(true);
		}

		PublishPlanWidget();
		PublishGoalWidget();
		DispatchSessionLifecycle("session_start", options.SessionStartReason, options.PreviousSessionFile);
		// session_start 里扩展可能才注册监听：在首轮请求前按最新监听情况重算请求钩子。
		RefreshProviderHooks();
	}

	/// 按当前扩展与宿主钩子重算请求体/响应回调；没有监听者时置空，让提供方跳过整份请求体解析。
	private void RefreshProviderHooks()
	{
		var extensionPayloadEvents = Extensions is { } payloadExtensions &&
			payloadExtensions.ListensTo("before_provider_request");
		_streamOptions = _streamOptions with
		{
			OnPayload = _userOnPayload is null && !extensionPayloadEvents ? null : OnProviderPayload,
			OnResponse = OnProviderResponse,
			OnProviderActivity = RecordProviderActivity,
		};
		_agent.SetStreamOptions(_streamOptions);
	}

	/// 上游最近一次有数据流过的单调时间戳（Stopwatch 刻度），0 表示还没发出过请求。
	internal long LastProviderActivity => Volatile.Read(ref _lastProviderActivity);

	private void RecordProviderActivity() => Interlocked.Exchange(ref _lastProviderActivity, Stopwatch.GetTimestamp());

	public string Cwd { get; }

	public CodingAgentSettings Settings { get; }

	/// 当前生效的安全门配置。启动时来自 <c>settings.security</c>（只读全局），
	/// 用户在界面上改档位时就地替换，换档不重建会话，也不要求重启。
	public SecurityConfig Security { get; set; } = SecurityConfig.Off;

	public string SecurityLevelId => Security.Resolve(Session.SessionFile).Level;

	private readonly HashSet<string> _securityApprovedTools = new(StringComparer.Ordinal);

	public IUiHost? UiHost { get; }

	public bool ProjectTrusted { get; }

	public SessionManager Session { get; private set; }

	/// <summary>上下文折叠层；内置扩展 <c>context-fold</c> 停用时为 <see langword="null"/>。</summary>
	public FoldEngine? Fold => _contextFold;

	/// 关联会话：开出子会话、互相转发消息、把子会话的回合结果回报到本会话。
	/// 只在宿主提供了 <see cref="ILinkedSessionHost"/> 时存在；纯 CLI 为 null。
	public LinkedSessionHub? Linked { get; }

	/// 异步委派：开出子代理、把最终回复送回本会话。
	/// 宿主支持且未达到深度上限时为非 null；子代理会话本身为 null。
	public SubagentHub? Subagents { get; }

	/// 本会话是子代理会话时，指向开出它的父会话。父会话已回收时为 null。
	public CodingAgentSession? SubagentParent =>
		_subagentParent is { } weak && weak.TryGetTarget(out var parent) ? parent : null;

	public AgentRuntime Agent => _agent;

	public Model Model => _agent.Model;

	/// 本会话解析模型用的目录；缓存未命中提示按它取缓存读单价。
	public ModelRegistry? Registry => _registry;

	public Compaction.CacheWarmingStatus? CacheWarmingStatus => _cacheWarmer?.Status;

	public string ThinkingLevel => _agent.ThinkingLevel;

	public IReadOnlyList<AgentTool> Tools => _agent.Tools;

	public IReadOnlyList<AgentTool> DeclaredTools => _agent.DeclaredTools;

	/// 当前生效的完整系统提示词。pi 的 <c>/share</c> 把它写进 <c>pi.share</c> 尾条目，
	/// 查看器据此渲染工具说明；会话文件本身不存系统提示词。
	public string CurrentSystemPrompt
	{
		get
		{
			// 系统提示词按具名章节存放（preamble/tools/rules/cwd…），发给模型前才拼成文本；
			// /share 要的是模型实际看到的那一份，所以走同一个渲染函数。
			var leading = Transcript.GetText(CurrentPromptMessage);
			if (CurrentDynamicSections() is not { Count: > 0 } dynamic)
			{
				return leading;
			}

			// 变化章节走中段 system：渲染成补丁文本，模型看到的是完整提示词。
			var update = Transcript.RenderSystemMessageUpdate(new SystemMessage
			{
				Content = MessageContent.Empty,
				Sections = dynamic,
			});
			return update.Length == 0 ? leading : $"{leading}\n\n{update}";
		}
	}

	/// 本轮跟在开头提示词后面的变化章节（plan/goal/agent_team/mcp_servers/context_fold，
	/// 加上扩展改写的章节）。不放进首条 system：任一变化都会让前缀缓存失效。
	public IReadOnlyDictionary<string, string?> DynamicSections =>
		CurrentDynamicSections() ?? EmptySections;

	private static readonly IReadOnlyDictionary<string, string?> EmptySections =
		new Dictionary<string, string?>(StringComparer.Ordinal);

	public IReadOnlyList<Message> Messages => Project();

	/// 下一次请求将携带的消息：分支投影；若会话中途工具集发生变化，
	/// 其中的系统提示词会被重建。
	public IReadOnlyList<Message> ProjectedMessages => Project();

	/// <summary>会话是否正在进行压缩。</summary>
	public bool IsCompacting => _isCompacting;

	private bool TryBeginCompaction()
	{
		lock (_compactionGate)
		{
			if (_isCompacting)
			{
				return false;
			}

			_isCompacting = true;
			return true;
		}
	}

	private void EndCompaction()
	{
		lock (_compactionGate)
		{
			_isCompacting = false;
		}
	}

	public int PendingMessageCount => _agent.PendingMessageCount;

	public string? SessionName => Session.CurrentName();

	public ResourceSnapshot Resources { get; private set; }

	public IReadOnlyList<Skills.Skill> DiscoveredSkills => Resources.Skills;

	public IReadOnlyList<PromptTemplate> PromptTemplates => Resources.Templates;

	/// 重新解析技能、提示词模板与主题，对应 pi 的 <c>/reload</c>：不重建会话，
	/// 只刷新提示词里的技能章节，使后续请求看到新的资源集合。
	public void ReloadResources()
	{
		ThrowIfDisposed();

		var resolved = ResourceResolver.Resolve(WorkingDirectory, agentDir: null, includeProject: ProjectTrusted, settings: Settings);
		Resources = resolved with
		{
			// 显式传入的列表（--no-skills 等）在重载后继续生效。
			Skills = _explicitSkills ?? resolved.Skills,
			Templates = _explicitTemplates ?? resolved.Templates,
		};

		_systemPromptSections = _systemPromptSections with
		{
			Skills = Skills.Skills.FormatForPrompt(Resources.Skills),
		};

		// 扩展也要重载：改完扩展文件还要重启应用才生效，等于没有热更新。
		// 只有宿主自己加载的才重建。注入进来的（options.Extensions）生命周期归宿主，
		// 这里擅自 Dispose 别人的宿主是越界。
		if (_ownsExtensions)
		{
			// 旧宿主先收 session_shutdown，新宿主重建后补一次 session_start：
			// 依赖它初始化的扩展（连 MCP、装监听）在 /reload 后不能停摆。
			DispatchSessionLifecycle("session_shutdown", "reload", null);
			if (_diagnosticHost is { } previousHost)
			{
				previousHost.Reported -= OnExtensionDiagnostic;
				_diagnosticHost = null;
			}

			Extensions?.Dispose();
			Extensions = null;
			// -e npm:/git: 的解析结果也要重查：改了包版本后 /reload 就该拿到新代码。
			ExtensionPackageCache.Invalidate();
			LoadExtensions(_sessionOptions! with { Extensions = null });
			DispatchSessionLifecycle("session_start", "reload", null);
		}

		RefreshProviderHooks();
		ApplyTools();
	}

	public string ExpandPromptTemplate(string text) => Prompts.PromptTemplates.Expand(text, PromptTemplates);

	/// 展开一条用户输入：先展开 <c>/skill:name</c> 技能命令，再展开提示词模板，顺序与 pi 一致。
	public string ExpandInput(string text)
	{
		if (text.Length == 0)
		{
			return text;
		}

		// 大多数输入既不是技能命令也不是模板（不以 '/' 开头），先快速返回避免任何额外分配。
		if (text[0] != '/')
		{
			return text;
		}

		return Prompts.PromptTemplates.Expand(
			Skills.Skills.ExpandCommand(text, DiscoveredSkills),
			PromptTemplates);
	}

	/// 把一条文本输入（可选图片）组装成待发送的用户消息，展开技能命令与提示词模板。
	/// CLI、RPC 与桌面共用这条路径，保证三者的输入语义一致。
	public UserMessage PrepareInput(string text, IReadOnlyList<ImageContent>? images = null)
	{
		// 用户发消息：关联会话的自动续跑额度与子代理启动预算清零（PiDeck 同义）。
		// 子会话回报不走这里，所以不会被自己触发的父会话轮次清零。
		Linked?.NoteUserPrompt();
		Subagents?.NoteUserPrompt();

		// 计划模式：PiDeck 的 Plan 开关会在消息首行注入隐藏标记。带标记就开启，
		// 随后第一条无标记消息（来自同一开关流）自动退出；/plan 手动的源不自动退出。
		if (PlanMode.TryStripMarker(text, out var withoutMarker))
		{
			_planModeFromMarker = true;
			SetPlanMode(true);
			text = withoutMarker;
		}
		else if (PlanModeEnabled && _planModeFromMarker)
		{
			_planModeFromMarker = false;
			SetPlanMode(false);
		}

		// 目标模式：带标记进入/推进目标；切回普通模式的下一条无标记消息只暂停，不清除。
		var goalMarked = GoalMode.TryStripMarker(text, out var objective);
		if (goalMarked)
		{
			text = objective;
			if (_goal.Objective.Length == 0 || _goal.Phase == GoalState.Complete)
			{
				SetGoal(objective);
			}
			else if (_goal.Phase is GoalState.Paused or GoalState.Blocked)
			{
				// 暂停/阻塞 ≠ 完成：正文只是这一轮的指令，目标保持不变（PiDeck 同义）。
				// 与 /goal resume 同一入口：轮次/token 触顶阻塞的目标恢复时补预算，否则刚开跑又会撞墙。
				PrepareGoalResumeBudget();
				SetGoal(_goal.Objective, resetRounds: false);
			}
			// 目标已是 active：正文只是本轮指令，状态不变，不必写条目或重画目标条。
		}
		else if (_goal.Running)
		{
			// 切回普通模式发的第一条消息：目标不静默停掉，给一条提示。
			// 只丢自动续轮，不打断正在跑的轮次：用户可能只是补充一句，不是喊停。
			PauseGoal(notify: true);
		}

		var expanded = ExpandInput(text);
		var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		UserMessage message;
		if (images is not { Count: > 0 })
		{
			message = new UserMessage { Content = MessageContent.FromText(expanded), Timestamp = timestamp };
		}
		else
		{
			var blocks = new List<ContentBlock>(images.Count + 1) { new TextContent { Text = expanded } };
			blocks.AddRange(images);
			message = new UserMessage { Content = MessageContent.FromBlocks(blocks), Timestamp = timestamp };
		}

		if (goalMarked)
		{
			_goalMarkedMessages.Add(message, GoalMarkedTag);
		}

		return message;
	}

	/// 附件图片按当前模型的 <c>inputLimits.images.resize</c> 归一化：限制内原样保留
	/// （动画 GIF/WebP 也不动），超限才解码、应用 EXIF 方向、缩放并重编码；失败的那张
	/// 改成一句括注。与 pi 的 <c>_normalizePromptImages</c> 同义。
	/// <para>
	/// 归一化放在要进上下文的时刻，不放在 <see cref="PrepareInput"/>：
	/// 解码 + 重采样是 CPU 重活（12MP 照片数百毫秒），<see cref="PrepareInput"/> 在桌面端
	/// 是 UI 线程上的同步调用；排队消息也可能在等待期间换了模型。
	/// </para>
	private UserMessage NormalizeMessage(UserMessage message)
	{
		if (message.Content.Blocks is not { Count: > 0 } blocks ||
			!blocks.Any(static block => block is ImageContent))
		{
			return message;
		}

		if (Settings.Images.BlockImages)
		{
			return message with { Content = MessageContent.FromBlocks(ReplaceImages(blocks, ImageBlockedNote)) };
		}

		var options = ImageResizeOptions.FromInputLimits(Model.InputLimits);
		var normalized = new List<ContentBlock>(blocks.Count);
		var hints = new List<string>();
		var changed = false;
		var imageCount = 0;

		foreach (var block in blocks)
		{
			if (block is not ImageContent image)
			{
				normalized.Add(block);
				continue;
			}

			if (++imageCount > options.MaxPerMessage)
			{
				hints.Add($"[Image omitted: maxPerMessage={options.MaxPerMessage}.]");
				changed = true;
				continue;
			}

			if (!image.TryGetByteArray(out var bytes))
			{
				hints.Add("[Image omitted: data is not valid base64.]");
				changed = true;
				continue;
			}

			var processed = ImagePipeline.ProcessBytes(bytes, image.MimeType, options, autoResize: Settings.Images.AutoResize);
			if (!processed.Ok)
			{
				hints.Add(processed.Error ?? "[Image omitted.]");
				changed = true;
				continue;
			}

			// 未重编码时沿用原始 base64 字符串：省一次大字符串的分配与拷贝。
			// 判据用「原样返回同一个数组」，不比较 mime：扩展名与内容不符时 mime 会变，
			// 但字节没变，仍可复用调用方手里的 base64。
			var unchanged = ReferenceEquals(processed.Bytes, bytes);
			normalized.Add(unchanged
				? image
				: ImageContent.FromOwnedBytes(processed.Bytes, processed.MimeType));
			changed |= !unchanged;
			hints.AddRange(processed.Hints);
		}

		if (!changed && hints.Count == 0)
		{
			return message;
		}

		if (hints.Count > 0)
		{
			AppendHints(normalized, hints);
		}

		return message with { Content = MessageContent.FromBlocks(normalized) };
	}

	/// 扩展的 <c>before_agent_start</c>：应用返回的 <c>systemPrompt</c>、就地修改的
	/// <c>systemPromptOptions.sections</c>，以及要注入本轮的隐藏 <c>message</c>。
	/// 注入的消息作为 <see cref="UserMessage"/> 跟在用户消息后面进入同一轮，
	/// 由 MessageStart/End 事件照常落盘。
	private IReadOnlyList<Message> DispatchBeforeAgentStart(Message message)
	{
		if (Extensions is not { } extensions || !extensions.ListensTo("before_agent_start"))
		{
			_extensionSystemPrompt = null;
			_extensionSections = null;
			_extensionSignature = string.Empty;
			return [message];
		}

		// 始终以基础提示词为输入：扩展看到的是「没有它自己上一轮改动」的版本。
		var basePrompt = _refreshedSystemPrompt ??= BuildRefreshedPrompt();
		var baseSections = basePrompt.Sections;
		var sectionsNode = new JsonObject();
		var currentSections = new Dictionary<string, string?>(StringComparer.Ordinal);
		if (baseSections is not null)
		{
			foreach (var pair in baseSections)
			{
				sectionsNode[pair.Key] = pair.Value;
				currentSections[pair.Key] = pair.Value;
			}
		}

		// 扩展看到完整章节集合，包括本轮变化的 plan/goal 等；但不含它自己上轮的改动。
		if (_dynamicSections is { Count: > 0 } dynamicSections)
		{
			foreach (var pair in dynamicSections)
			{
				sectionsNode[pair.Key] = pair.Value;
				currentSections[pair.Key] = pair.Value;
			}
		}

		var payload = new JsonObject
		{
			["messageType"] = message is UserMessage ? "user" : "custom",
			["systemPrompt"] = Transcript.GetText(basePrompt),
			// pi 1.5.x 的可变章节；PiDeck 0.12 的 plan/goal/security 扩展优先改这里。
			["systemPromptOptions"] = new JsonObject { ["sections"] = sectionsNode },
		};
		if (message is UserMessage { Content.IsText: true } user)
		{
			payload["prompt"] = user.Content.Text;
		}
		else if (message is UserMessage { Content.Blocks: { } blocks })
		{
			payload["images"] = PiJson.SerializeBlocks(
				[.. blocks.OfType<ImageContent>()]);
		}

		var baseSystemPrompt = Transcript.GetText(basePrompt);
		var updated = extensions.Dispatch("before_agent_start", payload);
		// payload 里本来就带 systemPrompt；只有扩展把它改成别的文本才算覆盖。
		// 只改 sections 的扩展（PiDeck 0.12 的 plan/goal）不能因为回声覆盖掉自己的章节。
		if (updated["systemPrompt"] is JsonValue value &&
			value.TryGetValue<string>(out var systemPrompt) &&
			!string.IsNullOrWhiteSpace(systemPrompt) &&
			!string.Equals(systemPrompt, baseSystemPrompt, StringComparison.Ordinal))
		{
			_extensionSystemPrompt = new SystemMessage
			{
				Content = MessageContent.FromText(systemPrompt),
				Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			};
			_extensionSections = null;
			_extensionSignature = string.Empty;
		}
		else
		{
			// 只改 sections 时不重建首条 system：章节差量随中段 system 发出，开头前缀不变。
			_extensionSystemPrompt = null;
			_extensionSections = SectionDiff(updated, currentSections);
			_extensionSignature = DynamicSignature(_extensionSections);
		}

		return WithExtensionMessage(message, updated);
	}

	/// 把扩展就地改写的 sections 与当前集合比对，只留下变化的名字。没有变化返回 null。
	private static Dictionary<string, string?>? SectionDiff(
		JsonObject updated,
		Dictionary<string, string?> current)
	{
		if (updated["systemPromptOptions"] is not JsonObject options ||
			options["sections"] is not JsonObject sections)
		{
			return null;
		}

		var diff = new Dictionary<string, string?>(StringComparer.Ordinal);
		foreach (var pair in sections)
		{
			var text = pair.Value is JsonValue value && value.GetValueKind() == JsonValueKind.String
				? value.GetValue<string>()
				: pair.Value?.ToString();
			if (!current.TryGetValue(pair.Key, out var existing) ||
				!string.Equals(existing, text, StringComparison.Ordinal))
			{
				diff[pair.Key] = text;
			}
		}

		// 扩展删掉的章节也要发出，否则模型仍按旧章节执行。
		foreach (var name in current.Keys)
		{
			if (!sections.ContainsKey(name))
			{
				diff[name] = null;
			}
		}

		return diff.Count > 0 ? diff : null;
	}

	/// 应用 before_agent_start 返回的隐藏消息。PiDeck 的 goal 用它在每轮带上 Round 行。
	private static IReadOnlyList<Message> WithExtensionMessage(Message message, JsonObject updated)
	{
		if (updated["message"] is not JsonObject custom ||
			custom["customType"] is not JsonValue typeValue ||
			typeValue.GetValueKind() != JsonValueKind.String ||
			typeValue.GetValue<string>() is not { Length: > 0 } customType)
		{
			return [message];
		}

		var injected = new UserMessage
		{
			Content = PiJsonValue.ReadMessageContent(custom["content"]),
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			CustomType = customType,
			// display 缺省为 true；只有显式 false 才不进时间线。
			Display = custom["display"] is not JsonValue display ||
				display.GetValueKind() != JsonValueKind.False,
		};
		return [message, injected];
	}

	/// 扩展的 <c>tool_result</c>：先让扩展改写结果，再跑用户钩子与图片归一化。
	private AfterToolCallResult? DispatchToolResult(AfterToolCallContext context)
	{
		if (Extensions is not { } extensions || !extensions.ListensTo("tool_result"))
		{
			return null;
		}

		var payload = new JsonObject
		{
			["toolName"] = context.ToolCall.Name,
			["toolCallId"] = context.ToolCall.Id,
			["input"] = context.Arguments.DeepClone(),
			["content"] = PiJson.SerializeBlocks(context.Result.Content),
			["isError"] = context.IsError,
		};
		if (context.Result.Details is { } details)
		{
			payload["details"] = details.DeepClone();
		}
		if (context.Result.StructuredContent is { } structured)
		{
			payload["structuredContent"] = structured.DeepClone();
		}

		var updated = extensions.Dispatch("tool_result", payload);
		var content = ReadContent(updated["content"]);
		var hasDetails = updated.ContainsKey("details");
		var hasStructured = updated.ContainsKey("structuredContent");
		bool? isError = updated["isError"] is JsonValue errorValue && errorValue.TryGetValue<bool>(out var parsedError)
			? parsedError
			: null;
		if (content is null && !hasDetails && !hasStructured && isError is null)
		{
			return null;
		}

		return new AfterToolCallResult
		{
			Content = content,
			Details = hasDetails ? updated["details"]?.DeepClone() : null,
			HasDetails = hasDetails,
			StructuredContent = hasStructured ? updated["structuredContent"]?.DeepClone() : null,
			HasStructuredContent = hasStructured,
			IsError = isError,
		};
	}

	private static IReadOnlyList<ContentBlock>? ReadContent(JsonNode? node) =>
		node is JsonArray ? PiJson.DeserializeBlocks(node) : null;

	/// 扩展的 <c>agent_end</c>：本轮结束、自动重试与后续队列尚未决定时触发。
	private void DispatchAgentEnd(AgentEndEvent end)
	{
		var messages = new JsonArray();
		foreach (var message in end.Messages)
		{
			messages.Add(PiJson.SerializeMessageNode(message));
		}

		DispatchExtension("agent_end", new JsonObject
		{
			["messages"] = messages,
			["willRetry"] = end.WillRetry,
		});
	}

	/// 工具结果的图片同样会进入历史与后续每个请求（MCP、扩展、截图工具），
	/// 与 pi 的 <c>normalizeToolResultImages</c> 同义：先跑扩展与用户钩子，再把结果里的图片按当前模型
	/// 限制缩放/转码；括注作为额外的文本块追加在后面。与 <c>read</c> 的差别是失败时**保留原图块**：
	/// 工具已经产出了它，删掉等于改变工具行为。
	private async ValueTask<AfterToolCallResult?> NormalizeToolResultImagesAsync(
		AfterToolCallContext context,
		CancellationToken cancellationToken)
	{
		var extensionHook = DispatchToolResult(context);
		if (extensionHook is not null)
		{
			context = context with
			{
				Result = context.Result with
				{
					Content = extensionHook.Content ?? context.Result.Content,
					Details = extensionHook.HasDetails ? extensionHook.Details : context.Result.Details,
					StructuredContent = extensionHook.HasStructuredContent ? extensionHook.StructuredContent : context.Result.StructuredContent,
					IsError = extensionHook.IsError ?? context.Result.IsError,
				},
				IsError = extensionHook.IsError ?? context.IsError,
			};
		}

		var userHook = _userAfterToolCall is { } hook
			? await hook(context, cancellationToken).ConfigureAwait(false)
			: null;
		var merged = MergeAfterToolCallHooks(extensionHook, userHook);

		var content = merged?.Content ?? context.Result.Content;
		if (RepeatToolCallNote(context) is { Length: > 0 } repeatNote)
		{
			// 提醒追加在结果末尾：不改变工具自己的输出，模型也能看见。
			content = [.. content, new TextContent { Text = repeatNote }];
			merged = new AfterToolCallResult
			{
				Content = content,
				Details = merged?.Details,
				HasDetails = merged?.HasDetails ?? false,
				StructuredContent = merged?.StructuredContent,
				HasStructuredContent = merged?.HasStructuredContent ?? false,
				IsError = merged?.IsError,
				Usage = merged?.Usage,
				Terminate = merged?.Terminate,
			};
		}
		if (!content.Any(static block => block is ImageContent))
		{
			return merged;
		}

		var normalized = await Task.Run(() => NormalizeImageBlocks(content), cancellationToken).ConfigureAwait(false);
		if (ReferenceEquals(normalized, content))
		{
			return merged;
		}

		return new AfterToolCallResult
		{
			Content = normalized,
			Details = merged?.Details,
			HasDetails = merged?.HasDetails ?? false,
			StructuredContent = merged?.StructuredContent,
			HasStructuredContent = merged?.HasStructuredContent ?? false,
			IsError = merged?.IsError,
			Usage = merged?.Usage,
			Terminate = merged?.Terminate,
		};
	}

	private const string ImageBlockedNote = "(image omitted: image input is disabled)";

	/// 同一工具与同一参数的调用计数。阈值与 DSH 的 repeat-tool-reminder 同值：
	/// 第 3、5、8 次追加一句提醒，用户发新消息时清零。
	/// 并行工具批次的 afterToolCall 会并发进来，必须用并发字典。
	private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, int> _recentToolCalls = new();

	private string? RepeatToolCallNote(AfterToolCallContext context)
	{
		var signature = HashToolCall(context.ToolCall.Name, context.ToolCall.Arguments);
		var count = _recentToolCalls.AddOrUpdate(signature, 1, static (_, previous) => previous + 1);
		if (count is not (3 or 5 or 8))
		{
			return null;
		}

		return $"[重复调用提醒] `{context.ToolCall.Name}` 用相同参数已调用 {count} 次。先确认是否在原地打转：换参数、换工具，或把结论写给用户。";
	}

	/// 参数 JSON 的 FNV-1a 64 位哈希。签名只在本进程内比较，不需要密码学强度。
	/// 直接遍历 JsonNode，不先 ToJsonString：write 的正文可能几 MB，为算 64 位签名
	/// 生成整串是单次 MB 级分配。字符串只取前 512 字符加长度，足够区分调用。
	private static ulong HashToolCall(string toolName, JsonObject arguments)
	{
		var hash = Mix(14695981039346656037UL, toolName);
		return MixNode(hash, arguments);
	}

	private static ulong Mix(ulong hash, ReadOnlySpan<char> text)
	{
		foreach (var c in text)
		{
			hash = (hash ^ c) * 1099511628211UL;
		}

		return hash;
	}

	private static ulong Mix(ulong hash, char value) => (hash ^ value) * 1099511628211UL;

	private static ulong Mix(ulong hash, int value)
	{
		hash = (hash ^ (uint)value) * 1099511628211UL;
		return (hash ^ (uint)(value >> 32)) * 1099511628211UL;
	}

	private static ulong MixNode(ulong hash, JsonNode? node)
	{
		switch (node)
		{
			case JsonObject obj:
				hash = Mix(hash, '{');
				foreach (var (name, value) in obj)
				{
					hash = Mix(hash, name);
					hash = MixNode(hash, value);
				}

				return Mix(hash, '}');

			case JsonArray array:
				hash = Mix(hash, '[');
				foreach (var item in array)
				{
					hash = MixNode(hash, item);
				}

				return Mix(hash, ']');

			case JsonValue value when value.TryGetValue<string>(out var text):
				hash = Mix(hash, text.AsSpan(0, Math.Min(text.Length, 512)));
				return Mix(hash, text.Length);

			case JsonValue value:
				return Mix(hash, value.ToJsonString());

			default:
				return Mix(hash, 'n');
		}
	}

	private static List<ContentBlock> ReplaceImages(IReadOnlyList<ContentBlock> blocks, string note)
	{
		var replaced = new List<ContentBlock>(blocks.Count);
		var previousWasNote = false;
		foreach (var block in blocks)
		{
			if (block is ImageContent)
			{
				if (!previousWasNote)
				{
					replaced.Add(new TextContent { Text = note });
				}

				previousWasNote = true;
				continue;
			}

			replaced.Add(block);
			// 延迟正文很长，长度不同不可能是括注，不必为比较解码整段。
			previousWasNote = block is TextContent text &&
				text.TextLength == note.Length &&
				string.Equals(text.Text, note, StringComparison.Ordinal);
		}

		return replaced;
	}

	private static AfterToolCallResult? MergeAfterToolCallHooks(
		AfterToolCallResult? extensionHook,
		AfterToolCallResult? userHook)
	{
		if (extensionHook is null)
		{
			return userHook;
		}

		if (userHook is null)
		{
			return extensionHook;
		}

		return new AfterToolCallResult
		{
			Content = userHook.Content ?? extensionHook.Content,
			Details = userHook.HasDetails ? userHook.Details : extensionHook.Details,
			HasDetails = userHook.HasDetails || extensionHook.HasDetails,
			StructuredContent = userHook.HasStructuredContent ? userHook.StructuredContent : extensionHook.StructuredContent,
			HasStructuredContent = userHook.HasStructuredContent || extensionHook.HasStructuredContent,
			IsError = userHook.IsError ?? extensionHook.IsError,
			Usage = userHook.Usage ?? extensionHook.Usage,
			Terminate = userHook.Terminate ?? extensionHook.Terminate,
		};
	}

	/// 逐块处理图片；没有任何改动时返回原列表（调用方据此跳过重写）。
	private List<ContentBlock>? NormalizeImageBlocks(IReadOnlyList<ContentBlock> content)
	{
		if (Settings.Images.BlockImages)
		{
			return ReplaceImages(content, ImageBlockedNote);
		}

		var options = ImageResizeOptions.FromInputLimits(Model.InputLimits);
		List<ContentBlock>? normalized = null;
		for (var index = 0; index < content.Count; index++)
		{
			if (content[index] is not ImageContent image)
			{
				normalized?.Add(content[index]);
				continue;
			}

			// 解不开/处理失败：保留原图块（与 pi 一致），不删工具产出。
			if (!image.TryGetByteArray(out var bytes))
			{
				normalized?.Add(image);
				continue;
			}

			var processed = ImagePipeline.ProcessBytes(bytes, image.MimeType, options, autoResize: Settings.Images.AutoResize);
			if (!processed.Ok)
			{
				normalized?.Add(image);
				continue;
			}

			var bytesUnchanged = ReferenceEquals(processed.Bytes, bytes);
			if (bytesUnchanged && processed.Hints.Count == 0)
			{
				normalized?.Add(image);
				continue;
			}

			normalized ??= [.. content.Take(index)];
			normalized.Add(bytesUnchanged
				? image
				: ImageContent.FromOwnedBytes(processed.Bytes, processed.MimeType));
			if (processed.Hints.Count > 0)
			{
				normalized.Add(new TextContent { Text = string.Join("\n", processed.Hints) });
			}
		}

		return normalized;
	}

	/// 把括注并进第一个文本块（没有就补一个），与 pi 把 hints 拼进 prompt 的位置一致。
	private static void AppendHints(List<ContentBlock> blocks, IReadOnlyList<string> hints)
	{
		var text = string.Join("\n", hints);
		for (var index = 0; index < blocks.Count; index++)
		{
			if (blocks[index] is TextContent existing)
			{
				blocks[index] = new TextContent
				{
					Text = existing.Text.Length > 0 ? $"{existing.Text}\n\n{text}" : text,
				};
				return;
			}
		}

		blocks.Insert(0, new TextContent { Text = text });
	}

	private ValueTask<Message> NormalizeQueuedMessageAsync(Message message, CancellationToken cancellationToken) =>
		new(NormalizeMessageAsync(message, cancellationToken));

	/// 归一化是 CPU 密集的：放到线程池，别占住桌面 UI 线程或 RPC 事件循环。
	private Task<Message> NormalizeMessageAsync(Message message, CancellationToken cancellationToken)
	{
		if (message is not UserMessage user ||
			user.Content.Blocks is not { Count: > 0 } blocks ||
			!blocks.Any(static block => block is ImageContent))
		{
			return Task.FromResult(message);
		}

		return Task.Run<Message>(() =>
		{
			cancellationToken.ThrowIfCancellationRequested();
			return NormalizeMessage(user);
		}, cancellationToken);
	}

	/// 把叶子移动到 <paramref name="targetId"/>，并先把被放弃的路径摘要成一条
	/// <c>branch_summary</c> 条目。
	public async Task<BranchSummaryResult?> NavigateWithSummaryAsync(
		string targetId,
		string? customInstructions = null,
		CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();
		if (IsRunning)
		{
			throw new InvalidOperationException("Cannot navigate while the session is streaming");
		}

		var result = await BranchSummarizer.NavigateWithSummaryAsync(
			Session,
			_agent.Model,
			_directStreamFn,
			_streamOptions,
			Settings.Compaction.ForModel(_agent.Model),
			Settings.BranchSummary,
			targetId,
			customInstructions,
			cancellationToken,
			thinkingLevel: _agent.ThinkingLevel).ConfigureAwait(false);

		_agent.SetMessages(Session.BuildProjectedMessages());
		RestoreModeStateAfterBranchChange();
		return result;
	}

	/// 直接把叶子移到某个条目并重载消息，不生成分支摘要。界面上的「跳到此处」用它，
	/// 只做回退不做摘要生成，因此是即时操作。
	public void NavigateTo(string entryId)
	{
		ThrowIfDisposed();

		if (IsRunning)
		{
			throw new InvalidOperationException("运行期间不能切换分支");
		}

		if (!Session.Contains(entryId))
		{
			throw new InvalidOperationException($"找不到条目 {entryId}");
		}

		Session.Branch(entryId);
		ReloadWorktreeState();
		_agent.SetMessages(Session.BuildProjectedMessages());
		RestoreModeStateAfterBranchChange();
	}

	/// 替换当前会话，<c>switch_session</c>、<c>fork</c>、<c>clone</c> 都需要它。代理保留自己的模型、
	/// 工具与设置，会话记录则按新会话的分支重建。
	public void SwitchSession(SessionManager session)
	{
		ThrowIfDisposed();
		ArgumentNullException.ThrowIfNull(session);

		if (IsRunning)
		{
			throw new InvalidOperationException("Cannot switch sessions while streaming");
		}

		var previousFile = Session.SessionFile;
		Session = session;
		ReloadWorktreeState();
		// 投影缓存按修订号去重，两个会话的修订号可能相同；换会话必须清掉，
		// 否则下一次请求会把旧分支的消息发出去。
		_projectedCache = null;
		_projectedIdsCache = null;
		_projectedCacheRevision = -1;
		_projectedCachePrompt = null;
		_projectedCacheHead = null;
		// 冻结的 head 属于上一个会话：新会话按自己的历史（有压缩检查点就用它）重新定。
		_frozenHead = null;
		// 「已写入的思考档」也属于上一个会话：不复位会让新会话少写或多写一条，重开时读到错档位。
		_persistedThinkingLevelLoaded = false;
		_persistedThinkingLevel = null;
		_scanProjected = null;
		_scanSnapshot = null;
		_scanSystems = [];
		_agent.SetMessages(Session.BuildProjectedMessages());

		// 恢复会话记录的思考级别；没有记录时回落到 settings / pi 默认，而不是把占位的 off 当显式选择。
		var context = Session.Entries.Count > 0 ? Session.BuildSessionContext() : null;
		var restored = context is { ThinkingLevelRecorded: true }
			? context.ThinkingLevel
			: DefaultThinkingLevel(_agent.Model);
		_agent.SetThinkingLevel(ThinkingLevelResolver.Clamp(_agent.Model, restored));

		RestoreModeStateAfterBranchChange();
		PublishTodoWidget(CurrentTodo());
		// pi 在会话替换时给扩展 shutdown + start；本端口复用宿主，但事件照发。
		NotifySessionReplaced("resume", previousFile);
	}

	/// 在当前会话的 <paramref name="entryId"/> 处派生，并切换到新的会话文件。
	/// <paramref name="position"/> 取 <c>before</c>（在用户消息之前派生，RPC 的默认值）或 <c>at</c>
	/// （保留该条目本身，也就是 <see cref="CloneAsync"/> 的行为）。
	/// <returns>被派生那条用户消息的文本；在条目处派生时返回 <c>null</c>。</returns>
	public string? ForkAt(string entryId, string position = "before")
	{
		ThrowIfDisposed();

		if (IsRunning)
		{
			throw new InvalidOperationException("Cannot fork while streaming");
		}

		var selected = Session.GetEntry(entryId)
			?? throw new InvalidOperationException("Invalid entry ID for forking");

		string? targetLeafId;
		string? selectedText = null;

		if (position == "at")
		{
			targetLeafId = selected.Id;
		}
		else
		{
			if (selected is not SessionMessageEntry { Message: UserMessage user })
			{
				throw new InvalidOperationException("Invalid entry ID for forking");
			}

			targetLeafId = selected.ParentId;
			selectedText = user.Content.Text ?? string.Empty;
		}

		if (!Session.IsPersisted)
		{
			// 内存会话无法再产生第二个文件，改为移动叶子。
			if (targetLeafId is null)
			{
				Session.StartNew();
			}
			else
			{
				Session.Branch(targetLeafId);
			}

			_agent.SetMessages(Session.BuildProjectedMessages());
			ReloadWorktreeState();
			RestoreModeStateAfterBranchChange();
			PublishTodoWidget(CurrentTodo());
			NotifySessionReplaced("fork", null);
			return selectedText;
		}

		var sourceFile = Session.SessionFile;
		if (targetLeafId is null)
		{
			Session.StartNew(parentSession: sourceFile);
		}
		else
		{
			Session.CreateBranchedSession(targetLeafId);
		}

		_agent.SetMessages(Session.BuildProjectedMessages());
		ReloadWorktreeState();
		RestoreModeStateAfterBranchChange();
		PublishTodoWidget(CurrentTodo());
		NotifySessionReplaced("fork", sourceFile);
		return selectedText;
	}

	/// 「编辑重发」：在当前会话文件里把 <paramref name="entryId"/> 及其全部后继改成墓碑，
	/// 再把代理消息重置为截断后的投影。会话 id 与文件不变，侧栏不会多出一条会话；
	/// 旧回答的工具调用链也不会作为平行分支残留。
	/// <returns>被截断的条目数。</returns>
	public int RewindForResend(string entryId)
	{
		ThrowIfDisposed();

		if (IsRunning)
		{
			throw new InvalidOperationException("Cannot rewind while streaming");
		}

		var truncated = Session.TruncateForResend(entryId);
		ReloadWorktreeState();
		_agent.SetMessages(Session.BuildProjectedMessages());
		RestoreModeStateAfterBranchChange();
		PublishTodoWidget(CurrentTodo());
		return truncated;
	}

	/// 「编辑助手回复」：原条目留在文件里，追加一条 <c>context_edit</c> 把投影换成新正文。
	/// 与编辑重发不同：不截断后续回合，也不重新请求模型，下一轮看到的才是改过的正文。
	public void EditAssistantMessage(string entryId, string text)
	{
		ThrowIfDisposed();

		if (IsRunning)
		{
			throw new InvalidOperationException("Cannot edit a message while streaming");
		}

		if (Session.Entries.FirstOrDefault(entry => string.Equals(entry.Id, entryId, StringComparison.Ordinal))
			is not SessionMessageEntry { Message: AssistantMessage })
		{
			throw new InvalidOperationException($"Entry {entryId} is not an assistant message");
		}

		Session.AppendContextEdit(entryId, MessageContent.FromText(text));
		_agent.SetMessages(Session.BuildProjectedMessages());
	}

	public void CloneAsync()
	{
		ThrowIfDisposed();
		var leaf = Session.LeafId ?? throw new InvalidOperationException("Cannot clone session: no current entry selected");
		ForkAt(leaf, "at");
	}

	public Task<BranchSummaryResult?> SummarizeBranchAsync(
		string targetId,
		string? customInstructions = null,
		CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();
		return BranchSummarizer.SummarizeBranchAsync(
			Session,
			_agent.Model,
			_directStreamFn,
			_streamOptions,
			Settings.Compaction.ForModel(_agent.Model),
			Settings.BranchSummary,
			targetId,
			customInstructions,
			cancellationToken,
			thinkingLevel: _agent.ThinkingLevel);
	}

	public (long Tokens, int? LastUsageIndex) ContextTokens()
	{
		lock (_statisticsGate)
		{
			var messages = Session.BuildProjectedMessages();
			var anchorValid = UsageAnchorValid(Session.Revision);
			if (!ReferenceEquals(messages, _contextMessages) || anchorValid != _contextAnchorValid)
			{
				_contextTokens = EstimateContextIncrementally(messages, anchorValid);
				_contextMessages = messages;
				_contextAnchorValid = anchorValid;
			}

			// 开头提示词不进会话文件，投影里没有：不计入就会系统性低估，
			// 开了 context-fold 时光章节就四五 K token。已落盘的中段章节在投影里，不重复算。
			RefreshPromptOverhead(messages);
				return (_contextTokens.Tokens + _promptOverheadTokens, _contextTokens.LastUsageIndex);
		}
	}

	/// 重新计算提示词开销：开头那一份，加上还没落盘的中段差量。
	/// 提示词实例、章节签名与 revision 都没变就沿用上一次的值。
	/// 签名分开比，不拼成一整串：拼接每次都要把几十 KB 的章节复制一遍。
	private void RefreshPromptOverhead(IReadOnlyList<Message> projected)
	{
		var prompt = CurrentPromptMessage;
		var revision = Session.Revision;
		if (ReferenceEquals(prompt, _promptOverheadSource) &&
			_promptOverheadRevision == revision &&
			string.Equals(_dynamicSignature, _promptOverheadDynamic, StringComparison.Ordinal) &&
			string.Equals(_extensionSignature, _promptOverheadExtension, StringComparison.Ordinal))
		{
			return;
		}

		EnsureScan(projected, Session.BuildProjectedMessageIds());
		var head = PromptHead();
		// head 不在投影里时（普通会话）要自己算上；压缩检查点已经在投影里，不重复计。
		// 估算按 head 实例缓存：加消息、改章节时 head 往往没变，不必每轮再扫几十 KB。
		var tokens = 0L;
		if (_scanSnapshot is null)
		{
			if (!ReferenceEquals(head, _headTokensSource))
			{
				_headTokensSource = head;
				_headTokens = Compaction.ContextTokens.EstimateTokens(head);
			}

			tokens = _headTokens;
		}

		// 工具差量不计：它已经在 wire 的工具表里（另一份账），这里只补还没落盘的章节。
		if (SectionDelta(head, prompt) is { Count: > 0 } sections)
		{
			tokens += Compaction.ContextTokens.EstimateTokens(new SystemMessage
			{
				Content = MessageContent.Empty,
				Sections = sections,
			});
		}

		_promptOverheadTokens = tokens;
		_promptOverheadSource = prompt;
		_promptOverheadRevision = revision;
		_promptOverheadDynamic = _dynamicSignature;
		_promptOverheadExtension = _extensionSignature;
	}

	/// <summary>
	/// 与 pi 的 estimateProjectedContextTokens 一致：最后一次 usage 之后如果发生过
	/// compaction / context_edit / context-fold 提交，那条 usage 的 input 已不能代表当前投影，
	/// 退回全量估算。否则压缩完的大会话仍会显示/判断成 600K+，小窗口模型会反复触发压缩。
	/// </summary>
	private bool UsageAnchorValid(long revision)
	{
		if (_contextAnchorRevision == revision)
		{
			return _contextAnchorValid;
		}

		_contextAnchorRevision = revision;

		// 从叶子往上找到第一条相关条目就够了：命中带用量的助手回复说明它之后没有失效信号；
		// 先碰到 compaction/context_edit 则锚点已失效。不必构建整条分支。
		var lastRelevant = Session.FindFromLeaf(static entry => entry switch
		{
			CompactionEntry or ContextEditEntry => true,
			CustomEntry { CustomType: FoldStore.EntryType } => true,
			SessionMessageEntry { Message: AssistantMessage assistant } => HasUsableUsage(assistant),
			_ => false,
		});

		_contextAnchorValid = lastRelevant is SessionMessageEntry { Message: AssistantMessage };
		return _contextAnchorValid;
	}

	private static bool HasUsableUsage(AssistantMessage message) =>
		message.StopReason is not (StopReason.Aborted or StopReason.Error) &&
		Compaction.ContextTokens.CalculateContextTokens(message.Usage) > 0;

	/// 与 <see cref="Compaction.ContextTokens.EstimateContextTokens"/> 同语义，但按消息引用复用已估算的
	/// 前缀：追加一条消息只重新估算那一条，不重算整段历史。26,983 条的真实会话里，这一步从
	/// 约 124 ms（UI 线程）降到不足 1 ms；分支导航或上下文编辑改写了前缀时，退回到第一个不一致处重算。
	/// <para>
	/// 压缩会把旧前缀换成摘要、保留尾部消息：尾部引用对齐时直接搬运旧估算值，
	/// 压缩后不再为整条保留历史重新估算。
	/// </para>
	private (long Tokens, int? LastUsageIndex) EstimateContextIncrementally(
		IReadOnlyList<Message> messages,
		bool useUsageAnchor)
	{
		var previous = _estimateSource;
		var oldCount = previous is null ? 0 : Math.Min(_estimateCount, previous.Count);

		var reusable = 0;
		if (previous is not null)
		{
			var limit = Math.Min(oldCount, messages.Count);
			while (reusable < limit && ReferenceEquals(previous[reusable], messages[reusable])) reusable++;
		}

		// 同一列表引用时只能按末尾追加处理；就地改写无法用引用比较发现。
		var sameList = ReferenceEquals(previous, messages);
		var appendOnly = reusable == oldCount && _estimateCount == oldCount && messages.Count >= oldCount;
		var copiedSuffix = 0;

		if (!appendOnly && !sameList && previous is not null && reusable < Math.Min(oldCount, messages.Count))
		{
			var limit = Math.Min(oldCount, messages.Count) - reusable;
			while (copiedSuffix < limit &&
				ReferenceEquals(previous[oldCount - 1 - copiedSuffix], messages[messages.Count - 1 - copiedSuffix]))
			{
				copiedSuffix++;
			}
		}

		if (_estimateValues.Length < messages.Count)
		{
			// 追加式增长：按倍增扩容，避免每条新消息都重分配整段数组。
			var capacity = Math.Max(messages.Count, _estimateValues.Length * 2 + 64);
			var resized = GC.AllocateUninitializedArray<long>(capacity);
			Array.Copy(_estimateValues, resized, _estimateCount);
			_estimateValues = resized;
		}

		if (copiedSuffix > 0)
		{
			// 源与目标可能重叠，Array.Copy 按 memmove 语义处理。
			Array.Copy(
				_estimateValues,
				oldCount - copiedSuffix,
				_estimateValues,
				messages.Count - copiedSuffix,
				copiedSuffix);
		}

		var estimateEnd = messages.Count - copiedSuffix;
		for (var i = reusable; i < estimateEnd; i++)
		{
			_estimateValues[i] = Compaction.ContextTokens.EstimateTokens(messages[i]);
		}

		_estimateSource = messages;
		_estimateCount = messages.Count;

		long total;
		if (appendOnly)
		{
			total = _estimateTotal;
			for (var i = oldCount; i < messages.Count; i++)
			{
				total += _estimateValues[i];
			}
		}
		else
		{
			total = 0;
			for (var i = 0; i < messages.Count; i++)
			{
				total += _estimateValues[i];
			}
		}

		_estimateTotal = total;

		if (!useUsageAnchor)
		{
			return (total, null);
		}

		var anchor = Compaction.ContextTokens.LastAssistantUsage(messages);
		if (anchor is null)
		{
			return (total, null);
		}

		// 有可用用量时：锚点之前按真实用量，之后按估算累加。只求尾部，不再扫锚点前的前缀。
		long trailing = 0;
		for (var i = anchor.Value.Index + 1; i < messages.Count; i++)
		{
			trailing += _estimateValues[i];
		}

		return (Compaction.ContextTokens.CalculateContextTokens(anchor.Value.Usage) + trailing, anchor.Value.Index);
	}

	public bool ShouldCompact() =>
		Compaction.ContextTokens.ShouldCompact(ContextTokens().Tokens, _agent.Model.ContextWindow, Settings.Compaction.ForModel(_agent.Model));

	/// 摘要较旧的条目并记录一条 <c>compaction</c> 条目。没有可压缩内容时返回 <c>null</c>。
	/// 完成后会从会话刷新代理的会话记录。
	/// <param name="reason">压缩原因（<c>manual</c> / <c>threshold</c> / <c>overflow</c>），随事件发给客户端。</param>
	public async Task<CompactionResult?> CompactAsync(
		string? customInstructions = null,
		CancellationToken cancellationToken = default,
		string reason = CompactionReasons.Manual,
		bool willRetry = false)
	{
		ThrowIfDisposed();
		if (_agent.IsStreaming)
		{
			throw new InvalidOperationException("Cannot compact while the session is streaming");
		}

		if (!TryBeginCompaction())
		{
			throw new InvalidOperationException("Cannot compact while compaction is already in progress");
		}

		// 手动压缩会把检查点之前的条目整体挤出投影，折叠块随之失效；先记住数量，成功后告诉用户。
		var foldedBlocks = _contextFold?.Status()?.ActiveBlocks ?? 0;
		CompactionResult? result;
		try
		{
			_cacheWarmer?.Cancel();
			Emit(new CompactionStartEvent { Reason = reason });
			var tokensBefore = ContextTokens().Tokens;
			result = await RunSummarizationWithRetryAsync(
				() => Compactor.CompactAsync(
					Session,
					_agent.Model,
					_directStreamFn,
					_streamOptions,
					Settings.Compaction.ForModel(_agent.Model),
					customInstructions,
					cancellationToken,
					thinkingLevel: _agent.ThinkingLevel,
					currentSystemMessage: CurrentSystemMessageSnapshot(),
					tokensBefore: tokensBefore),
				"compaction",
				reason,
				cancellationToken).ConfigureAwait(false);

			if (result is not null)
			{
				AppendTodoBriefAfterCompaction();
				_agent.SetMessages(Session.BuildProjectedMessages());
				if (foldedBlocks > 0)
				{
					UiHost?.Notify(new UiNotifyRequest(
						$"手动压缩已生效；之前的 {foldedBlocks} 个上下文折叠块已失效（原文被压缩检查点取代）。",
						"info"));
				}
			}
		}
		catch (OperationCanceledException)
		{
			Emit(new CompactionEndEvent { Reason = reason, Aborted = true, WillRetry = willRetry });
			throw;
		}
		catch (Exception exception)
		{
			Emit(new CompactionEndEvent
			{
				Reason = reason,
				ErrorMessage = exception.Message,
				WillRetry = willRetry,
			});
			throw;
		}
		finally
		{
			EndCompaction();
		}

		Emit(new CompactionEndEvent
		{
			Reason = reason,
			Result = result,
			EstimatedTokensAfter = result is null ? null : ContextTokens().Tokens,
			WillRetry = willRetry && result is not null,
		});

		return result;
	}

	public bool IsStreaming => _agent.IsStreaming;

	/// 会话已释放：关联会话的回报/转发不该再拉起它。
	public bool IsDisposed => _disposed;

	public AgentQueueMode SteeringMode
	{
		get => _agent.SteeringMode;
		set => _agent.SteeringMode = value;
	}

	public AgentQueueMode FollowUpMode
	{
		get => _agent.FollowUpMode;
		set => _agent.FollowUpMode = value;
	}

	public bool AutoCompactionEnabled { get; set; } = true;

	public (IReadOnlyList<Message> Steering, IReadOnlyList<Message> FollowUp) ClearQueue()
	{
		var cleared = _agent.ClearQueue();
		EmitQueueUpdate();
		return cleared;
	}

	public (IReadOnlyList<Message> Steering, IReadOnlyList<Message> FollowUp) PendingQueues() => _agent.PendingQueues();

	/// 撤回一条尚未投递的排队消息（界面的「撤回输入框 / 丢弃」）。
	/// 已投递给模型的那条不在队列里，会返回 false。
	public bool RemoveQueued(Message message)
	{
		var removed = _agent.RemoveQueued(message);
		if (removed)
		{
			EmitQueueUpdate();
		}

		return removed;
	}

	private void EmitQueueUpdate()
	{
		var (steering, followUp) = _agent.PendingQueues();
		Emit(new QueueUpdateEvent { Steering = steering, FollowUp = followUp });
	}

	public string? ErrorMessage => _agent.ErrorMessage;

	/// 订阅会话事件。外部订阅（UI、RPC 输出）默认隔离异常：一个渲染回调抛错不该让整轮会话失败。
	public IDisposable Subscribe(Func<AgentEvent, ValueTask> listener) => Subscribe(listener, isolateErrors: true);

	internal IDisposable Subscribe(Func<AgentEvent, ValueTask> listener, bool isolateErrors)
	{
		var effective = isolateErrors ? Isolate(listener) : listener;
		var subscription = _agent.Subscribe(effective);
		lock (_listenerGate)
		{
			_listeners = [.. _listeners, new ListenerRegistration(listener, effective, isolateErrors)];
		}

		return new ListenerHandle(subscription, this, listener);
	}

	private static Func<AgentEvent, ValueTask> Isolate(Func<AgentEvent, ValueTask> listener) =>
		@event => InvokeIsolatedAsync(listener, @event);

	private static async ValueTask InvokeIsolatedAsync(Func<AgentEvent, ValueTask> listener, AgentEvent @event)
	{
		try
		{
			await listener(@event).ConfigureAwait(false);
		}
		catch (Exception exception)
		{
			// 库不引日志依赖：宿主用 Trace 监听，未挂监听器时也不会丢行为。
			Trace.TraceError($"session event listener failed: {exception}");
		}
	}

	private void RemoveListener(Func<AgentEvent, ValueTask> listener)
	{
		lock (_listenerGate)
		{
			var index = Array.FindIndex(_listeners, registration => ReferenceEquals(registration.Original, listener));
			if (index < 0)
			{
				return;
			}

			if (_listeners.Length == 1)
			{
				_listeners = [];
				return;
			}

			var next = new ListenerRegistration[_listeners.Length - 1];
			Array.Copy(_listeners, 0, next, 0, index);
			Array.Copy(_listeners, index + 1, next, index, _listeners.Length - index - 1);
			_listeners = next;
		}
	}

	private void Emit(AgentEvent @event)
	{
		// 数组只整体替换，不在原数组上增删；这里拿到的是某一代的稳定快照。
		var listeners = _listeners;
		foreach (var listener in listeners)
		{
			if (listener.IsolateErrors)
			{
				// 异步订阅不阻塞会话；包装层已经吞掉异常。
				var pending = listener.Effective(@event);
				if (!pending.IsCompletedSuccessfully)
				{
					_ = pending.AsTask();
				}

				continue;
			}

			listener.Original(@event).AsTask().GetAwaiter().GetResult();
		}
	}

	private sealed class ListenerHandle(
		IDisposable inner,
		CodingAgentSession session,
		Func<AgentEvent, ValueTask> listener) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0)
			{
				return;
			}

			inner.Dispose();
			session.RemoveListener(listener);
		}
	}

	public void Abort()
	{
		_agent.Abort();
		CancelQuietly(_retryAbort);

		CancellationTokenSource? run;
		lock (_abortGate)
		{
			run = _runAbort;
		}

		// 自动压缩与重试退避期间 agent 本身并未流式运行，只取消 agent 不会停下这些阶段。
		CancelQuietly(run);
	}

	public async Task AbortAsync(CancellationToken cancellationToken = default)
	{
		Abort();

		TaskCompletionSource? completion;
		lock (_abortGate)
		{
			completion = _runCompletion;
		}

		if (completion is null)
		{
			return;
		}

		try
		{
			// 30 秒上盖：收尾阶段挂在不响应取消的 await 上时，调用方（RPC abort / 桌面停止）仍能拿到返回。
			await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			// 仍在收尾，把控制权交回调用方；下一轮开始前会话自己会落定。
		}
	}

	public bool IsRunning
	{
		get
		{
			lock (_abortGate)
			{
				return _runAbort is not null;
			}
		}
	}

	private CancellationTokenSource BeginRun(CancellationToken cancellationToken, bool goalRound = false)
	{
		CancellationTokenSource run;
		lock (_abortGate)
		{
			// 同一会话只允许一轮在跑：自动重试/压缩期间 IsStreaming 可能为 false，
			// 只靠 _agent 的 streaming 检查会让第二轮覆盖 _runAbort 并并行重入。
			if (_runAbort is not null)
			{
				throw new InvalidOperationException("Agent is already running");
			}

			run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			_runAbort = run;
			_runCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		}

		// 所有新 run 的统一入口：溢出/截断恢复额度按轮重置，并停掉上一轮留下的后台保温。
		_cacheWarmer?.Cancel();
		_overflowRecoveryAttempted = false;
		// 本轮属于起跑时的目标代次：目标在流中被暂停/清空/改写后，收尾事件不能改新目标。
		Interlocked.Exchange(ref _runGoalEpoch, Interlocked.Read(ref _goalEpoch));
		Interlocked.Exchange(ref _runCountsAsGoalRound, goalRound ? 1 : 0);
		return run;
	}

	private void EndRun(CancellationTokenSource run)
	{
		lock (_abortGate)
		{
			if (ReferenceEquals(_runAbort, run))
			{
				_runAbort = null;
				_runCompletion?.TrySetResult();
				_runCompletion = null;
			}
		}
	}

	/// 外部调用方的取消令牌被取消时，即使本轮已经落定 aborted 消息并收尾，也把取消继续向上传递：
	/// CLI 需要据此返回 130，桌面会用同一信号清掉发送状态。会话内部的 <see cref="Abort"/>（例如 RPC
	/// 的 abort 命令）不会取消调用方令牌，因此仍按正常收尾返回。
	private static void ThrowIfCallerCancelled(CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			throw new OperationCanceledException(cancellationToken);
		}
	}

	private static void CancelQuietly(CancellationTokenSource? cancellation)
	{
		if (cancellation is null)
		{
			return;
		}

		try
		{
			cancellation.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// 运行刚好收尾并释放了 CTS。
		}
	}

	public SessionStatistics Statistics()
	{
		lock (_statisticsGate) return _statistics.Get(Session);
	}

	/// 当前分支的累计 token：只算当前路径，截断掉的尝试与别的分支不混进来。
	public long BranchTokens()
	{
		long tokens = 0;
		foreach (var entry in Session.GetBranch())
		{
			switch (entry)
			{
				case SessionMessageEntry { Message: AssistantMessage assistant }:
					tokens += assistant.Usage.TotalTokens;
					break;
				case UsageEntry usage:
					tokens += usage.Usage.TotalTokens;
					break;
			}
		}

		return tokens;
	}

	/// 当前目标已消耗的 token：按当前分支算，未设预算时返回 0。
	public long GoalTokensUsed()
	{
		var goal = _goal;
		if (goal.MaxTokens <= 0)
		{
			return 0;
		}

		// 目标条每秒读一次；按分支修订号缓存累计值，长会话不必每秒重走整条分支。
		var manager = Session;
		var revision = manager.Revision;
		long branchTokens;
		lock (_goalTokensGate)
		{
			if (!ReferenceEquals(_goalTokensSession, manager) || _goalTokensRevision != revision)
			{
				_goalBranchTokens = BranchTokens();
				_goalTokensRevision = revision;
				_goalTokensSession = manager;
			}

			branchTokens = _goalBranchTokens;
		}

		return Math.Max(0, branchTokens - goal.TokensAtStart);
	}

	/// 当前目标累计耗时（毫秒，含进行中的活动区间）。
	public long GoalElapsedMs()
	{
		var goal = _goal;
		return GoalMode.ElapsedAt(goal, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
	}

	public bool PlanModeEnabled { get; private set; }

	public void SetPlanMode(bool enabled)
	{
		if (PlanModeEnabled == enabled)
		{
			return;
		}

		PlanModeEnabled = enabled;
		if (_planExecution)
		{
			// 从执行态切回规划/普通模式：执行指令不能继续留在投影里。
			ReplacePlanExecutionInstruction("Plan execution finished.");
		}
		if (enabled)
		{
			_planDraftNotified = false;
		}
		else
		{
			// 退出计划模式不能把「从 composer 标记进入」留在身上：
			// 否则下次手动开计划模式，第一条普通消息会被当成切回普通而立即退出。
			_planModeFromMarker = false;
		}
		// 退出计划模式同时结束执行态；草案步骤一并清掉，避免下一轮把旧计划当当前计划。
		_planExecution = false;
		_planToolSubmitted = false;
		_planSteps.Clear();
		ApplyTools();
		PublishPlanWidget();
		PersistPlanState();
	}

	private void ApplyTools(bool rebindCodeMode = true)
	{
		// submit_plan 只在计划模式出现；普通模式留着会让模型把计划交给一个不存在的流程。
		IReadOnlyList<BuiltinTool> EffectiveTools() => PlanModeEnabled
			? [.. _fullTools.Where(static tool => PlanMode.IsToolAllowed(tool.Tool))]
			: [.. _fullTools.Where(static tool => !string.Equals(tool.Tool.Name, PlanSubmitTool.Name, StringComparison.Ordinal))];

		var effective = EffectiveTools();

		// codemode 描述在 RebindCodeMode 里构建，会读 ToolGuidelines：先刷新这张表。
		var guidelines = new Dictionary<string, IReadOnlyList<string>>(_fullTools.Count, StringComparer.Ordinal);
		foreach (var tool in _fullTools)
		{
			guidelines[tool.Tool.Name] = tool.Guidelines;
		}

		_guidelinesByName = guidelines.ToFrozenDictionary(StringComparer.Ordinal);

		if (rebindCodeMode)
		{
			// codemode 的描述列出当前可调用工具：工具集变了就重绑，否则 /reload 后脚本看不到新工具。
			// model-only 只声明给模型，脚本碰不到，别在描述里当可调用工具列出来。
			RebindCodeMode(
				[.. effective
					.Where(static tool => tool.Tool.Exposure != ToolExposure.ModelOnly && !WorktreeTools.IsName(tool.Tool.Name))
					.Select(static tool => tool.Tool)],
				applyTools: false);
			// RebindCodeMode 换掉了 _fullTools 里的 codemode 实例：不重算的话，
			// 接下来 SetTools 装进去的还是旧占位实现，脚本会看不到任何工具。
			effective = EffectiveTools();
		}

		// 工具表连同提示词章节一起刷新；守卫与 tool_search 都读这一份。
		var byName = new Dictionary<string, AgentTool>(_fullTools.Count, StringComparer.Ordinal);
		foreach (var tool in _fullTools)
		{
			byName[tool.Tool.Name] = tool.Tool;
		}

		_toolsByName = byName.ToFrozenDictionary(StringComparer.Ordinal);

		var loaded = LoadedToolNames();

		// 声明给模型：direct 工具 + tool_search 加载过的非 direct 工具。
		// tool_search 自己就是 direct 工具，走同一条路径进来，不额外补一份。
		var declared = new List<BuiltinTool>(effective.Count);
		foreach (var tool in effective)
		{
			var exposure = tool.Tool.Exposure;
			if (string.Equals(exposure, ToolExposure.Direct, StringComparison.Ordinal)
				|| string.Equals(exposure, ToolExposure.ModelOnly, StringComparison.Ordinal)
				|| (!string.Equals(exposure, ToolExposure.Hidden, StringComparison.Ordinal) && loaded.Contains(tool.Tool.Name)))
			{
				declared.Add(tool);
			}
		}

		var codemodeActive = effective.Any(static tool => tool.Tool.Name == CodeModeToolFactory.Name);
		// codemode 的 mode=on：直接声明给模型的工具补上从脚本调用的说明。
		if (string.Equals(Settings.Codemode.Mode, "on", StringComparison.Ordinal) && codemodeActive)
		{
			declared = [.. declared.Select(static tool => tool.Tool.Name is CodeModeToolFactory.Name or ToolSearchName
				|| tool.Tool.Exposure == ToolExposure.ModelOnly
				? tool
				: tool with { Tool = WithCodemodeHint(tool.Tool) })];
		}
		// mode=only：直接工具只给脚本，不再声明给模型（codemode/tool_search 自身除外）。
		else if (string.Equals(Settings.Codemode.Mode, "only", StringComparison.Ordinal) && codemodeActive)
		{
			declared = [.. declared.Where(static tool =>
				!string.Equals(tool.Tool.Exposure, ToolExposure.Direct, StringComparison.Ordinal)
				|| tool.Tool.Name is CodeModeToolFactory.Name or ToolSearchName)];
		}

		// model-only 只声明给模型，不能被 codemode/嵌套调用碰到（与 pi 的 exposure 语义一致）。
		List<AgentTool> callableTools = [.. effective
			.Select(static tool => tool.Tool)
			.Where(static tool => tool.Exposure != ToolExposure.ModelOnly)];
		_agent.SetTools(callableTools, declared.Select(static tool => tool.Tool).ToList());
		var callableByName = new Dictionary<string, AgentTool>(callableTools.Count, StringComparer.Ordinal);
		foreach (var tool in callableTools)
		{
			callableByName[tool.Name] = tool;
		}

		_callableByName = callableByName.ToFrozenDictionary(StringComparer.Ordinal);
		_promptTools = declared;
		_promptDeclarations = [.. declared.Select(static tool => tool.Tool.ToDeclaration())];
		_promptDeclarationsByName = new Dictionary<string, PiWeft.Ai.Tool>(
			_promptDeclarations.Count,
			StringComparer.Ordinal);
		foreach (var declaration in _promptDeclarations)
		{
			_promptDeclarationsByName[declaration.Name] = declaration;
		}
		// 首个真正发给模型的声明是冻结基线：之后工具增删只发差量，前缀不重写。
		_initialTools ??= _promptDeclarations;
		_refreshedSystemPrompt = SystemPrompt.Build(SectionsFor(declared, out _dynamicSections));
		_dynamicSignature = DynamicSignature(_dynamicSections);
	}

	/// 只改模式章节、不动工具集时用：计划执行态与目标态都要让下一轮请求看到新章节。
	private void RefreshSystemPrompt() => _refreshedSystemPrompt = BuildRefreshedPrompt();

	/// 重建开头提示词，并同步本轮变化的章节。两者必须一起算：只重算提示词会丢掉章节。
	private SystemMessage BuildRefreshedPrompt()
	{
		var prompt = SystemPrompt.Build(SectionsFor(_promptTools, out _dynamicSections));
		_dynamicSignature = DynamicSignature(_dynamicSections);
		return prompt;
	}

	private const string ToolSearchName = ToolSearchToolFactory.Name;

	private static bool IsDiscoveryExposure(string exposure) =>
		string.Equals(exposure, ToolExposure.Codemode, StringComparison.Ordinal)
		|| string.Equals(exposure, ToolExposure.Deferred, StringComparison.Ordinal);

	private static AgentQueueMode ParseQueueMode(string? value) =>
		string.Equals(value, "all", StringComparison.OrdinalIgnoreCase)
			? AgentQueueMode.All
			: AgentQueueMode.OneAtATime;

	/// pi 的语义：显式给了 <c>--append-system-prompt</c> 就不再读 APPEND_SYSTEM.md，两者不叠加。
	/// 叠加会让"临时换一段追加提示词"变成"还得先把文件挪走"。
	private static string? ResolveAddendum(string? fileText, string? optionText) =>
		string.IsNullOrEmpty(optionText) ? fileText : optionText;

	private SystemPromptOptions SectionsFor(IReadOnlyList<BuiltinTool> tools) => SectionsFor(tools, out _);

	/// <param name="dynamic">每轮可能变化的章节。它们不参与开头提示词，而是发成末尾的中段 system。</param>
	private SystemPromptOptions SectionsFor(IReadOnlyList<BuiltinTool> tools, out Dictionary<string, string?>? dynamic)
	{
		IReadOnlyDictionary<string, string?>? overrides = _systemPromptSections.SectionOverrides;
		// context_fold 在创建会话时就定下（_contextFold 不随设置重建），所以它是静态章节：
		// 它是全篇最长的一节（十几 KB），留在中段等于每个请求重发一遍。
		if (_contextFold is not null)
		{
			var fold = EffectiveContextFold();
			var staticSections = new Dictionary<string, string?>(StringComparer.Ordinal)
			{
				["context_fold"] = FoldPrompts.SystemPrompt(
					fold.BlockOpsEnabled,
					fold.LeanPrompts,
					fold.CcrEnabled,
					fold.DeterministicFoldEnabled),
			};
			// 用户覆盖优先：显式覆盖能改文案，置 null 能整段去掉。
			if (overrides is not null)
			{
				foreach (var pair in overrides)
				{
					staticSections[pair.Key] = pair.Value;
				}
			}

			overrides = staticSections;
		}

		Dictionary<string, string?>? changed = null;
		Dictionary<string, string?> Merge()
		{
			changed ??= new Dictionary<string, string?>(StringComparer.Ordinal);
			return changed;
		}

		if (PlanModeEnabled) Merge()["plan_mode"] = PlanMode.Instructions;
		if (PlanExecutionSection() is { } planExecution) Merge()["plan_execution"] = planExecution;
		if (GoalSection() is { } goal) Merge()["goal_mode"] = goal;
		// 任务板打开就把规则挂到父会话提示词里：只靠工具描述，模型容易把板子当第二套待办而不去建任务。
		if (Subagents?.Team is not null) Merge()["agent_team"] = TeamBoard.Policy;
		if (BuildMcpServersSection() is { } mcpServers) Merge()["mcp_servers"] = mcpServers;
		if (BuildCodemodeSection() is { } codemodeSection) Merge()["codemode"] = codemodeSection;

		dynamic = changed;
		return _systemPromptSections with
		{
			Tools = tools,
			InitialTools = _initialTools,
			SectionOverrides = overrides,
		};
	}

	/// <summary>pi 的 <c>codemode</c> 章节：脚本能调用的工具与命名空间。</summary>
	private string? BuildCodemodeSection()
	{
		if (!_fullTools.Any(static builtin => string.Equals(builtin.Tool.Name, CodeModeToolFactory.Name, StringComparison.Ordinal)))
		{
			return null;
		}

		var only = string.Equals(Settings.Codemode.Mode, "only", StringComparison.Ordinal);
		var scripts = new List<JsCodeModeTool>();
		var namespaces = new List<CodeModeNamespace>();
		var inline = new HashSet<string>(StringComparer.Ordinal);
		foreach (var builtin in _fullTools)
		{
			var tool = builtin.Tool;
			if (tool.Name is CodeModeToolFactory.Name or ToolSearchName || WorktreeTools.IsName(tool.Name))
			{
				continue;
			}

			if (string.Equals(tool.Exposure, ToolExposure.Hidden, StringComparison.Ordinal)
				|| string.Equals(tool.Exposure, ToolExposure.ModelOnly, StringComparison.Ordinal)
				|| (PlanModeEnabled && !PlanMode.IsToolAllowed(tool)))
			{
				continue;
			}

			var direct = string.Equals(tool.Exposure, ToolExposure.Direct, StringComparison.Ordinal);
			// mode=on：直接声明的工具不重复列在章节里；mode=only：它们不声明给模型，必须列。
			if (direct && !only)
			{
				continue;
			}

			if (direct) inline.Add(tool.Name);
			// 预算为 0 且不是 inline 的工具不会贴声明，别为它们拼 guideline 文本。
			var needsDeclaration = Settings.Codemode.InlineBudget > 0 || inline.Contains(tool.Name);

			// deferred 工具等 tool_search 加载：只列命名空间，不列工具名。
			if (string.Equals(tool.Exposure, ToolExposure.Deferred, StringComparison.Ordinal))
			{
				if (tool.Namespace is { Length: > 0 } deferredNamespace)
				{
					namespaces.Add(new CodeModeNamespace
					{
						Name = deferredNamespace,
						Aliases = tool.NamespaceAliases,
						Description = tool.NamespaceDescription,
						Instructions = tool.NamespaceInstructions,
					});
				}

				continue;
			}

			scripts.Add(new JsCodeModeTool
			{
				Name = tool.Name,
				Description = needsDeclaration
					? CodeModeToolFactory.AppendGuidelines(
						tool.Description,
						_guidelinesByName.TryGetValue(tool.Name, out var guidelines) ? guidelines : null)
					: tool.Description,
				InputSchema = tool.Parameters,
				OutputSchema = tool.OutputSchema,
				Namespace = tool.Namespace,
				NamespaceAliases = tool.NamespaceAliases,
				NamespaceDescription = tool.NamespaceDescription,
				NamespaceInstructions = tool.NamespaceInstructions,
				Execute = static (_, _) => Task.FromResult<JsonNode?>(null),
			});
		}

		namespaces.AddRange(AllPendingNamespaces());
		return CodeModeDiscovery.Section(scripts, namespaces, Settings.Codemode.InlineBudget, inline);
	}

	/// 与 pi 的 <c>mcp_servers</c> 章节对齐：列出工具没有直接声明给模型的 MCP 服务器，
	/// 以及该用 codemode 还是 tool_search 去够到它们。
	private string? BuildMcpServersSection()
	{
		var namespaces = new Dictionary<string, McpNamespaceInfo>(StringComparer.Ordinal);
		foreach (var builtin in _fullTools)
		{
			var tool = builtin.Tool;
			if (tool.Namespace is null
				|| string.Equals(tool.Exposure, ToolExposure.Direct, StringComparison.Ordinal)
				|| string.Equals(tool.Exposure, ToolExposure.ModelOnly, StringComparison.Ordinal)
				|| string.Equals(tool.Exposure, ToolExposure.Hidden, StringComparison.Ordinal))
			{
				continue;
			}

			// 计划模式只列真正可调用的 MCP 工具：未声明只读的服务器不该出现在提示词里。
			if (PlanModeEnabled && !PlanMode.IsToolAllowed(tool)) continue;

			var deferred = string.Equals(tool.Exposure, ToolExposure.Deferred, StringComparison.Ordinal);
			namespaces[tool.Namespace] = namespaces.TryGetValue(tool.Namespace, out var info)
				? info with
				{
					Description = info.Description ?? tool.NamespaceDescription,
					Instructions = info.Instructions ?? tool.NamespaceInstructions,
					Deferred = info.Deferred || deferred,
					Codemode = info.Codemode || !deferred,
				}
				: new McpNamespaceInfo(tool.NamespaceDescription, tool.NamespaceInstructions, deferred, !deferred);
		}

		if (namespaces.Count == 0) return null;

		var hasCodemode = namespaces.Values.Any(static info => info.Codemode);
		var hasDeferred = namespaces.Values.Any(static info => info.Deferred);
		var intro = new StringBuilder("MCP servers whose tools are not declared to you.");
		if (hasCodemode) intro.Append(" Call the tools of `codemode` servers from codemode scripts.");
		if (hasDeferred) intro.Append(" Load the tools of `tool_search` servers with `tool_search`.");

		// 与 pi 的 renderServersSection 同口径：先把服务器行排完，超长时从尾部丢服务器并计数，
		// 剩下的长度均分给描述。直接按字符硬截会把最后一个服务器的半行留在提示词里。
		const int maxSectionChars = 4096;
		const int maxDescriptionChars = 250;
		var listed = namespaces
			.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
			.Select(static pair =>
			{
				var mode = pair.Value.Codemode && pair.Value.Deferred
					? "codemode/tool_search"
					: pair.Value.Deferred ? "tool_search" : "codemode";
				return (Head: $"- `{pair.Key}` ({mode})", pair.Value);
			})
			.ToList();

		var introText = intro.ToString();
		static string Omitted(int count) => count > 0
			? $"\n- … {count} more server{(count == 1 ? string.Empty : "s")}; find their tools with searchTools()"
			: string.Empty;
		int Size(int kept) => introText.Length +
			listed.Take(kept).Sum(static head => head.Head.Length + 1) +
			Omitted(listed.Count - kept).Length;

		var keep = listed.Count;
		while (keep > 0 && Size(keep) > maxSectionChars)
		{
			keep--;
		}

		var perServer = keep == 0
			? 0
			: Math.Min(maxDescriptionChars, (maxSectionChars - Size(keep)) / keep - 2);
		var builder = new StringBuilder(introText);
		foreach (var (head, info) in listed.Take(keep))
		{
			builder.Append('\n').Append(head);
			var summary = FirstLine(info.Description) ?? FirstLine(info.Instructions);
			if (perServer > 0 && summary is { Length: > 0 })
			{
				builder.Append(": ").Append(summary.Length > perServer ? summary[..(perServer - 1)] + "…" : summary);
			}
		}

		builder.Append(Omitted(listed.Count - keep));
		return builder.ToString();
	}

	/// 摘要只取第一行：配置里的 description 与服务器 initialize 的 instructions 都可能是多段文字，
	/// 整段塞进系统提示会把章节预算吃掉。以冒号结尾的标题行（<c>Azure MCP server usage rules:</c>）
	/// 不提供信息，跳过它取下一条；与 pi 的 <c>mcpServerSummary</c> 同口径。
	private static string? FirstLine(string? text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return null;
		}

		string? first = null;
		foreach (var raw in text.Split('\n'))
		{
			var line = raw.Trim();
			first ??= line;
			if (line.Length > 0 && !line.EndsWith(':'))
			{
				return line;
			}
		}

		return first;
	}

	private sealed record McpNamespaceInfo(string? Description, string? Instructions, bool Deferred, bool Codemode);

	private async ValueTask<BeforeToolCallResult?> GuardedBeforeToolCallAsync(
		BeforeToolCallContext context,
		CancellationToken cancellationToken)
	{
		if (!PlanModeEnabled && string.Equals(context.ToolCall.Name, PlanSubmitTool.Name, StringComparison.Ordinal))
		{
			return new BeforeToolCallResult { Block = true, Reason = "submit_plan is only available in plan mode" };
		}

		if (PlanModeEnabled)
		{
			// 工具表可能刚刷新：按名字查当前 AgentTool，未声明只读的工具一律拒绝。
			if (!_toolsByName.TryGetValue(context.ToolCall.Name, out var planTool) || PlanMode.IsToolDenied(planTool))
			{
				return new BeforeToolCallResult
				{
					Block = true,
					Reason = "plan mode: this tool is not available until the plan is approved. Use read-only tools, or submit the plan with submit_plan.",
				};
			}

			if (context.ToolCall.Name == PlanSubmitTool.Name && _planExecution)
			{
				return new BeforeToolCallResult { Block = true, Reason = "plan mode: the plan is already being executed" };
			}

			if (context.ToolCall.Name == "bash" &&
				context.Arguments["command"]?.GetValue<string>() is { Length: > 0 } command &&
				!PlanMode.IsReadOnlyShellCommand(command))
			{
				return new BeforeToolCallResult
				{
					Block = true,
					Reason = "plan mode: only read-only shell commands are allowed. Use git status/log/diff, ls, cat, grep, or submit the plan.",
				};
			}
		}

		// 扩展的 tool_call 钩子在安全门之前：扩展可以主动拦下调用（例如禁止某类写），
		// 但不能绕过安全门，被它放行的调用仍要过档位检查。
		if (Extensions is { } extensions && extensions.ListensTo("tool_call"))
		{
			var payload = new System.Text.Json.Nodes.JsonObject
			{
				["toolName"] = context.ToolCall.Name,
				["arguments"] = context.Arguments.DeepClone(),
			};
			// 用返回值：处理器在 JS 侧改的是那一份对象，宿主拿回的是重新解析的副本，
			// 读原 payload 看不到扩展的改写（第一版在这里漏掉了拦截）。
			var outcome = extensions.Dispatch("tool_call", payload);
			if (outcome["block"]?.GetValue<bool>() == true)
			{
				var blockReason = outcome["reason"]?.GetValue<string>();
				return new BeforeToolCallResult { Block = true, Reason = blockReason ?? $"扩展阻止了这次 `{context.ToolCall.Name}` 调用。" };
			}
		}

		// 安全门在用户钩子之前：宿主钩子拿到的是已经过安全判定的调用。
		// 所有工具调用的唯一汇合点：直接调用、codemode 里的嵌套调用、MCP 工具都经过它
		// （见 ExecuteNestedToolAsync），只需在这里拦一次。
		if (await SecurityGateAsync(context, cancellationToken).ConfigureAwait(false) is { } gated)
		{
			return gated;
		}

		if (OperatingSystem.IsWindows() &&
			context.ToolCall.Name == "bash" &&
			context.Arguments["command"]?.GetValue<string>() is { Length: > 0 } nulCommand)
		{
			// Windows Git Bash 不把 `nul` 当空设备；与 PiDeck 的扩展一样在调用前改写。
			var normalized = ShellCommandNormalizer.NormalizeNulRedirects(nulCommand);
			if (!string.Equals(normalized, nulCommand, StringComparison.Ordinal))
			{
				context.Arguments["command"] = normalized;
			}
		}

		if (context.ToolCall.Name is "bash" or "powershell" &&
			context.Arguments["command"]?.GetValue<string>() is { Length: > 0 } deleteCommand)
		{
			// 删除照常发生，但字面量目标先复制进回收站；失败不阻断调用。
			await TrashGuard.BackupAsync(context.ToolCall.Name, deleteCommand, WorkingDirectory, cancellationToken).ConfigureAwait(false);
		}

		return _userBeforeToolCall is null
			? null
			: await _userBeforeToolCall(context, cancellationToken).ConfigureAwait(false);
	}

	/// 发现并加载扩展，把注册的工具并进本会话的工具集。
	/// 项目扩展只在受信时加载（扩展能注册工具、改工具调用，不受信等于让仓库在用户机器上执行代码）；
	/// 单个扩展加载失败只影响它自己，会话照常起；一个坏扩展不该让整个工作台打不开。
	private static void ApplyFlagValues(ExtensionHost host, IReadOnlyDictionary<string, string?> values)
	{
		if (values.Count > 0)
		{
			host.ApplyFlagValues(values);
		}
	}

	private void LoadExtensions(CodingAgentSessionOptions options)
	{
		ExtensionHost host;
		if (options.Extensions is { } provided)
		{
			// 宿主注入的扩展宿主由宿主负责释放与重载。
			Extensions = provided;
			_ownsExtensions = false;
			ApplyFlagValues(provided, options.FlagValues);
			host = provided;
		}
		else if (!options.LoadExtensions)
		{
			// 没加载也就没有可重载/释放的东西：注入分支同理。
			_ownsExtensions = false;
			return;
		}
		else
		{
			host = new ExtensionHost(options.UiHost);
			host.Load(
				Cwd,
				options.ProjectTrusted,
				explicitPaths: options.ExtensionPaths,
				includeDiscovered: options.DiscoverExtensions,
				rules: options.Settings.ExtensionRules);
			ApplyFlagValues(host, options.FlagValues);
			Extensions = host;
		}

		AttachExtensionDiagnostics(host);

		// 每次都从内置基线重建：/reload 后旧扩展的工具不能留着（宿主已 Dispose，
		// 调用会打到死引擎）；新宿主没注册工具时也要把表收回到内置集。
		var taken = new HashSet<string>(StringComparer.Ordinal);
		foreach (var builtin in _builtinTools)
		{
			taken.Add(builtin.Tool.Name);
		}

		var merged = _builtinTools.ToList();
		foreach (var registered in host.ToolRegistrations)
		{
			var tool = registered.Tool;
			// 内置工具优先：扩展不该悄悄顶掉 read/write/bash，那会让行为无法解释。
			if (taken.Add(tool.Name))
			{
				merged.Add(new BuiltinTool(
					tool,
					registered.PromptSnippet ?? string.Empty,
					registered.PromptGuidelines));
			}
		}

		var baselineHasSearch = ContainsToolNamed(_builtinTools, ToolSearchToolFactory.Name);
		var hadSearch = ContainsToolNamed(merged, ToolSearchToolFactory.Name);
		_fullTools = merged;
		AppendToolSearchIfDeferred(merged);
		var hasSearch = ContainsToolNamed(merged, ToolSearchToolFactory.Name);
		if (hasSearch && !hadSearch)
		{
			_autoAddedToolSearch = true;
		}
		else if (!hasSearch || !baselineHasSearch)
		{
			// 没补成或由扩展显式提供时都清掉自动标记，避免以后误删扩展工具。
			_autoAddedToolSearch = false;
		}

		_toolSearchIndex = null;
		_extensionPendingNamespaces =
		[
			.. host.PendingNamespaces.Select(static pending => new CodeModeNamespace
			{
				Name = pending.Name,
				Aliases = pending.Aliases,
				Description = pending.Description,
				Instructions = pending.Instructions,
				Pending = true,
			}),
		];
	}

	/// tool_search 默认关闭；存在 deferred 工具时必须补回，否则模型永远看不到它们。
	private void AppendToolSearchIfDeferred(List<BuiltinTool> tools)
	{
		if (_toolSearch is null || _toolSearchExplicitlyDisabled) return;
		var hasDeferred = false;
		var hasToolSearch = false;
		for (var index = 0; index < tools.Count; index++)
		{
			var tool = tools[index].Tool;
			if (string.Equals(tool.Name, ToolSearchToolFactory.Name, StringComparison.Ordinal)) hasToolSearch = true;
			if (string.Equals(tool.Exposure, ToolExposure.Deferred, StringComparison.Ordinal)) hasDeferred = true;
			if (hasDeferred && hasToolSearch) return;
		}

		if (!hasDeferred) return;
		tools.Add(new BuiltinTool(_toolSearch.Value, ToolSearchToolFactory.Snippet, []));
		_autoAddedToolSearch = true;
	}

	private static bool ContainsToolNamed(IReadOnlyList<BuiltinTool> tools, string name)
	{
		for (var index = 0; index < tools.Count; index++)
		{
			if (string.Equals(tools[index].Tool.Name, name, StringComparison.Ordinal)) return true;
		}

		return false;
	}

	private IReadOnlyList<CodeModeNamespace> AllPendingNamespaces() =>
		[.. _extensionPendingNamespaces, .. _pendingCodemodeNamespaces];

	/// 工具调用前置钩子的公开缝：计划模式、扩展 tool_call 与安全门都在这里按顺序生效。
	/// 宿主（RPC / 桌面）也可以直接作为 <c>BeforeToolCall</c> 选项注入自己的钩子。
	public ValueTask<BeforeToolCallResult?> InvokeBeforeToolCallAsync(
		BeforeToolCallContext context,
		CancellationToken cancellationToken) =>
		GuardedBeforeToolCallAsync(context, cancellationToken);

	/// 安全门判定：档位按**会话文件路径**解析（<c>sessionLevels</c> 可以逐会话收紧），
	/// 拒绝直接挡下并给出原因；要求确认时通过宿主的确认对话框问用户。
	/// 没有宿主（RPC / print / 守护进程直连）时 ask 退化为拒绝：无审批人在场却放行，
	/// 等于这道门只在有人看着时才关上。
	private async ValueTask<BeforeToolCallResult?> SecurityGateAsync(
		BeforeToolCallContext context,
		CancellationToken cancellationToken)
	{
		var level = PiDeckSecuritySnapshot.Resolve(Security, Session.SessionFile);
		var decision = level.Evaluate(context.ToolCall.Name, context.Arguments, WorkingDirectory);
		if (decision.Effect == SecurityEffect.Allow)
		{
			return null;
		}

		if (decision.Effect == SecurityEffect.Deny)
		{
			return new BeforeToolCallResult { Block = true, Reason = decision.Reason };
		}

		var tool = context.ToolCall.Name;
		lock (_securityApprovedTools)
		{
			if (_securityApprovedTools.Contains(tool))
			{
				return null;
			}
		}

		if (UiHost is not { HasUi: true } host)
		{
			return new BeforeToolCallResult
			{
				Block = true,
				Reason = $"{decision.Reason} 当前环境没有可用来确认的界面，已按拒绝处理；需要执行请让用户先切换档位或在界面上确认。",
			};
		}

		var summary = context.Arguments["command"]?.ToString() is { Length: > 0 } command
			? command.Length <= 300 ? command : command[..300] + "…"
			: context.Arguments.ToJsonString();
		var confirmed = await host.ApproveAsync(
			new UiApprovalRequest(
				"安全确认",
				$"{decision.Reason}\n\n工具：{tool}\n参数：{summary}"),
			cancellationToken).ConfigureAwait(false);

		// 没界面（null）按拒绝处理：无法确认就不执行，与 pi 的 ask 无审批人时同义。
		if (confirmed is ToolApproval.Session)
		{
			lock (_securityApprovedTools)
			{
				_securityApprovedTools.Add(tool);
			}

			return null;
		}

		return confirmed is ToolApproval.Once
			? null
			: new BeforeToolCallResult { Block = true, Reason = $"用户拒绝了这次 `{tool}` 调用。" };
	}

	private void RebindCodeMode(IReadOnlyList<AgentTool> tools, bool applyTools = true)
	{
		var index = -1;
		for (var i = 0; i < _fullTools.Count; i++)
		{
			if (_fullTools[i].Tool.Name == CodeModeToolFactory.Name)
			{
				index = i;
				break;
			}
		}

		if (index < 0)
		{
			return;
		}

		var rebuilt = _fullTools.ToList();
		rebuilt[index] = CreateCodeModeTool();
		_fullTools = rebuilt;
		_toolSearchIndex = null;
		if (applyTools)
		{
			ApplyTools(rebindCodeMode: false);
		}
	}

	private BuiltinTool CreateCodeModeTool() => CodeModeToolFactory.Create(
		new CodeModeHost
		{
			// 执行时用代理当前的工具集（MCP 刷新/计划模式之后仍然正确）。
			// 副本切换会重建工具集，只允许模型直接调用，脚本里看不到。
			Tools = () =>
			{
				var current = _agent?.Tools ?? [];
				// 没有副本工具时直接返回原列表，避免每次执行脚本都分配一份新数组。
				return current.Any(static tool => WorktreeTools.IsName(tool.Name))
					? [.. current.Where(static tool => !WorktreeTools.IsName(tool.Name))]
					: current;
			},
			ExecuteTool = ExecuteNestedToolAsync,
			LoadStore = LoadCodeModeStore,
			SaveStore = SaveCodeModeStore,
			Models = QueryCodeModeModels,
			ModelCall = _images is not null || _classifiers is not null ? ExecuteModelCallAsync : null,
			Guidelines = ToolGuidelines,
			// 嵌套调用的钩子上下文复用同一份消息快照，避免每次工具调用拷贝整段会话记录。
			Messages = () => [.. _agent.Messages],
			PendingNamespaces = AllPendingNamespaces,
		});

	/// 只在 codemode 活跃时给「可被脚本调用但没直接声明」的工具一个明确去处；
	/// 顺序批次里 tool_search 刚加载的工具下一轮就会被声明，这里不再拦。
	private string? FindDirectCallError(string name)
	{
		if (!_callableByName.ContainsKey(CodeModeToolFactory.Name)) return null;
		if (_agent?.DeclaredTools.Any(tool => string.Equals(tool.Name, name, StringComparison.Ordinal)) == true) return null;
		if (!_callableByName.ContainsKey(name)) return null;
		return $"Tool {name} is not available as a direct tool call: call it from a {CodeModeToolFactory.Name} script, as `await tools.{CodeModeIdentifier.ToIdentifier(name)}(args)`";
	}

	private HashSet<string> LoadedToolNames()
	{
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var entry in Session.GetBranch())
		{
			if (entry is not CustomEntry { CustomType: ToolLoadEntryType } custom || custom.Data?["tools"] is not JsonArray tools)
			{
				continue;
			}

			foreach (var node in tools)
			{
				if (node?.GetValue<string>() is { Length: > 0 } name)
				{
					names.Add(name);
				}
			}
		}

		return names;
	}

	/// 面向模型的 <c>tool_search</c>：在尚未声明的 <c>codemode</c>/<c>deferred</c> 工具里按 BM25
	/// 排序，把命中的工具写成 <c>tool-load</c> 条目并立即声明（后续回合可直接调用）。
	/// 与 pi 一样，加载会进入会话记录，因此恢复、fork 与切换分支都看得到。
	private AgentTool CreateToolSearchTool() => new()
	{
		Name = ToolSearchName,
		Label = ToolSearchName,
		PlanAccess = ToolPlanAccess.Allowed,
		Description = ToolSearchToolFactory.Description,
		Parameters = ToolSearchToolFactory.Parameters(),
		Execute = SearchToolsAsync,
	};

	/// tool_search 的语料随 <c>_fullTools</c> 重建；查询时只按声明/加载/计划模式过滤。
	private IReadOnlyList<(AgentTool Tool, CodeModeSearch.IndexedDocument Indexed)> ToolSearchIndex()
	{
		if (_toolSearchIndex is { } cached) return cached;
		var fullTools = _fullTools;
		var index = new List<(AgentTool, CodeModeSearch.IndexedDocument)>(fullTools.Count);
		foreach (var builtin in fullTools)
		{
			var tool = builtin.Tool;
			// hidden/direct 永远不会进 tool_search 候选，别为它们分词。
			if (!IsDiscoveryExposure(tool.Exposure)) continue;
			var document = CodeModeSearch.CreateToolSearchDocument(
				tool.Name,
				tool.Description,
				tool.Parameters,
				namespaceText: string.Join(
					" ",
					new[] { tool.Namespace, tool.NamespaceDescription, tool.NamespaceInstructions }
						.Where(static part => !string.IsNullOrWhiteSpace(part))));
			index.Add((tool, CodeModeSearch.Index(document)));
		}

		// 构建期间工具集可能被 MCP 刷新换掉；只缓存与快照一致的结果，否则查询仍用本地索引。
		if (ReferenceEquals(_fullTools, fullTools)) _toolSearchIndex = index;
		return index;
	}

	private Task<AgentToolResult> SearchToolsAsync(AgentToolInvocation invocation)
	{
		var query = invocation.Arguments["query"] is JsonValue value && value.TryGetValue<string>(out var text)
			? text.Trim()
			: string.Empty;
		if (query.Length == 0)
		{
			return Task.FromResult(AgentToolResult.Error("tool_search expects a non-empty query"));
		}

		var limit = 8;
		if (invocation.Arguments["limit"] is JsonValue limitValue
			&& (!limitValue.TryGetValue<int>(out limit) || limit <= 0))
		{
			return Task.FromResult(AgentToolResult.Error("tool_search limit must be a positive integer"));
		}

		var declared = _agent.DeclaredTools.Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal);
		var loaded = LoadedToolNames();
		var candidates = ToolSearchIndex()
			.Where(entry => IsDiscoveryExposure(entry.Tool.Exposure)
				&& (!PlanModeEnabled || PlanMode.IsToolAllowed(entry.Tool))
				&& !declared.Contains(entry.Tool.Name)
				&& !loaded.Contains(entry.Tool.Name))
			.Select(static entry => entry.Indexed)
			.ToList();
		if (candidates.Count == 0)
		{
			return Task.FromResult(AgentToolResult.Text("No matching tools found."));
		}

		var matches = CodeModeSearch.Rank(query, candidates, limit);
		if (matches.Count == 0)
		{
			return Task.FromResult(AgentToolResult.Text("No matching tools found."));
		}

		var names = new JsonArray();
		foreach (var name in matches)
		{
			names.Add((JsonNode?)JsonValue.Create(name));
		}

		Session.AppendCustom(ToolLoadEntryType, new JsonObject { ["tools"] = names });
		// 立即重建 loadout：后续回合的声明与脚本可调用集合都包含这些工具。
		ApplyTools();

		var index = ToolSearchIndex();
		var loadedLines = matches.Select(name =>
		{
			var tool = index.First(entry => string.Equals(entry.Indexed.Name, name, StringComparison.Ordinal)).Tool;
			var firstLine = tool.Description.Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
			return $"- {name}: {firstLine}";
		});
		return Task.FromResult(AgentToolResult.Text(
			$"Loaded {matches.Count} tool{(matches.Count == 1 ? string.Empty : "s")}. They are available from your next call:\n{string.Join("\n", loadedLines)}",
			new JsonObject { ["loaded"] = new JsonArray([.. matches.Select(static name => (JsonNode?)JsonValue.Create(name))]) }));
	}

	private IReadOnlyList<string> ToolGuidelines(string name) =>
		_guidelinesByName.TryGetValue(name, out var guidelines) ? guidelines : [];

	private static AgentTool WithCodemodeHint(AgentTool tool)
	{
		// 调用方可能把已经带提示的工具再传回来（MCP 刷新/测试），避免重复追加。
		if (tool.Description.Contains("\n\nCodemode: `tools.", StringComparison.Ordinal)) return tool;

		// 没有输出类型的工具在脚本里拿到的就是它的文本，codemode 工具描述已经说过这个默认，
		// 不再给每个工具加一行（pi 的 offeredToolsLine 只列不解析成文本的工具）。
		if (ScriptOutputShape(tool) is not { } output) return tool;
		return tool with
		{
			Description = $"{tool.Description.Trim()}\n\nCodemode: `tools.{CodeModeIdentifier.ToIdentifier(tool.Name)}(args)` resolves to {output}.",
		};
	}

	/// 工具在脚本里的返回值形状；纯文本返回 <see langword="null"/>，不需要提示。
	private static string? ScriptOutputShape(AgentTool tool)
	{
		if (tool.OutputSchema is null) return null;
		var variants = tool.OutputSchema["anyOf"] as JsonArray;
		if (variants is null)
		{
			return tool.OutputSchema["type"] is JsonValue type
				&& type.TryGetValue<string>(out var name)
				&& name == "string"
				? null
				: "an object";
		}

		var hasString = false;
		var hasObject = false;
		var hasImage = false;
		foreach (var variant in variants)
		{
			if (variant is not JsonObject obj) continue;
			if (obj["type"] is not JsonValue type || !type.TryGetValue<string>(out var kind)) continue;
			switch (kind)
			{
				case "string":
					hasString = true;
					break;
				case "object":
					hasObject = true;
					if (obj["properties"] is JsonObject properties
						&& properties.ContainsKey("data")
						&& properties.ContainsKey("mimeType"))
					{
						hasImage = true;
					}

					break;
			}
		}

		if (!hasObject && hasString) return null;
		if (hasObject && hasString) return hasImage ? "a string, or an image object" : "a string, or an object";
		return hasObject ? "an object" : null;
	}

	/// 执行脚本发起的一次嵌套调用。与顶层调用共用同一条管线：参数修正、schema 校验、
	/// 计划模式安全网与宿主钩子都会执行，嵌套结果不进入 LLM 上下文。
	private async Task<AgentToolCallOutcome> ExecuteNestedToolAsync(
		string name,
		JsonObject arguments,
		string toolCallId,
		CancellationToken cancellationToken,
		IReadOnlyList<Message>? messages)
	{
		var tools = _agent.Tools;
		var toolCall = new ToolCall { Id = toolCallId, Name = name, Arguments = arguments };
		// 副本切换会重建工具集，只允许模型直接调用；脚本里与写工具并发会把路径换在半路。
		if (WorktreeTools.IsName(name))
		{
			return new AgentToolCallOutcome
			{
				ToolCall = toolCall,
				Result = AgentToolResult.Error($"{name} must be called directly, not from codemode"),
				IsError = true,
			};
		}

		// 嵌套调用是 codemode 的热路径：按名字查冻结表，不再每次扫一遍工具列表。
		if (!_callableByName.TryGetValue(name, out var tool))
		{
			return new AgentToolCallOutcome
			{
				ToolCall = toolCall,
				Result = AgentToolResult.Error(FindDirectCallError(name) ?? $"Tool {name} not found"),
				IsError = true,
			};
		}

		var prepared = tool.PrepareArguments is { } prepare ? prepare(arguments) : arguments;
		var validation = JsonSchemaValidator.ValidateToolArguments(tool.ToDeclaration(), prepared);
		if (validation.Error is { } validationError)
		{
			return new AgentToolCallOutcome
			{
				ToolCall = toolCall,
				Result = AgentToolResult.Error(validationError),
				IsError = true,
			};
		}

		var value = validation.Value!;
		toolCall = toolCall with { Arguments = value };
		// 每次 codemode 执行一份消息快照，全部嵌套调用复用；没有会话上下文时才按调用取。
		var snapshot = messages ?? [.. _agent.Messages];
		var context = new AgentContext
		{
			Messages = snapshot as List<Message> ?? [.. snapshot],
			Tools = tools,
			DeclaredTools = _agent.DeclaredTools,
			ToolProvider = () => _agent.Tools,
			DeclaredToolProvider = () => _agent.DeclaredTools,
		};
		var assistant = snapshot.LastOrDefault(static message => message is AssistantMessage) as AssistantMessage
			?? new AssistantMessage
			{
				Content = [],
				Api = _agent.Model.Api,
				Provider = _agent.Model.Provider,
				Model = _agent.Model.Id,
			};

		var blocked = await GuardedBeforeToolCallAsync(
			new BeforeToolCallContext
			{
				AssistantMessage = assistant,
				ToolCall = toolCall,
				Arguments = value,
				Context = context,
			},
			cancellationToken).ConfigureAwait(false);
		if (blocked?.Block == true)
		{
			return new AgentToolCallOutcome
			{
				ToolCall = toolCall,
				Result = AgentToolResult.Error(blocked.Reason ?? $"Tool call blocked by policy: {name}") with
				{
					Terminate = blocked.Terminate,
				},
				IsError = true,
			};
		}

		var startedAt = Stopwatch.GetTimestamp();
		AgentToolResult result;
		bool isError;
		try
		{
			result = await tool.Execute(new AgentToolInvocation
			{
				ToolCallId = toolCallId,
				ToolName = name,
				Arguments = value,
				CancellationToken = cancellationToken,
			}).ConfigureAwait(false);
			isError = result.IsError;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// 取消不是工具失败：让沙箱把这次调用标成 cancelled，不产出 error 结果。
			throw;
		}
		catch (Exception ex)
		{
			result = AgentToolResult.Error(ex.Message);
			isError = true;
		}

		var durationMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
		if (_userAfterToolCall is { } after)
		{
			var hook = await after(
				new AfterToolCallContext
				{
					AssistantMessage = assistant,
					ToolCall = toolCall,
					Arguments = value,
					Result = result,
					IsError = isError,
					Context = context,
				},
				cancellationToken).ConfigureAwait(false);
			if (hook is not null)
			{
				result = result with
				{
					Content = hook.Content ?? result.Content,
					Details = hook.HasDetails ? hook.Details : result.Details,
					StructuredContent = hook.HasStructuredContent
						? hook.StructuredContent
						: (hook.Content is not null ? null : result.StructuredContent),
					Usage = hook.Usage ?? result.Usage,
					Terminate = hook.Terminate ?? result.Terminate,
					IsError = hook.IsError ?? result.IsError,
				};
				isError = hook.IsError ?? isError;
			}
		}

		return new AgentToolCallOutcome
		{
			ToolCall = toolCall,
			Result = result,
			IsError = isError,
			DurationMs = durationMs,
		};
	}

	/// 脚本的 <c>models.*</c>：只查询会话的模型目录，不发请求。pi 的 <c>classify</c>/<c>generateImages</c>
	/// 需要网关与凭据，PiWeft 还没把这两个入口接到会话，因此这里只暴露目录查询。
	private JsonNode? QueryCodeModeModels(CodeModeModelsRequest request)
	{
		var type = request.Type switch
		{
			"chat" => ModelType.Chat,
			"image" => ModelType.Image,
			"classifier" => ModelType.Classifier,
			_ => throw new ArgumentException(
				$"Unknown model type \"{request.Type}\". Use \"chat\", \"image\", or \"classifier\"."),
		};

		var registry = _registry ?? FallbackModelRegistry.Value;
		if (request.Operation == CodeModeModelOperation.Get)
		{
			if (request.Provider is null || request.Id is null)
			{
				throw new ArgumentException("models.getModelOfType(type, provider, id) expects three strings");
			}

			var model = registry.Get(request.Provider, request.Id, type);
			return model is null ? null : ModelInfo(model);
		}

		IEnumerable<Model> models = registry.List(request.Provider).Where(model => model.Type == type);
		if (request.Operation == CodeModeModelOperation.Available)
		{
			// 与 pi 的 getAvailableOfType 一致：凭据可来自 --api-key、models.json、auth.json
			// （API key / 命令型 / env）或进程环境；OAuth 过期刷新留给实际请求。
			var available = AvailableCredentials(registry);
			if (available is { } credentials)
			{
				models = models.Where(model => credentials.Providers.Contains(model.Provider) &&
					(credentials.OAuth.GetValueOrDefault(model.Provider) is not { } credential ||
						CredentialModelFilter.Allows(model, credential)));
			}
		}

		var array = new JsonArray();
		foreach (var model in models) array.Add((JsonNode)ModelInfo(model));
		return array;
	}

	/// <summary>
	/// 有凭据的 provider 集合；<c>null</c> 表示会话没有凭据来源（测试或嵌入宿主），不做过滤。
	/// </summary>
	private (HashSet<string> Providers, IReadOnlyDictionary<string, OAuthCredential> OAuth)? AvailableCredentials(
		ModelRegistry registry)
	{
		if (_apiKeyForProvider is null)
		{
			return null;
		}

		var names = new HashSet<string>(StringComparer.Ordinal);
		var keyProviders = new HashSet<string>(StringComparer.Ordinal);
		foreach (var provider in registry.Providers)
		{
			if (_apiKeyForProvider(provider) is { Length: > 0 } ||
				ProviderEnvironment.ResolveEnvironmentKey(provider) is { Length: > 0 })
			{
				names.Add(provider);
				keyProviders.Add(provider);
			}
		}

		// 命令型凭据只算「已配置」，不在这里执行命令；实际请求仍走 ReadApiKeyAsync。
		foreach (var (provider, credential) in AuthStore.ReadAllStoredApiKeys())
		{
			if (credential.IsConfigured)
			{
				names.Add(provider);
				keyProviders.Add(provider);
			}
		}

		var oauth = OAuthStore.ReadAll();
		var activeOAuth = new Dictionary<string, OAuthCredential>(StringComparer.Ordinal);
		foreach (var (provider, credential) in oauth)
		{
			names.Add(provider);
			if (!keyProviders.Contains(provider))
			{
				activeOAuth[provider] = credential;
			}
		}

		return (names, activeOAuth);
	}

	private static JsonObject ModelInfo(Model model)
	{
		var info = JsonSerializer.SerializeToNode(model, PiJsonContext.Default.Model) as JsonObject ?? new JsonObject();
		// 目录里的 headers 可能带凭据，脚本不能看到（与 pi 一样剔除）。
		info.Remove("headers");
		return info;
	}

	/// 执行一次 <c>models.classify()</c> / <c>models.generateImages()</c>。模型由脚本给出
	/// provider + id，凭据与请求头沿用会话的解析结果，脚本无法自带 baseUrl/headers。
	private async Task<CodeModeModelCallResult> ExecuteModelCallAsync(
		CodeModeModelCall call,
		CancellationToken cancellationToken)
	{
		var registry = _registry ?? FallbackModelRegistry.Value;
		var requestedType = string.Equals(call.Operation, "classify", StringComparison.Ordinal)
			? ModelType.Classifier
			: string.Equals(call.Operation, "generateImages", StringComparison.Ordinal) ? ModelType.Image : (ModelType?)null;
		var model = registry.Resolve(call.Provider, call.Id, requestedType)
			?? throw new InvalidOperationException($"Unknown model \"{call.Provider}/{call.Id}\"");
		var options = new ProviderRequestOptions
		{
			ApiKey = _apiKeyForProvider?.Invoke(model.Provider),
			TimeoutMs = Settings.TimeoutMs,
			Headers = _streamOptions.Headers,
			SessionId = Session.SessionId,
			CancellationToken = cancellationToken,
		};

		if (string.Equals(call.Operation, "classify", StringComparison.Ordinal))
		{
			if (model.Type != ModelType.Classifier)
			{
				throw new InvalidOperationException($"\"{call.Provider}/{call.Id}\" is not a classifier model");
			}

			var gateway = _classifiers ?? throw new InvalidOperationException("classifiers are not available in this session");
			var result = await gateway
				.ClassifyAsync(model, ParseClassifierContext(call.Context), options, cancellationToken)
				.ConfigureAwait(false);
			return new CodeModeModelCallResult
			{
				Status = StopStatus(result.StopReason),
				Error = result.ErrorMessage,
				Output = ClassifierJson(result),
				InputTokens = result.Usage?.Input ?? 0,
				OutputTokens = result.Usage?.Output ?? 0,
				TotalTokens = result.Usage?.TotalTokens ?? 0,
				Cost = result.Usage?.Cost.Total ?? 0,
			};
		}

		if (string.Equals(call.Operation, "generateImages", StringComparison.Ordinal))
		{
			if (model.Type != ModelType.Image)
			{
				throw new InvalidOperationException($"\"{call.Provider}/{call.Id}\" is not an image model");
			}

			var gateway = _images ?? throw new InvalidOperationException("image generation is not available in this session");
			var (aspectRatio, size, background, outputFormat) = ParseImagesOptions(call.Options);
			var result = await gateway
				.GenerateAsync(
					model,
					ParseImagesContext(call.Context) with
					{
						AspectRatio = aspectRatio,
						Size = size,
						Background = background,
						OutputFormat = outputFormat,
					},
					options,
					cancellationToken)
				.ConfigureAwait(false);
			return new CodeModeModelCallResult
			{
				Status = StopStatus(result.StopReason),
				Error = result.ErrorMessage,
				Output = ImagesJson(result),
				InputTokens = result.Usage.Input,
				OutputTokens = result.Usage.Output,
				TotalTokens = result.Usage.TotalTokens,
				Cost = result.Usage.Cost.Total,
				GeneratedImages = result.Output.OfType<ImageContent>().Count(),
			};
		}

		throw new InvalidOperationException($"Unknown model operation \"{call.Operation}\"");
	}

	private static string StopStatus(StopReason reason) => reason switch
	{
		StopReason.Error => "error",
		StopReason.Aborted => "aborted",
		_ => "stop",
	};

	private static JsonObject ClassifierJson(ClassifierResult result)
	{
		var answers = new JsonObject();
		foreach (var (id, answer) in result.Answers)
		{
			answers[id] = answer switch
			{
				ClassifierChoiceAnswer choice => new JsonObject
				{
					["type"] = "choice",
					["choice"] = choice.Choice,
					["probabilities"] = MapJson(choice.Probabilities),
					["confidence"] = choice.Confidence,
				},
				ClassifierScoreAnswer score => new JsonObject
				{
					["type"] = "score",
					["score"] = score.Score,
					["confidence"] = score.Confidence,
				},
				ClassifierBoolAnswer boolean => new JsonObject
				{
					["type"] = "bool",
					["probability"] = boolean.Probability,
				},
				_ => null,
			};
		}

		return new JsonObject
		{
			["api"] = result.Api,
			["provider"] = result.Provider,
			["model"] = result.Model,
			["answers"] = answers,
			["usage"] = UsageJson(result.Usage),
			["stopReason"] = StopStatus(result.StopReason),
			["errorMessage"] = result.ErrorMessage,
			["timestamp"] = result.Timestamp,
		};
	}

	private static JsonObject ImagesJson(ImageGenerationResult result)
	{
		var output = new JsonArray();
		foreach (var block in result.Output)
		{
			output.Add(block switch
			{
				TextContent text => (JsonNode)new JsonObject { ["type"] = "text", ["text"] = text.Text },
				ImageContent image => new JsonObject
				{
					["type"] = "image",
					["data"] = image.Data,
					["mimeType"] = image.MimeType,
				},
				_ => null,
			});
		}

		return new JsonObject
		{
			["api"] = result.Api,
			["provider"] = result.Provider,
			["model"] = result.Model,
			["output"] = output,
			["usage"] = UsageJson(result.Usage),
			["stopReason"] = StopStatus(result.StopReason),
			["errorMessage"] = result.ErrorMessage,
			["timestamp"] = result.Timestamp,
		};
	}

	private static JsonObject? UsageJson(Usage? usage) => usage is null
		? null
		: new JsonObject
		{
			["input"] = usage.Input,
			["output"] = usage.Output,
			["cacheRead"] = usage.CacheRead,
			["cacheWrite"] = usage.CacheWrite,
			["totalTokens"] = usage.TotalTokens,
			["cost"] = new JsonObject { ["total"] = usage.Cost.Total },
		};

	private static JsonObject MapJson(IReadOnlyDictionary<string, double> values)
	{
		var node = new JsonObject();
		foreach (var (key, value) in values) node[key] = value;
		return node;
	}

	private static ClassifierContext ParseClassifierContext(JsonNode? node)
	{
		if (node is not JsonObject context)
		{
			throw new InvalidOperationException("models.classify() expects a context object as its second argument");
		}

		if (context["state"] is not JsonObject state)
		{
			throw new InvalidOperationException("models.classify() context.state must be an object");
		}

		var images = ParseImages(context["images"], "models.classify() context.images");
		if (context["questions"] is not JsonObject questions || questions.Count == 0)
		{
			throw new InvalidOperationException("models.classify() context.questions must map question IDs to questions");
		}

		var parsed = new Dictionary<string, ClassifierQuestion>(StringComparer.Ordinal);
		foreach (var (id, value) in questions)
		{
			if (value is not JsonObject question)
			{
				throw new InvalidOperationException($"models.classify() context.questions.{id} must be an object");
			}

			var instructions = question["instructions"]?.GetValue<string>() ?? string.Empty;
			var type = question["type"]?.GetValue<string>();
			switch (type)
			{
				case "choice":
				{
					if (question["criteria"] is not JsonObject criteria)
					{
						throw new InvalidOperationException(
							$"models.classify() context.questions.{id} is a \"choice\" question, so criteria must map each label to its meaning");
					}

					var labels = new Dictionary<string, string>(StringComparer.Ordinal);
					foreach (var (label, meaning) in criteria)
					{
						labels[label] = meaning?.GetValue<string>()
							?? throw new InvalidOperationException($"models.classify() context.questions.{id}.criteria.{label} must be a string");
					}

					parsed[id] = new ClassifierChoiceQuestion { Instructions = instructions, Criteria = labels };
					break;
				}

				case "score":
				{
					parsed[id] = new ClassifierScoreQuestion
					{
						Instructions = instructions,
						Criteria = ReadStrings(question["criteria"], $"models.classify() context.questions.{id}.criteria"),
					};
					break;
				}

				case "bool":
				{
					if (question["criteria"] is not JsonObject criteria)
					{
						throw new InvalidOperationException(
							$"models.classify() context.questions.{id} is a \"bool\" question, so criteria must be {{ true: string, false: string }}");
					}

					parsed[id] = new ClassifierBoolQuestion
					{
						Instructions = instructions,
						TrueMeaning = criteria["true"]?.GetValue<string>()
							?? throw new InvalidOperationException($"models.classify() context.questions.{id}.criteria.true must be a string"),
						FalseMeaning = criteria["false"]?.GetValue<string>()
							?? throw new InvalidOperationException($"models.classify() context.questions.{id}.criteria.false must be a string"),
					};
					break;
				}

				default:
					throw new InvalidOperationException(
						$"models.classify() context.questions.{id}.type must be \"choice\", \"score\", or \"bool\"");
			}
		}

		return new ClassifierContext
		{
			State = (JsonObject)state.DeepClone(),
			Images = images.Count > 0 ? images : null,
			Questions = parsed,
		};
	}

	private static readonly string ImageOptionsShape =
		"{ " + string.Join(", ", PiWeft.JavaScript.CodeModePrelude.ImageOptionKeys.Select(static key => key + "?")) + " }";

	private static (string? AspectRatio, string? Size, string? Background, string? OutputFormat) ParseImagesOptions(JsonNode? node)
	{
		if (node is null)
		{
			return (null, null, null, null);
		}

		if (node is not JsonObject options)
		{
			throw new InvalidOperationException(
				$"models.generateImages() expects an options object as its third argument: {ImageOptionsShape}");
		}

		foreach (var (key, _) in options)
		{
			if (!PiWeft.JavaScript.CodeModePrelude.ImageOptionKeys.Contains(key, StringComparer.Ordinal))
			{
				throw new InvalidOperationException(
					$"models.generateImages() does not accept options.{key}. Expected options: {ImageOptionsShape}");
			}
		}

		return (
			ReadNonEmpty(options["aspectRatio"], "aspectRatio"),
			ReadNonEmpty(options["size"], "size"),
			ReadNonEmpty(options["background"], "background"),
			ReadNonEmpty(options["outputFormat"], "outputFormat"));
	}

	private static string? ReadNonEmpty(JsonNode? node, string name)
	{
		if (node is null)
		{
			return null;
		}

		if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || text.Trim().Length == 0)
		{
			throw new InvalidOperationException($"models.generateImages() options.{name} must be a non-empty string");
		}

		return text.Trim();
	}

	private static ImageGenerationRequest ParseImagesContext(JsonNode? node)
	{
		if (node is not JsonObject context || context["input"] is not JsonArray input || input.Count == 0)
		{
			throw new InvalidOperationException(
				"models.generateImages() expects a context object with a non-empty input array of text/image blocks");
		}

		var blocks = new List<ContentBlock>(input.Count);
		foreach (var item in input)
		{
			if (item is not JsonObject block)
			{
				throw new InvalidOperationException("models.generateImages() context.input items must be text or image blocks");
			}

			switch (block["type"]?.GetValue<string>())
			{
				case "text":
					blocks.Add(new TextContent
					{
						Text = block["text"]?.GetValue<string>()
							?? throw new InvalidOperationException("models.generateImages() text blocks need a string text field"),
					});
					break;
				case "image":
					blocks.Add(new ImageContent
					{
						Data = block["data"]?.GetValue<string>()
							?? throw new InvalidOperationException("models.generateImages() image blocks need a string data field"),
						MimeType = block["mimeType"]?.GetValue<string>()
							?? throw new InvalidOperationException("models.generateImages() image blocks need a string mimeType field"),
					});
					break;
				default:
					throw new InvalidOperationException("models.generateImages() context.input items must be text or image blocks");
			}
		}

		return new ImageGenerationRequest { Input = blocks };
	}

	private static List<ImageContent> ParseImages(JsonNode? node, string label)
	{
		var images = new List<ImageContent>();
		if (node is null) return images;
		if (node is not JsonArray array)
		{
			throw new InvalidOperationException($"{label} must be an array of image blocks");
		}

		foreach (var item in array)
		{
			if (item is not JsonObject image || image["type"]?.GetValue<string>() != "image")
			{
				throw new InvalidOperationException($"{label} items must be image blocks");
			}

			images.Add(new ImageContent
			{
				Data = image["data"]?.GetValue<string>()
					?? throw new InvalidOperationException($"{label} image blocks need a string data field"),
				MimeType = image["mimeType"]?.GetValue<string>()
					?? throw new InvalidOperationException($"{label} image blocks need a string mimeType field"),
			});
		}

		return images;
	}

	private static IReadOnlyList<string> ReadStrings(JsonNode? node, string label)
	{
		if (node is not JsonArray array || array.Count == 0)
		{
			throw new InvalidOperationException($"{label} must be a non-empty array of strings");
		}

		var values = new List<string>(array.Count);
		foreach (var item in array)
		{
			values.Add(item?.GetValue<string>()
				?? throw new InvalidOperationException($"{label} must be a non-empty array of strings"));
		}

		return values;
	}

	private IReadOnlyDictionary<string, JsonNode?> LoadCodeModeStore()
	{
		var store = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
		foreach (var entry in Session.GetBranch())
		{
			if (entry is not CustomEntry { CustomType: CodeModeToolFactory.EntryType } custom || custom.Data is not JsonObject data)
			{
				continue;
			}

			if (data["delete"] is JsonArray deleted)
			{
				foreach (var key in deleted)
				{
					if (key?.GetValue<string>() is { } name) store.Remove(name);
				}
			}

			if (data["set"] is JsonObject set)
			{
				foreach (var (key, value) in set)
				{
					store[key] = value?.DeepClone();
				}
			}
		}

		return store;
	}

	private void SaveCodeModeStore(PiWeft.JavaScript.CodeModeStoreWrites writes)
	{
		var set = new JsonObject();
		foreach (var (key, value) in writes.Set)
		{
			set[key] = value?.DeepClone();
		}

		var delete = new JsonArray();
		foreach (var key in writes.Delete)
		{
			delete.Add((JsonNode?)JsonValue.Create(key));
		}

		Session.AppendCustom(CodeModeToolFactory.EntryType, new JsonObject { ["set"] = set, ["delete"] = delete });
	}

	/// 用本会话的模型、凭据与选项做一次连接测试（只发 1 个输出 token）。
	/// 桌面的「测试连接」与 RPC 的 <c>test_model</c> 共用它。
	public Task<ProviderTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) =>
		ProviderProbe.TestAsync(_directStreamFn, _agent.Model, _streamOptions, cancellationToken);

	public TodoState CurrentTodo()
	{
		lock (_statisticsGate)
		{
			if (_todoRevision != Session.Revision)
			{
				_todo = TodoToolFactory.Current(Session);
				_todoRevision = Session.Revision;
			}

			return _todo;
		}
	}

	public (long Input, long Output, long CacheRead, long CacheWrite) UsageBreakdown()
	{
		var stats = Statistics();
		return (stats.Input, stats.Output, stats.CacheRead, stats.CacheWrite);
	}

	public (long Tokens, double Cost) UsageTotals()
	{
		var stats = Statistics();
		return (stats.Tokens, stats.Cost);
	}

	public async Task<IReadOnlyList<Message>> PromptAsync(string text, CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();
		// 用户新开一轮：重复调用提醒按用户消息清零。
		_recentToolCalls.Clear();
		// 展开技能命令与提示词模板，让 CLI、RPC、桌面与交互模式共享同一语义。
		// 图片在这之后按当前模型归一化。PrepareInput 保持同步：计划模式与模板展开要立即生效。
		var prepared = PrepareInput(text);
		var goalRound = TakeGoalMarked(prepared);
		var message = await NormalizeMessageAsync(prepared, cancellationToken).ConfigureAwait(false);
		var prompts = DispatchBeforeAgentStart(message);
		IReadOnlyList<Message> messages;
		using (var run = BeginRun(cancellationToken, goalRound))
		{
			try
			{
				await AutoCompactAsync(run.Token).ConfigureAwait(false);
				messages = await RunWithRetryAsync(
					// 只有首次才追加用户消息；重试时它已经在投影里，再 PromptAsync 会写第二份进内存与 JSONL。
					attempt => attempt == 0
						? _agent.PromptAsync(prompts, run.Token)
						: _agent.ContinueAsync(run.Token),
					run.Token).ConfigureAwait(false);
				ThrowIfCallerCancelled(cancellationToken);
			}
			finally
			{
				EndRun(run);
			}
		}

		// 计划确认选在 agent_end 里发生，执行要一轮新请求：本轮完全收尾后再起。
		await RunPendingModeTurnAsync(cancellationToken).ConfigureAwait(false);
		return messages;
	}


	public bool AutoRetryEnabled => _autoRetryOverride ?? Settings.Retry.Enabled;

	public void SetAutoRetryEnabled(bool enabled) => _autoRetryOverride = enabled;

	public int RetryAttempt => _retryAttempt;

	public bool IsRetrying => _retryAbort is not null;

	public void AbortRetry() => CancelQuietly(_retryAbort);

	private async Task<CompactionResult?> RunSummarizationWithRetryAsync(
		Func<Task<CompactionResult?>> run,
		string source,
		string? reason,
		CancellationToken cancellationToken)
	{
		var policy = Settings.Retry;
		var maxAttempts = policy.Enabled ? Math.Max(1, policy.MaxRetries + 1) : 1;
		var retried = false;

		for (var attempt = 1; ; attempt++)
		{
			try
			{
				var result = await run().ConfigureAwait(false);
				if (retried)
				{
					Emit(new SummarizationRetryFinishedEvent());
				}

				return result;
			}
			catch (OperationCanceledException)
			{
				if (retried)
				{
					Emit(new SummarizationRetryFinishedEvent());
				}

				throw;
			}
			catch (Exception exception) when (
				attempt < maxAttempts && RetryClassifier.IsRetryableErrorMessage(exception.Message))
			{
				retried = true;
				var delay = RetryClassifier.DelayMs(policy, attempt, exception.Message);
				Emit(new SummarizationRetryScheduledEvent
				{
					Attempt = attempt,
					MaxAttempts = maxAttempts,
					DelayMs = delay,
					ErrorMessage = exception.Message,
				});

				if (delay > 0)
				{
					await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
				}

				Emit(new SummarizationRetryAttemptStartEvent { Source = source, Reason = reason });
			}
			catch
			{
				if (retried)
				{
					Emit(new SummarizationRetryFinishedEvent());
				}

				throw;
			}
		}
	}

	/// 虚拟模型的请求入口：先按当前会话选择路由到物理模型，再把事件原样转发。
	/// 助手消息因此记录物理 provider/model，而 <c>model_change</c> 仍保留虚拟模型。
	private AssistantMessageEventStream StreamWithVirtualRouting(
		Model model,
		IReadOnlyList<Message> messages,
		StreamOptions options) =>
		StreamWithVirtualRouting(model, messages, options, direct: false);

	private AssistantMessageEventStream StreamDirectWithVirtualRouting(
		Model model,
		IReadOnlyList<Message> messages,
		StreamOptions options) =>
		StreamWithVirtualRouting(model, messages, options, direct: true);

	private AssistantMessageEventStream StreamWithVirtualRouting(
		Model model,
		IReadOnlyList<Message> messages,
		StreamOptions options,
		bool direct)
	{
		// 会话身份每次请求现取：fork / switch_session 后 Session 已换，不能沿用构造时的 ID。
		// 宿主显式传入的 SessionId 优先（跨会话缓存等场景）。
		// 旁路请求（缓存保温、压缩、摘要、模型探测）不算主流程上游活动，否则会掩盖静默警告。
		// 主流程的回调随 requests 传入；调用方显式置空（自动标题）的也保持为空。
		options = options with
		{
			SessionId = options.SessionId ?? Session.SessionId,
			OnProviderActivity = direct ? null : options.OnProviderActivity,
		};
		if (!direct && options.OnProviderActivity is not null)
		{
			// 发请求也算一次活动：等响应头那段时间界面才不会误判成上游静默。
			RecordProviderActivity();
		}
		var definition = VirtualModels.IsVirtual(model) && _registry is not null
			? _registry.Virtual(model.Provider, model.Id)
			: null;
		if (definition is null)
		{
			return _streamFn(model, messages, options);
		}

		var stream = new AssistantMessageEventStream();
		var cancellationToken = options.CancellationToken;
		_ = Task.Run(async () =>
		{
			try
			{
				var previous = FindPreviousPhysicalResponse(messages);
				var failed = direct ? null : _routeFailed;
				var state = direct ? null : ReadVirtualModelState(model.Provider, model.Id);
				var route = await VirtualModels.RouteAsync(
					definition,
					new VirtualModelRequest
					{
						Model = model,
						ThinkingLevel = options.ThinkingLevel ?? _agent?.ThinkingLevel ?? ThinkingLevels.Off,
						Reason = direct
							? VirtualRouteReason.Direct
							: failed is not null ? VirtualRouteReason.Retry : RouteReason(messages),
						Messages = messages,
						Registry = _registry!,
						PreviousModel = previous?.Model,
						PreviousThinkingLevel = previous?.ThinkingLevel,
						Failed = failed,
						State = state,
					},
					cancellationToken).ConfigureAwait(false);

				if (!direct && route.State is not null && !JsonNode.DeepEquals(route.State, state))
				{
					StoreVirtualModelState(model.Provider, model.Id, route.State);
				}

				UiHost?.SetStatus(new UiStatusRequest(
					"piweft:virtual-model",
					$"{model.Provider}/{model.Id} → {route.Model.Provider}/{route.Model.Id}"));

				var routedOptions = options with
				{
					ThinkingLevel = route.ThinkingLevel ?? options.ThinkingLevel,
				};
				if (_apiKeyForProvider?.Invoke(route.Model.Provider) is { Length: > 0 } apiKey)
				{
					routedOptions = routedOptions with { ApiKey = apiKey };
				}

				var inner = _streamFn(route.Model, messages, routedOptions);
				await foreach (var @event in inner.WithCancellation(cancellationToken).ConfigureAwait(false))
				{
					if ((@event is DoneEvent or ErrorEvent) && inner.DsmlMarkupStripped)
					{
						stream.MarkDsmlMarkupStripped();
					}

					stream.Push(@event switch
					{
						DoneEvent done => done with { Partial = done.Partial with { ThinkingLevel = route.ThinkingLevel } },
						ErrorEvent error => error with { Partial = error.Partial with { ThinkingLevel = route.ThinkingLevel } },
						_ => @event,
					});
				}

				if (!stream.IsDone)
				{
					var result = await inner.Result.ConfigureAwait(false);
					if (inner.DsmlMarkupStripped)
					{
						stream.MarkDsmlMarkupStripped();
					}

					stream.End(result with { ThinkingLevel = route.ThinkingLevel });
				}
			}
			catch (OperationCanceledException)
			{
				PushRouteFailure(stream, model, "Request aborted", StopReason.Aborted);
			}
			catch (Exception exception)
			{
				PushRouteFailure(stream, model, exception.Message, StopReason.Error);
			}
		}, CancellationToken.None);

		return stream;
	}

	private JsonNode? ReadVirtualModelState(string provider, string modelId)
	{
		foreach (var entry in Session.GetBranch())
		{
			if (entry is not CustomEntry { CustomType: VirtualModels.StateEntryType, Data: JsonObject data }
				|| data["provider"]?.GetValue<string>() != provider
				|| data["modelId"]?.GetValue<string>() != modelId)
			{
				continue;
			}

			return data["state"]?.DeepClone();
		}

		return null;
	}

	private void StoreVirtualModelState(string provider, string modelId, JsonNode state)
	{
		var id = Session.AppendCustom(VirtualModels.StateEntryType, new JsonObject
		{
			["provider"] = provider,
			["modelId"] = modelId,
			["state"] = state.DeepClone(),
		});
		EmitEntryAppended(id);
	}

	private (Model Model, string? ThinkingLevel)? FindPreviousPhysicalResponse(IReadOnlyList<Message> messages)
	{
		for (var index = messages.Count - 1; index >= 0; index--)
		{
			if (messages[index] is not AssistantMessage assistant ||
				assistant.StopReason is StopReason.Error or StopReason.Aborted ||
				_registry?.Get(assistant.Provider, assistant.Model) is not { } physical ||
				VirtualModels.IsVirtual(physical))
			{
				continue;
			}

			return (physical, assistant.ThinkingLevel);
		}

		return null;
	}

	private static VirtualRouteReason RouteReason(IReadOnlyList<Message> messages)
	{
		for (var index = messages.Count - 1; index >= 0; index--)
		{
			if (messages[index] is AssistantMessage)
			{
				break;
			}

			if (messages[index] is UserMessage)
			{
				return VirtualRouteReason.User;
			}
		}

		return VirtualRouteReason.Continuation;
	}

	private static void PushRouteFailure(
		AssistantMessageEventStream stream,
		Model model,
		string message,
		StopReason reason)
	{
		var error = new AssistantMessage
		{
			Provider = model.Provider,
			Model = model.Id,
			Api = model.Api,
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			StopReason = reason,
			ErrorMessage = message,
		};
		stream.Push(new ErrorEvent { Reason = reason, Partial = error });
	}

	/// 低频扩展事件。流式 update 不在每帧派发：Jint 处理器是同步的，逐 delta 回调会把流式渲染拖慢。
	private ValueTask ExtensionLifecycleAsync(AgentEvent @event)
	{
		if (Extensions is null)
		{
			return ValueTask.CompletedTask;
		}

		switch (@event)
		{
			case AgentStartEvent:
				DispatchExtension("agent_start", new JsonObject());
				break;
			case AgentEndEvent end:
				DispatchAgentEnd(end);
				break;
			case TurnStartEvent:
				DispatchExtension("turn_start", new JsonObject());
				break;
			case TurnEndEvent turn:
				DispatchExtension("turn_end", () => new JsonObject
				{
					["message"] = PiJson.SerializeMessageNode(turn.Message),
					["toolResults"] = new JsonArray([.. turn.ToolResults.Select(static result =>
						PiJson.SerializeMessageNode(result))]),
				});
				break;
			case MessageStartEvent start:
				DispatchExtension("message_start", () => new JsonObject
				{
					["message"] = PiJson.SerializeMessageNode(start.Message),
				});
				break;
			case MessageEndEvent end:
				DispatchExtension("message_end", () => new JsonObject
				{
					["message"] = PiJson.SerializeMessageNode(end.Message),
				});
				break;
			case ToolExecutionStartEvent start:
				DispatchExtension("tool_execution_start", () => new JsonObject
				{
					["toolCallId"] = start.ToolCallId,
					["toolName"] = start.ToolName,
					["input"] = start.Arguments.DeepClone(),
				});
				break;
			case ToolExecutionEndEvent end:
				DispatchExtension("tool_execution_end", () => new JsonObject
				{
					["toolCallId"] = end.ToolCallId,
					["toolName"] = end.ToolName,
					["content"] = PiJson.SerializeBlocks(end.Result.Content),
					["isError"] = end.IsError,
					["durationMs"] = end.DurationMs,
				});
				break;
		}

		return ValueTask.CompletedTask;
	}

	/// 请求体钩子：先跑宿主传入的 <see cref="StreamOptions.OnPayload"/>（测试与 PiDeck 用），
	/// 再派发扩展事件；扩展返回的对象里 <c>payload</c> 键就是新请求体，与 pi 的「返回值替换」同义。
	private JsonNode? OnProviderPayload(JsonNode payload, Model model)
	{
		var current = payload;
		if (_userOnPayload is { } hook && hook(current, model) is { } replaced)
		{
			current = replaced;
		}

		if (Extensions is not { } extensions || !extensions.ListensTo("before_provider_request"))
		{
			return ReferenceEquals(current, payload) ? null : current;
		}

		var @event = new JsonObject
		{
			["type"] = "before_provider_request",
			["payload"] = current.DeepClone(),
			["model"] = new JsonObject { ["provider"] = model.Provider, ["id"] = model.Id },
		};
		var updated = extensions.Dispatch("before_provider_request", @event);
		return updated["payload"] ?? current;
	}

	/// 每个 HTTP 响应（含错误与重试）各派发一次 pi 的 after_provider_response，成功响应在读流之前。
	private void OnProviderResponse(ProviderResponse response, Model model)
	{
		_userOnResponse?.Invoke(response, model);
		UpdateBillingFromResponse(response, model);
		if (Extensions is not { } extensions || !extensions.ListensTo("after_provider_response"))
		{
			return;
		}

		var headers = new JsonObject();
		foreach (var (name, value) in response.Headers)
		{
			headers[name] = value;
		}

		extensions.Dispatch("after_provider_response", new JsonObject
		{
			["type"] = "after_provider_response",
			["status"] = response.Status,
			["headers"] = headers,
			["model"] = new JsonObject { ["provider"] = model.Provider, ["id"] = model.Id },
		});
	}

	/// 归一化之前的原始流事件；只读，用于排查 provider 序列化。
	private void DispatchProviderStreamEvent(JsonNode data, Model model)
	{
		if (Extensions is not { } extensions || !extensions.ListensTo("provider_stream_event"))
		{
			return;
		}

		extensions.Dispatch("provider_stream_event", new JsonObject
		{
			["type"] = "provider_stream_event",
			["provider"] = model.Provider,
			["api"] = model.Api,
			["model"] = model.Id,
			["data"] = data.DeepClone(),
		});
	}

	private void DispatchExtension(string @event, JsonObject payload)
	{
		if (Extensions is { } extensions && extensions.ListensTo(@event))
		{
			extensions.Dispatch(@event, payload);
		}
	}

	/// 懒构造 payload：没人监听时连序列化都不做。消息与工具结果的 JSON 化是每轮最大的一笔临时分配。
	private void DispatchExtension(string @event, Func<JsonObject> payload)
	{
		if (Extensions is { } extensions && extensions.ListensTo(@event))
		{
			extensions.Dispatch(@event, payload());
		}
	}

	private void DispatchSessionLifecycle(string @event, string reason, string? previousSessionFile)
	{
		var payload = new JsonObject
		{
			["sessionId"] = Session.SessionId,
			["sessionFile"] = Session.SessionFile,
			["reason"] = reason,
		};
		if (previousSessionFile is { Length: > 0 })
		{
			payload["previousSessionFile"] = previousSessionFile;
		}

		DispatchExtension(@event, payload);
	}

	/// 终结这个会话：派发一次 <c>session_shutdown</c>，之后的 <see cref="Dispose"/> 不再重复派发。
	/// RPC 的 new_session 在换实例前调用它，扩展才能分清「退出」与「换会话」。
	public void Shutdown(string reason = "quit")
	{
		if (_shutdownDispatched)
		{
			return;
		}

		_shutdownDispatched = true;
		DispatchSessionLifecycle("session_shutdown", reason, null);
	}

	/// 同一个会话实例换了底层会话（switch / fork / clone）：先 shutdown 再 start，
	/// 扩展据此重新初始化。pi 在会话替换时重建扩展实例，本端口复用实例但事件语义一致。
	public void NotifySessionReplaced(string reason, string? previousSessionFile)
	{
		DispatchSessionLifecycle("session_shutdown", reason, previousSessionFile);
		DispatchSessionLifecycle("session_start", reason, previousSessionFile);
	}

	private ValueTask CacheWarmLifecycleAsync(AgentEvent @event)
	{
		switch (@event)
		{
			case AgentStartEvent:
				_cacheWarmer?.Cancel();
				break;
			case MessageEndEvent { Message: AssistantMessage }:
				StartCacheWarmer();
				break;
			case AgentEndEvent:
				_cacheWarmer?.AgentSettled();
				break;
		}

		return ValueTask.CompletedTask;
	}

	private void PushCacheWarmingStatus(Compaction.CacheWarmingStatus status)
	{
		var text = status.State switch
		{
			"scheduled" => "缓存已排程",
			"refreshing" => "缓存保温中",
			_ => null,
		};
		UiHost?.SetStatus(new UiStatusRequest("piweft:cache-warming", text));
	}

	/// 压缩检查点带上当前运行时提示词（pi 会把它写进 compaction 条目的 systemMessage）。
	private SystemMessage CurrentPromptMessage =>
		_extensionSystemPrompt ?? (_refreshedSystemPrompt ??= BuildRefreshedPrompt());

	private SystemMessage CurrentSystemMessageSnapshot() =>
		// 检查点只记完整工具集；ToolsRemoved 是会话内的增量，不该跟着检查点走。
		CurrentPromptMessage with { ToolsRemoved = null };

	private void StartCacheWarmer()
	{
		try
		{
			// 折叠开启时保温必须用折叠后的请求视图，否则预热的是另一条前缀。
			var projection = ProjectWithIds();
			var messages = _contextFold is { } fold
				? fold.WarmView(projection.Messages, projection.EntryIds)
				: projection.Messages;
			_cacheWarmer?.Start(_agent.Model, messages, _streamOptions with { ThinkingLevel = _agent.ThinkingLevel });
		}
		catch (Exception)
		{
			// 保温是尽力而为，不影响会话。
		}
	}

	// 连续剥离 DSML 残片后最多催两次；再多通常是模型或网关持续异常，继续续轮只会空转。
	private const int MaxDsmlLeakNudges = 2;

	// 模型吐出 DSML 残片后注入的隐藏提示（与 oh-my-pi 的 dsml-tool-call-leak prompt 同义）。
	private const string DsmlLeakPrompt = """
		Tool call failed: your previous response tried to invoke a tool, but the tool-call markup was malformed, so it arrived as plain text, no tool was executed, and the broken markup was removed from your response. Usually the opening `<｜DSML｜tool_calls>` and/or `<｜DSML｜invoke name="…">` tags are missing, the tool name was written as a plain line, or the chat template's tool-call special tokens were typed out as text.

		A tool call must be one complete envelope:

		```
		<｜DSML｜tool_calls>
		<｜DSML｜invoke name="TOOL_NAME">
		<｜DSML｜parameter name="ARG_NAME" string="true">text value</｜DSML｜parameter>
		<｜DSML｜parameter name="OTHER_ARG" string="false">{"json": "value"}</｜DSML｜parameter>
		</｜DSML｜invoke>
		</｜DSML｜tool_calls>
		```

		- `<｜DSML｜tool_calls>` wraps every call; put one `<｜DSML｜invoke>` per call inside it.
		- The tool name goes in the `name` attribute of `<｜DSML｜invoke>`, never on its own line.
		- Use `string="true"` for raw text values and `string="false"` for numbers, booleans, arrays, and objects (JSON).
		- Close every tag.

		Re-issue the intended call now in this shape, or reply in plain prose if no tool is needed.
		""";

	private const string DsmlLeakFinishedText = "[Malformed DeepSeek DSML tool-call markup was removed from the previous reply.]";

	private ValueTask<AgentTurnAction> FinishTurnAsync(AgentTurnContext turn, CancellationToken cancellationToken)
	{
		var assistant = turn.Message;
		if (assistant.StopReason != StopReason.Stop || !turn.DsmlMarkupStripped || HasToolCall(assistant))
		{
			_dsmlLeakNudges = 0;
			RetireDsmlNudge();
			return ValueTask.FromResult(AgentTurnAction.Normal);
		}

		if (_dsmlLeakNudges >= MaxDsmlLeakNudges)
		{
			_dsmlLeakNudges = 0;
			RetireDsmlNudge();
			UiHost?.Notify(new UiNotifyRequest(
				"模型连续输出残缺的 DSML 工具调用标记，已停止自动重试。请检查模型或网关输出，或手动继续。",
				"warning"));
			return ValueTask.FromResult(AgentTurnAction.Normal);
		}

		_dsmlLeakNudges++;
		RetireDsmlNudge();
		_dsmlNudgeEntryId = Session.AppendCustomMessage(
			PiWeftProtocol.DsmlLeakContinueRole,
			MessageContent.FromText(DsmlLeakPrompt),
			display: false);
		return ValueTask.FromResult(AgentTurnAction.Continue);
	}

	private static bool HasToolCall(AssistantMessage message)
	{
		for (var index = 0; index < message.Content.Count; index++)
		{
			if (message.Content[index] is ToolCall)
			{
				return true;
			}
		}

		return false;
	}

	/// 把上一条续轮提示缩成一句收尾，保留 user/assistant 角色交替，又不让长提示反复占用上下文。
	private void RetireDsmlNudge()
	{
		var id = _dsmlNudgeEntryId;
		_dsmlNudgeEntryId = null;
		if (id is not { Length: > 0 })
		{
			return;
		}

		try
		{
			Session.AppendContextEdit(id, MessageContent.FromText(DsmlLeakFinishedText));
		}
		catch (InvalidOperationException)
		{
			// 条目已不在当前分支（切会话或回退）：没有可替换的投影。
		}
	}

	private async ValueTask<AgentTurnUpdate?> PrepareNextTurnAsync(
		AgentTurnContext turn,
		CancellationToken cancellationToken)
	{
		// 折叠层接管上下文管理时不再做破坏性检查点压缩：压缩条目会把块锚点整体挤出投影。
		if (!AutoCompactionEnabled || !Settings.Compaction.Enabled || IsCompacting || _contextFold is not null)
		{
			return null;
		}

		var (tokens, _) = ContextTokens();
		if (!Compaction.ContextTokens.ShouldCompact(tokens, _agent.Model.ContextWindow, Settings.Compaction.ForModel(_agent.Model)))
		{
			return null;
		}

		try
		{
			await CompactDuringRunAsync(CompactionReasons.Threshold, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			// 压缩只是为下一个请求腾空间；摘要服务挂了不应该中断正在跑的工具回合。
			// CompactDuringRunAsync 已经发过 compaction_end 错误事件。
			return null;
		}

		// 工具上下文是 Agent 运行期提供的活引用：只复制 Messages/Tools 会丢掉声明差异与
			// tool_search 加载后的 provider，压缩后下一轮声明与执行就会错位。
		return new AgentTurnUpdate
		{
			Context = new AgentContext
			{
				Messages = [.. Session.BuildProjectedMessages()],
				Tools = turn.Context.Tools,
				DeclaredTools = turn.Context.DeclaredTools,
				ToolProvider = turn.Context.ToolProvider,
				DeclaredToolProvider = turn.Context.DeclaredToolProvider,
			},
		};
	}

	private async Task CompactDuringRunAsync(string reason, CancellationToken cancellationToken)
	{
		if (!TryBeginCompaction())
		{
			return;
		}

		// 手动压缩会把检查点之前的条目整体挤出投影，折叠块随之失效；先记住数量，成功后告诉用户。
		var foldedBlocks = _contextFold?.Status()?.ActiveBlocks ?? 0;
		CompactionResult? result;
		try
		{
			_cacheWarmer?.Cancel();
			Emit(new CompactionStartEvent { Reason = reason });
			var tokensBefore = ContextTokens().Tokens;
			result = await RunSummarizationWithRetryAsync(
				() => Compactor.CompactAsync(
					Session,
					_agent.Model,
					_directStreamFn,
					_streamOptions,
					Settings.Compaction.ForModel(_agent.Model),
					customInstructions: null,
					cancellationToken,
					thinkingLevel: _agent.ThinkingLevel,
					currentSystemMessage: CurrentSystemMessageSnapshot(),
					tokensBefore: tokensBefore),
				"compaction",
				reason,
				cancellationToken).ConfigureAwait(false);

			if (result is not null)
			{
				AppendTodoBriefAfterCompaction();
			}
		}
		catch (OperationCanceledException)
		{
			Emit(new CompactionEndEvent { Reason = reason, Aborted = true });
			throw;
		}
		catch (Exception exception)
		{
			Emit(new CompactionEndEvent { Reason = reason, ErrorMessage = exception.Message });
			throw;
		}
		finally
		{
			EndCompaction();
		}

		Emit(new CompactionEndEvent
		{
			Reason = reason,
			Result = result,
			EstimatedTokensAfter = result is null ? null : ContextTokens().Tokens,
		});
	}

	/// 跑一次代理，并在「可重试的失败」上按退避策略重试。与 pi 一致：
	/// 失败的助手回复保留在会话文件里，但通过 <c>context_edit</c> 从模型投影中移除，
	/// 这样重试请求不会带上那次失败；重试本身不重新提交用户消息。
	/// <param name="run">接收「本次调用内的第几次尝试」（0 表示首次），跑一轮代理。</param>
	private async Task<IReadOnlyList<Message>> RunWithRetryAsync(
		Func<int, Task<IReadOnlyList<Message>>> run,
		CancellationToken cancellationToken)
	{
		var attempt = 0;
		AssistantMessage? routeFailed = null;
		try
		{
			for (;;)
			{
				_routeFailed = attempt == 0 ? null : routeFailed;
				var messages = await run(attempt).ConfigureAwait(false);
				var last = LastAssistantMessage(messages);
				var policy = Settings.Retry;

				if (last is null)
				{
					FinishRetry(success: true, finalError: null);
					return messages;
				}

				var sameModel = IsSameModelResponse(last);
				var responseModel = sameModel ? ResponseModel(last) ?? _agent.Model : _agent.Model;
				var overflow = sameModel && ContextOverflow.IsOverflow(last, responseModel.ContextWindow);
				var recoverableLength = sameModel &&
					ContextOverflow.IsRecoverableLength(last, responseModel.MaxTokens);

				// 静默溢出：回复本身成功，压缩后保留它。continue 无法接在已完成的助手回复后面，
				// 也不能为了压缩丢掉一个完整回答。
				if (overflow && last.StopReason == StopReason.Stop)
				{
					try
					{
						await CompactAsync(
							customInstructions: null,
							cancellationToken,
							CompactionReasons.Overflow,
							willRetry: false).ConfigureAwait(false);
					}
					catch (Exception exception) when (exception is not OperationCanceledException)
					{
						// 压缩失败不能作废一个已经拿到的回答；下一轮还会再试。
					}

					FinishRetry(success: true, finalError: null);
					return messages;
				}

				if (last.StopReason == StopReason.Aborted)
				{
					FinishRetry(success: false, finalError: "Aborted");
					return messages;
				}

				if (last.StopReason != StopReason.Error && !recoverableLength)
				{
					FinishRetry(success: true, finalError: null);
					return messages;
				}

				routeFailed = last;

				if (overflow || recoverableLength)
				{
					if (_overflowRecoveryAttempted)
					{
						FinishRetry(
							success: false,
							overflow
								? "Context overflow recovery failed after one compact-and-retry attempt. Try reducing context or switching to a larger-context model."
								: "Truncated response recovery failed after one compact-and-retry attempt.");
						return messages;
					}

					_overflowRecoveryAttempted = true;
					OmitFromContext(last);
					try
					{
						var compacted = await CompactAsync(
							customInstructions: null,
							cancellationToken,
							CompactionReasons.Overflow,
							willRetry: true).ConfigureAwait(false);
						if (compacted is null)
						{
							if (overflow)
							{
								FinishRetry(success: false, "Context overflow recovery could not compact the conversation.");
								return messages;
							}

							// 可恢复截断没有旧历史可压时也重试一次：agent_end 已经对外承诺 willRetry，
							// 这里直接放弃会让关联会话/子代理一直停在 Running。
							_agent.SetMessages(Project());
						}
					}
					catch (Exception exception) when (exception is not OperationCanceledException)
					{
						if (overflow)
						{
							FinishRetry(success: false, $"Context overflow recovery failed: {exception.Message}");
							return messages;
						}

						// 摘要失败不该把可恢复截断的那次重试也吞掉：半截回复已移出投影，继续重试一次。
						_agent.SetMessages(Project());
					}

					attempt++;
					continue;
				}

				var maxRetries = Math.Max(0, policy.MaxRetries);
				if (!AutoRetryEnabled || _retryAttempt >= maxRetries || !RetryClassifier.IsRetryable(last))
				{
					FinishRetry(success: false, last.ErrorMessage);
					return messages;
				}

				_retryAttempt++;
				var delayMs = RetryClassifier.DelayMs(policy, _retryAttempt, last.ErrorMessage);

				Emit(new AutoRetryStartEvent
				{
					Attempt = _retryAttempt,
					MaxAttempts = maxRetries,
					DelayMs = delayMs,
					ErrorMessage = last.ErrorMessage ?? "Unknown error",
				});

				// 把失败的那次尝试从投影里去掉（文件里保留）。
				OmitFromContext(last);

				using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				_retryAbort = abort;
				try
				{
					await Task.Delay(delayMs, abort.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					_retryAbort = null;
					FinishRetry(success: false, "Aborted");
					return messages;
				}
				finally
				{
					_retryAbort = null;
				}

				// 代理自身的消息列表里还留着那次失败，重置为当前投影（已排除它）再继续。
				_agent.SetMessages(Project());

				// 下一次尝试走"继续"分支：用户消息已经在投影里了。
				attempt++;
			}
		}
		catch (Exception ex)
		{
			if (_retryAttempt > 0)
			{
				FinishRetry(success: false, ex is OperationCanceledException ? "Aborted" : ex.Message);
			}

			throw;
		}
		finally
		{
			_retryAttempt = 0;
			_retryAbort = null;
			_routeFailed = null;
		}
	}

	private void FinishRetry(bool success, string? finalError)
	{
		if (_retryAttempt == 0)
		{
			return;
		}

		Emit(new AutoRetryEndEvent
		{
			Success = success,
			Attempt = _retryAttempt,
			FinalError = success ? null : finalError,
		});

		_retryAttempt = 0;
	}

	private bool ShouldRetryAssistant(AssistantMessage message)
	{
		var sameModel = IsSameModelResponse(message);
		var messageModel = sameModel ? ResponseModel(message) ?? _agent.Model : _agent.Model;

		if (message.StopReason == StopReason.Length)
		{
			return sameModel &&
				!_overflowRecoveryAttempted &&
				ContextOverflow.IsRecoverableLength(message, messageModel.MaxTokens);
		}

		if (message.StopReason != StopReason.Error)
		{
			return false;
		}

		if (sameModel &&
			!_overflowRecoveryAttempted &&
			ContextOverflow.IsOverflow(message, messageModel.ContextWindow))
		{
			return true;
		}

		// 普通瞬态错误与模型无关：换过模型也还是同一个退避重试。
		var policy = Settings.Retry;
		return AutoRetryEnabled &&
			_retryAttempt < Math.Max(0, policy.MaxRetries) &&
			RetryClassifier.IsRetryable(message);
	}

	/// 溢出判定要看产生这条回复的模型：虚拟模型每轮记录的是物理 provider/model。
	private Model? ResponseModel(AssistantMessage message)
	{
		var current = _agent.Model;
		if (!VirtualModels.IsVirtual(current))
		{
			return current;
		}

		return _registry?.Get(message.Provider, message.Model) is { } physical && !VirtualModels.IsVirtual(physical)
			? physical
			: null;
	}

	/// 换过模型后，旧模型留下的溢出错误/截断不该触发新模型的恢复。空的供应商标识视为同一模型。
	private bool IsSameModelResponse(AssistantMessage message)
	{
		var current = _agent.Model;
		if (VirtualModels.IsVirtual(current))
		{
			// 虚拟模型本身不产生回复；能解析回物理模型就算同一选择。
			return string.IsNullOrEmpty(message.Provider) ||
				string.IsNullOrEmpty(message.Model) ||
				ResponseModel(message) is not null;
		}

		return (string.IsNullOrEmpty(message.Provider) ||
				string.Equals(message.Provider, current.Provider, StringComparison.Ordinal)) &&
			(string.IsNullOrEmpty(message.Model) ||
				string.Equals(message.Model, current.Id, StringComparison.Ordinal));
	}

	private static AssistantMessage? LastAssistantMessage(IReadOnlyList<Message> messages)
	{
		for (var index = messages.Count - 1; index >= 0; index--)
		{
			if (messages[index] is AssistantMessage assistant)
			{
				return assistant;
			}
		}

		return null;
	}

	/// 把一条失败的尝试移出模型投影（会话文件保留）。助手消息里的工具调用与它后面
	/// 配对的工具结果要一起移除：只删调用会留下孤立的工具结果，下一次请求会被拒绝。
	private void OmitFromContext(Message message)
	{
		var branch = Session.GetBranch();
		for (var index = branch.Count - 1; index >= 0; index--)
		{
			if (branch[index] is not SessionMessageEntry entry || !ReferenceEquals(entry.Message, message))
			{
				continue;
			}

			Session.AppendContextEdit(entry.Id, replacement: null);
			if (message is AssistantMessage assistant)
			{
				var toolCallIds = assistant.Content
					.OfType<ToolCall>()
					.Select(static call => call.Id)
					.Where(static id => id.Length > 0)
					.ToHashSet(StringComparer.Ordinal);
				if (toolCallIds.Count > 0)
				{
					for (var i = index + 1; i < branch.Count; i++)
					{
						if (branch[i] is SessionMessageEntry { Message: AssistantMessage })
						{
							break;
						}

						if (branch[i] is SessionMessageEntry { Message: ToolResultMessage result } &&
							toolCallIds.Contains(result.ToolCallId))
						{
							Session.AppendContextEdit(branch[i].Id, replacement: null);
						}
					}
				}
			}

			return;
		}
	}

	private async Task AutoCompactAsync(CancellationToken cancellationToken)
	{
		if (!AutoCompactionEnabled || !Settings.Compaction.Enabled || _agent.IsStreaming || _contextFold is not null)
		{
			return;
		}

		if (ShouldCompact())
		{
			try
			{
				await CompactAsync(
					customInstructions: null,
					cancellationToken,
					CompactionReasons.Threshold).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is not OperationCanceledException)
			{
				// 自动压缩失败不能把用户的提问也拦下来：CompactAsync 已经发出带错误信息的
				// compaction_end，请求照常继续，真的溢出时再走 overflow recovery。
			}
		}
	}

	public async Task<IReadOnlyList<Message>> PromptAsync(Message message, CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();
		_recentToolCalls.Clear();
		// 目标标记在归一化前读出：NormalizeMessage 可能复制出新的消息对象。
		var marked = message as UserMessage;
		var goalRound = marked is not null && IsGoalMarked(marked);
		// 用户消息发送前才归一化图片：桌面端的 PrepareInput 在 UI 线程上，不能在那里解码大图。
		message = await NormalizeMessageAsync(message, cancellationToken).ConfigureAwait(false);
		if (marked is not null)
		{
			ForgetGoalMarked(marked);
		}
		var prompts = DispatchBeforeAgentStart(message);
		_cacheWarmer?.Cancel();
		_overflowRecoveryAttempted = false;
		IReadOnlyList<Message> messages;
		using (var run = BeginRun(cancellationToken, goalRound))
		{
			try
			{
				// 与字符串重载一致：先自动压缩，再按重试策略运行；重试走「继续」，不重新提问。
				await AutoCompactAsync(run.Token).ConfigureAwait(false);
				messages = await RunWithRetryAsync(
					attempt => attempt == 0
						? _agent.PromptAsync(prompts, run.Token)
						: _agent.ContinueAsync(run.Token),
					run.Token).ConfigureAwait(false);
				ThrowIfCallerCancelled(cancellationToken);
			}
			finally
			{
				EndRun(run);
			}
		}

		await RunPendingModeTurnAsync(cancellationToken).ConfigureAwait(false);
		return messages;
	}

	public Task<IReadOnlyList<Message>> ContinueAsync(CancellationToken cancellationToken = default) =>
		ContinueAsync(goalRound: false, cancellationToken);

	private async Task<IReadOnlyList<Message>> ContinueAsync(bool goalRound, CancellationToken cancellationToken)
	{
		ThrowIfDisposed();
		_cacheWarmer?.Cancel();
		IReadOnlyList<Message> messages;
		using (var run = BeginRun(cancellationToken, goalRound))
		{
			try
			{
				await AutoCompactAsync(run.Token).ConfigureAwait(false);
				messages = await RunWithRetryAsync(
					_ => _agent.ContinueAsync(run.Token),
					run.Token).ConfigureAwait(false);
				ThrowIfCallerCancelled(cancellationToken);
			}
			finally
			{
				EndRun(run);
			}
		}

		await RunPendingModeTurnAsync(cancellationToken).ConfigureAwait(false);
		return messages;
	}

	/// <summary>上一轮是否停在可继续的位置：瞬态失败或输出被截断。</summary>
	public bool CanContinueGeneration()
	{
		// IsRunning 比 _agent.IsStreaming 早：自动压缩、请求准备期间还没有流，
		// 但跑已经开始了，再起一轮会被代理当成重入。
		if (_agent.IsStreaming || IsRunning)
		{
			return false;
		}

		// 用户写好的消息还没投递：继续会插到它前面，顺序就变了。
		// 注入的上下文不拦，它会随继续这次请求一起交给模型。
		if (_agent.HasPendingUserInput())
		{
			return false;
		}

		var messages = Session.BuildProjectedMessages();
		for (var index = messages.Count - 1; index >= 0; index--)
		{
			switch (messages[index])
			{
				case UserMessage user when user.CustomType == PiWeftProtocol.ContinueGenerationRole:
					// 上一次继续留下的空标记不结束资格：它自己没产出任何消息时还能再点一次。
					continue;
				case UserMessage { IsUserAuthored: true }:
					return false;
				case UserMessage:
					// 注入的上下文（回报、模式续轮）不重置资格。
					continue;
				case AssistantMessage assistant:
					// 中止后是否还能接着写由 ContinuationPolicy 判：已写出正文的可以，只有思考的不能。
					return ContinuationPolicy.IsContinuable(assistant);
			}
		}

		return false;
	}

	/// <summary>不新增提问，接着上一轮继续跑一轮。</summary>
	public async Task<IReadOnlyList<Message>> ContinueGenerationAsync(CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();
		if (_agent.IsStreaming || IsRunning)
		{
			throw new InvalidOperationException("Cannot continue while the session is running");
		}

		// 先分出来：用户排队在先，报错要说清是排队，而不是「上一轮不值得继续」。
		if (_agent.HasPendingUserInput())
		{
			throw new InvalidOperationException("Cannot continue while user input is queued");
		}

		if (!CanContinueGeneration())
		{
			throw new InvalidOperationException("Cannot continue: the last turn did not end in a transient failure or a cut-off reply");
		}

		_cacheWarmer?.Cancel();
		_overflowRecoveryAttempted = false;
		// 空的隐藏消息是这一轮的准入标记：pi 的 continue 要求最后一条不是 assistant，
		// 失败回合留下的正好是 assistant。重放时 provider 丢掉空的 user 正文，
		// 所以模型看到的是同一个提问，或那段被截断的半截回答。
		Session.AppendCustomMessage(PiWeftProtocol.ContinueGenerationRole, MessageContent.Empty, display: false);
		_agent.SetMessages(Session.BuildProjectedMessages());
		return await ContinueAsync(cancellationToken).ConfigureAwait(false);
	}

	/// 外部注入的一轮（关联会话回报或跨会话消息）：运行中默认 steer（当前工具批次结束、
	/// 下一次模型请求前投递），显式 <see cref="MessageDeliveryMode.FollowUp"/> 才等整轮结束；
	/// 模式续轮排到队列尾，空闲时立即起一轮。
	public Task DeliverMessageAsync(UserMessage message, CancellationToken cancellationToken = default) =>
		DeliverMessageAsync(message, MessageDeliveryMode.Auto, cancellationToken);

	/// 同上，显式指定投递方式。
	public async Task DeliverMessageAsync(
		UserMessage message,
		MessageDeliveryMode mode,
		CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();
		if (IsRunning)
		{
			if (mode == MessageDeliveryMode.FollowUp)
			{
				FollowUp(message);
			}
			else
			{
				Steer(message);
			}

			return;
		}

		var queuedForModeTurn = false;
		lock (_modeTurnGate)
		{
			if (Volatile.Read(ref _drainingModeTurn) != 0)
			{
				// 续轮循环马上要重建投影并 ContinueAsync：把消息写进分支，下一轮自然带上。
				Session.AppendMessage(message);
				Interlocked.Exchange(ref _pendingModeTurn, 1);
				queuedForModeTurn = true;
			}
		}

		if (queuedForModeTurn)
		{
			return;
		}

		await PromptAsync(message, cancellationToken).ConfigureAwait(false);
	}

	/// 改变一条尚未投递排队消息的投递时机；<paramref name="promote"/> 为 true 时同时置顶。
	/// 消息已经投递或不在队列里返回 false。
	public bool RequeueQueued(Message message, bool steer, bool promote = false)
	{
		if (message is UserMessage user)
		{
			ForgetGoalMarked(user);
		}

		if (!_agent.Requeue(message, steer, promote)) return false;
		EmitQueueUpdate();
		return true;
	}

	public void Steer(Message message)
	{
		if (message is UserMessage user)
		{
			ForgetGoalMarked(user);
		}

		_agent.Steer(message);
		EmitQueueUpdate();
	}

	public void FollowUp(Message message)
	{
		if (message is UserMessage user)
		{
			ForgetGoalMarked(user);
		}

		_agent.FollowUp(message);
		EmitQueueUpdate();
	}

	public void SetModel(Model model)
	{
		_cacheWarmer?.Cancel();
		ArgumentNullException.ThrowIfNull(model);
		var previous = _agent.Model;
		// 目录重建会产出「同 id 不同元数据」的实例（端点、窗口、计价、请求头）：按值比较，
		// 否则已打开的会话永远用着旧端点。
		if (model == previous)
		{
			return;
		}

		_agent.SetModel(model);
		PublishBillingChanged();
		// 提示词里的 model 章节跟着换：留着旧名字会让模型以为还是上一个。
		_systemPromptSections = _systemPromptSections with { Model = model };
		if (_contextFold is not null)
		{
			// modelOverrides 可能改变工具注册（CCR/确定性折叠/块操作）与提示词章节，必须一起刷新。
			ReplaceContextFoldTools();
			ApplyTools();
		}
		else
		{
			RefreshSystemPrompt();
		}
		DispatchExtension("model_select", new JsonObject
		{
			["model"] = PiJson.SerializeModelNode(model),
		});
		// 只是元数据刷新时不追加 model_change：历史里多一条同 id 的切换记录没有意义。
		if (model.Id != previous.Id || model.Provider != previous.Provider)
		{
			Session.AppendModelChange(model.Provider, model.Id);
		}
	}

	public void SetThinkingLevel(string level)
	{
		var clamped = ThinkingLevelResolver.Clamp(_agent.Model, level);
		if (clamped == _agent.ThinkingLevel)
		{
			return;
		}

		_agent.SetThinkingLevel(clamped);
		Session.AppendThinkingLevelChange(clamped);
		// 记下已写入的值：下一轮 PersistAsync 不再为同一档位多写一条。
		_persistedThinkingLevel = clamped;
		_persistedThinkingLevelLoaded = true;
		Emit(new ThinkingLevelChangedEvent { Level = clamped });
		DispatchExtension("thinking_level_select", new JsonObject { ["level"] = clamped });
	}

	public sealed record BashRunResult
	{
		public required string Output { get; init; }

		public int? ExitCode { get; init; }

		public bool Cancelled { get; init; }

		public bool Truncated { get; init; }

		public string? FullOutputPath { get; init; }

		public string? FullOutputError { get; init; }
	}

	/// 立即执行一条 shell 命令，并记为 <c>bashExecution</c> 消息，下一次提示能看到它；
	/// 除非设置了 <paramref name="excludeFromContext"/>。交互模式的 <c>!</c> 命令与 RPC 的 <c>bash</c>
	/// 命令都由它支撑。
	public async Task<BashRunResult> RunBashAsync(
		string command,
		bool excludeFromContext = false,
		Action<string>? onOutput = null,
		CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();

		var result = await ShellRunner
			.RunAsync(
				command,
				WorkingDirectory,
				timeoutSeconds: null,
				onOutput,
				cancellationToken,
				new ShellInvocation
				{
					ShellPath = Settings.ShellPath,
					CommandPrefix = Settings.ShellCommandPrefix,
					KillContainerOnExit = Settings.ShellKillContainerOnExit,
					// pi 的 bash-executor 对用户 `!` 命令去掉 CR；工具输出仍保留原始 CR。
					StripCarriageReturns = true,
				})
			.ConfigureAwait(false);

		var truncation = Truncate.Tail(result.Output);
		if (result.OutputTruncated)
		{
			truncation = truncation with { TotalLines = result.TotalLines, TotalBytes = result.TotalBytes };
		}

		string? fullOutputPath = null;
		var fullOutputError = truncation.Truncated ? result.FullOutputError : null;
		if (truncation.Truncated)
		{
			fullOutputPath = result.FullOutputPath;
			if (fullOutputPath is null)
			{
				try
				{
					fullOutputPath = ShellRunner.WriteFullOutput(result.Output);
					fullOutputError = null;
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
				{
					// 落盘失败不能把已经跑完的命令变成错误；把原因留给消息正文与诊断。
					fullOutputError = exception.Message;
				}
			}
		}

		Session.AppendMessage(CodingMessages.BashExecution(
			command,
			truncation.Content,
			result.ExitCode,
			result.Cancelled,
			truncation.Truncated,
			fullOutputPath,
			excludeFromContext,
			DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			fullOutputError));

		if (!IsRunning)
		{
			_agent.SetMessages(Session.BuildProjectedMessages());
		}

		return new BashRunResult
		{
			Output = truncation.Content,
			ExitCode = result.ExitCode,
			Cancelled = result.Cancelled,
			Truncated = truncation.Truncated,
			FullOutputPath = fullOutputPath,
			FullOutputError = fullOutputError,
		};
	}

	public string AppendCustomMessage(string customType, string content, bool display = true)
	{
		var id = Session.AppendCustomMessage(customType, MessageContent.FromText(content), display);
		EmitEntryAppended(id);
		return id;
	}

	public void SetSessionName(string? name)
	{
		// 用户/宿主自己改名：取消自动命名，手动意图优先。
		NoteManualSessionName();
		Session.AppendSessionInfo(name);
		Emit(new SessionInfoChangedEvent { Name = name });
		DispatchExtension("session_info_changed", new JsonObject { ["name"] = name });
	}

	private void EmitEntryAppended(string entryId)
	{
		if (_listeners.Length == 0)
		{
			return;
		}

		if (Session.GetEntry(entryId) is not { } entry)
		{
			return;
		}

		Emit(new EntryAppendedEvent { Entry = SessionJson.SerializeEntryNode(entry) });
	}

	public void Dispose()
	{
		_cacheWarmer?.Dispose();
		_cacheWarmer = null;
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		// 在途 run/重试不因 Dispose 而继续跑：取消令牌并中止代理；收尾由各自 finally 完成。
		Abort();
		// 浏览器收尾走同步路径：退出时不等异步关闭，杀掉进程树就够。
		// 子代理继承的浏览器属于父会话，不在这里释放。
		if (_ownsBrowser)
		{
			_browser?.Kill();
		}

		_browser = null;
		_computer?.Dispose();
		_computer = null;
		_modelTrace?.Dispose();
		_autoTitleLifecycle?.Dispose();
		CancelAutoTitle();
		_autoTitleCancellation?.Dispose();
		_autoTitleCancellation = null;
		SubagentParent?.Subagents?.NoteChildClosed(Session.SessionId, this);
		Linked?.Dispose();
		Subagents?.Dispose();
		Shutdown();
		if (_diagnosticHost is { } diagnosticHost)
		{
			diagnosticHost.Reported -= OnExtensionDiagnostic;
			_diagnosticHost = null;
		}

		_persistence.Dispose();
		_cacheWarmLifecycle.Dispose();
		_modeLifecycle.Dispose();
		_extensionLifecycle.Dispose();
		if (_ownsExtensions)
		{
			Extensions?.Dispose();
			Extensions = null;
		}

		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// 会话的浏览器标签页。首次调用工具才启动 Chrome；默认所有会话共享一个浏览器进程，
	/// 各占一个标签页，登录态跨会话保留（与 pi-browser-use / pi-agent-browser-native 同一取舍）。
	/// </summary>
	private PiWeft.BrowserUser.BrowserSession EnsureBrowser()
	{
		if (_browser is { } existing)
		{
			return existing;
		}

		// 子代理共用开出它的会话的标签页：再开一个浏览器只会多一份登录态与上下文，
		// 而父会话正在看的页面通常就是子代理要用的。
		if (_subagentParent is { } parentReference &&
			parentReference.TryGetTarget(out var parent) &&
			parent.Settings.IsBuiltinExtensionEnabled(ExtensionRules.BrowserBuiltin))
		{
			_browser = parent.EnsureBrowser();
			_ownsBrowser = false;
			return _browser;
		}

		// 每个限制都来自 settings.browser；可执行文件没配就交给环境变量与自动探测。
		var settings = Settings.Browser;
		var profileRoot = settings.UserDataDir ?? Path.Combine(SessionPaths.GetAgentDir(), "browser-profile");
		var options = new PiWeft.BrowserUser.BrowserOptions
		{
			ExecutablePath = settings.ExecutablePath,
			// 共享模式下所有会话用同一个 Chrome（各占一个标签页）；独立模式下按会话拆子目录。
			UserDataDir = settings.IsolatedSessions
				? Path.Combine(profileRoot, IsolatedProfileName())
				: profileRoot,
			Headless = settings.Headless,
			ViewportWidth = settings.ViewportWidth,
			ViewportHeight = settings.ViewportHeight,
			MaxSnapshotElements = settings.MaxSnapshotElements,
			MaxSnapshotChars = settings.MaxSnapshotChars,
			MaxNameChars = settings.MaxNameChars,
			NavigateTimeoutMs = settings.NavigateTimeoutMs,
			ActionTimeoutMs = settings.ActionTimeoutMs,
			ScreenshotQuality = settings.ScreenshotQuality,
			ScreenshotMaxPngBytes = settings.ScreenshotMaxPngBytes,
			LaunchTimeoutMs = settings.LaunchTimeoutMs,
		};

		_browser = new PiWeft.BrowserUser.BrowserSession(options.WithEnvironmentOverrides());
		_ownsBrowser = true;
		return _browser;
	}

	// 会话 id 里可能有冒号、斜杠之类的路径非法字符，统一换成下划线再当目录名。
	private string IsolatedProfileName()
	{
		var id = Session.SessionId;
		var chars = id.ToCharArray();
		for (var index = 0; index < chars.Length; index++)
		{
			if (!char.IsLetterOrDigit(chars[index]) && chars[index] is not ('-' or '_'))
			{
				chars[index] = '_';
			}
		}

		return chars.Length == 0 ? "session" : new string(chars, 0, Math.Min(chars.Length, 40));
	}

	/// <summary>
	/// 会话级的桌面会话。Linux 走 X11 或 Wayland（portal 截图 + uinput 注入），
	/// Windows 走 GDI + SendInput，macOS 走 Quartz。
	/// </summary>
	private PiWeft.ComputerUse.ComputerSession EnsureComputer()
	{
		if (_computer is { } existing)
		{
			return existing;
		}

		// 长边跟模型上限取小：缩在图交给模型之前做一次就够，缩两次只会让文字更糊。
		var resize = PiWeft.Imaging.ImageResizeOptions.FromInputLimits(_agent?.Model?.InputLimits);
		var computer = Settings.Computer;
		var longEdge = Math.Max(320, Math.Min(computer.MaxLongEdge, Math.Min(resize.MaxWidth, resize.MaxHeight)));
		_computer = PiWeft.ComputerUse.ComputerSession.Create(new PiWeft.ComputerUse.ComputerOptions
		{
			MaxLongEdge = longEdge,
			SettleMs = computer.SettleMs,
			ScreenshotMaxPngBytes = computer.ScreenshotMaxPngBytes,
			ScreenshotQuality = computer.ScreenshotQuality,
			ActionTimeoutMs = computer.ActionTimeoutMs,
			TreeMaxNodes = computer.TreeMaxNodes,
			TreeMaxDepth = computer.TreeMaxDepth,
			TreePerAppNodes = computer.TreePerAppNodes,
			TreeMaxChars = computer.TreeMaxChars,
			TreeBudgetMs = computer.TreeBudgetMs,
		}) ?? throw new PiWeft.ComputerUse.ComputerException(
			"没有可用的桌面后端：Linux 需要 DISPLAY 或 WAYLAND_DISPLAY，Windows 与 macOS 需要交互式登录会话。");
		return _computer;
	}

	private ValueTask<IReadOnlyList<Message>> TransformContextAsync(
		IReadOnlyList<Message> messages,
		CancellationToken cancellationToken)
	{
		// 先落盘再投影：投影里就含刚提交的中段 system，请求与历史保持一致，下一轮不再重发。
		CommitDynamicSystemMessage();
		var projection = ProjectWithIds();
		IReadOnlyList<Message> request = projection.Messages;
		if (_contextFold is { } fold)
		{
			request = fold.Transform(projection.Messages, projection.EntryIds, out _);
		}

		// 旧会话里可能还留着模型吐出的 DSML 残片；按每条消息记录的模型判断再清理，
		// 这样虚拟模型路由或中途换过模型时也能清掉 DeepSeek 留下的历史。
		request = DsmlMarkup.CleanMessages(request);

		var images = LimitRequestImages(BlockRequestImages(request));
		return ValueTask.FromResult(
			RequestImageOffload.Apply(images, Settings.Images.MaxRequestBytes, SessionPaths.GetAgentDir()));
	}

	/// <c>images.blockImages</c> 的请求层兜底，与 pi 在 <c>convertToLlm</c> 里的过滤同义：
	/// 设置打开之前就写进历史的图片、扩展注入的 <see cref="CustomMessage"/> 图片，
	/// 也要在发出去之前换成一句括注。只作用于请求投影，不改会话文件与界面。
	private IReadOnlyList<Message> BlockRequestImages(IReadOnlyList<Message> messages)
	{
		if (!Settings.Images.BlockImages)
		{
			return messages;
		}

		List<Message>? blocked = null;
		for (var index = 0; index < messages.Count; index++)
		{
			var message = messages[index];
			Message? replacement = message switch
			{
				UserMessage user when HasImages(user.Content.Blocks) =>
					user with { Content = MessageContent.FromBlocks(ReplaceImages(user.Content.Blocks!, ImageBlockedNote)) },
				ToolResultMessage result when result.Content.Any(static block => block is ImageContent) =>
					result with { Content = ReplaceImages(result.Content, ImageBlockedNote) },
				CustomMessage custom when HasImages(custom.Content.Blocks) =>
					custom with { Content = MessageContent.FromBlocks(ReplaceImages(custom.Content.Blocks!, ImageBlockedNote)) },
				_ => null,
			};

			if (replacement is null)
			{
				blocked?.Add(message);
				continue;
			}

			(blocked ??= [.. messages.Take(index)]).Add(replacement);
		}

		return blocked ?? messages;
	}

	private static bool HasImages(IReadOnlyList<ContentBlock>? blocks) =>
		blocks is { Count: > 0 } && blocks.Any(static block => block is ImageContent);

	/// <c>inputLimits.images.maxPerRequest</c>：按从新到旧保留图片，超出的换成文本括注。
	/// 只作用于请求投影，不改会话文件与界面。
	private IReadOnlyList<Message> LimitRequestImages(IReadOnlyList<Message> messages)
	{
		var options = ImageResizeOptions.FromInputLimits(Model.InputLimits);
		if (options.MaxPerRequest == int.MaxValue)
		{
			return messages;
		}

		// 每次请求都要数一遍图片；投影对象在无变化时是同一个实例，按引用缓存计数。
		if (!ReferenceEquals(_imageCountSource, messages))
		{
			var counted = 0;
			foreach (var message in messages)
			{
				counted += message switch
				{
					UserMessage user => user.Content.Blocks?.Count(static block => block is ImageContent) ?? 0,
					ToolResultMessage toolResult => toolResult.Content.Count(static block => block is ImageContent),
					CustomMessage custom => custom.Content.Blocks?.Count(static block => block is ImageContent) ?? 0,
					_ => 0,
				};
			}

			_imageCountSource = messages;
			_imageCount = counted;
		}

		if (_imageCount <= options.MaxPerRequest)
		{
			return messages;
		}

		var remaining = options.MaxPerRequest;
		var limitedMessages = new List<Message>(messages.Count);
		for (var index = messages.Count - 1; index >= 0; index--)
		{
			limitedMessages.Add(LimitMessageImages(messages[index], ref remaining, options.MaxPerRequest));
		}

		limitedMessages.Reverse();
		return limitedMessages;
	}

	private static Message LimitMessageImages(Message message, ref int remaining, int limit) => message switch
	{
		UserMessage user when user.Content.Blocks is { Count: > 0 } blocks &&
			LimitBlocks(blocks, ref remaining, limit) is { } limited =>
			user with { Content = MessageContent.FromBlocks(limited) },
		ToolResultMessage result when result.Content.Count > 0 &&
			LimitBlocks(result.Content, ref remaining, limit) is { } limited =>
			result with { Content = limited },
		CustomMessage custom when custom.Content.Blocks is { Count: > 0 } blocks &&
			LimitBlocks(blocks, ref remaining, limit) is { } limited =>
			custom with { Content = MessageContent.FromBlocks(limited) },
		_ => message,
	};

	private static List<ContentBlock>? LimitBlocks(IReadOnlyList<ContentBlock> blocks, ref int remaining, int limit)
	{
		List<ContentBlock>? limited = null;
		for (var index = 0; index < blocks.Count; index++)
		{
			var block = blocks[index];
			if (block is not ImageContent)
			{
				limited?.Add(block);
				continue;
			}

			if (remaining > 0)
			{
				remaining--;
				limited?.Add(block);
				continue;
			}

			limited ??= [.. blocks.Take(index)];
			limited.Add(new TextContent { Text = $"[Image omitted: maxPerRequest={limit}.]" });
		}

		return limited;
	}

	private IReadOnlyList<Message> Project() => ProjectWithIds().Messages;

	/// <summary>
	/// 分支投影，外加当前系统提示词。会话运行期间工具集可能变化（例如 MCP 服务器宣告了新工具），
	/// 所以模型看到的提示词每次都按当前状态重建。
	/// 会话文件里不存系统提示（与 pi 一致）：文件里若因历史原因残留了 role:system 的消息，用当前
	/// 提示词替换它；否则插到最前面。压缩产生的 system 消息不在开头，保持原样。
	/// 第二条返回值是与消息逐项对齐的条目 id，供上下文折叠层按条目锚定块。
	/// </summary>
	private (IReadOnlyList<Message> Messages, IReadOnlyList<string?> EntryIds) ProjectWithIds()
	{
		// The prompt is built once and only replaced when tools/resources rebuild it. Reusing the
		// projected list also keeps the historical Message instances stable for incremental views.
		var prompt = CurrentPromptMessage;
		// 请求最前面那份提示词发出去就冻结：之后工具、模型、cwd 的变化都写成中段补丁，
		// 前缀缓存不会因为某节重写整段失效。
		var head = _frozenHead ?? prompt;
		var revision = Session.Revision;
		// 三段签名分开比，不拼成一整串：拼接每次都要把几十 KB 的章节复制一遍。
		// 命中时不再碰 Session：两次投影取用各要进一次会话锁，而界面每帧都会读这个属性。
		if (_projectedCache is { } cached && _projectedIdsCache is { } cachedIds &&
			_projectedCacheRevision == revision &&
			// 两段都要比：head 冻结后不变，但当前提示词会变（换工具、换模型），投影必须跟着重算。
			ReferenceEquals(_projectedCachePrompt, prompt) &&
			ReferenceEquals(_projectedCacheHead, head) &&
			string.Equals(_projectedCacheDynamic, _dynamicSignature, StringComparison.Ordinal) &&
			string.Equals(_projectedCacheExtension, _extensionSignature, StringComparison.Ordinal))
		{
			return (cached, cachedIds);
		}

		var projected = Session.BuildProjectedMessages();
		var projectedIds = Session.BuildProjectedMessageIds();
		EnsureScan(projected, projectedIds);
		head = PromptHead();

		// 中段 system 落盘后就成为历史的一部分：命中时这里返回 null，前缀缓存从它之后继续命中。
		var dynamicMessage = BuildDynamicSystemMessage(head, prompt);

		IReadOnlyList<Message> result;
		IReadOnlyList<string?> ids;
		if (projected.Count == 0)
		{
			result = dynamicMessage is null ? [head] : [head, dynamicMessage];
			ids = dynamicMessage is null ? new string?[] { null } : new string?[] { null, null };
		}
		else if (projected[0] is SystemMessage existing)
		{
			// 替换章节而不拍平，provider 侧缓存仍能看到相同的分界（preamble、tools、rules 等）。
			var rewritten = new List<Message>(projected)
			{
				[0] = existing with
				{
					Sections = head.Sections,
					ToolsAdded = head.ToolsAdded,
				},
			};
			if (dynamicMessage is not null)
			{
				rewritten.Add(dynamicMessage);
				projectedIds = [.. projectedIds, null];
			}

			result = rewritten;
			ids = projectedIds;
		}
		else
		{
			// The prompt is the only new element; keep the projected list shared instead of
			// copying thousands of message references on every revision.
			result = new PromptedMessages(head, projected, dynamicMessage);
			ids = new PromptedIds(projectedIds, tail: dynamicMessage is not null);
		}

		_projectedCache = result;
		_projectedIdsCache = ids;
		_projectedCacheRevision = revision;
		_projectedCachePrompt = prompt;
		_projectedCacheHead = head;
		_projectedCacheDynamic = _dynamicSignature;
		_projectedCacheExtension = _extensionSignature;
		return (result, ids);
	}

	/// 请求最前面那份提示词。会话里已有完整提示词（压缩检查点）就是它；否则用本进程首次请求时
	/// 冻结的那一份。冻结后提示词的任何变化都走中段补丁，head 逐字节不变，前缀缓存才稳。
	private SystemMessage PromptHead() => _scanSnapshot is { } snapshot
		? _frozenHead = snapshot
		: _frozenHead ??= CurrentPromptMessage;

	/// 投影里 system 消息的一次扫描：head、已落盘章节、工具回放三处共用同一趟遍历。
	/// 一万八千条消息上每轮省掉两次全扫（约 1 ms），界面每帧读投影时也走这条路。
	private void EnsureScan(IReadOnlyList<Message> projected, IReadOnlyList<string?> projectedIds)
	{
		if (ReferenceEquals(_scanProjected, projected))
		{
			return;
		}

		// 不复用列表：EnsureScan 之后调用方可能跨一次会话变更继续持有它。
		var systems = new List<SystemMessage>();
		SystemMessage? snapshot = null;
		for (var index = 0; index < projected.Count; index++)
		{
			// 完整提示词快照（压缩检查点）定义新的 head，也不参与章节补丁。
			// 只按内容判断不够：章节式提示词正文为空，而 cwd 这类单节补丁也可能带着全套的样子。
			// 条目类型是唯一确定的判据。
			if (projected[index] is not SystemMessage system)
			{
				continue;
			}

			if (projectedIds[index] is { } entryId && Session.IsCompactionEntry(entryId))
			{
				snapshot ??= system;
				continue;
			}

			if (system.Sections is { Count: > 0 } || system.ToolsAdded is { Count: > 0 } || system.ToolsRemoved is { Count: > 0 })
			{
				systems.Add(system);
			}
		}

		_scanProjected = projected;
		_scanSystems = systems;
		_scanSnapshot = snapshot;
		_replayedToolsRevision = -1;
	}

	/// 本轮要发的中段 system：只带与已落盘状态不同的章节与工具增删。
	/// 内容没变就不发，投影里也就没有这一条。
	private SystemMessage? BuildDynamicSystemMessage(SystemMessage head, SystemMessage prompt)
	{
		// 工具差量按「回放已有声明 vs 当前声明」算：会话活着的轮次靠它，冷恢复时首条已重发全量。
		// 它依赖自 revision、提示词实例与声明；走到这里时这几项都已确认变化。
		var (toolsAdded, toolsRemoved) = CurrentToolDelta(head);
		var sections = SectionDelta(head, prompt);
		if (sections is null && toolsAdded is null && toolsRemoved is null)
		{
			return null;
		}

		return new SystemMessage
		{
			Content = MessageContent.Empty,
			Sections = sections,
			ToolsAdded = toolsAdded,
			ToolsRemoved = toolsRemoved,
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
		};
	}

	/// 章节的中段差量：基线是「冻结的 head 章节 + 历史补丁」，目标是「当前提示词的章节 + 本轮动态章节」。
	/// 正文带在 <see cref="SystemMessage.Content"/> 里的条目是完整提示词快照（压缩检查点），跳过。
	private Dictionary<string, string?>? SectionDelta(SystemMessage head, SystemMessage prompt)
	{
		Dictionary<string, string?>? committed = null;
		foreach (var system in _scanSystems)
		{
			if (system.Sections is not { Count: > 0 } patch)
			{
				continue;
			}

			committed ??= new Dictionary<string, string?>(StringComparer.Ordinal);
			foreach (var (name, value) in patch)
			{
				if (value is null)
				{
					committed.Remove(name);
				}
				else
				{
					committed[name] = value;
				}
			}
		}

		// 基线带上冻结 head 的章节：head 冻结之后，工具、模型、cwd 这些章节的变化也得说出去。
		var baseline = head.Sections is { Count: > 0 } initial
			? new Dictionary<string, string?>(initial, StringComparer.Ordinal)
			: new Dictionary<string, string?>(StringComparer.Ordinal);
		if (committed is { Count: > 0 })
		{
			foreach (var (name, value) in committed)
			{
				if (value is null)
				{
					baseline.Remove(name);
				}
				else
				{
					baseline[name] = value;
				}
			}
		}

		// 目标：当前提示词的章节，动态章节覆盖同名键。
		var target = prompt.Sections is { Count: > 0 } promptSections
			? new Dictionary<string, string?>(promptSections, StringComparer.Ordinal)
			: new Dictionary<string, string?>(StringComparer.Ordinal);
		if (CurrentDynamicSections() is { Count: > 0 } dynamic)
		{
			foreach (var (name, value) in dynamic)
			{
				target[name] = value;
			}
		}

		Dictionary<string, string?>? delta = null;
		foreach (var (name, text) in target)
		{
			if (!baseline.TryGetValue(name, out var previous) || !string.Equals(previous, text, StringComparison.Ordinal))
			{
				(delta ??= new Dictionary<string, string?>(StringComparer.Ordinal))[name] = text;
			}
		}

		foreach (var name in baseline.Keys)
		{
			if (!target.ContainsKey(name))
			{
				// null 是章节撤回的写法，provider 侧会把这一节整段去掉。
				(delta ??= new Dictionary<string, string?>(StringComparer.Ordinal))[name] = null;
			}
		}

		return delta;
	}

	/// 中段 system 发出去就落盘：内容没变就不再发，前缀缓存从它之后继续命中。
	/// 只真变化时写，会话文件的生长与「章节/工具真的改了」一致。
	/// <para>
	/// 压缩检查点的 system 是完整提示词（正文非空），<see cref="SectionDelta"/> 会跳过它，
	/// 所以中段 system 必须保持正文为空，否则压缩后会多出一批错误的「章节撤回」。
	/// </para>
	private void CommitDynamicSystemMessage()
	{
		if (_committingDynamicSystem)
		{
			return;
		}

		EnsureScan(Session.BuildProjectedMessages(), Session.BuildProjectedMessageIds());
		if (BuildDynamicSystemMessage(PromptHead(), CurrentPromptMessage) is not { } message)
		{
			return;
		}

		// 会话变更事件会把界面拉回投影；递归提交不需要，也要避免重入。
		_committingDynamicSystem = true;
		try
		{
			Session.AppendMessage(message);
		}
		finally
		{
			_committingDynamicSystem = false;
		}
	}

	/// 本轮要发的中段 system 章节：会话级变化章节与扩展改写的章节，后者覆盖前者。
	private Dictionary<string, string?>? CurrentDynamicSections()
	{
		if ((_dynamicSections is not { Count: > 0 }) && (_extensionSections is not { Count: > 0 }))
		{
			return null;
		}

		var merged = _dynamicSections is { Count: > 0 }
			? new Dictionary<string, string?>(_dynamicSections, StringComparer.Ordinal)
			: new Dictionary<string, string?>(StringComparer.Ordinal);
		if (_extensionSections is { Count: > 0 } extensions)
		{
			foreach (var pair in extensions)
			{
				merged[pair.Key] = pair.Value;
			}
		}

		return merged;
	}

	/// 章节的稳定签名，只用于缓存失效判断；长度前缀避免内容里的分隔符钞车。
	/// 当前声明与回放声明的差量。同名工具按重定义处理：只报新增，不报删除。
	private (IReadOnlyList<PiWeft.Ai.Tool>? Added, IReadOnlyList<PiWeft.Ai.ToolReference>? Removed) CurrentToolDelta(
		SystemMessage head)
	{
		if (head.ToolsAdded is not { Count: > 0 })
		{
			// 还没发出过请求：首条 system 自带全量声明，没有差量可发。
			return (null, null);
		}

		var declared = _promptDeclarations;
		var declaredByName = _promptDeclarationsByName;
		// 回放基线是 head 自己声明的那份，不取当前工具集：恢复会话时 head 来自历史，
		// 两份在两次运行的配置不同时并不相等，拿当前集回放会算错增删。
		var replayed = ReplayedTools(head);

		List<PiWeft.Ai.Tool>? added = null;
		for (var index = 0; index < declared.Count; index++)
		{
			var tool = declared[index];
			if (!replayed.TryGetValue(tool.Name, out var previous) || !previous.DeclaresSameInterface(tool))
			{
				(added ??= []).Add(tool);
			}
		}

		List<PiWeft.Ai.ToolReference>? removed = null;
		foreach (var (name, previous) in replayed)
		{
			// 改定义算删除再加：wire 上同名的新声明会取代旧的，但只有报了删除，
			// additions 模式才会把这条声明抬到请求级工具列表里。
			if (!declaredByName.TryGetValue(name, out var current) || !previous.DeclaresSameInterface(current))
			{
				(removed ??= []).Add(new PiWeft.Ai.ToolReference { Name = name });
			}
		}

		return (added, removed);
	}

	/// 回放过的声明。比对需要完整定义，不能只记名字：同名改 schema 的工具得重新声明。
	private Dictionary<string, PiWeft.Ai.Tool> ReplayedTools(SystemMessage head)
	{
		var revision = Session.Revision;
		if (_replayedToolsRevision == revision && ReferenceEquals(_replayedToolsPrompt, head))
		{
			return _replayedTools;
		}

		var order = new Dictionary<string, PiWeft.Ai.Tool>(StringComparer.Ordinal);
		ApplyToolDeclaration(head, order);
		foreach (var system in _scanSystems)
		{
			ApplyToolDeclaration(system, order);
		}

		_replayedTools = order;
		_replayedToolsRevision = revision;
		_replayedToolsPrompt = head;
		return _replayedTools;
	}

	/// 按 Transcript.GetTools 的语义合并一条 system 的工具声明：先删后加，重加的名字排到末尾。
	private static void ApplyToolDeclaration(SystemMessage system, Dictionary<string, PiWeft.Ai.Tool> order)
	{
		if (system.ToolsRemoved is { Count: > 0 } removed)
		{
			foreach (var reference in removed)
			{
				order.Remove(reference.Name);
			}
		}

		if (system.ToolsAdded is { Count: > 0 } added)
		{
			foreach (var tool in added)
			{
				order[tool.Name] = tool;
			}
		}
	}

	private static string DynamicSignature(Dictionary<string, string?>? sections)
	{
		if (sections is not { Count: > 0 })
		{
			return string.Empty;
		}

		var builder = new StringBuilder();
		foreach (var (name, value) in sections)
		{
			builder.Append(name).Append('\u0000');
			if (value is null)
			{
				builder.Append("-");
			}
			else
			{
				builder.Append(value.Length).Append('\u0000').Append(value);
			}

			builder.Append('\u0001');
		}

		return builder.ToString();
	}

	/// <summary>折叠层按当前模型的窗口取策略；窗口为 0 时按 200K 兜底。</summary>
	private FoldConfig CurrentFoldConfig()
	{
		var window = _agent?.Model.ContextWindow ?? 0;
		if (window <= 0)
		{
			window = 200_000;
		}

		var fold = EffectiveContextFold();
		var minPct = Clamp01(fold.MinContextLimitPct);
		var maxPct = Math.Max(minPct, Clamp01(fold.MaxContextLimitPct));
		var emergencyPct = Math.Max(maxPct, Clamp01(fold.EmergencyThresholdPct));
		var maxSummary = Math.Max(0, fold.MaxSummaryLength);
		var minSummary = Math.Min(Math.Max(0, fold.MinSummaryLength), maxSummary);
		var growthFloor = Math.Max(1, fold.GrowthFloor);
		return new FoldConfig
		{
			ModelContextLimit = window,
			TiersEnabled = fold.TiersEnabled,
			LeanPrompts = fold.LeanPrompts,
			Tier2Trigger = Math.Max(1, fold.Tier2Trigger),
			Tier3Trigger = Math.Max(1, fold.Tier3Trigger),
			Tier2GrowthMultiplier = Math.Max(0.1, FiniteOr(fold.Tier2GrowthMultiplier, 1.5)),
			PreserveRecentMessages = Math.Max(0, fold.PreserveRecentMessages),
			PreserveRecentTokens = Math.Max(0, fold.PreserveRecentTokens),
			MinCompressRangeChars = Math.Max(0, fold.MinCompressRange),
			MaxSummaryChars = maxSummary,
			MinSummaryChars = minSummary,
			GrowthFloor = growthFloor,
			GrowthCap = Math.Max(growthFloor, fold.GrowthCap),
			MinGrowthFloor = Math.Max(1, fold.MinGrowthFloor),
			GrowthRatio = Math.Max(0, FiniteOr(fold.GrowthRatio, 0.05)),
			MinGrowthRatio = Math.Max(0, FiniteOr(fold.MinGrowthRatio, 0.45)),
			MinContextLimitPct = minPct,
			MaxContextLimitPct = maxPct,
			EmergencyThresholdPct = emergencyPct,
			TruncateThreshold = Clamp01(fold.TruncateThreshold),
			PromotionThreshold = Math.Max(1, fold.PromotionThreshold),
			PreserveAnchorMessages = Math.Max(0, fold.PreserveAnchorMessages),
			PreserveAnchorTokens = Math.Max(0, fold.PreserveAnchorTokens),
			AuditConstraints = fold.AuditConstraints,
			CcrEnabled = fold.CcrEnabled,
			CcrMinToolTokens = Math.Max(1, fold.CcrMinToolTokens),
			CcrMaxHeadChars = Math.Max(0, fold.CcrMaxHeadChars),
			DeterministicFoldEnabled = fold.DeterministicFoldEnabled,
			DeterministicFoldMinToolTokens = Math.Max(1, fold.DeterministicFoldMinToolTokens),
			ProtectedTools = fold.ProtectedTools,
			ProtectedLatestTools = fold.ProtectedLatestTools,
			NeverPreserveRecentTools = fold.NeverPreserveRecentTools,
			PreserveRecentTools = fold.PreserveRecentTools,
		};
	}

	private string BuildFoldHandoffExtras()
	{
		var lines = new List<string>();
		if (WorkingDirectory is { Length: > 0 } directory)
		{
			lines.Add("- Working directory: `" + directory + "`");
		}

		if (Session.SessionFile is { Length: > 0 } sessionFile)
		{
			lines.Add("- Session file: `" + sessionFile + "`");
		}

		lines.Add("- Model: " + Model.Provider + "/" + Model.Id);
		var goal = Goal;
		if (goal.Enabled || goal.Objective.Length > 0)
		{
			lines.Add("- Goal: [" + goal.Phase + "] " + goal.Objective);
			if (goal.BlockReason is { Length: > 0 } block)
			{
				lines.Add("- Goal block: " + block);
			}
		}

		var plan = ActivePlanSteps;
		if (plan.Count > 0)
		{
			lines.Add("- Plan:");
			foreach (var step in plan)
			{
				lines.Add("  - [" + (step.Completed ? "x" : " ") + "] " + step.Step + ". " + step.Text);
			}
		}

		var todos = CurrentTodo().ActivePlan?.Items ?? [];
		if (todos.Count > 0)
		{
			lines.Add("- Todos:");
			foreach (var todo in todos)
			{
				lines.Add("  - #" + todo.Id + " [" + todo.Status + "] " + todo.Text);
			}
		}

		var runs = Subagents?.Runs ?? [];
		if (runs.Count > 0)
		{
			lines.Add("- Subagents:");
			var start = Math.Max(0, runs.Count - 8);
			for (var index = start; index < runs.Count; index++)
			{
				var run = runs[index];
				lines.Add("  - " + run.Name + " (" + run.Agent + ") [" + run.State + "] " + run.Label);
			}
		}

		if (lines.Count == 0)
		{
			return string.Empty;
		}

		lines.Insert(0, "## Session progress");
		return string.Join('\n', lines);
	}

	private ContextFoldSettings EffectiveContextFold() =>
		Settings.ContextFold.ForModel(_agent?.Model ?? _systemPromptSections.Model);

	private List<BuiltinTool> BuildContextFoldTools()
	{
		if (_contextFold is null)
		{
			return [];
		}

		var fold = EffectiveContextFold();
		return [.. ContextFoldTools.Create(
			() => _contextFold,
			() => WorkingDirectory,
			() => PlanModeEnabled,
			fold.BlockOpsEnabled,
			fold.LeanPrompts,
			fold.CcrEnabled,
			fold.DeterministicFoldEnabled,
			BuildFoldHandoffExtras)];
	}

	private void ReplaceContextFoldTools()
	{
		if (_contextFold is null)
		{
			return;
		}

		var fresh = BuildContextFoldTools();
		_fullTools = [.. _fullTools.Where(static tool => !IsContextFoldTool(tool.Tool.Name)), .. fresh];
		// /reload 会从 _builtinTools 重建工具表；这里不同步的话模型切换后的折叠工具会被旧配置盖回去。
		_builtinTools = [.. _builtinTools.Where(static tool => !IsContextFoldTool(tool.Tool.Name)), .. fresh];
		_toolSearchIndex = null;
	}

	private static double Clamp01(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);

	private static double FiniteOr(double value, double fallback) => double.IsFinite(value) ? value : fallback;

	/// <summary>外部代理的两种可靠痕迹：baseUrl 里的 <c>/bili/</c> 前缀，或代理注入的环境变量。</summary>
	private static bool UsesExternalBillionContextProxy(Model model) =>
		model.BaseUrl.Contains("/bili/", StringComparison.OrdinalIgnoreCase) ||
		!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BILLION_CONTEXT_PROXY"));

	private static bool IsContextFoldTool(string name) =>
		name is ContextFoldTools.Compress or ContextFoldTools.Decompress or
			ContextFoldTools.SearchContext or ContextFoldTools.Status or
			ContextFoldTools.RetireBlock or ContextFoldTools.RestoreBlock or ContextFoldTools.RewriteBlock or
			ContextFoldTools.PinMessage or ContextFoldTools.UnpinMessage or ContextFoldTools.Observe or
			ContextFoldTools.Unobserve or ContextFoldTools.Hide or ContextFoldTools.Unhide or
			ContextFoldTools.Handoff or ContextFoldTools.Retrieve;

	/// 替换生效的工具集，例如 MCP 服务器宣告 <c>tools/list_changed</c> 之后。系统提示词会
	/// 用新的工具声明重建，未变动的工具沿用已有的措辞。
	/// <summary>更新仍在连接的 codemode 命名空间：系统提示的 codemode 章节与脚本的等待都用这一份。</summary>
	public void SetPendingCodemodeNamespaces(IReadOnlyList<CodeModeNamespace> namespaces)
	{
		_pendingCodemodeNamespaces = [.. namespaces];
		if (_agent is not null)
		{
			RefreshSystemPrompt();
		}
	}

	public void SetTools(IReadOnlyList<AgentTool> tools)
	{
		// builtin:codemode 停用后，MCP 工具刷新也不能把 codemode 带回来。
		if (!Settings.IsBuiltinExtensionEnabled(ExtensionRules.CodemodeBuiltin))
		{
			tools = [.. tools.Where(static tool => !string.Equals(tool.Name, CodeModeToolFactory.Name, StringComparison.Ordinal))];
		}

		// 没有宿主的会话不保留关联会话工具（工具列表刷新后重新塞回来的也要去掉）。
		if (Linked is null)
		{
			tools = [.. tools.Where(static tool => !LinkedSessionsTool.IsName(tool.Name))];
		}
		else
		{
			tools = [.. tools, .. LinkedSessionsTool.Names
				.Where(name => tools.All(tool => !string.Equals(tool.Name, name, StringComparison.Ordinal)))
				.Select(name => LinkedSessionsTool.Bind(name, () => this).Tool)];
		}

		// 副本工具跟宿主能力走；子代理会话没有这个入口。
		if (WorktreeHost is not null && _subagentParent is null)
		{
			tools = [.. tools, .. WorktreeTools.Create(this)
				.Select(static tool => tool.Tool)
				.Where(tool => tools.All(existing => !string.Equals(existing.Name, tool.Name, StringComparison.Ordinal)))];
		}
		else
		{
			tools = [.. tools.Where(static tool => !WorktreeTools.IsName(tool.Name))];
		}

		// 有 exposure: codemode 的工具时自动补上 codemode（pi 的 autoEnableCodemode 行为）。
		if (Settings.IsBuiltinExtensionEnabled(ExtensionRules.CodemodeBuiltin)
			&& Settings.Codemode.AutoEnable
			&& tools.Any(static tool => string.Equals(tool.Exposure, ToolExposure.Codemode, StringComparison.Ordinal))
			&& tools.All(static tool => !string.Equals(tool.Name, CodeModeToolFactory.Name, StringComparison.Ordinal)))
		{
			tools = [.. tools, CodeModeToolFactory.CreatePlaceholder().Tool];
		}

		// builtin:tool-search 停用时，刷新工具集也不能把它带回来。
		if (_toolSearch is null)
		{
			tools = [.. tools.Where(static tool => !string.Equals(tool.Name, ToolSearchToolFactory.Name, StringComparison.Ordinal))];
			_autoAddedToolSearch = false;
		}
		else
		{
			var hasDeferred = false;
			var hasToolSearch = false;
			for (var index = 0; index < tools.Count; index++)
			{
				var tool = tools[index];
				if (string.Equals(tool.Name, ToolSearchToolFactory.Name, StringComparison.Ordinal)) hasToolSearch = true;
				if (string.Equals(tool.Exposure, ToolExposure.Deferred, StringComparison.Ordinal)) hasDeferred = true;
				if (hasDeferred && hasToolSearch) break;
			}

			if (!_toolSearchExplicitlyDisabled && hasDeferred && !hasToolSearch)
			{
				// MCP 的 deferred 工具需要 tool_search 才能被发现（pi 的 MCP 扩展会自动激活它）。
				List<AgentTool> expanded = [with(capacity: tools.Count + 1), .. tools, _toolSearch.Value];
				tools = expanded;
				_autoAddedToolSearch = true;
			}
			else if (hasToolSearch && !hasDeferred && _autoAddedToolSearch)
			{
				// deferred 工具消失（例如 MCP 断开）后，摘掉之前自动补的 tool_search。
				List<AgentTool> trimmed = [with(capacity: tools.Count - 1)];
				for (var index = 0; index < tools.Count; index++)
				{
					var tool = tools[index];
					if (!string.Equals(tool.Name, ToolSearchToolFactory.Name, StringComparison.Ordinal)) trimmed.Add(tool);
				}

				tools = trimmed;
				_autoAddedToolSearch = false;
			}
			else if (!hasToolSearch)
			{
				_autoAddedToolSearch = false;
			}
		}

		// 折叠工具不进调用方的工具列表，MCP 刷新后要补回来；停用时则剔除。先全部剔除再按当前设置重建，
		// 这样运行中关闭块操作也不会留下旧工具。
		tools = [.. tools.Where(static tool => !IsContextFoldTool(tool.Name))];
		if (_contextFold is not null)
		{
			tools = [.. tools, .. BuildContextFoldTools().Select(static tool => tool.Tool)];
		}

		// 同样把占位 todo 工具换成绑定到本会话的版本，保持提示词与执行一致。
		var bound = new List<AgentTool>(tools.Count);
		foreach (var tool in tools)
		{
			bound.Add(tool.Name switch
			{
				TodoToolFactory.Name => TodoToolFactory.Create(() => Session, PublishTodoWidget).Tool,
				AskQuestionToolFactory.Name => AskQuestionToolFactory.Create(() => this).Tool,
				PlanSubmitTool.Name => PlanSubmitTool.Create(() => this).Tool,
				LinkedSessionsTool.StartName or LinkedSessionsTool.SendName or LinkedSessionsTool.ListName =>
					LinkedSessionsTool.Bind(tool.Name, () => this).Tool,
				ToolSearchToolFactory.Name when _toolSearch is { } lazy => lazy.Value,
				_ => tool,
			});
		}

		var known = new Dictionary<string, BuiltinTool>(StringComparer.Ordinal);
		foreach (var tool in _fullTools)
		{
			known[tool.Tool.Name] = tool;
		}

		var rebuilt = new List<BuiltinTool>(bound.Count);
		foreach (var tool in bound)
		{
			switch (tool.Name)
			{
				case TodoToolFactory.Name:
					rebuilt.Add(TodoToolFactory.Create(() => Session, PublishTodoWidget));
					continue;
				case AskQuestionToolFactory.Name:
					rebuilt.Add(AskQuestionToolFactory.Create(() => this));
					continue;
				case PlanSubmitTool.Name:
					rebuilt.Add(PlanSubmitTool.Create(() => this));
					continue;
				case LinkedSessionsTool.StartName:
				case LinkedSessionsTool.SendName:
				case LinkedSessionsTool.ListName:
					rebuilt.Add(LinkedSessionsTool.Bind(tool.Name, () => this));
					continue;
				case CodeModeToolFactory.Name:
					// 工具集变化后 codemode 的描述也要重新列出可调用工具。
					rebuilt.Add(CreateCodeModeTool());
					continue;
				case "bash":
					// 工具集被 MCP 刷新重建时，bash 也要重新绑定会话上下文（PI_* 注入）。
					rebuilt.Add(known.TryGetValue(tool.Name, out var bashDescribed)
						? bashDescribed with { Tool = PiWeft.CodingAgent.Tools.BashTool.Create(WorkingDirectory, BashEnvironment) }
						: new BuiltinTool(tool, tool.Description, []));
					continue;
				case "powershell":
					rebuilt.Add(known.TryGetValue(tool.Name, out var powershellDescribed)
						? powershellDescribed with { Tool = PowerShellTool.Create(WorkingDirectory, BashEnvironment) }
						: new BuiltinTool(tool, tool.Description, []));
					continue;
				case "read":
					rebuilt.Add(known.TryGetValue(tool.Name, out var readDescribed)
						? readDescribed with { Tool = FileTools.Read(WorkingDirectory, () => _agent?.Model, () => Settings.Images.AutoResize, _fileReadState) }
						: new BuiltinTool(tool, tool.Description, []));
					continue;
				// edit/write 与 read 共用会话的读记录：MCP 刷新重建工具集时也要重新绑定。
				case "edit":
					rebuilt.Add(known.TryGetValue(tool.Name, out var editDescribed)
						? editDescribed with { Tool = FileTools.Edit(WorkingDirectory, _fileReadState) }
						: new BuiltinTool(tool, tool.Description, []));
					continue;
				case "write":
					rebuilt.Add(known.TryGetValue(tool.Name, out var writeDescribed)
						? writeDescribed with { Tool = FileTools.Write(WorkingDirectory, _fileReadState) }
						: new BuiltinTool(tool, tool.Description, []));
					continue;
				case "grep":
					rebuilt.Add(known.TryGetValue(tool.Name, out var grepDescribed)
						? grepDescribed with { Tool = SearchTools.Grep(WorkingDirectory) }
						: new BuiltinTool(tool, tool.Description, []));
					continue;
				case "find":
					rebuilt.Add(known.TryGetValue(tool.Name, out var findDescribed)
						? findDescribed with { Tool = SearchTools.Find(WorkingDirectory) }
						: new BuiltinTool(tool, tool.Description, []));
					continue;
				case "ls":
					rebuilt.Add(known.TryGetValue(tool.Name, out var lsDescribed)
						? lsDescribed with { Tool = SearchTools.Ls(WorkingDirectory) }
						: new BuiltinTool(tool, tool.Description, []));
					continue;
				case ToolSearchToolFactory.Name:
					rebuilt.Add(known.TryGetValue(tool.Name, out var searchDescribed)
						? searchDescribed with { Tool = tool }
						: new BuiltinTool(tool, ToolSearchToolFactory.Snippet, []));
					continue;
			}

			rebuilt.Add(known.TryGetValue(tool.Name, out var described)
				? described with { Tool = tool }
				: new BuiltinTool(tool, tool.Description, []));
		}

		_fullTools = rebuilt;
		_toolSearchIndex = null;
		ApplyTools();
	}

	private void PublishTodoWidget(TodoState state)
	{
		if (UiHost is not { HasUi: true, SupportsPiDeckWidgets: true } host)
		{
			return;
		}

		if (state.ActivePlan is not { } plan)
		{
			if (_todoWidgetPublished)
			{
				host.SetWidget(new UiWidgetRequest(PiDeckProtocol.TodoWidgetKey, null, null));
				_todoWidgetPublished = false;
			}

			return;
		}

		_todoWidgetPublished = true;
		host.SetWidget(new UiWidgetRequest(PiDeckProtocol.TodoWidgetKey, TodoToolFactory.WidgetLines(plan, Session.LeafId), null));
	}

	/// 压缩/分支摘要会冲掉历史里的计划视图；只在需要时补一条不可见 custom message，
	/// 与 PiDeck 的 pi-deck-todo-brief 行为一致。补注后再次压缩前不会重复添加。
	private void AppendTodoBriefAfterCompaction()
	{
		var state = CurrentTodo();
		if (state.ActivePlan is not { } plan || !TodoToolFactory.NeedsBriefAfterCompaction(Session))
		{
			return;
		}

		// PiDeck 同时写一条私有 marker 和一条 display:false 的 custom message；前者供
		// 下一次压缩判定可见性，后者才进入模型上下文。
		Session.AppendCustom(TodoToolFactory.BriefEntryType, new JsonObject { ["reason"] = "post-compaction" });
		Session.AppendCustomMessage(
			TodoToolFactory.BriefEntryType,
			MessageContent.FromText(TodoToolFactory.BriefText(plan)),
			display: false);
		PublishTodoWidget(state);
	}

	private Tools.BashSessionEnvironment? BashEnvironment() => new()
	{
		SessionId = Session.SessionId,
		SessionFile = Session.SessionFile,
		Provider = _agent.Model.Provider,
		ModelId = _agent.Model.Id,
		ThinkingLevel = _agent.ThinkingLevel,
		ShellPath = Settings.ShellPath,
		CommandPrefix = Settings.ShellCommandPrefix,
		KillContainerOnExit = Settings.ShellKillContainerOnExit,
	};

	private ValueTask PersistAsync(AgentEvent @event)
	{
		if (@event is not MessageEndEvent messageEnd)
		{
			return ValueTask.CompletedTask;
		}

		switch (messageEnd.Message)
		{
			// 提示词不进库：它是运行时构造的。中段 system 是例外，由 CommitDynamicSystemMessage 在请求前写，
			// 而且只在章节/工具真的变化时写；这里拦住的是代理自己产出的 system。
			case AssistantMessage or UserMessage or ToolResultMessage:
				if (!string.Equals(PersistedThinkingLevel(), _agent.ThinkingLevel, StringComparison.Ordinal))
				{
					Session.AppendThinkingLevelChange(_agent.ThinkingLevel);
					_persistedThinkingLevel = _agent.ThinkingLevel;
				}

				Session.AppendMessage(messageEnd.Message is AssistantMessage assistant
					? FoldText.StripTags(assistant)
					: messageEnd.Message);
				break;
		}

		return ValueTask.CompletedTask;
	}

	private bool _persistedThinkingLevelLoaded;

	private string? _persistedThinkingLevel;

	/// 会话文件里最近一次写入的 thinking level。只在第一次需要时重建分支上下文（O(n)），
	/// 之后随写入同步更新，否则每条消息结束都要遍历一遍分支。
	private string? PersistedThinkingLevel()
	{
		if (!_persistedThinkingLevelLoaded)
		{
			_persistedThinkingLevelLoaded = true;

			// 没有记录时分支返回占位的 off，不能当成用户显式选择；用当前默认值避免首条消息多写一条变化。
			var context = Session.BuildSessionContext();
			_persistedThinkingLevel = context.ThinkingLevelRecorded
				? context.ThinkingLevel
				: DefaultThinkingLevel(_agent.Model);
		}

		return _persistedThinkingLevel;
	}

	private string DefaultThinkingLevel(Model model) =>
		Settings.ModelThinkingLevels.GetValueOrDefault($"{model.Provider}/{model.Id}")
		?? Settings.DefaultThinkingLevel
		?? ThinkingLevels.Medium;

	private sealed class PromptedIds(IReadOnlyList<string?> projected, bool tail = false) : IReadOnlyList<string?>
	{
		public int Count => projected.Count + 1 + (tail ? 1 : 0);

		public string? this[int index] => index == 0 || (tail && index == projected.Count + 1) ? null : projected[index - 1];

		public IEnumerator<string?> GetEnumerator()
		{
			yield return null;
			foreach (var id in projected)
			{
				yield return id;
			}

			if (tail)
			{
				yield return null;
			}
		}

		System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
	}

	private sealed class PromptedMessages(Message prompt, IReadOnlyList<Message> projected, Message? tail = null) : IReadOnlyList<Message>
	{
		public int Count => projected.Count + 1 + (tail is null ? 0 : 1);

		public Message this[int index] => index == 0
			? prompt
			: tail is not null && index == projected.Count + 1
				? tail
				: projected[index - 1];

		public IEnumerator<Message> GetEnumerator()
		{
			yield return prompt;
			foreach (var message in projected)
			{
				yield return message;
			}

			if (tail is not null)
			{
				yield return tail;
			}
		}

		System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
	}

	private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
