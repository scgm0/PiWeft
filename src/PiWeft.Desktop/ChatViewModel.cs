using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Compatibility;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Subagents;
using PiWeft.CodingAgent.Tools;

using PiWeft.Ai.Json;
using PiWeft.Cli;
using ZLogger;
namespace PiWeft.Desktop;

public enum ChatRole
{
	User,

	Assistant,

	Tool,

	Error,

	Process,

	/// 一轮开始时的事件收据（目前只有「已请求继续生成」），不占用户气泡也不进过程组。
	Notice,

	/// 外部注入的一轮起因：子代理回报、关联会话消息。它是模型看到的 user 消息，
	/// 但不是用户写的，所以不用用户气泡（否则「撤回」会把机器文本当草稿放回输入框）。
	Report,

	/// 模式状态（目标结束、计划执行/完成）：独立一行，不折进过程组，也不进用户气泡。
	System,
}

/// 轮次边界：用户消息与继续生成收据。过程组与尾投都按这两个角色切。
/// 注入的回报不是边界行：它折进下一轮的执行过程组里（见 ExecutionProcess.ProjectRange）。
public static class ChatRoles
{
	public static bool IsTurnBoundary(this ChatRole role) =>
		role is ChatRole.User or ChatRole.Notice;
}

/// 会话里的一张图。字节可用时直接持有字节：base64 只在预览复制、导出这类冷路径上生成。
public sealed record ChatImage
{
	private readonly string? _data;

	public ChatImage(string data, string mimeType)
	{
		_data = data;
		MimeType = mimeType;
	}

	private ChatImage(ImageContent origin)
	{
		Origin = origin;
		MimeType = origin.MimeType;
	}

	/// base64 载荷。字节表示时每次访问重新编码，不把第二份表示常驻下来。
	public string Data => _data ?? Origin?.Data ?? string.Empty;

	public string MimeType { get; init; }

	/// 会话里对应的块。同一张图在不同投影里换 <see cref="ChatImage"/> 实例时，
	/// 解码缓存仍按这个稳定对象命中。
	internal ImageContent? Origin { get; init; }

	internal bool TryGetBytes(out byte[] bytes)
	{
		if (!string.IsNullOrEmpty(_data))
		{
			try
			{
				bytes = Base64.DecodeFromChars(_data.AsSpan());
				return true;
			}
			catch (FormatException)
			{
				bytes = [];
				return false;
			}
		}

		if (Origin is { } origin)
		{
			return origin.TryGetByteArray(out bytes);
		}

		bytes = [];
		return true;
	}

	/// 从会话块建快照：只保留 Origin，不复制 base64。
	/// 追加写盘后原块会被改成按需读取，界面若另存一份字符串就释放不掉。
	internal static ChatImage From(ImageContent image) => new(image);

	/// 回到会话块；没有本地副本时直接复用 Origin，避免再复制一份载荷。
	internal ImageContent ToContent() =>
		_data is null && Origin is { } origin
			? origin
			: new ImageContent { Data = Data, MimeType = MimeType };
}

/// 一次思考段的独立起止（Unix 毫秒）。只在当前进程的流式事件里可得：
/// pi 的会话文件只保存 assistant 的请求起点与整条回复耗时，不落盘思考段起止。
internal readonly record struct ChatThinkingTiming(long StartedAt, long EndedAt);

public sealed record ChatEntry
{
	private string? _text;
	private string? _thinking;

	public required ChatRole Role { get; init; }

	/// 正文。流式行由 <see cref="StreamedText"/> 提供，已落盘的工具结果由 <see cref="Deferred"/> 提供，
	/// 这里只在复制/导出这类冷路径上整篇物化；逐帧渲染走 <see cref="BodyText"/>，不会产生整篇字符串拷贝。
	public required string Text
	{
		get => _text ?? StreamedText?.Materialize() ?? Deferred?.Materialize() ?? string.Empty;
		init
		{
			_text = string.IsNullOrEmpty(value) ? null : value;
			// 显式给了正文就不再使用流式/延迟来源：投影用 with { Text = … } 抹掉正文时必须真的抹掉。
			StreamedText = null;
			Deferred = null;
		}
	}

	/// 已落盘工具结果的正文来源。初始化顺序必须在 <see cref="Text"/> 之后：那个 init 会把它清空。
	internal DeferredText? Deferred { get; init; }

	public StreamedText? StreamedText { get; init; }

	/// 这一轮用的模型（<c>provider/id</c>）。落盘的助手消息带着它，历史里切过模型也看得出来。
	public string? ModelLabel { get; init; }

	/// 本轮自动重试的次数；0 表示没有重试。只挂在最终错误行上。
	public int RetryAttempts { get; init; }

	/// 每次重试前的错误原因（按发生顺序），供错误行展开。
	public IReadOnlyList<string>? RetryErrors { get; init; }

	public int TextLength => _text is not null ? _text.Length : StreamedText?.Length ?? Deferred?.Length ?? 0;

	/// 搜索用的子串判定：不走 <see cref="Text"/>，免得为一行命中把整篇工具输出物化出来。
	internal bool ContainsText(string value, StringComparison comparison)
	{
		if (value.Length == 0) return true;
		if (value.Length > TextLength) return false;
		if (_text is { } text) return text.Contains(value, comparison);
		if (StreamedText is { } streamed) return streamed.Contains(value, comparison);
		return Deferred?.Contains(value, comparison) ?? false;
	}

	/// <summary>搜索用的思考文本判定：流式/延迟思考不物化整篇。</summary>
	internal bool ContainsThinking(string value, StringComparison comparison)
	{
		if (value.Length == 0) return true;
		if (value.Length > ThinkingLength) return false;
		if (_thinking is { } text) return text.Contains(value, comparison);
		if (DeferredThinking is { } deferred) return deferred.Contains(value, comparison);
		return StreamedThinking?.Contains(value, comparison) ?? false;
	}

	/// 正文前 <paramref name="maxCharacters"/> 个字符。表头摘要、单行预览用它：不必为一行字把几十 KB 解出来。
	internal string TextPrefix(int maxCharacters)
	{
		if (maxCharacters <= 0 || TextLength == 0)
		{
			return string.Empty;
		}

		if (_text is not null)
		{
			return _text.Length <= maxCharacters ? _text : _text[..maxCharacters];
		}

		return StreamedText is { } live
			? live.Slice(0, maxCharacters)
			: Deferred?.Prefix(maxCharacters) ?? string.Empty;
	}

	internal StreamText BodyText => _text is not null
		? new StreamText(_text)
		: StreamedText is { } live ? new StreamText(live) : Deferred is { } deferred ? new StreamText(deferred) : StreamText.Empty;

	public string Thinking
	{
		get => _thinking ?? StreamedThinking?.Materialize() ?? DeferredThinking?.Materialize() ?? string.Empty;
		init
		{
			_thinking = string.IsNullOrEmpty(value) ? null : value;
			StreamedThinking = null;
			DeferredThinking = null;
		}
	}

	/// 已落盘思考正文的来源。初始化顺序必须在 <see cref="Thinking"/> 之后：那个 init 会把它清空。
	internal DeferredText? DeferredThinking { get; init; }

	public StreamedText? StreamedThinking { get; init; }

	public int ThinkingLength => _thinking is not null ? _thinking.Length : StreamedThinking?.Length ?? DeferredThinking?.Length ?? 0;

	internal StreamText ThinkingSource => _thinking is not null
		? new StreamText(_thinking)
		: StreamedThinking is { } live ? new StreamText(live)
		: DeferredThinking is { } deferred ? new StreamText(deferred) : StreamText.Empty;

	public bool IsThinking { get; init; }

	public long? ThinkingStartedAt { get; init; }

	public long? ThinkingEndedAt { get; init; }

	public long? ThinkingDurationMs => ThinkingStartedAt is { } startedAt && ThinkingEndedAt is { } endedAt && endedAt >= startedAt
		? endedAt - startedAt
		: null;

	public string? ToolName { get; init; }

	public string? ToolCallId { get; init; }

	public string? ToolArguments { get; init; }

	public IReadOnlyList<ChatEntry> ProcessEntries { get; init; } = [];

	public bool IsError { get; init; }

	public bool IsStopped { get; init; }

	public double? DurationMs { get; init; }

	public long? ToolStartedAt { get; init; }

	public string? EntryId { get; init; }

	/// 回报行的来源标题（「子代理回报「scout-1」」）；其它角色不用。
	public string? Label { get; init; }

	public IReadOnlyList<ChatImage> Images { get; init; } = [];

	public long Timestamp { get; init; }

	public bool Compact { get; init; }

	public string? Patch { get; init; }

	/// 工具结果附带的 details（ask_question 的题目与答案等），结果正文里的 id 要靠它配回题干。
	public JsonNode? ToolDetails { get; init; }

	/// 本轮（自上一条用户消息以来）成功修改过的文件，用于回答下方的修改汇总。
	/// 只在助手正文行有意义。
	public IReadOnlyList<ChatFileChange> ChangedFiles { get; init; } = [];

	/// 供应商报告的丢弃思考块提示（只在 <c>notices.reasoningDrops</c> 开启时填充）。
	public string? DiagnosticNotice { get; init; }

	/// 最后一次请求的缓存未命中提示（只在 <c>notices.cacheMisses</c> 开启时填充，只挂在最后一条助手行）。
	public string? CacheMissNotice { get; init; }

	public bool IsStreaming { get; init; }

	internal bool SameText(ChatEntry other)
	{
		if (ReferenceEquals(this, other)) return true;
		if (_text is not null || other._text is not null) return string.Equals(_text, other._text, StringComparison.Ordinal);
		if (StreamedText is not null || other.StreamedText is not null)
			return StreamedText is { } mine ? mine.SameSnapshot(other.StreamedText) : false;
		// 延迟正文不可变：同一批内容块的来源就算同一段正文，不为了比较把它拼出来。
		return Deferred is { } deferred ? deferred.SameAs(other.Deferred) : other.Deferred is null;
	}

	internal bool SameThinking(ChatEntry other)
	{
		if (ReferenceEquals(this, other)) return true;
		if (_thinking is not null || other._thinking is not null) return string.Equals(_thinking, other._thinking, StringComparison.Ordinal);
		if (StreamedThinking is not null || other.StreamedThinking is not null)
			return StreamedThinking is { } mine ? mine.SameSnapshot(other.StreamedThinking) : false;
		return DeferredThinking is { } deferred ? deferred.SameAs(other.DeferredThinking) : other.DeferredThinking is null;
	}
}

/// 一次自动重试的退避窗口。倒计时终点是 <see cref="RetryAtUnixMs"/>；窗口里界面报
/// 「N 秒后重试」，窗口结束后报「正在自动重试 n/m」。重试的回复一开始出字就交回
/// 实时阶段：否则重试成功后整轮都挂着「正在自动重试」。
public sealed record ChatRetryStatus(
	int Attempt,
	int MaxAttempts,
	int DelayMs,
	long StartedAtUnixMs,
	string ErrorMessage,
	bool Running)
{
	public long RetryAtUnixMs => DelayMs > 0 ? StartedAtUnixMs + DelayMs : 0;
}

/// 一条还没被模型消费的排队消息（PiDeck 的排队行）。用户运行中再发一条时，
/// 它先待在 steering 或 follow-up 队列里；界面靠这张快照把它列出来、撤回或丢弃。
/// <param name="Message">原始消息，撤回时按引用匹配。</param>
/// <param name="Text">预览文本（只取正文，不含图片数据）。</param>
/// <param name="ImageCount">随行的图片张数。</param>
/// <param name="Steer">true 表示下一次模型调用前插入当前回合，false 表示排队到下一轮。</param>
public sealed record ChatQueuedMessage(Message Message, string Text, int ImageCount, bool Steer)
{
	/// 排队的是用户写的消息。注入的回报不能「撤回」：那会把机器文本当成草稿塞回输入框。
	public bool IsUserAuthored => Message is not UserMessage { CustomType: not null };
}

public sealed record ChatRetryNotice(bool Success, int Attempt, int MaxAttempts, string? FinalError);

/// 把 <see cref="CodingAgentSession"/> 转成聊天视图要渲染的行，外加底部状态栏的一行文字。
/// 这里不依赖任何 UI 框架，可以无窗口运行，因此映射逻辑都能被单元测试覆盖；窗口只订阅
/// <see cref="Changed"/> 并在 UI 线程重绘。
/// 聊天记录由会话的投影消息推导，不逐事件累加：压缩、上下文编辑和分支切换都已由会话处理，
/// 视图不会偏离模型看到的内容。只有尚未落盘的流式文本走增量。
public sealed class ChatViewModel : IDisposable
{
	private readonly Lock _gate = new();
	private readonly List<ChatEntry> _entries = [];
	private IReadOnlyList<ChatEntry> _committedRows = [];
	private IReadOnlyList<ChatEntry>? _rowsSnapshot;
	private SessionManager? _builtSession;
	private long _builtRevision = -1;
	private IReadOnlyList<Message>? _rebuiltMessages;
	private int _rebuiltLastUserIndex = -1;
	private int _stableEntryCount;
	private Dictionary<Message, string>? _entryIds;
	private IReadOnlyList<SessionEntry>? _entryIdsBranch;
	private readonly List<ToolEntry> _tools = [];
	private IDisposable? _subscription;
	private CodingAgentSession? _session;
	// 追加式缓冲：片段不可变、快照共享，UI 线程读旧快照时不会碰到被下一轮清空的缓冲。
	private readonly StreamingBuffer _streamingText = new();
	private readonly StreamingBuffer _streamingThinking = new();
	// 回合代号在 ResetStreaming 时推进。只有同回合、同来源的快照才谈得上纯追加，
	// 否则下一回合会拿新长度去套上一回合的前缀。
	private int _streamingGeneration;
	private long _streamingTimestamp;
	private long _streamingThinkingStartedAt;
	private long _streamingThinkingEndedAt;
	private readonly ConcurrentDictionary<long, ChatThinkingTiming> _thinkingTimings = new();
	// 回合重建会反复回放本轮写工具：补丁解析与 write 的整篇合成对同一工具结果是确定的。
	// 按结果实例缓存，避免流式期每个事件都重扫同一份补丁。弱键：分支切换或压缩丢掉的消息
	// 不该被缓存按住（结果里还带着工具输出）。
	private readonly ConditionalWeakTable<ToolResultMessage, FileChangeInfo> _fileChanges = new();
	// 本轮改动只挂在最后一条助手行（轮末 chip）。中间行各带一份累计补丁，
	// 一轮几十行就是几十份；这里记住当前主人，新助手行接手时把上一行的置空。
	private int _turnChangeOwner = -1;
	private long _thinkingTimingsRevision;
	private bool _isThinking;
	private bool _isStreaming;
	private bool _isCompacting;
	private string? _error;
	private long _runStarted;
	// 进入过 AgentStart 的轮次数。发送收口用它判断这一轮有没有被会话接受：
	// 未接受就失败/中断时草稿还没交给模型，输入要能放回输入框。
	private long _agentStartCount;
	// 最近一次 RunAsync 是否进入过 AgentStart：区分「输入被会话接受」与「启动前就失败」。
	// 每次 run 独立记，避免等待检查点期间别的后台轮次推进全局次数。
	private bool _lastRunAccepted;
	// 自动重试的实时状态与收口提示：重试退避没有消息事件，界面靠这两个字段显示「正在重试」。
	// 状态覆盖退避窗口和重试请求的等待期；重试的回复一出字就交给实时阶段。
	private ChatRetryStatus? _retry;
	// 重试的回复一出字重试状态就没了，收口提示仍要报「共重试 n/m 次」，上限单独留着。
	private int _retryMaxAttempts;
	private ChatRetryNotice? _retryNotice;

	/// 本轮自动重试的历次失败原因。最终失败时挂到错误行上；用户发新消息时清空。
	private readonly List<string> _retryErrors = [];
	private bool _aborting;
	// 未投递给模型的排队消息（steer + follow-up），顺序与队列一致。
	private ChatQueuedMessage[] _queued = [];

	public event Action? Changed;

	public CodingAgentSession? Session
	{
		get
		{
			lock (_gate)
			{
				return _session;
			}
		}
	}

	public bool IsStreaming
	{
		get
		{
			lock (_gate)
			{
				return _isStreaming;
			}
		}
	}

	/// 当前进程已经观测到的思考段起止，按 assistant 请求时间戳索引。轨迹页用它给已落盘的
	/// 思考行补独立耗时；新进程重新打开历史会话时表为空，回退到发生时刻（不伪造耗时）。
	internal IReadOnlyDictionary<long, ChatThinkingTiming> ThinkingTimings => _thinkingTimings;

	internal long ThinkingTimingsRevision => Volatile.Read(ref _thinkingTimingsRevision);

	/// 本回合开始的单调时间戳（<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> 口径），
	/// 在 <c>AgentStart</c> 上刷新；0 表示这一轮还没起过。等待期要回答「已经让读者等多久了」，
	/// 只能用一个不受系统时钟调改影响的起点。
	internal long TurnStarted
	{
		get
		{
			lock (_gate)
			{
				return _runStarted;
			}
		}
	}

	/// 当前会话进入 AgentStart 的累计次数。
	internal long AgentStartCount
	{
		get
		{
			lock (_gate)
			{
				return _agentStartCount;
			}
		}
	}

	/// 最近一次 <see cref="RunAsync"/> 是否真的进过 AgentStart。
	internal bool LastRunAccepted
	{
		get
		{
			lock (_gate)
			{
				return _lastRunAccepted;
			}
		}
	}

	public string? Error
	{
		get
		{
			lock (_gate)
			{
				return _error;
			}
		}
	}

	public ChatRetryStatus? Retry
	{
		get
		{
			lock (_gate)
			{
				return _retry;
			}
		}
	}

	public ChatRetryNotice? TakeRetryNotice()
	{
		lock (_gate)
		{
			var notice = _retryNotice;
			_retryNotice = null;
			return notice;
		}
	}

	/// 当前还没被模型消费的排队消息，steering 在前（它会先进上下文）、follow-up 在后。
	/// PiDeck 的排队区同口径：一轮里可以排多条，逐条撤回或丢弃。
	public IReadOnlyList<ChatQueuedMessage> QueuedMessages()
	{
		lock (_gate)
		{
			return _queued;
		}
	}

	public bool RetractQueued(ChatQueuedMessage queued)
	{
		ArgumentNullException.ThrowIfNull(queued);
		var removed = Session?.RemoveQueued(queued.Message) ?? false;
		if (!removed)
		{
			// 已经投递给模型了：队列快照会由 queue_update 纠正，这里只拒绝这次撤回。
			return false;
		}

		Changed?.Invoke();
		return true;
	}

	/// 改投递时机，或置顶（<paramref name="promote"/>）尚未投递的消息。
	/// 已经不在队列里返回 false。
	public bool ChangeQueuedDelivery(ChatQueuedMessage queued, bool steer, bool promote = false)
	{
		ArgumentNullException.ThrowIfNull(queued);
		if (Session?.RequeueQueued(queued.Message, steer, promote) != true) return false;
		Changed?.Invoke();
		return true;
	}

	/// 空闲时立即投递排队消息：先移出队列，再作为新回合提问；队列里其余消息保留。
	public async Task<bool> SendQueuedNowAsync(ChatQueuedMessage queued, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(queued);
		var session = Session;
		if (session is null || !session.RemoveQueued(queued.Message)) return false;
		await RunAsync(() => session.PromptAsync(queued.Message, cancellationToken)).ConfigureAwait(false);
		return true;
	}

	public void Attach(CodingAgentSession session)
	{
		ArgumentNullException.ThrowIfNull(session);

		lock (_gate)
		{
			_subscription?.Dispose();
			_session = session;
			_builtSession = null;
			_rebuiltMessages = null;
			_rebuiltLastUserIndex = -1;
			_stableEntryCount = 0;
			_turnChangeOwner = -1;
			_entryIds = null;
			_entryIdsBranch = null;
			_entries.Clear();
			_tools.Clear();
			ResetStreaming();
			_error = null;
			_isStreaming = false;
			_isCompacting = false;
			_retry = null;
			_retryNotice = null;
			_retryErrors.Clear();
			_aborting = false;
			_queued = [];
			// 打开会话时的首次投影就从这里走：长会话整段映射要 200+ 毫秒，必须计时。
			RebuildTimed(session);
			_subscription = session.Subscribe(OnAgentEvent);
		}

		Changed?.Invoke();
	}

	public void Detach()
	{
		lock (_gate)
		{
			_subscription?.Dispose();
			_subscription = null;
			_session = null;
			_entries.Clear();
			_committedRows = [];
			_rowsSnapshot = null;
			_builtSession = null;
			_rebuiltMessages = null;
			_rebuiltLastUserIndex = -1;
			_stableEntryCount = 0;
			_turnChangeOwner = -1;
			_entryIds = null;
			_entryIdsBranch = null;
			_tools.Clear();
			ResetStreaming();
			_isStreaming = false;
			_error = null;
			_retry = null;
			_retryNotice = null;
			_retryErrors.Clear();
			_aborting = false;
			_queued = [];
		}

		Changed?.Invoke();
	}

	private static ChatQueuedMessage[] ProjectQueue(QueueUpdateEvent queue)
	{
		var total = queue.Steering.Count + queue.FollowUp.Count;
		if (total == 0)
		{
			return [];
		}

		var rows = new ChatQueuedMessage[total];
		var index = 0;
		foreach (var message in queue.Steering)
		{
			rows[index++] = Queued(message, steer: true);
		}

		foreach (var message in queue.FollowUp)
		{
			rows[index++] = Queued(message, steer: false);
		}

		return rows;
	}

	private static ChatQueuedMessage Queued(Message message, bool steer) => message switch
	{
		UserMessage user => new(message, TextOf(user.Content), ImagesOf(user.Content).Count, steer),
		_ => new(message, string.Empty, 0, steer),
	};

	public IReadOnlyList<ChatEntry> Entries()
	{
		lock (_gate)
		{
			// 投影是长会话里最贵的 UI 前置工作之一：整段重建时记一次，供诊断页对照。
			if (_session is { } session &&
				(!ReferenceEquals(_builtSession, session.Session) || _builtRevision != session.Session.Revision))
			{
				RebuildTimed(session);
			}
			if (_rowsSnapshot is { } cached) return cached;
			var rows = new List<ChatEntry>(_tools.Count + 1);

			// 尚未写入会话文件的工具调用来自事件流，因此单独补齐。
			foreach (var tool in _tools)
			{
				rows.Add(tool.ToEntry());
			}

			// 只有空白的思考不算内容：有的 provider 会先发一个空格（或只有换行）再调工具，
			// 照原样投影会在过程组里留下一条没有预览、展开也空白的「思考了 X」步骤。
			if (_isStreaming && (_streamingText.Length > 0 || _streamingThinking.HasText || _isThinking))
			{
				// 流式正文/思考只给快照（来源 + 长度），不复制正文：每帧整篇 ToString() 是
				// 诊断面板「每帧分配」的来源（200K 字回复 = 每帧 ~400 KB）。渲染侧的打字机与
				// 增量 Markdown 按前缀切片，整篇物化只发生在复制/导出这类冷路径。
				var row = new ChatEntry
				{
					Role = ChatRole.Assistant,
					Text = string.Empty,
					Thinking = string.Empty,
					IsThinking = _isThinking,
					ThinkingStartedAt = _streamingThinkingStartedAt > 0 ? _streamingThinkingStartedAt : null,
					ThinkingEndedAt = _streamingThinkingEndedAt > 0 ? _streamingThinkingEndedAt : null,
					Timestamp = _streamingTimestamp,
					EntryId = $"live-assistant/{_streamingTimestamp}",
					IsStreaming = true,
				};
				// 两个来源必须在 Text/Thinking 之后赋值：那两个 init 会把来源清空。
				rows.Add(row with
				{
					StreamedText = new StreamedText(_streamingText, _streamingGeneration),
					StreamedThinking = _streamingThinking.HasText ? new StreamedText(_streamingThinking, _streamingGeneration) : null,
				});
			}

			return _rowsSnapshot = rows.Count == 0 ? _committedRows : new JoinedRows(_committedRows, rows.ToArray());
		}
	}

	public string? LastAssistantText()
	{
		lock (_gate)
		{
			return _session?.Session.LastAssistantText();
		}
	}

	public string? LastUserText()
	{
		lock (_gate)
		{
			if (_session is null)
			{
				return null;
			}

			var forkable = _session.Session.GetUserMessagesForForking();
			return forkable.Count > 0 ? forkable[^1].Text : null;
		}
	}

	public string StatusLine()
	{
		lock (_gate)
		{
			if (_session is not { } session)
			{
				return Strings.NoSession;
			}

			var stats = session.Statistics();
			var tokens = stats.Tokens;
			var cost = stats.Cost;
			var (contextTokens, usageIndex) = session.ContextTokens();
			var window = session.Model.ContextWindow;
			// 有 usage 锚点时不需要折叠视图，跳过 Status() 的视图重算。
			var fold = usageIndex is null ? session.Fold?.Status() : null;
			var effective = SessionStatisticsDisplay.EffectiveContextTokens(contextTokens, fold, usageIndex is not null);
			var percent = window > 0 ? 100.0 * effective / window : 0;
			var cacheHit = stats.LatestCacheHitPercent ?? 0;

			// 状态行只保留决策相关的信息；缓存命中与 token 明细在设置面板里，避免状态行变成日志。
			var parts = new List<string>
			{
				session.Model.Id,
				Strings.ThinkingShort(session.ThinkingLevel),
				$"{Strings.Context} {percent:0.#}%",
			};

			if (tokens > 0)
			{
				parts.Add($"{Strings.Tokens} {tokens}");
			}

			if (cost > 0)
			{
				parts.Add($"${cost:0.0000}");
			}

			if (cacheHit > 0)
			{
				parts.Add($"{Strings.CacheHit} {cacheHit:0}%");
			}

			if (_isCompacting)
			{
				parts.Add(Strings.Compacting);
			}

			if (_isStreaming)
			{
				parts.Add(Strings.Streaming);
			}

			if (session.SessionName is { Length: > 0 } name)
			{
				parts.Insert(0, name);
			}

			return string.Join("  ·  ", parts);
		}
	}

	public async Task SendAsync(string text, CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}

		var session = Session ?? throw new InvalidOperationException("尚未绑定会话");
		await RunAsync(() => session.PromptAsync(text, cancellationToken)).ConfigureAwait(false);
	}

	/// 手动继续生成：不新增提问，接着失败或截断的那一轮再跑一次。
	public async Task ContinueAsync(CancellationToken cancellationToken = default)
	{
		var session = Session ?? throw new InvalidOperationException("尚未绑定会话");
		// 点下去的瞬间后台可能刚起了一轮（子会话回报、目标恢复）：静默放弃，
		// 不把这种竞态写成错误横幅。
		if (!session.CanContinueGeneration())
		{
			return;
		}

		await RunAsync(() => session.ContinueGenerationAsync(cancellationToken)).ConfigureAwait(false);
	}

	/// 上一轮是否可以继续生成。界面用它把发送键换成「继续生成」。
	public bool CanContinue()
	{
		CodingAgentSession? session;
		lock (_gate)
		{
			session = _session;
		}

		// 会话侧的资格判定要取会话锁、扫投影：不在聊天锁里做，后台事件不用等它。
		return session?.CanContinueGeneration() ?? false;
	}

	/// 发送与继续共用一条收口：中断不当作错误，失败只记一条消息，结束总通知界面。
	private async Task RunAsync(Func<Task> run)
	{
		long startCount;
		lock (_gate)
		{
			// 上一轮被中断后留下的中止标记不能污染这一次重试收口判定。
			_aborting = false;
			_error = null;
			_lastRunAccepted = false;
			startCount = _agentStartCount;
		}

		try
		{
			await run().ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			// 用户主动中断属于正常操作，不当作错误展示；但必须清掉流式状态，
			// 否则桌面会一直停在「中断」按钮上，后续消息也发不出去。
			lock (_gate)
			{
				_isStreaming = false;
				_retry = null;
				_retryMaxAttempts = 0;
				ResetStreaming();
				Rebuild();
			}
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<ChatViewModel>(), "Session prompt", ex);
			lock (_gate)
			{
				// 监听器或落盘抛错时 AgentLoop 不会补发 AgentEnd；这里收掉流式状态，
				// 否则界面永远停在「中断」并且 busyTimer 继续空转。
				_isStreaming = false;
				_retry = null;
				_retryMaxAttempts = 0;
				ResetStreaming();
				_error = ex.Message;
				Rebuild();
			}
		}

		lock (_gate)
		{
			_lastRunAccepted = _agentStartCount != startCount;
		}

		Changed?.Invoke();
	}

	public void Abort()
	{
		lock (_gate)
		{
			_aborting = true;
		}
		Session?.Abort();
	}

	public bool Steer(string text, IReadOnlyList<ImageContent>? images = null) => Enqueue(text, images, steer: true);

	public bool FollowUp(string text, IReadOnlyList<ImageContent>? images = null) => Enqueue(text, images, steer: false);

	private bool Enqueue(string text, IReadOnlyList<ImageContent>? images, bool steer)
	{
		var session = Session;
		if (session is null) return false;
		var message = session.PrepareInput(text, images);
		if (steer) session.Steer(message);
		else session.FollowUp(message);
		return true;
	}

	public void Dispose()
	{
		Detach();
		GC.SuppressFinalize(this);
	}

	private ValueTask OnAgentEvent(AgentEvent @event)
	{
		// 工具的部分输出还没进 UI：这类事件既不改投影也不改状态，早退可避免每次
		// tool_execution_update 都清空快照并让宿主整帧重绘（接实时输出时再在这里处理）。
		if (@event is ToolExecutionUpdateEvent)
		{
			return ValueTask.CompletedTask;
		}

		lock (_gate)
		{
			_rowsSnapshot = null;
			switch (@event)
			{
				case AgentStartEvent:
					_runStarted = System.Diagnostics.Stopwatch.GetTimestamp();
					AppLog.For<ChatViewModel>().ZLogInformation($"Session run started: session={_session?.Session.SessionId}");
					_agentStartCount++;
					_isStreaming = true;
					_error = null;
					ResetStreaming();
					break;

				case MessageStartEvent { Message: UserMessage }:
					// 新的用户回合：上一轮的重试记录不再属于时间线。
					_retryErrors.Clear();
					break;

				case MessageStartEvent { Message: AssistantMessage assistant }:
					// 重试的回复开始写了：屏幕上有东西在长，状态条改报实时阶段。
					// 留着重试状态，整轮重试（包括它跑工具的时间）都在说「正在自动重试」。
					_retry = null;
					ResetStreaming();
					_streamingTimestamp = assistant.Timestamp;
					break;

				case MessageUpdateEvent { AssistantMessageEvent: TextStartEvent }:
					// 正文块一开始就收口思考段：等第一个 delta 会让长回复的过程组
					// 在正文已经输出后还挂着「正在思考…」的秒表。
					EndStreamingThinking();
					break;

				case MessageUpdateEvent { AssistantMessageEvent: TextDeltaEvent delta }:
					_streamingText.Append(delta.Delta);
					// 有的 provider 不补 thinking_end：首个正文 delta 就是思考段的事实终点。
					// 只记结束时间不够——过程组用 IsThinking 决定显示「正在思考…」并继续走秒，
					// 不在这里收口，正文已经流了很久，最后一步还在计时。
					EndStreamingThinking();
					break;

				case MessageUpdateEvent { AssistantMessageEvent: ThinkingStartEvent }:
					// 只有已经有可见思考时才插分隔线；纯空白的前一段不算一段。
					if (_streamingThinking.HasText)
					{
						_streamingThinking.Append("\n\n");
					}

					if (_streamingThinkingStartedAt <= 0)
					{
						_streamingThinkingStartedAt = NowMs();
					}

					_streamingThinkingEndedAt = 0;
					_isThinking = true;
					break;

				case MessageUpdateEvent { AssistantMessageEvent: ThinkingDeltaEvent thinking }:
					if (_streamingThinkingStartedAt <= 0)
					{
						_streamingThinkingStartedAt = NowMs();
					}

					_streamingThinkingEndedAt = 0;
					_streamingThinking.Append(thinking.Delta);
					_isThinking = true;
					break;

				case MessageUpdateEvent { AssistantMessageEvent: ThinkingEndEvent }:
					// 正文已经开始就别再用迟到的 thinking_end 延长耗时。
					if (_streamingThinkingEndedAt == 0)
					{
						_streamingThinkingEndedAt = NowMs();
					}

					_isThinking = false;
					break;

				case MessageUpdateEvent { AssistantMessageEvent: ErrorEvent error }:
					_error = error.Error.ErrorMessage;
					_isStreaming = false;
					Rebuild();
					break;

				case MessageEndEvent ended:
					if (ended.Message is AssistantMessage endedAssistant)
					{
						RecordThinkingTiming(endedAssistant);
					}

					if (ended.Message is AssistantMessage { StopReason: StopReason.Error or StopReason.Aborted } failed)
					{
						AppLog.For<ChatViewModel>().ZLogWarning($"Assistant stopped: session={_session?.Session.SessionId}, reason={failed.StopReason.ToString()}");
					}

					// 落盘的消息已经包含刚才流式输出的内容。
					ResetStreaming();
					Rebuild();
					break;

				case ToolExecutionStartEvent start:
					_tools.RemoveAll(tool => tool.ToolCallId == start.ToolCallId);
					// 开始时刻只在这里取一次：tool_execution_update 会带新的部分结果，但不会重置秒表。
					_tools.Add(new ToolEntry(start.ToolCallId, start.ToolName, start.Arguments.ToJsonString(PiJson.NodeOptions), null, false, null, NowMs(), null));
					break;

				case ToolExecutionEndEvent end:
					var running = _tools.FirstOrDefault(tool => tool.ToolCallId == end.ToolCallId);
					var arguments = running?.Arguments ?? string.Empty;
					var startedAt = running?.StartedAt ?? (end.DurationMs is { } elapsedMs
						? NowMs() - (long)elapsedMs
						: NowMs());
					_tools.RemoveAll(tool => tool.ToolCallId == end.ToolCallId);
					_tools.Add(new ToolEntry(
						end.ToolCallId,
						end.ToolName,
						arguments,
						ToolResultText(end.Result),
						end.IsError,
						end.DurationMs,
						startedAt,
						end.Result.Details));
					break;

				case QueueUpdateEvent queue:
					// pi 的 queue_update 带的是变化后的全量队列，直接替换即可。
					_queued = ProjectQueue(queue);
					break;

				case AutoRetryStartEvent retry:
					AppLog.For<ChatViewModel>().ZLogWarning($"Retry scheduled: session={_session?.Session.SessionId}, attempt={retry.Attempt}, delayMs={retry.DelayMs}");
					_retryErrors.Add(retry.ErrorMessage);
					// 退避期间没有其它消息事件：把「正在重试 n/m」连同倒计时终点交给界面。
					_retryMaxAttempts = retry.MaxAttempts;
					_retry = new ChatRetryStatus(
						retry.Attempt,
						retry.MaxAttempts,
						retry.DelayMs,
						DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
						retry.ErrorMessage,
						Running: true);
					// 失败的那次尝试不是最终结果：状态栏不要提前挂上错误。
					_error = null;
					break;

				case AutoRetryEndEvent retryEnd:
				{
					var maxAttempts = _retry?.MaxAttempts ?? _retryMaxAttempts;
					_retry = null;
					_retryMaxAttempts = 0;
					if (retryEnd.Success)
					{
						AppLog.For<ChatViewModel>().ZLogInformation($"Retry succeeded: session={_session?.Session.SessionId}, attempt={retryEnd.Attempt}");
						_retryNotice = new ChatRetryNotice(true, retryEnd.Attempt, maxAttempts, null);
					}
					else if (!_aborting && !string.Equals(retryEnd.FinalError, "Aborted", StringComparison.Ordinal))
					{
						AppLog.For<ChatViewModel>().ZLogWarning($"Retry exhausted: session={_session?.Session.SessionId}, attempt={retryEnd.Attempt}, error={retryEnd.FinalError}");
						_error = retryEnd.FinalError;
						_retryNotice = new ChatRetryNotice(false, retryEnd.Attempt, maxAttempts, retryEnd.FinalError);
					}
					break;
				}

				case AgentEndEvent:
					var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_runStarted).TotalMilliseconds;
					AppLog.For<ChatViewModel>().ZLogInformation($"Session run ended: session={_session?.Session.SessionId}, elapsedMs={elapsed:0}");
					_isStreaming = false;
					ResetStreaming();
					Rebuild();
					break;
			}
		}

		Changed?.Invoke();
		return ValueTask.CompletedTask;
	}

	private void EndStreamingThinking()
	{
		if (_streamingThinkingStartedAt > 0 && _streamingThinkingEndedAt == 0)
		{
			_streamingThinkingEndedAt = NowMs();
		}

		_isThinking = false;
	}

	private void ResetStreaming()
	{
		_streamingText.Reset();
		_streamingThinking.Reset();
		_streamingGeneration++;
		_streamingTimestamp = 0;
		_streamingThinkingStartedAt = 0;
		_streamingThinkingEndedAt = 0;
		_isThinking = false;
	}

	private void RecordThinkingTiming(AssistantMessage message)
	{
		if (_streamingThinkingStartedAt <= 0)
		{
			return;
		}

		var endedAt = _streamingThinkingEndedAt > 0 ? _streamingThinkingEndedAt : NowMs();
		if (endedAt < _streamingThinkingStartedAt)
		{
			endedAt = _streamingThinkingStartedAt;
		}

		_thinkingTimings[message.Timestamp] = new ChatThinkingTiming(_streamingThinkingStartedAt, endedAt);
		Interlocked.Increment(ref _thinkingTimingsRevision);
	}

	private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

	/// 仅供 <c>--ui-smoke stream</c>：把一段流式增量塞进当前行。没有模型也能复现
	/// 「逐字打字机 + 增量 Markdown + 每帧重绘」这条路径，用来观察流式期的内存曲线。
	internal void SmokeStream(string bodyDelta, string thinkingDelta, bool finish)
	{
		lock (_gate)
		{
			_rowsSnapshot = null;
			if (!_isStreaming && !finish)
			{
				_isStreaming = true;
				ResetStreaming();
				_streamingTimestamp = DateTimeOffset.Now.ToUnixTimeMilliseconds();
			}
			if (thinkingDelta.Length > 0)
			{
				_streamingThinking.Append(thinkingDelta);
				_isThinking = true;
			}
			if (bodyDelta.Length > 0)
			{
				_streamingText.Append(bodyDelta);
				_isThinking = false;
			}
			if (finish)
			{
				_isStreaming = false;
				_isThinking = false;
			}
		}
		Changed?.Invoke();
	}

	/// 仅供 <c>--ui-smoke waiting</c>：把视图模型摆成「刚发出一条消息、首 token 还没到」。
	/// 这一步在真实运行里要等网络，视觉验收不能等，所以直接种一行用户消息并把回合标为运行中；
	/// 之后的行为与真的首轮等待一致（状态条判预热、时间线尾部拼占位行）。
	internal void SmokeWaitingTurn(string text)
	{
		lock (_gate)
		{
			_entries.Clear();
			_entries.Add(new ChatEntry
			{
				Role = ChatRole.User,
				Text = text,
				Timestamp = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
				EntryId = "smoke-user",
			});
			_committedRows = _entries.ToArray();
			// 把重建基线定在「当前版本」：下一次 Entries() 不会用真会话把这一行冲掉。
			_builtSession = _session?.Session;
			_builtRevision = _session?.Session.Revision ?? -1;
			_rowsSnapshot = null;
			_isStreaming = true;
			ResetStreaming();
		}

		Changed?.Invoke();
	}

	private void RebuildTimed(CodingAgentSession session)
	{
		if (!Diagnostics.Enabled)
		{
			Rebuild();
			return;
		}

		var watch = System.Diagnostics.Stopwatch.StartNew();
		Rebuild();
		Diagnostics.Record("chat.project", watch, $"messages={session.Messages.Count}, rows={_entries.Count}");
	}

	private void Rebuild()
	{
		// revision 没变就不要碰投影缓存与运行中的工具表：这一步在事件流的收口分支里调，
		// 清掉 _tools 会把还没落盘的工具行从界面上抹掉（要等 tool_execution_end 才回来）。
		if (_session is not null && ReferenceEquals(_builtSession, _session.Session) &&
			_builtRevision == _session.Session.Revision) return;

		_rowsSnapshot = null;
		_tools.Clear();
		if (_session is null)
		{
			_entries.Clear();
			_committedRows = [];
			return;
		}
		_builtSession = _session.Session;
		_builtRevision = _session.Session.Revision;

		var messages = _session.Messages;
		var lastUser = LastUserIndex(messages);

		// Streaming and tool events append to the current turn. Reuse every row before the last
		// user message and rebuild only that turn; a full mapping of a long session is O(history)
		// allocations on the UI thread for each new message.
		if (TryRebuildTail(messages, lastUser))
		{
			ApplyRuntimeNotices(messages);
			_committedRows = _entries.ToArray();
			return;
		}

		_entries.Clear();
		_committedRows = [];
		_turnChangeOwner = -1;
		var entryIds = BuildEntryIds();
		var results = BuildResults(messages, 0);
		// 本轮（自上一条用户消息以来）成功修改过的文件，附在助手正文行下方。
		var turnChanges = new TurnFileChanges();
		var stableEntryCount = 0;
		for (var index = 0; index < messages.Count; index++)
		{
			if (index == lastUser)
			{
				stableEntryCount = _entries.Count;
			}

			AppendMessage(messages[index], entryIds, results, turnChanges);
		}

		_stableEntryCount = lastUser >= 0 ? stableEntryCount : _entries.Count;
		_rebuiltMessages = messages;
		_rebuiltLastUserIndex = lastUser;
		ApplyRuntimeNotices(messages);
		_committedRows = _entries.ToArray();
	}

	/// 缓存未命中提示只挂最后一条助手行：pi 也只在当轮插一行，历史行不重复报。
	private void ApplyRuntimeNotices(IReadOnlyList<Message> messages)
	{
		if (_session?.Settings.Notices.CacheMisses != true)
		{
			return;
		}

		var miss = CacheMissDetector.Detect(messages, _session.Registry);
		var notice = miss is { IsNoteworthy: true } ? miss.Notice : null;
		// 只给最后一条助手行挂当轮提示。旧提示随历史保留（pi 的 transcript 也不回改旧行）；
		// 前缀行按引用复用，回改它们只会在下一次全量重投时突然消失。
		var lastAssistant = -1;
		for (var index = _entries.Count - 1; index >= 0; index--)
		{
			if (_entries[index].Role == ChatRole.Assistant)
			{
				lastAssistant = index;
				break;
			}
		}

		if (lastAssistant >= 0 && _entries[lastAssistant].CacheMissNotice != notice)
		{
			_entries[lastAssistant] = _entries[lastAssistant] with { CacheMissNotice = notice };
		}
	}

	private bool TryRebuildTail(IReadOnlyList<Message> messages, int lastUser)
	{
		if (_rebuiltMessages is not { } previous || lastUser < 0)
		{
			return false;
		}

		// 投影尾部可能挂着每次修订都重新生成的动态 system 消息（章节/工具差量），
		// 它会把新消息往前挤一位；尾部重放只看 lastUser 之前的引用前缀，
		// 尾部的 system/新消息整体重放，判定不能依赖 previous.Count。
		if (lastUser == _rebuiltLastUserIndex)
		{
			if (!PrefixEquals(messages, previous, lastUser))
			{
				return false;
			}

			var retained = Math.Min(_stableEntryCount, _entries.Count);
			_entries.RemoveRange(retained, _entries.Count - retained);
			AppendTail(messages, lastUser);
			_rebuiltMessages = messages;
			return true;
		}

		// 上一轮最后一条用户消息之前的历史行全部稳定：新用户消息落在 lastUser，
		// 从那里重放尾部即可；旧投影尾部多出的动态 system 没有对应行，不影响前缀。
		if (lastUser > _rebuiltLastUserIndex && lastUser <= previous.Count &&
			PrefixEquals(messages, previous, lastUser) &&
			(lastUser == previous.Count || AllSystemMessages(previous, lastUser)))
		{
			_stableEntryCount = _entries.Count;
			AppendTail(messages, lastUser);
			_rebuiltMessages = messages;
			_rebuiltLastUserIndex = lastUser;
			return true;
		}

		return false;
	}

	private void AppendTail(IReadOnlyList<Message> messages, int start)
	{
		var entryIds = BuildEntryIds();
		var results = BuildResults(messages, start);
		var turnChanges = new TurnFileChanges();
		_turnChangeOwner = -1;
		for (var index = start; index < messages.Count; index++)
		{
			AppendMessage(messages[index], entryIds, results, turnChanges);
		}
	}

	private Dictionary<Message, string> BuildEntryIds()
	{
		var branch = _session!.Session.GetBranch();
		if (_entryIds is null || !BranchPrefixEquals(branch, _entryIdsBranch))
		{
			// 会话条目 id 与投影消息的对应关系：投影基本复用原实例，因此按引用匹配即可。
			_entryIds = new Dictionary<Message, string>(ReferenceEqualityComparer.Instance);
			foreach (var entry in branch)
			{
				AddEntryId(_entryIds, entry);
			}
		}
		else
		{
			for (var index = _entryIdsBranch!.Count; index < branch.Count; index++)
			{
				AddEntryId(_entryIds, branch[index]);
			}
		}

		_entryIdsBranch = branch;
		return _entryIds;
	}

	private static void AddEntryId(Dictionary<Message, string> entryIds, SessionEntry entry)
	{
		if (entry is SessionMessageEntry sessionEntry)
		{
			entryIds[sessionEntry.Message] = sessionEntry.Id;
		}
	}

	private static bool BranchPrefixEquals(IReadOnlyList<SessionEntry> branch, IReadOnlyList<SessionEntry>? previous)
	{
		if (previous is null || branch.Count < previous.Count)
		{
			return false;
		}

		// A branch is a tree path: if the last previously cached entry still sits at the same
		// depth, its parent chain proves every entry before it is unchanged.
		return previous.Count == 0 || ReferenceEquals(branch[previous.Count - 1], previous[previous.Count - 1]);
	}

	private static Dictionary<string, ToolResultMessage> BuildResults(IReadOnlyList<Message> messages, int start)
	{
		// 工具结果按调用 id 索引：判断写工具是否真的成功了。
		var results = new Dictionary<string, ToolResultMessage>(StringComparer.Ordinal);
		for (var index = start; index < messages.Count; index++)
		{
			if (messages[index] is ToolResultMessage result)
			{
				results[result.ToolCallId] = result;
			}
		}

		return results;
	}

	private void AppendMessage(
		Message message,
		Dictionary<Message, string> entryIds,
		Dictionary<string, ToolResultMessage> results,
		TurnFileChanges turnChanges)
	{
		switch (message)
		{
			case SystemMessage:
				return;

			case UserMessage user:
				// 扩展注入的内部上下文（目标模式 / 计划模式等 display:false）仍参与模型上下文，
				// 也仍是一轮的边界，但不占用户气泡：和 PiDeck 一样不把这类注入铺在对话里。
				turnChanges.Clear();
				_turnChangeOwner = -1;
				// 手动继续生成落一条空的自定义消息：它开一轮新请求，不该冒充用户提问，
				// 只在时间线上留一行收据。
				if (user.CustomType == PiWeftProtocol.ContinueGenerationRole)
				{
					_entries.Add(new ChatEntry
					{
						Role = ChatRole.Notice,
						Text = Strings.ContinueRequested,
						Timestamp = user.Timestamp,
						// 自定义消息不在 _entryIds 里；时间戳稳定，重开会话也是同一个行标识。
						EntryId = entryIds.GetValueOrDefault(message) ?? $"continue/{user.Timestamp}",
						Compact = true,
					});
					return;
				}

				if (!user.Display) return;

				// 子代理回报、关联会话消息：模型看到的是 user 消息，但用户没写它。
				// 只有注入行与旧会话的回报前缀需要全文；普通用户消息用延迟正文，不把大段 UTF-16 常驻进投影。
				var blocks = user.Content.Blocks;
				var deferred = blocks is { Count: > 0 } ? DeferredText.Of(blocks, stripTags: true) : null;
				var probeLength = deferred is { Length: > 0 } ? Math.Min(40, deferred.Length) : 0;
				var injectedProbe = deferred is not null ? deferred.Prefix(probeLength) : TextOf(user.Content);
				if (InjectedContext.Label(user.CustomType, injectedProbe) is { } label)
				{
					var injected = deferred?.Materialize() ?? injectedProbe;
					_entries.Add(new ChatEntry
					{
						// 计划/目标状态是独立系统行，不能借 Report 折进「收到子代理回报」过程组。
						Role = InjectedContext.IsSystemNotice(user.CustomType)
							? ChatRole.System
							: ChatRole.Report,
						Label = InjectedContext.Title(label, injected),
						Text = injected,
						Timestamp = user.Timestamp,
						EntryId = entryIds.GetValueOrDefault(message),
					});
					return;
				}

				var deferredBody = deferred is { Length: > TextContent.DeferredTextThreshold } ? deferred : null;
				var userRow = new ChatEntry
				{
					Role = ChatRole.User,
					Text = deferredBody is null ? FoldText.StripTags(deferred?.Materialize() ?? TextOf(user.Content)) : string.Empty,
					Images = ImagesOf(user.Content),
					Timestamp = user.Timestamp,
					EntryId = entryIds.GetValueOrDefault(message),
				};
				_entries.Add(deferredBody is null ? userRow : userRow with { Deferred = deferredBody });
				return;

			case AssistantMessage assistant:
			{
				// 终态标记与 DSML 残片只影响展示。大段正文延迟物化：普通回复不再把整篇 UTF-16 常驻进投影，
				// 只有真的含这些标记时才在物化阶段剥离；短消息仍走原来的即时字符串，热路径照旧。
				var bodyDeferred = DeferredText.Of(
					assistant.Content,
					stripTags: true,
					stripTerminal: BlocksNeedTerminalStrip(assistant.Content),
					stripDsml: DsmlMarkup.IsTarget(assistant.Model, assistant.Provider) && BlocksNeedDsmlStrip(assistant.Content));
				var text = string.Empty;
				if (bodyDeferred is not { Length: > TextContent.DeferredTextThreshold })
				{
					bodyDeferred = null;
					// 终态标记只用于驱动目标状态，不当作正文展示。
					text = FoldText.StripTags(GoalMode.StripTerminal(TextOfBlocks(assistant.Content)));
					if (DsmlMarkup.IsTarget(assistant.Model, assistant.Provider))
					{
						// 旧会话里落过 DSML 残片；重新打开或继续时不再把残片铺在界面上。
						text = DsmlMarkup.Strip(text);
					}
				}

				var deferredThinking = CanDeferThinking(assistant.Content)
					? DeferredText.OfThinking(assistant.Content)
					: null;
				var thinking = deferredThinking is null
					? ThinkingOf(assistant.Content, DsmlMarkup.IsTarget(assistant.Model, assistant.Provider))
					: string.Empty;
				var calls = CallsOf(assistant.Content);
				var images = ImagesOfBlocks(assistant.Content);

				// 先累计本轮写工具的成功改动，再给正文行挂上汇总。
				foreach (var call in calls)
				{
					if (call.Name is not ("edit" or "write"))
					{
						continue;
					}

					if (call.Arguments["path"]?.GetValue<string>() is not { Length: > 0 } changedPath)
					{
						continue;
					}

					if (results.TryGetValue(call.Id, out var toolResult) && !toolResult.IsError)
					{
						var change = FileChangeOf(call, toolResult, changedPath);
						turnChanges.Add(changedPath, change.Added, change.Removed, change.Patch);
					}
				}

				var diagnosticNotice = _session?.Settings.Notices.ReasoningDrops == true
					? AssistantDiagnostics.DroppedReasoningOf(assistant.Diagnostics)?.Notice
					: null;
				var bodyLength = bodyDeferred?.Length ?? text.Length;
				var thinkingLength = deferredThinking?.Length ?? thinking.Length;
				// 只有工具调用的助手轮没有正文行；带诊断时仍要建一行，否则提示无处可挂。
				if (bodyLength > 0 || thinkingLength > 0 || images.Count > 0 || diagnosticNotice is not null)
				{
					ChatFileChange[] changedFiles = turnChanges.Count > 0 ? turnChanges.Snapshot() : [];
					if (changedFiles.Length > 0 && _turnChangeOwner >= 0 && _turnChangeOwner < _entries.Count &&
						_entries[_turnChangeOwner].ChangedFiles.Count > 0)
					{
						_entries[_turnChangeOwner] = _entries[_turnChangeOwner] with { ChangedFiles = [] };
					}

					var hasThinkingTiming = _thinkingTimings.TryGetValue(assistant.Timestamp, out var thinkingTiming);
					var assistantRow = new ChatEntry
					{
						Role = ChatRole.Assistant,
						Text = bodyDeferred is null ? text : string.Empty,
						Thinking = deferredThinking is null ? thinking : string.Empty,
						ThinkingStartedAt = hasThinkingTiming ? thinkingTiming.StartedAt : null,
						ThinkingEndedAt = hasThinkingTiming ? thinkingTiming.EndedAt : null,
						DurationMs = assistant.DurationMs,
						EntryId = entryIds.GetValueOrDefault(message),
						Images = images,
						Timestamp = assistant.Timestamp,
						ModelLabel = assistant.Provider.Length > 0 && assistant.Model.Length > 0
							? $"{assistant.Provider}/{assistant.Model}"
							: null,
						ChangedFiles = changedFiles,
						DiagnosticNotice = diagnosticNotice,
					};
					var assistantEntry = assistantRow;
					if (bodyDeferred is not null)
					{
						assistantEntry = assistantEntry with { Deferred = bodyDeferred };
					}

					if (deferredThinking is not null)
					{
						assistantEntry = assistantEntry with { DeferredThinking = deferredThinking };
					}

					_entries.Add(assistantEntry);
					if (changedFiles.Length > 0)
					{
						_turnChangeOwner = _entries.Count - 1;
					}
				}

				foreach (var call in calls)
				{
					// 同一份参数序列化一次复用：连续两次 ToJsonString 在工具多的会话里是白做的热路径开销。
					var arguments = call.Arguments.ToJsonString(PiJson.NodeOptions);
					_entries.Add(new ChatEntry
					{
						Role = ChatRole.Tool,
						EntryId = $"{entryIds.GetValueOrDefault(message) ?? call.Id}/tool/{call.Id}",
						ToolName = call.Name,
						ToolCallId = call.Id,
						ToolArguments = arguments,
						IsStreaming = true,
						Text = arguments,
					});
				}

				if (assistant.StopReason == StopReason.Error && assistant.ErrorMessage is { Length: > 0 } error)
				{
					// 最终失败：把本轮自动重试的次数与历次原因留在时间线上，
					// 而不是只闪一次 toast（事后翻记录要能看出重试过几次、为什么）。
					_entries.Add(new ChatEntry
					{
						Role = ChatRole.Error,
						Text = error,
						RetryAttempts = _retryErrors.Count,
						RetryErrors = _retryErrors.Count > 0 ? [.. _retryErrors] : null,
					});
				}

				return;
			}

			case ToolResultMessage result:
			{
				_entries.Add(new ChatEntry
				{
					Role = ChatRole.Tool,
					EntryId = entryIds.GetValueOrDefault(message),
					ToolName = result.ToolName,
					ToolCallId = result.ToolCallId,
					Text = string.Empty,
					// 工具输出常在几十 KB 量级：投影时不拼成字符串，展开/复制时再解。
					Deferred = DeferredText.Of(result.Content, stripTags: true),
					Images = ImagesOfBlocks(result.Content),
					Timestamp = result.Timestamp,
					Patch = ToolCallDetails.PatchOf(result.Details),
					ToolDetails = result.Details,
					IsError = result.IsError,
					DurationMs = result.DurationMs,
				});

				// wait_subagents 取走的结果不会再有消息投递（同一段正文不进两次上下文）。
				// 时间线仍要看得见：按工具结果里的结构化数据补一张只读回报卡，纯显示、不写会话。
				AppendWaitedReports(result, entryIds.GetValueOrDefault(message));
				return;
			}

			case CustomMessage custom:
			{
				// 压缩检查点和分支摘要各自成行。
				var text = custom.Content.Text ?? string.Empty;
				if (text.Length > 0)
				{
					_entries.Add(new ChatEntry { Role = ChatRole.Assistant, Text = $"【{custom.CustomRole}】\n{text}" });
				}

				return;
			}
		}
	}

	/// 被 wait 取走的子代理结果：每个有正文的子代理补一张只读回报卡。
	/// 只认 `returned: true` 的行——否则结果本来就会以消息形式投递，会画出两张卡。
	private void AppendWaitedReports(ToolResultMessage result, string? entryId)
	{
		if (!string.Equals(result.ToolName, SubagentTools.WaitName, StringComparison.Ordinal) ||
			result.Details is not JsonObject details ||
			details["subagents"] is not JsonArray rows)
		{
			return;
		}

		for (var index = 0; index < rows.Count; index++)
		{
			if (rows[index] is not JsonObject row ||
				row["returned"]?.GetValue<bool>() != true ||
				row["result"]?.GetValue<string>() is not { Length: > 0 } text)
			{
				continue;
			}

			var agent = row["agent"]?.GetValue<string>() ?? string.Empty;
			var name = row["name"]?.GetValue<string>() ?? agent;
			_entries.Add(new ChatEntry
			{
				Role = ChatRole.Report,
				Label = InjectedContext.Title(Strings.ReportSubagentResult, $"子代理「{name}」"),
				Text = text,
				Timestamp = result.Timestamp,
				EntryId = $"{entryId ?? result.ToolCallId}/wait-report/{index}",
			});
		}
	}

	private static int LastUserIndex(IReadOnlyList<Message> messages)
	{
		for (var index = messages.Count - 1; index >= 0; index--)
		{
			if (messages[index] is UserMessage)
			{
				return index;
			}
		}

		return -1;
	}

	private static bool AllSystemMessages(IReadOnlyList<Message> messages, int from)
	{
		for (var index = from; index < messages.Count; index++)
		{
			if (messages[index] is not SystemMessage)
			{
				return false;
			}
		}

		return true;
	}

	private static bool PrefixEquals(IReadOnlyList<Message> messages, IReadOnlyList<Message> previous, int count)
	{
		if (messages.Count < count || previous.Count < count)
		{
			return false;
		}

		for (var index = 0; index < count; index++)
		{
			if (!ReferenceEquals(messages[index], previous[index]))
			{
				return false;
			}
		}

		return true;
	}

	/// 正文块里是否有目标模式的终态标记行：延迟块只扫 UTF-8 字节，普通大回复不为剥离付全文解码。
	private static bool BlocksNeedTerminalStrip(IReadOnlyList<ContentBlock> blocks)
	{
		foreach (var block in blocks)
		{
			if (block is not TextContent { TextLength: > 0 } text)
			{
				continue;
			}

			if (text.TryGetUtf8(out var utf8)
				? GoalMode.MightStripTerminal(utf8)
				: GoalMode.MightStripTerminal(text.Text))
			{
				return true;
			}
		}

		return false;
	}

	/// 正文块里是否有 DSML/XML 工具调用标记：延迟块只做字节预检，命中才在物化时清理残片。
	private static bool BlocksNeedDsmlStrip(IReadOnlyList<ContentBlock> blocks)
	{
		foreach (var block in blocks)
		{
			if (block is TextContent { TextLength: > 0 } text && text.MightContainDsml())
			{
				return true;
			}
		}

		return false;
	}

	private static string TextOfBlocks(IReadOnlyList<ContentBlock> blocks)
	{
		if (blocks.Count == 0)
		{
			return string.Empty;
		}

		if (blocks.Count == 1 && blocks[0] is TextContent only)
		{
			return only.Text;
		}

		var builder = new StringBuilder();
		foreach (var block in blocks)
		{
			if (block is TextContent text && text.Text.Length > 0)
			{
				builder.Append(text.Text);
			}
		}

		return builder.ToString();
	}

	private static bool CanDeferThinking(IReadOnlyList<ContentBlock> blocks)
	{
		foreach (var block in blocks)
		{
			if (block is not ThinkingContent { Redacted: not true } thinking || thinking.ThinkingLength == 0)
			{
				continue;
			}

			// 旧口径逐块剥离引用标签并跳过纯空白块；出现这些少见的边界就退回物化路径。
			// 思考里混进 DSML 残片时同样退回，由 ThinkingOf 在物化路径上剥离。
			if (!thinking.HasNonWhitespace() || thinking.HasAcpTagMarker() || thinking.MightContainDsml())
			{
				return false;
			}
		}

		return true;
	}

	private static string ThinkingOf(IReadOnlyList<ContentBlock> blocks, bool stripDsml)
	{
		StringBuilder? builder = null;
		foreach (var block in blocks)
		{
			if (block is ThinkingContent { Redacted: not true, Thinking.Length: > 0 } thinking)
			{
				// 模型也可能在思考里回显引用标签；标签不是可见思考。
				var text = FoldText.StripTags(thinking.Thinking);
				if (stripDsml)
				{
					text = DsmlMarkup.Strip(text);
				}
				// 纯空白（常见于 provider 只回一个空格）不是可见思考；留着会生成空步骤。
				if (string.IsNullOrWhiteSpace(text)) continue;
				if (builder is null)
				{
					builder = new StringBuilder(text);
				}
				else
				{
					builder.Append("\n\n").Append(text);
				}
			}
		}

		return builder?.ToString() ?? string.Empty;
	}

	private static List<ToolCall> CallsOf(IReadOnlyList<ContentBlock> blocks)
	{
		List<ToolCall>? calls = null;
		foreach (var block in blocks)
		{
			if (block is ToolCall call)
			{
				(calls ??= []).Add(call);
			}
		}

		return calls ?? [];
	}

	// Share the immutable historical prefix; a streaming frame allocates only its small tail.
	private sealed class JoinedRows(IReadOnlyList<ChatEntry> history, IReadOnlyList<ChatEntry> tail) : IReadOnlyList<ChatEntry>
	{
		public int Count => history.Count + tail.Count;
		public ChatEntry this[int index] => index < history.Count ? history[index] : tail[index - history.Count];
		public IEnumerator<ChatEntry> GetEnumerator()
		{
			foreach (var entry in history) yield return entry;
			foreach (var entry in tail) yield return entry;
		}
		System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
	}

	private FileChangeInfo FileChangeOf(ToolCall call, ToolResultMessage result, string path)
	{
		if (_fileChanges.TryGetValue(result, out var cached)) return cached;
		// 重建都在 _gate 内串行执行，TryGetValue + Add 不会撞上并发写入。
		var info = ComputeFileChange(call, result, path);
		_fileChanges.Add(result, info);
		return info;
	}

	/// 把一次成功的写工具调用折算成增删行数与补丁：优先用结果里的统一补丁，
	/// 历史会话没有补丁时 write 按整篇新增、edit 按参数里的 oldText/newText 估算。
	private static FileChangeInfo ComputeFileChange(ToolCall call, ToolResultMessage result, string path)
	{
		if (ToolCallDetails.PatchOf(result.Details) is { } patch)
		{
			var (added, removed) = DiffStats.Count(patch);
			return new FileChangeInfo(added, removed, patch);
		}

		if (call.Name == "write" && StringOf(call.Arguments["content"]) is { } content)
		{
			var written = EditDiff.UnifiedPatch(string.Empty, content, path);
			var (addedLines, removedLines) = DiffStats.Count(written);
			return new FileChangeInfo(addedLines, removedLines, written);
		}

		return new FileChangeInfo(
			EditArgumentLines(call.Arguments, "newText"),
			EditArgumentLines(call.Arguments, "oldText"),
			string.Empty);
	}

	private static int EditArgumentLines(JsonObject arguments, string field)
	{
		var lines = 0;
		if (arguments["edits"] is JsonArray edits)
		{
			foreach (var edit in edits)
			{
				if (edit is JsonObject item) lines += LineCount(StringOf(item[field]));
			}

			return lines;
		}

		return LineCount(StringOf(arguments[field]));
	}

	private sealed class FileChangeInfo(int added, int removed, string patch)
	{
		public int Added { get; } = added;

		public int Removed { get; } = removed;

		public string Patch { get; } = patch;
	}

	private static int LineCount(string? text) => text is { Length: > 0 } ? text.Count('\n') + 1 : 0;

	private static string? StringOf(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

	private static string TextOf(MessageContent content)
	{
		if (content.Blocks is not { Count: > 0 } blocks)
		{
			return content.Text ?? string.Empty;
		}

		// 手写循环：流式投影每次重建都会走这里，LINQ 的枚举器与 Select 闭包是纯开销。
		StringBuilder? builder = null;
		foreach (var block in blocks)
		{
			if (block is not TextContent text)
			{
				continue;
			}

			if (builder is null)
			{
				builder = new StringBuilder(text.Text);
			}
			else
			{
				builder.Append(text.Text);
			}
		}

		return builder?.ToString() ?? string.Empty;
	}

	private static IReadOnlyList<ChatImage> ImagesOf(MessageContent content) =>
		content.Blocks is { Count: > 0 } blocks ? ImagesOfBlocks(blocks) : [];

	private static IReadOnlyList<ChatImage> ImagesOfBlocks(IReadOnlyList<ContentBlock> blocks)
	{
		List<ChatImage>? images = null;
		foreach (var block in blocks)
		{
			if (block is ImageContent image)
			{
				(images ??= []).Add(ChatImage.From(image));
			}
		}

		return images ?? [];
	}

	private sealed record ToolEntry(
		string ToolCallId,
		string ToolName,
		string Arguments,
		string? Result,
		bool IsError,
		double? DurationMs,
		long StartedAt,
		JsonNode? Details)
	{
		// 流式期每帧都会重投影：已完成的工具结果可能几十 KB，逐帧重拼一遍纯属垃圾。
		// 条目本身不可变（事件到达时换新实例），缓存一次投影即安全。
		private ChatEntry? _projected;

		public ChatEntry ToEntry() => _projected ??= new ChatEntry
		{
			Role = ChatRole.Tool,
			ToolName = ToolName,
			ToolCallId = ToolCallId,
			ToolArguments = Arguments.Length > 0 ? Arguments : null,
			ToolDetails = Details,
			IsStreaming = Result is null,
			EntryId = $"live-tool/{ToolCallId}",
			IsError = IsError,
			DurationMs = DurationMs,
			ToolStartedAt = Result is null && StartedAt > 0 ? StartedAt : null,
			Text = Result is null ? $"→ {ToolName} {Arguments}" : $"→ {ToolName}\n{Result}",
		};
	}

	private static string ToolResultText(AgentToolResult result)
	{
		StringBuilder? builder = null;
		foreach (var block in result.Content)
		{
			if (block is not TextContent text)
			{
				continue;
			}

			if (builder is null)
			{
				builder = new StringBuilder(text.Text);
			}
			else
			{
				builder.Append(text.Text);
			}
		}

		return builder?.ToString() ?? string.Empty;
	}
}
