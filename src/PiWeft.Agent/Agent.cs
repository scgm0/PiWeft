using PiWeft.Ai;

namespace PiWeft.Agent;

public sealed record AgentOptions
{
	public string SystemPrompt { get; init; } = string.Empty;

	public required Model Model { get; init; }

	public string ThinkingLevel { get; init; } = ThinkingLevels.Off;

	public IReadOnlyList<AgentTool> Tools { get; init; } = [];

	public IReadOnlyList<AgentTool>? DeclaredTools { get; init; }

	public required StreamFn StreamFn { get; init; }

	public Func<IReadOnlyList<Message>, CancellationToken, IReadOnlyList<Message>>? ConvertToLlm { get; init; }

	public Func<IReadOnlyList<Message>, CancellationToken, ValueTask<IReadOnlyList<Message>>>? TransformContext { get; init; }

	public Func<string, string?>? GetApiKey { get; init; }

	public ToolExecutionMode ToolExecution { get; init; } = ToolExecutionMode.Parallel;

	public Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>>? BeforeToolCall { get; init; }

	public Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>>? AfterToolCall { get; init; }

	/// 未找到工具时的说明；返回 null 仍用默认的 `Tool <name> not found`。
	public Func<ToolCall, string?>? MissingToolError { get; init; }

	public Func<AgentTurnContext, CancellationToken, ValueTask<AgentTurnAction>>? FinishTurn { get; init; }

	public Func<PrepareRequestContext, CancellationToken, ValueTask<PrepareRequestUpdate?>>? PrepareRequest { get; init; }

	public Func<AgentTurnContext, CancellationToken, ValueTask<AgentTurnUpdate?>>? PrepareNextTurn { get; init; }

	public Func<AssistantMessage, bool>? WillRetry { get; init; }

	/// 队列消息（steering / follow-up）真正交给模型之前的归一化钩子。pi 在出队时按当前模型
	/// 处理图片（_normalizeQueuedMessageImages）：排队期间模型可能换过，限制也跟着变。
	public Func<Message, CancellationToken, ValueTask<Message>>? NormalizeQueuedMessage { get; init; }

	public StreamOptions Options { get; init; } = new();
}

/// 有状态代理：负责工具执行与事件流。它持有会话记录、steering 队列、follow-up 队列与监听器集合；
/// 具体调度交给 <see cref="AgentLoop"/>。
public sealed class Agent
{
	private static readonly Func<IReadOnlyList<Message>, CancellationToken, IReadOnlyList<Message>> DefaultConvertToLlm =
		static (messages, _) => messages;

	private readonly Lock _gate = new();
	private readonly List<Message> _messages = [];
	// 事件每来一条就遍历一次监听器：数组整体替换，读取不加锁也不复制。
	private volatile Func<AgentEvent, ValueTask>[] _listeners = [];
	private readonly Lock _listenersGate = new();
	private readonly Queue<Message> _steering = new();
	private readonly Queue<Message> _followUp = new();

	private AgentOptions _options;
	private AgentQueueMode _steeringMode = AgentQueueMode.OneAtATime;
	private AgentQueueMode _followUpMode = AgentQueueMode.OneAtATime;
	private IReadOnlyList<AgentTool> _tools;
	private IReadOnlyList<AgentTool> _declaredTools;
	private CancellationTokenSource? _cancellation;
	private bool _isStreaming;
	private string? _errorMessage;

	public Agent(AgentOptions options)
	{
		_options = options;
		_tools = options.Tools;
		_declaredTools = options.DeclaredTools ?? options.Tools;
		if (!string.IsNullOrEmpty(options.SystemPrompt))
		{
			_messages.Add(new SystemMessage
			{
				Content = MessageContent.FromText(options.SystemPrompt),
				Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			});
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

	public string? ErrorMessage
	{
		get
		{
			lock (_gate)
			{
				return _errorMessage;
			}
		}
	}

	public string SystemPrompt => _options.SystemPrompt;

	public Model Model
	{
		get
		{
			lock (_gate)
			{
				return _options.Model;
			}
		}
	}

	public string ThinkingLevel
	{
		get
		{
			lock (_gate)
			{
				return _options.ThinkingLevel;
			}
		}
	}

	public IReadOnlyList<AgentTool> Tools
	{
		get
		{
			lock (_gate)
			{
				return _tools;
			}
		}
	}

	public IReadOnlyList<AgentTool> DeclaredTools
	{
		get
		{
			lock (_gate)
			{
				return _declaredTools;
			}
		}
	}

	public IReadOnlyList<Message> Messages
	{
		get
		{
			lock (_gate)
			{
				return [.. _messages];
			}
		}
	}

	public void SetModel(Model model)
	{
		lock (_gate)
		{
			_options = _options with { Model = model };
		}
	}

	public void SetThinkingLevel(string level)
	{
		lock (_gate)
		{
			_options = _options with { ThinkingLevel = level };
		}
	}

	/// <summary>替换后续请求使用的流选项（扩展重载后更新请求体/响应钩子）。</summary>
	public void SetStreamOptions(StreamOptions options)
	{
		lock (_gate)
		{
			_options = _options with { Options = options };
		}
	}

	public void SetTools(IReadOnlyList<AgentTool> tools) => SetTools(tools, tools);

	/// 分别设置可执行与声明给模型的工具集。codemode/deferred 工具留在可执行集合里，
	/// 但只有 <paramref name="declared"/> 会进入请求的工具声明。
	public void SetTools(IReadOnlyList<AgentTool> tools, IReadOnlyList<AgentTool> declared)
	{
		lock (_gate)
		{
			_tools = tools;
			_declaredTools = declared;
		}
	}

	public void SetMessages(IReadOnlyList<Message> messages)
	{
		lock (_gate)
		{
			_messages.Clear();
			_messages.AddRange(messages);
		}
	}

	public IDisposable Subscribe(Func<AgentEvent, ValueTask> listener)
	{
		lock (_listenersGate)
		{
			_listeners = [.. _listeners, listener];
		}

		return new Subscription(this, listener);
	}

	private void RemoveListener(Func<AgentEvent, ValueTask> listener)
	{
		lock (_listenersGate)
		{
			var index = Array.IndexOf(_listeners, listener);
			if (index < 0)
			{
				return;
			}

			if (_listeners.Length == 1)
			{
				_listeners = [];
				return;
			}

			var next = new Func<AgentEvent, ValueTask>[_listeners.Length - 1];
			Array.Copy(_listeners, 0, next, 0, index);
			Array.Copy(_listeners, index + 1, next, index, _listeners.Length - index - 1);
			_listeners = next;
		}
	}

	public AgentQueueMode SteeringMode
	{
		get
		{
			lock (_gate)
			{
				return _steeringMode;
			}
		}

		set
		{
			lock (_gate)
			{
				_steeringMode = value;
			}
		}
	}

	public AgentQueueMode FollowUpMode
	{
		get
		{
			lock (_gate)
			{
				return _followUpMode;
			}
		}

		set
		{
			lock (_gate)
			{
				_followUpMode = value;
			}
		}
	}

	public int PendingMessageCount
	{
		get
		{
			lock (_gate)
			{
				return _steering.Count + _followUp.Count;
			}
		}
	}

	public (IReadOnlyList<Message> Steering, IReadOnlyList<Message> FollowUp) PendingQueues()
	{
		lock (_gate)
		{
			return (_steering.ToList(), _followUp.ToList());
		}
	}

	/// <summary>队列里还有用户亲手写、尚未投递给模型的消息。注入的上下文不算。</summary>
	public bool HasPendingUserInput()
	{
		lock (_gate)
		{
			return HasUserAuthored(_steering) || HasUserAuthored(_followUp);
		}

		static bool HasUserAuthored(Queue<Message> queue)
		{
			foreach (var message in queue)
			{
				if (message is UserMessage { IsUserAuthored: true })
				{
					return true;
				}
			}

			return false;
		}
	}

	public (IReadOnlyList<Message> Steering, IReadOnlyList<Message> FollowUp) ClearQueue()
	{
		lock (_gate)
		{
			var steering = _steering.ToList();
			var followUp = _followUp.ToList();
			_steering.Clear();
			_followUp.Clear();
			return (steering, followUp);
		}
	}

	/// 从队列里拿掉一条尚未投递的消息（界面上的「撤回 / 丢弃」）。
	/// 按引用匹配：调用方先拿 <see cref="PendingQueues"/> 的快照再选具体那一条。
	/// <param name="message">要移除的消息。</param>
	/// <returns>确实移除了返回 true；已经被投递（不在队列里）返回 false。</returns>
	public bool RemoveQueued(Message message)
	{
		ArgumentNullException.ThrowIfNull(message);
		lock (_gate)
		{
			return Remove(_steering, message) || Remove(_followUp, message);
		}
	}

	private static bool Remove(Queue<Message> queue, Message message)
	{
		if (queue.Count == 0)
		{
			return false;
		}

		// Queue 不支持按下标删除：按顺序搬到新队列，只在命中那一条时跳过。
		var remaining = new List<Message>(queue.Count);
		var removed = false;
		while (queue.Count > 0)
		{
			var item = queue.Dequeue();
			if (!removed && ReferenceEquals(item, message))
			{
				removed = true;
				continue;
			}

			remaining.Add(item);
		}

		foreach (var item in remaining)
		{
			queue.Enqueue(item);
		}

		return removed;
	}

	/// <summary>移动一条尚未投递消息的队列位置：<paramref name="steer"/> 选目标队列，
	/// <paramref name="promote"/> 为 true 时置顶。已经不在队列里返回 false。</summary>
	public bool Requeue(Message message, bool steer, bool promote = false)
	{
		ArgumentNullException.ThrowIfNull(message);
		lock (_gate)
		{
			var inSteering = ContainsReference(_steering, message);
			var inFollowUp = !inSteering && ContainsReference(_followUp, message);
			if (!inSteering && !inFollowUp) return false;

			var source = inSteering ? _steering : _followUp;
			var target = steer ? _steering : _followUp;
			if (!ReferenceEquals(source, target))
			{
				Remove(source, message);
				target.Enqueue(message);
			}

			return !promote || PromoteToFront(target, message);
		}
	}

	private static bool ContainsReference(Queue<Message> queue, Message message)
	{
		foreach (var item in queue)
		{
			if (ReferenceEquals(item, message)) return true;
		}

		return false;
	}

	private static bool PromoteToFront(Queue<Message> queue, Message message)
	{
		if (queue.Count == 0) return false;
		var remaining = new List<Message>(queue.Count);
		var found = false;
		while (queue.Count > 0)
		{
			var item = queue.Dequeue();
			if (!found && ReferenceEquals(item, message))
			{
				found = true;
				continue;
			}

			remaining.Add(item);
		}

		if (found) queue.Enqueue(message);
		foreach (var item in remaining)
		{
			queue.Enqueue(item);
		}

		return found;
	}

	public void Steer(Message message)
	{
		lock (_gate)
		{
			_steering.Enqueue(message);
		}
	}

	public void FollowUp(Message message)
	{
		lock (_gate)
		{
			_followUp.Enqueue(message);
		}
	}

	public void Abort()
	{
		CancellationTokenSource? cancellation;
		lock (_gate)
		{
			cancellation = _cancellation;
		}

		// 不要在持有 _gate 时 Cancel：取消回调可能同步推进运行收尾，而收尾需要同一把锁。
		try
		{
			cancellation?.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// 运行刚好结束并释放了 CTS。
		}
	}

	public Task<IReadOnlyList<Message>> PromptAsync(string text, CancellationToken cancellationToken = default) =>
		PromptAsync(
			new UserMessage
			{
				Content = MessageContent.FromText(text),
				Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			},
			cancellationToken);

	public Task<IReadOnlyList<Message>> PromptAsync(Message message, CancellationToken cancellationToken = default) =>
		PromptAsync([message], cancellationToken);

	/// 一轮带多条起始消息：用户消息之后可以跟扩展在 before_agent_start 注入的隐藏上下文。
	public async Task<IReadOnlyList<Message>> PromptAsync(IReadOnlyList<Message> prompts, CancellationToken cancellationToken = default)
	{
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var context = BeginRun(linked);
		try
		{
			return await AgentLoop.RunAsync(
				prompts,
				context,
				BuildConfig(),
				_options.StreamFn,
				EmitAsync,
				linked.Token).ConfigureAwait(false);
		}
		finally
		{
			EndRun();
		}
	}

	public async Task<IReadOnlyList<Message>> ContinueAsync(CancellationToken cancellationToken = default)
	{
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var context = BeginRun(linked);
		try
		{
			return await AgentLoop.ContinueAsync(
				context,
				BuildConfig(),
				_options.StreamFn,
				EmitAsync,
				linked.Token).ConfigureAwait(false);
		}
		finally
		{
			EndRun();
		}
	}

	private AgentContext BeginRun(CancellationTokenSource cancellation)
	{
		lock (_gate)
		{
			if (_isStreaming)
			{
				throw new InvalidOperationException("Agent is already streaming");
			}

			_isStreaming = true;
			_errorMessage = null;
			_cancellation = cancellation;
		}

		return new AgentContext
		{
			Tools = Tools,
			DeclaredTools = DeclaredTools,
			ToolProvider = () => Tools,
			DeclaredToolProvider = () => DeclaredTools,
			Messages = _messages,
		};
	}

	private void EndRun()
	{
		lock (_gate)
		{
			_isStreaming = false;
			_cancellation = null;
		}
	}

	private AgentLoopConfig BuildConfig() => new()
	{
		Model = _options.Model,
		ThinkingLevel = _options.ThinkingLevel,
		Options = _options.Options,
		ConvertToLlm = _options.ConvertToLlm ?? DefaultConvertToLlm,
		TransformContext = _options.TransformContext,
		GetApiKey = _options.GetApiKey,
		ToolExecution = _options.ToolExecution,
		BeforeToolCall = _options.BeforeToolCall,
		AfterToolCall = _options.AfterToolCall,
		MissingToolError = _options.MissingToolError,
		FinishTurn = _options.FinishTurn,
		PrepareRequest = _options.PrepareRequest,
		PrepareNextTurn = _options.PrepareNextTurn,
		WillRetry = _options.WillRetry,
		GetSteeringMessages = DrainSteering,
		GetFollowUpMessages = DrainFollowUp,
	};

	private async ValueTask<IReadOnlyList<Message>> DrainSteering(CancellationToken cancellationToken)
	{
		IReadOnlyList<Message> messages;
		QueueUpdateEvent update;
		lock (_gate)
		{
			messages = Drain(_steering, _steeringMode);
			update = QueueUpdate();
		}

		// 交给模型的那部分已经离开队列：把剩余队列的最新全量发给订阅者（pi 的 queue_update）。
		if (messages.Count > 0)
		{
			await EmitAsync(update).ConfigureAwait(false);
		}

		return await NormalizeDrainedAsync(messages, cancellationToken).ConfigureAwait(false);
	}

	private async ValueTask<IReadOnlyList<Message>> DrainFollowUp(CancellationToken cancellationToken)
	{
		IReadOnlyList<Message> messages;
		QueueUpdateEvent update;
		lock (_gate)
		{
			messages = Drain(_followUp, _followUpMode);
			update = QueueUpdate();
		}

		if (messages.Count > 0)
		{
			await EmitAsync(update).ConfigureAwait(false);
		}

		return await NormalizeDrainedAsync(messages, cancellationToken).ConfigureAwait(false);
	}

	/// 出队的消息按当前模型归一化（图片缩放/转码）。没有钩子或没有消息时原样返回。
	private async ValueTask<IReadOnlyList<Message>> NormalizeDrainedAsync(
		IReadOnlyList<Message> messages,
		CancellationToken cancellationToken)
	{
		if (messages.Count == 0 || _options.NormalizeQueuedMessage is not { } normalize)
		{
			return messages;
		}

		var normalized = new List<Message>(messages.Count);
		foreach (var message in messages)
		{
			normalized.Add(await normalize(message, cancellationToken).ConfigureAwait(false));
		}

		return normalized;
	}

	private QueueUpdateEvent QueueUpdate() => new()
	{
		Steering = _steering.ToList(),
		FollowUp = _followUp.ToList(),
	};

	private static List<Message> Drain(Queue<Message> queue, AgentQueueMode mode)
	{
		if (queue.Count == 0)
		{
			return [];
		}

		if (mode == AgentQueueMode.OneAtATime)
		{
			return [queue.Dequeue()];
		}

		var messages = new List<Message>(queue.Count);
		while (queue.Count > 0)
		{
			messages.Add(queue.Dequeue());
		}

		return messages;
	}

	private async ValueTask EmitAsync(AgentEvent @event)
	{
		// 从尾部找：AgentEnd 的 messages 是整个会话，OfType+LastOrDefault 会枚举并分配一遍。
		if (@event is AgentEndEvent end && LastAssistant(end.Messages) is { } last &&
			last.StopReason is StopReason.Error or StopReason.Aborted)
		{
			lock (_gate)
			{
				_errorMessage = last.ErrorMessage;
			}
		}

		var listeners = _listeners;
		foreach (var listener in listeners)
		{
			await listener(@event).ConfigureAwait(false);
		}
	}

	private static AssistantMessage? LastAssistant(IReadOnlyList<Message> messages)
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

	private sealed class Subscription(Agent agent, Func<AgentEvent, ValueTask> listener) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0)
			{
				return;
			}

			agent.RemoveListener(listener);
		}
	}
}
