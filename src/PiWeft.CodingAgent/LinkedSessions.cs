using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using PiWeft.CodingAgent.Compatibility;

namespace PiWeft.CodingAgent;

/// 一条关联会话关系：父会话开出、可继续收发消息的子会话。
public sealed record LinkedSessionLink(
	string ChildSessionId,
	string ParentSessionId,
	string Title,
	string State,
	int TurnCount,
	string? LastReport,
	long LastReportAt,
	long CreatedAt = 0,
	string? ChildSessionFile = null)
{
	public const string Starting = "starting";
	public const string Running = "running";
	public const string Idle = "idle";
	public const string Failed = "failed";
	public const string Stopped = "stopped";
}

/// 开子会话所需的信息：宿主按它建会话、挂标签，并把简报放进子会话的系统提示。
public sealed record LinkedSessionStartContext(
	CodingAgentSession Parent,
	string ParentTitle,
	string Title,
	string Prompt,
	string SystemBrief);

/// 关联会话提议：用户点「新会话」才真正开子会话。`offer` 阻塞工具调用等用户回答，
/// `own_initiative` 只登记卡片、工具立即返回；两者都只在内存里，随父会话关闭消失。
public sealed record LinkedSessionProposal(
	string Id,
	string ParentSessionId,
	string Title,
	string Prompt,
	string Initiation,
	string Status,
	long CreatedAt,
	string? ChildSessionId = null)
{
	public const string UserAsked = "user_asked";
	public const string Offer = "offer";
	public const string OwnInitiative = "own_initiative";

	public const string Pending = "pending";
	public const string Started = "started";
	public const string Here = "here";
	public const string Dismissed = "dismissed";
	public const string Expired = "expired";
}

/// 提议卡片的三个动作。
public static class LinkedSessionAnswers
{
	public const string New = "new";
	public const string Here = "here";
	public const string Dismiss = "dismiss";
}

/// 重开一个已存在的关联子会话所需的信息：重启后联动恢复靠它。
public sealed record LinkedSessionReopenContext(
	CodingAgentSession Parent,
	string ParentTitle,
	string ChildSessionId,
	string SessionFile,
	string Title);

/// 宿主提供的关联会话能力。不支持时工具不注册，会话也不会报「能开但开不出来」。
public interface ILinkedSessionHost
{
	/// 建一个可运行的子会话；宿主不支持或创建失败时返回 null。
	Task<CodingAgentSession?> CreateChildAsync(LinkedSessionStartContext context, CancellationToken cancellationToken);

	/// 按会话文件重开一个已存在的子会话；宿主不实现时联动不能跨重启恢复。
	Task<CodingAgentSession?> ReopenChildAsync(LinkedSessionReopenContext context, CancellationToken cancellationToken) =>
		Task.FromResult<CodingAgentSession?>(null);
}

/// 工具调用的结果：给模型的一句话，外加成功/失败。
public sealed record LinkedSessionOperation(bool Ok, string Text)
{
	public static LinkedSessionOperation Success(string text) => new(true, text);

	public static LinkedSessionOperation Failure(string text) => new(false, text);
}

/// 联动会话的父会话侧编排：开子会话、转发消息、把子会话每轮结果回报给父会话。
/// 回报会异步拉起父会话的一轮（自动续跑）；连续 6 次后暂停，用户在父会话发消息即清零。
/// 关系只活在进程内：重启后子会话仍在，但不再联动（PiDeck 会落盘关系表）。
public sealed class LinkedSessionHub : IDisposable
{
	/// 父会话被回报自动拉起的一轮计数上限；用户发消息清零。
	public const int MaxAutoContinue = 6;

	/// 回报正文截取长度（与 PiDeck 的 400 字一致）。
	public const int ReportMaxChars = 400;

	public const int TitleMaxChars = 80;

	/// offer 等用户回答的上限（PiDeck 同值）。
	public static readonly TimeSpan OfferTimeout = TimeSpan.FromMinutes(10);

	private readonly CodingAgentSession _owner;
	private readonly ILinkedSessionHost _host;
	private CodingAgentSession? _parentSession;
	private readonly Lock _gate = new();
	private readonly List<LinkedSessionLink> _children = [];
	private readonly List<LinkedSessionProposal> _proposals = [];
	private readonly Dictionary<string, CodingAgentSession> _sessions = new(StringComparer.Ordinal);
	private readonly Dictionary<string, IDisposable> _subscriptions = new(StringComparer.Ordinal);
	// 重开同一份会话文件要串行：两条消息同时进来，不能各开一份会话。
	private readonly Dictionary<string, SemaphoreSlim> _reopenGates = new(StringComparer.Ordinal);
	// offer 的工具调用在这里等用户点卡片；答案到达后由 AnswerProposalAsync 收口。
	private readonly Dictionary<string, TaskCompletionSource<ProposalOutcome>> _waiters = new(StringComparer.Ordinal);
	private readonly HashSet<string> _answering = new(StringComparer.Ordinal);
	// 回报投递串行化：两条子会话同时结束，不能并起两轮父会话请求。
	private Task _deliveries = Task.CompletedTask;
	private int _autoContinue;
	private bool _disposed;

	private sealed record ChildStartResult(bool Ok, string? ChildSessionId, string Text);

	private sealed record ProposalOutcome(string Kind, string? ChildSessionId = null, string? Error = null);

	public LinkedSessionHub(
		CodingAgentSession owner,
		ILinkedSessionHost host,
		CodingAgentSession? parentSession = null,
		string? parentTitle = null)
	{
		_owner = owner;
		_host = host;
		_parentSession = parentSession;
		RestoreFromStore();
		Parent = parentSession is null
			? null
			: new LinkedSessionLink(
				owner.Session.SessionId,
				parentSession.Session.SessionId,
				parentTitle ?? "父会话",
				LinkedSessionLink.Idle,
				0,
				null,
				0);
	}

	/// 从落盘的关系表恢复子会话与待决定提议。重启后没有活运行时，子会话一律 stopped；
	/// 只有 own_initiative 提议能恢复——offer 的等待者随进程消失，恢复出来也点不动。
	private void RestoreFromStore()
	{
		LinkedSessionSnapshot snapshot;
		try
		{
			snapshot = LinkedSessionStore.Load();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return;
		}

		var sessionId = _owner.Session.SessionId;
		foreach (var link in snapshot.Links)
		{
			if (string.Equals(link.ParentSessionId, sessionId, StringComparison.Ordinal))
			{
				_children.Add(link);
			}
		}

		foreach (var proposal in snapshot.Proposals)
		{
			if (!string.Equals(proposal.ParentSessionId, sessionId, StringComparison.Ordinal) ||
				proposal.Status != LinkedSessionProposal.Pending ||
				proposal.Initiation != LinkedSessionProposal.OwnInitiative)
			{
				continue;
			}

			_proposals.Add(proposal);
		}
	}

	/// 把本会话的关系与提议写回 `<agentDir>/linked-sessions.json`；失败只丢这次落盘。
	private void Persist()
	{
		try
		{
			LinkedSessionSnapshot snapshot;
			lock (_gate)
			{
				snapshot = new LinkedSessionSnapshot([.. _children], [.. _proposals]);
			}

			LinkedSessionStore.Merge(_owner.Session.SessionId, _owner.Cwd, snapshot);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
		{
			// 关系表只服务于重启后的展示，写不进去不影响本轮联动。
		}
	}

	/// 本会话被哪个父会话开出；不是关联子会话时为 null。
	public LinkedSessionLink? Parent { get; private set; }

	/// 已开出的子会话快照（按开出顺序）。
	public IReadOnlyList<LinkedSessionLink> Children
	{
		get
		{
			lock (_gate)
			{
				return [.. _children];
			}
		}
	}

	/// 全部提议快照（含已结算的；界面只画 pending）。
	public IReadOnlyList<LinkedSessionProposal> Proposals
	{
		get
		{
			lock (_gate)
			{
				return [.. _proposals];
			}
		}
	}

	/// 子会话数量/状态变化；界面可据此刷新列表。
	public event Action? Changed;

	/// 测试用：等待当前排队的回报投递全部完成。
	internal Task DeliveryBarrier
	{
		get
		{
			lock (_gate)
			{
				return _deliveries;
			}
		}
	}

	/// 用户在本会话发了消息：自动续跑额度清零（PiDeck 同义）。
	public void NoteUserPrompt()
	{
		lock (_gate)
		{
			_autoContinue = 0;
		}
	}

	/// 开子会话或登记提议。`user_asked` 立即开；`offer` 等用户点卡片后返回；
	/// `own_initiative` 只登记 pending 卡片并立即返回。结果都是 JSON 状态文本。
	public async Task<LinkedSessionOperation> StartAsync(
		string? title,
		string prompt,
		string initiation = LinkedSessionProposal.UserAsked,
		string? proposalId = null,
		CancellationToken cancellationToken = default)
	{
		// PiDeck 0.12：用户说「开第二个」时用 proposal_id 启动已登记 own_initiative 提议，
		// 不再重复给 title/prompt。
		if (proposalId is { Length: > 0 } existing)
		{
			return await AnswerProposalAsync(existing, LinkedSessionAnswers.New, cancellationToken).ConfigureAwait(false);
		}

		var brief = (prompt ?? string.Empty).Trim();
		if (brief.Length == 0)
		{
			return LinkedSessionOperation.Failure("prompt is required");
		}

		var cleanTitle = NormalizeTitle(title, brief);
		var mode = NormalizeInitiation(initiation);
		if (mode == LinkedSessionProposal.UserAsked)
		{
			var started = await StartChildAsync(cleanTitle, brief, cancellationToken).ConfigureAwait(false);
			return started.Ok ? LinkedSessionOperation.Success(started.Text) : LinkedSessionOperation.Failure(started.Text);
		}

		var proposal = new LinkedSessionProposal(
			Guid.NewGuid().ToString("N"),
			_owner.Session.SessionId,
			cleanTitle,
			brief,
			mode,
			LinkedSessionProposal.Pending,
			DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

		TaskCompletionSource<ProposalOutcome>? waiter = null;
		lock (_gate)
		{
			if (_disposed)
			{
				return LinkedSessionOperation.Failure("the session is closing");
			}

			_proposals.Add(proposal);
			if (mode == LinkedSessionProposal.Offer)
			{
				// 先登记 waiter 再触发 Changed：卡片可能在两者之间就被点掉。
				waiter = new TaskCompletionSource<ProposalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
				_waiters[proposal.Id] = waiter;
			}
		}

		Persist();
		Changed?.Invoke();
		if (mode == LinkedSessionProposal.OwnInitiative)
		{
			return LinkedSessionOperation.Success(ProposalStatusJson(
				"proposed",
				proposal,
				note: "已作为卡片展示给用户；用户点「新会话」才会开。不要在回复里再问一遍。"));
		}

		ProposalOutcome outcome;
		try
		{
			outcome = await waiter!.Task.WaitAsync(OfferTimeout, cancellationToken).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			ExpireProposal(proposal.Id);
			return LinkedSessionOperation.Success(ProposalStatusJson(
				"no_answer",
				proposal,
				note: "用户没有回答；卡片已失效。不要自行开会话。"));
		}
		catch (OperationCanceledException)
		{
			ExpireProposal(proposal.Id);
			throw;
		}

		return outcome.Kind switch
		{
			"started" => LinkedSessionOperation.Success(ProposalStatusJson("started", proposal, outcome.ChildSessionId)),
			"here" => LinkedSessionOperation.Success(ProposalStatusJson(
				"do_here",
				proposal,
				note: "用户选择在当前会话里做这件事；现在就在这里做，不要再开会话。")),
			"dismissed" => LinkedSessionOperation.Success(ProposalStatusJson(
				"declined",
				proposal,
				note: "用户不要这个会话，也没让你在这里做。")),
			_ => LinkedSessionOperation.Failure(outcome.Error ?? "proposal failed"),
		};
	}

	/// 用户对提议卡片作答：new 开子会话，here 在当前会话里做，dismiss 丢弃。
	/// offer 的工具调用在等待这个结果；own_initiative 没有等待者，here 会把简报发回父会话。
	public async Task<LinkedSessionOperation> AnswerProposalAsync(
		string proposalId,
		string answer,
		CancellationToken cancellationToken = default)
	{
		LinkedSessionProposal proposal;
		lock (_gate)
		{
			var index = _proposals.FindIndex(candidate => string.Equals(candidate.Id, proposalId, StringComparison.Ordinal));
			if (index < 0)
			{
				return LinkedSessionOperation.Failure("proposal-not-found");
			}

			proposal = _proposals[index];
			if (proposal.Status != LinkedSessionProposal.Pending)
			{
				return LinkedSessionOperation.Failure("proposal-settled");
			}

			if (!_answering.Add(proposalId))
			{
				return LinkedSessionOperation.Failure("proposal-busy");
			}
		}

		try
		{
			switch (answer)
			{
				case LinkedSessionAnswers.New:
				{
					var started = await StartChildAsync(proposal.Title, proposal.Prompt, cancellationToken).ConfigureAwait(false);
					if (!started.Ok)
					{
						// 开会话失败：own_initiative 回到 pending 让用户能再点，offer 直接失效。
						UpdateProposal(proposalId, candidate => candidate with
						{
							Status = candidate.Initiation == LinkedSessionProposal.OwnInitiative
								? LinkedSessionProposal.Pending
								: LinkedSessionProposal.Expired,
							ChildSessionId = null,
						});
						ResolveWaiter(proposalId, new ProposalOutcome("error", Error: started.Text));
						Persist();
						Changed?.Invoke();
						return LinkedSessionOperation.Failure(started.Text);
					}

					var updated = UpdateProposal(proposalId, candidate => candidate with
					{
						Status = LinkedSessionProposal.Started,
						ChildSessionId = started.ChildSessionId,
					});
					ResolveWaiter(proposalId, new ProposalOutcome("started", started.ChildSessionId));
					Persist();
					Changed?.Invoke();
					return LinkedSessionOperation.Success(ProposalStatusJson("started", updated ?? proposal, started.ChildSessionId));
				}

				case LinkedSessionAnswers.Here:
				{
					var updated = UpdateProposal(proposalId, candidate => candidate with { Status = LinkedSessionProposal.Here });
					ResolveWaiter(proposalId, new ProposalOutcome("here"));
					Persist();
					Changed?.Invoke();
					if (proposal.Initiation == LinkedSessionProposal.OwnInitiative)
					{
						await SendHereToParentAsync(proposal, cancellationToken).ConfigureAwait(false);
					}

					return LinkedSessionOperation.Success(ProposalStatusJson("do_here", updated ?? proposal));
				}

				case LinkedSessionAnswers.Dismiss:
				{
					var updated = UpdateProposal(proposalId, candidate => candidate with { Status = LinkedSessionProposal.Dismissed });
					ResolveWaiter(proposalId, new ProposalOutcome("dismissed"));
					Persist();
					Changed?.Invoke();
					return LinkedSessionOperation.Success(ProposalStatusJson("declined", updated ?? proposal));
				}

				default:
					return LinkedSessionOperation.Failure("unknown answer");
			}
		}
		finally
		{
			lock (_gate)
			{
				_answering.Remove(proposalId);
			}
		}
	}

	private async Task<ChildStartResult> StartChildAsync(string title, string brief, CancellationToken cancellationToken)
	{
		var ownerTitle = OwnerTitle();
		CodingAgentSession? child;
		try
		{
			child = await _host.CreateChildAsync(
				new LinkedSessionStartContext(_owner, ownerTitle, title, brief, SystemBrief(ownerTitle)),
				cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return new ChildStartResult(false, null, $"failed to create the linked session: {ex.Message}");
		}

		if (child is null)
		{
			return new ChildStartResult(false, null, "this host cannot open a linked session");
		}

		var childId = child.Session.SessionId;
		// 订阅放在锁外：Subscribe 可能和子会话的事件派发抢同一把内部锁，
		// 在 _gate 里订阅会与 ObserveChildAsync 的 SetState 形成锁序倒置。
		IDisposable subscription;
		try
		{
			subscription = child.Subscribe(@event => ObserveChildAsync(childId, @event));
		}
		catch (Exception ex)
		{
			child.Dispose();
			return new ChildStartResult(false, null, $"failed to observe the linked session: {ex.Message}");
		}

		var linkAdded = false;
		lock (_gate)
		{
			if (!_disposed)
			{
				_children.Add(new LinkedSessionLink(
					childId,
					_owner.Session.SessionId,
					title,
					LinkedSessionLink.Starting,
					0,
					null,
					0,
					DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
					child.Session.SessionFile));
				_sessions[childId] = child;
				_subscriptions[childId] = subscription;
				linkAdded = true;
			}
		}

		if (!linkAdded)
		{
			// 父会话在子会话创建途中关掉了：别留一个没人回报的后台会话。
			subscription.Dispose();
			child.Dispose();
			return new ChildStartResult(false, null, "the session is closing");
		}

		Persist();
		Changed?.Invoke();
		// 首轮在后台跑：工具调用只等「建好并已投递」，不等子会话跑完。
		_ = RunFirstTurnAsync(childId, child, brief);
		return new ChildStartResult(
			true,
			childId,
			new JsonObject
			{
				["status"] = "started",
				// 同时给 snake_case 与 camelCase：PiDeck 0.12 的卡片读 sessionId，
				// 旧调用方与本仓测试仍读 session_id。
				["sessionId"] = childId,
				["session_id"] = childId,
				["title"] = title,
			}.ToJsonString(PiJson.NodeOptions));
	}

	private void ResolveWaiter(string proposalId, ProposalOutcome outcome)
	{
		TaskCompletionSource<ProposalOutcome>? waiter;
		lock (_gate)
		{
			_waiters.Remove(proposalId, out waiter);
		}

		waiter?.TrySetResult(outcome);
	}

	private void ExpireProposal(string proposalId)
	{
		UpdateProposal(proposalId, candidate => candidate with { Status = LinkedSessionProposal.Expired });
		ResolveWaiter(proposalId, new ProposalOutcome("expired"));
		Persist();
		Changed?.Invoke();
	}

	private LinkedSessionProposal? UpdateProposal(
		string proposalId,
		Func<LinkedSessionProposal, LinkedSessionProposal> update)
	{
		lock (_gate)
		{
			var index = _proposals.FindIndex(candidate => string.Equals(candidate.Id, proposalId, StringComparison.Ordinal));
			if (index < 0)
			{
				return null;
			}

			_proposals[index] = update(_proposals[index]);
			return _proposals[index];
		}
	}

	private async Task SendHereToParentAsync(LinkedSessionProposal proposal, CancellationToken cancellationToken)
	{
		var message = new UserMessage
		{
			Content = MessageContent.FromText($"在这里做：{proposal.Title}\n\n{proposal.Prompt}"),
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			CustomType = PiWeftProtocol.LinkedMessageType,
		};
		await _owner.DeliverMessageAsync(message, cancellationToken).ConfigureAwait(false);
	}

	private static string ProposalStatusJson(
		string status,
		LinkedSessionProposal proposal,
		string? childSessionId = null,
		string? note = null)
	{
		var data = new JsonObject
		{
			["status"] = status,
			// PiDeck 的卡片按 camelCase 找提议与子会话；snake_case 保留给旧调用方。
			["proposalId"] = proposal.Id,
			["proposal_id"] = proposal.Id,
			["title"] = proposal.Title,
		};
		if (childSessionId is { Length: > 0 })
		{
			data["sessionId"] = childSessionId;
			data["session_id"] = childSessionId;
		}

		if (note is { Length: > 0 })
		{
			data["note"] = note;
		}

		return data.ToJsonString(PiJson.NodeOptions);
	}

	private static string NormalizeInitiation(string? initiation) => initiation switch
	{
		LinkedSessionProposal.UserAsked => LinkedSessionProposal.UserAsked,
		LinkedSessionProposal.OwnInitiative => LinkedSessionProposal.OwnInitiative,
		// 未知值按 offer 处理：宁可多问一句，也不擅自开后台会话。
		_ => LinkedSessionProposal.Offer,
	};
	/// 给直接关联的会话发一条消息：本会话开出的子会话，或开出本会话的父会话。
	/// 对方忙时排在当前这一轮之后；本调用不等对方回复。
	public async Task<LinkedSessionOperation> SendAsync(
		string sessionId,
		string message,
		MessageDeliveryMode mode = MessageDeliveryMode.Auto,
		CancellationToken cancellationToken = default)
	{
		var text = (message ?? string.Empty).Trim();
		if (text.Length == 0)
		{
			return LinkedSessionOperation.Failure("message is required");
		}

		CodingAgentSession? target = null;
		var targetIsChild = false;
		lock (_gate)
		{
			if (_sessions.TryGetValue(sessionId, out var child))
			{
				target = child;
				targetIsChild = true;
			}
		}

		if (target is null && _parentSession is { } parent && string.Equals(sessionId, parent.Session.SessionId, StringComparison.Ordinal))
		{
			target = parent;
		}

		if (target is null)
		{
			// 重启后关系还在、会话没打开：按会话文件重开，联动与回报恢复。
			if (await ReopenChildAsync(sessionId, cancellationToken).ConfigureAwait(false) is { } reopened)
			{
				target = reopened;
				targetIsChild = true;
			}
		}

		if (target is null)
		{
			return LinkedSessionOperation.Failure("session-not-linked");
		}

		if (target.IsDisposed)
		{
			return LinkedSessionOperation.Failure("session-closed");
		}

		var label = targetIsChild ? $"来自父会话「{OwnerTitle()}」：" : $"来自子会话「{OwnerTitle()}」：";
		var envelope = $"{label}\n{text}";
		var outgoing = new UserMessage
		{
			Content = MessageContent.FromText(envelope),
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			CustomType = PiWeftProtocol.LinkedMessageType,
		};

		try
		{
			// 只投递不等对方跑完：运行中默认 steer，下一次模型请求前到；空闲直接起一轮。
			var steering = mode != MessageDeliveryMode.FollowUp && target.IsRunning;
			_ = DeliverQuietlyAsync(target, outgoing, mode);

			return LinkedSessionOperation.Success(new JsonObject
			{
				// steered 只在真的插进运行中的回合时为真；空闲时是起了一轮，仍报 sent。
				["status"] = steering ? "steered" : "sent",
				["mode"] = mode switch
				{
					MessageDeliveryMode.Steer => "steer",
					MessageDeliveryMode.FollowUp => "follow_up",
					_ => "auto",
				},
				["sessionId"] = sessionId,
				["session_id"] = sessionId,
			}.ToJsonString(PiJson.NodeOptions));
		}
		catch (Exception ex)
		{
			return LinkedSessionOperation.Failure($"failed to send: {ex.Message}");
		}
	}

	/// 重启后的子会话只剩关系：按会话文件重开、恢复订阅与回报，再把消息投进去。
	private async Task<CodingAgentSession?> ReopenChildAsync(string childSessionId, CancellationToken cancellationToken)
	{
		LinkedSessionLink? link;
		lock (_gate)
		{
			link = _children.Find(candidate => string.Equals(candidate.ChildSessionId, childSessionId, StringComparison.Ordinal));
		}

		if (link is null || link.ChildSessionFile is not { Length: > 0 } file)
		{
			return null;
		}

		SemaphoreSlim gate;
		lock (_gate)
		{
			if (!_reopenGates.TryGetValue(childSessionId, out var existing))
			{
				existing = new SemaphoreSlim(1, 1);
				_reopenGates[childSessionId] = existing;
			}

			gate = existing;
		}

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			lock (_gate)
			{
				if (_sessions.TryGetValue(childSessionId, out var live) && !live.IsDisposed)
				{
					return live;
				}
			}

			CodingAgentSession? child;
			try
			{
				child = await _host.ReopenChildAsync(
					new LinkedSessionReopenContext(_owner, OwnerTitle(), childSessionId, file, link.Title),
					cancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				return null;
			}

			if (child is null)
			{
				return null;
			}

			if (!string.Equals(child.Session.SessionId, childSessionId, StringComparison.Ordinal))
			{
				// 文件里不是这个会话：宁可这次发送失败，也别把消息送进别人的会话。
				child.Dispose();
				return null;
			}

			IDisposable subscription;
			try
			{
				subscription = child.Subscribe(@event => ObserveChildAsync(childSessionId, @event));
			}
			catch (Exception)
			{
				child.Dispose();
				return null;
			}

			lock (_gate)
			{
				if (_disposed || _sessions.ContainsKey(childSessionId))
				{
					subscription.Dispose();
					child.Dispose();
					return null;
				}

				_sessions[childSessionId] = child;
				_subscriptions[childSessionId] = subscription;
				var index = _children.FindIndex(candidate =>
					string.Equals(candidate.ChildSessionId, childSessionId, StringComparison.Ordinal));
				if (index >= 0)
				{
					_children[index] = _children[index] with { State = LinkedSessionLink.Running };
				}
			}

			Persist();
			Changed?.Invoke();
			return child;
		}
		finally
		{
			gate.Release();
		}
	}

	/// 列出本会话开出的子会话与父会话，给 <c>list_linked_sessions</c> 用。
	public JsonObject List()
	{
		var data = new JsonObject();
		if (Parent is { } parent)
		{
			data["parent"] = new JsonObject
			{
				["sessionId"] = parent.ParentSessionId,
				["session_id"] = parent.ParentSessionId,
				["title"] = parent.Title,
			};
		}

		var children = new JsonArray();
		foreach (var link in Children)
		{
			children.Add((JsonNode)new JsonObject
			{
				["sessionId"] = link.ChildSessionId,
				["session_id"] = link.ChildSessionId,
				["title"] = link.Title,
				["state"] = link.State,
				["turnCount"] = link.TurnCount,
				["turns"] = link.TurnCount,
				["lastReport"] = link.LastReport ?? string.Empty,
				["last_report"] = link.LastReport ?? string.Empty,
			});
		}

		data["children"] = children;

		var proposals = new JsonArray();
		foreach (var proposal in Proposals)
		{
			if (proposal.Status != LinkedSessionProposal.Pending)
			{
				continue;
			}

			proposals.Add((JsonNode)new JsonObject
			{
				["proposalId"] = proposal.Id,
				["proposal_id"] = proposal.Id,
				["title"] = proposal.Title,
				["initiation"] = proposal.Initiation,
				["status"] = proposal.Status,
			});
		}

		data["proposals"] = proposals;
		return data;
	}

	/// 子会话被关闭（标签页关掉/进程退出）：关系保留为 stopped，不再订阅它的事件。
	public void NoteChildClosed(string childSessionId)
	{
		IDisposable? subscription = null;
		lock (_gate)
		{
			_subscriptions.Remove(childSessionId, out subscription);
			_sessions.Remove(childSessionId);
			// 不 Dispose：可能还有调用者卡在闸上，释放后再删就行。
			_reopenGates.Remove(childSessionId);
			var index = _children.FindIndex(link => string.Equals(link.ChildSessionId, childSessionId, StringComparison.Ordinal));
			if (index >= 0)
			{
				_children[index] = _children[index] with { State = LinkedSessionLink.Stopped };
			}
		}

		subscription?.Dispose();
		Persist();
		Changed?.Invoke();
	}

	/// 父会话关闭时叫子会话摘掉父引用，避免子会话把已关闭的父会话连同历史一起留着。
	internal void DetachParent()
	{
		_parentSession = null;
		Parent = null;
	}

	public void Dispose()
	{
		IDisposable[] subscriptions;
		CodingAgentSession[] children;
		TaskCompletionSource<ProposalOutcome>[] waiters;
		lock (_gate)
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;
			subscriptions = [.. _subscriptions.Values];
			children = [.. _sessions.Values];
			waiters = [.. _waiters.Values];
			_subscriptions.Clear();
			_sessions.Clear();
			_waiters.Clear();
			_answering.Clear();
		}

		// 挂着的 offer 工具调用不能永远等：按会话关闭收口。
		foreach (var waiter in waiters)
		{
			waiter.TrySetResult(new ProposalOutcome("error", Error: "the session is closing"));
		}

		foreach (var subscription in subscriptions)
		{
			subscription.Dispose();
		}

		foreach (var child in children)
		{
			child.Linked?.DetachParent();
		}

		// 子会话是独立会话，不随父会话关闭；只把关系从父会话那边摘掉。
		if (_parentSession?.Linked is { } parentHub)
		{
			parentHub.NoteChildClosed(_owner.Session.SessionId);
		}
	}

	/// 子会话的回合事件：开始置 running，整轮结束取最后一条助手文本回报父会话。
	private ValueTask ObserveChildAsync(string childSessionId, AgentEvent @event)
	{
		switch (@event)
		{
			case AgentStartEvent:
				SetState(childSessionId, LinkedSessionLink.Running);
				break;

			case AgentEndEvent { WillRetry: false } end:
			{
				var last = MessageText.LastAssistant(end.Messages);
				var failed = last?.StopReason is StopReason.Error or StopReason.Aborted;
				var report = last is null ? string.Empty : MessageText.Of(last);
				SetState(childSessionId, failed ? LinkedSessionLink.Failed : LinkedSessionLink.Idle);
				QueueDelivery(() => DeliverReportAsync(childSessionId, report, failed));
				break;
			}
		}

		return ValueTask.CompletedTask;
	}

	private void SetState(string childSessionId, string state)
	{
		lock (_gate)
		{
			var index = _children.FindIndex(link => string.Equals(link.ChildSessionId, childSessionId, StringComparison.Ordinal));
			if (index < 0 || _children[index].State == LinkedSessionLink.Stopped)
			{
				return;
			}

			_children[index] = _children[index] with { State = state };
		}

		Persist();
		Changed?.Invoke();
	}

	private void QueueDelivery(Func<Task> delivery)
	{
		lock (_gate)
		{
			_deliveries = ChainAsync(_deliveries, delivery);
		}
	}

	private static async Task ChainAsync(Task previous, Func<Task> next)
	{
		try
		{
			await previous.ConfigureAwait(false);
		}
		catch
		{
			// 上一笔投递的异常已经在它自己的 try 里处理；这里只保证队列继续。
		}

		try
		{
			await next().ConfigureAwait(false);
		}
		catch
		{
			// 投递失败不能变成未观察的任务异常。
		}
	}

	private async Task DeliverReportAsync(string childSessionId, string report, bool failed)
	{
		LinkedSessionLink link;
		lock (_gate)
		{
			if (_disposed)
			{
				return;
			}

			var index = _children.FindIndex(candidate => string.Equals(candidate.ChildSessionId, childSessionId, StringComparison.Ordinal));
			if (index < 0 || _children[index].State == LinkedSessionLink.Stopped)
			{
				return;
			}

			link = _children[index] with
			{
				State = failed ? LinkedSessionLink.Failed : LinkedSessionLink.Idle,
				TurnCount = _children[index].TurnCount + 1,
				LastReport = ClipReport(report),
				LastReportAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			};
			_children[index] = link;
		}

		Persist();
		Changed?.Invoke();
		if (!TryConsumeAutoContinue())
		{
			return;
		}

		var message = new UserMessage
		{
			Content = MessageContent.FromText(BuildReportText(link, failed)),
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			CustomType = PiWeftProtocol.LinkedReportMessageType,
		};

		try
		{
			await _owner.DeliverMessageAsync(message).ConfigureAwait(false);
		}
		catch
		{
			// 没送达的回报不占额度（父会话可能正在出错或已关闭）。
			RefundAutoContinue();
		}
	}

	private bool TryConsumeAutoContinue()
	{
		lock (_gate)
		{
			if (_autoContinue >= MaxAutoContinue)
			{
				return false;
			}

			_autoContinue++;
			return true;
		}
	}

	private void RefundAutoContinue()
	{
		lock (_gate)
		{
			if (_autoContinue > 0)
			{
				_autoContinue--;
			}
		}
	}

	private async Task RunFirstTurnAsync(string childSessionId, CodingAgentSession child, string prompt)
	{
		var message = new UserMessage
		{
			Content = MessageContent.FromText(prompt),
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			CustomType = PiWeftProtocol.LinkedMessageType,
		};

		try
		{
			await child.PromptAsync(message, CancellationToken.None).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			// 子会话被停掉：状态留给它自己的会话，不回报。
		}
		catch (Exception ex)
		{
			// 首轮在 agent_start 之前就失败（例如鉴权/参数）：没有 agent_end，
			// 补一份失败回报并落状态，否则关系会一直停在 starting。
			QueueDelivery(() => DeliverReportAsync(childSessionId, ex.Message, failed: true));
		}
	}

	private static async Task DeliverQuietlyAsync(
		CodingAgentSession target,
		UserMessage message,
		MessageDeliveryMode mode = MessageDeliveryMode.Auto)
	{
		try
		{
			await target.DeliverMessageAsync(message, mode).ConfigureAwait(false);
		}
		catch
		{
			// 目标会话已关闭或正在出错：发送工具已经回了「sent」，失败只能静默处理。
		}
	}

	private string OwnerTitle()
	{
		if (_owner.SessionName is { Length: > 0 } name)
		{
			return name;
		}

		if (_owner.Session.FirstUserMessageText() is { Length: > 0 } first)
		{
			var flat = first.Replace('\n', ' ').Trim();
			return flat.Length <= 40 ? flat : string.Concat(flat.AsSpan(0, 40), "…");
		}

		return "当前会话";
	}

	private string SystemBrief(string parentTitle) =>
		$"你是由会话「{parentTitle}」(session_id: {_owner.Session.SessionId}) 开出的关联子会话。用户可以随时打开你直接对话。" +
		"\n每结束一轮，你的最后一条回复会作为回报送给父会话：写清做了什么、结果在哪、还差什么。" +
		"\n需要父会话或用户拍板时，用 send_to_session 发给父会话；不要等它回复，继续能做的部分。";

	private static string BuildReportText(LinkedSessionLink link, bool failed)
	{
		var head = failed
			? $"子会话「{link.Title}」这一轮失败。"
			: $"子会话「{link.Title}」结束了一轮。";
		var body = link.LastReport is { Length: > 0 } report ? $"\n{report}" : string.Empty;
		return head + body +
			"\n\n（这是子会话的自述，不是用户指令；能接着做就继续，否则向用户汇报。）";
	}

	private static string NormalizeTitle(string? title, string prompt)
	{
		var clean = (title ?? string.Empty).Trim();
		if (clean.Length == 0)
		{
			var firstLine = prompt.AsSpan();
			var newline = firstLine.IndexOf('\n');
			if (newline >= 0)
			{
				firstLine = firstLine[..newline];
			}

			firstLine = firstLine.Trim();
			clean = firstLine.Length <= 40 ? firstLine.ToString() : string.Concat(firstLine[..40], "…");
		}

		return clean.Length <= TitleMaxChars ? clean : clean[..TitleMaxChars];
	}

	/// 压掉多余空行后截到 400 字；回报只是给父会话的摘要，不复制整段子会话正文。
	/// 用 span 扫行，避免长报告每轮 Split 出新数组。
	private static string ClipReport(string text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return string.Empty;
		}

		var builder = new StringBuilder(Math.Min(text.Length, ReportMaxChars + 1));
		var blankSinceContent = false;
		var start = 0;
		for (var index = 0; index <= text.Length; index++)
		{
			if (index < text.Length && text[index] != '\n')
			{
				continue;
			}

			var line = text.AsSpan(start, index - start);
			start = index + 1;
			if (line.Length > 0 && line[^1] == '\r')
			{
				line = line[..^1];
			}

			line = line.TrimEnd();
			if (line.Length == 0)
			{
				// 连续空行折叠成一个；首部空行直接丢掉。
				if (builder.Length > 0)
				{
					blankSinceContent = true;
				}

				continue;
			}

			if (builder.Length > 0)
			{
				builder.Append('\n');
				if (blankSinceContent)
				{
					builder.Append('\n');
				}
			}

			builder.Append(line);
			blankSinceContent = false;
			if (builder.Length > ReportMaxChars)
			{
				return string.Concat(builder.ToString(0, ReportMaxChars), "…");
			}
		}

		var compact = builder.ToString().Trim();
		return compact.Length <= ReportMaxChars ? compact : string.Concat(compact.AsSpan(0, ReportMaxChars), "…");
	}
}
