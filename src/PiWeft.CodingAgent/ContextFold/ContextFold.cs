using System.Diagnostics.CodeAnalysis;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>最近一次请求的折叠结果，供工具与界面读取。</summary>
public sealed record FoldTurn(
	FoldState State,
	FoldRecommendation Recommendation,
	FoldNudgeDecision Nudge,
	IReadOnlyList<FoldItem> Items,
	IReadOnlyList<FoldItem> View,
	long RawTokens,
	long ViewTokens);

/// <summary>
/// 会话级折叠层：把会话投影折成请求视图，并按需注入 nudge。
/// 状态与引用映射按会话修订号缓存；每次请求只重建变化的部分。
/// </summary>
public sealed class FoldEngine(Func<SessionManager?> session, Func<FoldConfig> config)
{
	private readonly Lock _gate = new();

	/// <summary>工具侧把“读快照→应用→落盘”当成一次事务时用的锁。</summary>
	public Lock SyncRoot { get; } = new();
	private FoldState? _state;
	private string? _foldMarker;
	private FoldRefMap? _refs;
	private SessionManager? _cachedSession;
	private SessionManager? _refsSession;
	private long _refsRevision = -1;
	private int _refsEntryCount;
	private string? _refsLastEntryId;
	private long _lastTurnRevision = -1;
	private readonly Dictionary<string, FoldItem> _itemCache = new(StringComparer.Ordinal);
	private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
	private SessionManager? _itemSession;
	private FoldStatus? _status;
	private bool _statusInitialized;
	private long _statusRevision = -1;

	/// 测试与诊断用：真正落到整份重算的次数。缓存命中时不该增长。
	internal long StatusRecomputes;
	private FoldTurn? _lastTurn;
	private int _stateBranchCount;
	private string? _stateLastEntryId;

	/// <summary>当前分支的折叠状态；消息追加不会让它重新读盘。</summary>
	public FoldState State
	{
		get
		{
			lock (_gate)
			{
				var manager = CurrentSession();
				if (manager is null)
				{
					return _state ?? new FoldState();
				}

				EnsureState(manager);
				return _state!;
			}
		}
	}

	/// <summary>最近一次请求的折叠结果；还没跑过请求时按需计算。</summary>
	public FoldTurn? LastTurn => _lastTurn;

	/// <summary>当前模型对应的折叠策略。</summary>
	public FoldConfig CurrentConfig => config();

	/// <summary>
	/// 只在“换会话”或“折叠快照条目变了”时重新加载状态。普通消息追加会改修订号，
	/// 但快照没变：此时重新读盘会把 nudge 节流与存活计数冲掉，导致每轮重复注入提示。
	/// </summary>
	[MemberNotNull(nameof(_state))]
	private void EnsureState(SessionManager manager)
	{
		var branch = manager.GetBranch();
		if (_state is not null && ReferenceEquals(_cachedSession, manager))
		{
			// 分支只在尾部追加时，只看新增的条目有没有新的折叠快照；没有就保留内存状态。
			var appended = branch.Count >= _stateBranchCount &&
				(_stateBranchCount == 0 ||
					string.Equals(branch[_stateBranchCount - 1].Id, _stateLastEntryId, StringComparison.Ordinal));
			if (appended)
			{
				var marker = FoldStore.LatestSnapshotId(branch, _stateBranchCount);
				if (marker is null)
				{
					_stateBranchCount = branch.Count;
					_stateLastEntryId = branch.Count > 0 ? branch[^1].Id : null;
					return;
				}
			}
		}

		var loaded = FoldStore.LoadWithMarker(branch);
		_state = loaded.State;
		_foldMarker = loaded.Marker;
		_cachedSession = manager;
		_stateBranchCount = branch.Count;
		_stateLastEntryId = branch.Count > 0 ? branch[^1].Id : null;
	}

	private void EnsureRefs(SessionManager manager)
	{
		var revision = manager.Revision;
		if (_refs is not null && ReferenceEquals(_refsSession, manager) && _refsRevision == revision)
		{
			return;
		}

		var entries = manager.Entries;
		var start = 0;
		if (!ReferenceEquals(_refsSession, manager))
		{
			_refs = new FoldRefMap();
			_refsSession = manager;
		}
		else if (entries.Count >= _refsEntryCount)
		{
			// 文件顺序追加：只补尾部的新条目。分支切换不增条目，末尾 id 不变，直接跳过。
			var lastId = entries.Count > 0 ? entries[^1].Id : null;
			start = string.Equals(lastId, _refsLastEntryId, StringComparison.Ordinal) ? entries.Count : _refsEntryCount;
		}

		// 只补新条目：整表重建会每轮分配一份引用字典，旧引用也没有必要重算。
		FoldRefs.Extend(entries, _refs!, start);
		_refsEntryCount = entries.Count;
		_refsLastEntryId = entries.Count > 0 ? entries[^1].Id : null;
		_refsRevision = revision;
	}

	/// <summary>把投影消息折成请求视图：剪枝、插摘要、注入 nudge、打引用标签。</summary>
	public IReadOnlyList<Message> Transform(
		IReadOnlyList<Message> messages,
		IReadOnlyList<string?> entryIds,
		out string nudgeText)
	{
		nudgeText = string.Empty;
		var manager = CurrentSession();
		if (manager is null)
		{
			return messages;
		}

		FoldTurn turn;
		lock (_gate)
		{
			EnsureState(manager);
			EnsureRefs(manager);
			_cachedSession = manager;

			var current = config();
			var items = ItemsFor(manager, messages, entryIds);
			SyncBlocks(_state, items);
			AdvanceSurvival(_state, current.PromotionThreshold);
			var covered = _state.CoveredMessageIds();

			var recommendation = FoldRanges.Build(items, _state, current, covered);
			var rawTokens = FoldItems.SumTokens(items);
			var warnings = new List<string>();
			var view = FoldPrune.BuildView(items, _state, current, warnings, covered, recommendation.ZoneRefs);
			var viewTokens = FoldItems.SumTokens(view);
			if (FoldActions.ShouldTruncate(current, viewTokens))
			{
				view = FoldActions.Truncate(view, current, viewTokens);
				viewTokens = FoldItems.SumTokens(view);
			}

			var nudge = FoldNudge.Decide(_state, current, view, recommendation, viewTokens);

			nudgeText = FoldNudge.Render(nudge, _state, current, view, items, viewTokens);
			turn = new FoldTurn(_state, recommendation, nudge, items, view, rawTokens, viewTokens);
			// 修订号只读一次：两次读取之间若又追加了条目，这一轮的数值就配上了更新的修订号，
			// 界面会拿旧快照当新的。
			var revision = manager.Revision;
			_lastTurn = turn;
			_lastTurnRevision = revision;
			_status = StatusOf(_state, turn.RawTokens, turn.ViewTokens);
			_statusInitialized = true;
			_statusRevision = revision;
		}

		var rendered = new List<Message>(turn.View.Count + 1);
		foreach (var item in turn.View)
		{
			var message = FoldCcr.ViewMessage(item);
			if (message is null)
			{
				continue;
			}

			rendered.Add(item.Ref is { Length: > 0 } reference && item.Kind != FoldKind.Summary
				? item.Tagged(reference, item.Tokens, FoldText.TypeName(item)) ?? message
				: message);
		}

		if (nudgeText.Length > 0)
		{
			rendered.Add(new UserMessage
			{
				Content = MessageContent.FromText(nudgeText),
				CustomType = "context-fold-nudge",
				Display = false,
				Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			});
		}

		return rendered;
	}

	/// <summary>缓存保温用：只渲染请求视图，不注入 nudge，也不推进任何状态。</summary>
	public IReadOnlyList<Message> WarmView(IReadOnlyList<Message> messages, IReadOnlyList<string?> entryIds)
	{
		var manager = CurrentSession();
		if (manager is null)
		{
			return messages;
		}

		FoldTurn turn;
		lock (_gate)
		{
			EnsureState(manager);
			EnsureRefs(manager);
			_cachedSession = manager;

			var current = config();
			var items = ItemsFor(manager, messages, entryIds);
			SyncBlocks(_state, items);
			var covered = _state.CoveredMessageIds();
			// 保温只渲染视图：候选区间是 nudge/status 的输入，这里不需要。
			var recommendation = new FoldRecommendation
			{
				Compressible = [],
				Protected = [],
				ZoneRefs = [],
				ProtectedIds = [],
			};
			var nudge = new FoldNudgeDecision(false, null, string.Empty, [], [], [], 0, 0, 0, 0, 0);
			var warnings = new List<string>();
			// 保温不需要推荐，但保护区必须真算：空集合会把最近区的大输出也换掉。
			var view = FoldPrune.BuildView(items, _state, current, warnings, covered);
			var rawTokens = FoldItems.SumTokens(items);
			var viewTokens = FoldItems.SumTokens(view);
			if (FoldActions.ShouldTruncate(current, viewTokens))
			{
				view = FoldActions.Truncate(view, current, viewTokens);
				viewTokens = FoldItems.SumTokens(view);
			}

			turn = new FoldTurn(_state, recommendation, nudge, items, view, rawTokens, viewTokens);
		}

		var rendered = new List<Message>(turn.View.Count);
		foreach (var item in turn.View)
		{
			var message = FoldCcr.ViewMessage(item);
			if (message is null)
			{
				continue;
			}

			rendered.Add(item.Ref is { Length: > 0 } reference && item.Kind != FoldKind.Summary
				? item.Tagged(reference, item.Tokens, FoldText.TypeName(item)) ?? message
				: message);
		}

		return rendered;
	}

	/// <summary>给界面用的只读快照；没有任何块时返回 <see langword="null"/>。</summary>
	public FoldStatus? Status()
	{
		var manager = CurrentSession();
		if (manager is null)
		{
			return null;
		}

		// 请求路径每轮刷新缓存；界面直接读，只有首次或换会话才进 _gate 重算。
		lock (_gate)
		{
			if (_statusInitialized && ReferenceEquals(_cachedSession, manager) && _statusRevision == manager.Revision)
			{
				return _status;
			}

			// 上一轮请求算过同样的输入：直接复用它的数值，别再摊一遍整份投影。
			if (_lastTurn is { } last && _state is { } state &&
				ReferenceEquals(_cachedSession, manager) && _lastTurnRevision == manager.Revision)
			{
				_status = StatusOf(state, last.RawTokens, last.ViewTokens);
				_statusInitialized = true;
				_statusRevision = manager.Revision;
				return _status;
			}

			// 重开或换会话时没有上一轮请求的数值：先按当前分支算一次完整快照，
			// 但不能顺手改 nudge 节流，否则界面看一眼就会把该注入的提示吞掉。
			StatusRecomputes++;
			_ = SnapshotLocked(manager, updateNudge: false);
			return _status;
		}
	}

	private static FoldStatus? StatusOf(FoldState state, long rawTokens, long viewTokens) =>
		state.Blocks.Count == 0
			? null
			: new FoldStatus(
				state.ActiveBlocks.Count(static block => !block.Retired),
				state.Blocks.Count,
				state.TokensCompressed,
				rawTokens,
				viewTokens,
				state.CompressionCount,
				state.ActiveBlocks.Count(static block => block.Retired),
				[.. state.Blocks]);

	/// <summary>工具侧使用：当前分支上的完整投影（未剪枝）与推荐。只读，不推进 nudge 节流。</summary>
	public FoldTurn Snapshot()
	{
		var manager = CurrentSession();
		if (manager is null)
		{
			throw new InvalidOperationException("No active session for context folding.");
		}

		lock (_gate)
		{
			// acp_status / search_context / decompress 都走这里。工具描述让模型压缩前先看状态，
			// 若在这里推进 LastNudgeShownTokens，下一次请求的增长就从当前值算起，提示被吞掉一轮。
			return SnapshotLocked(manager, updateNudge: false);
		}
	}

	private FoldTurn SnapshotLocked(SessionManager manager, bool updateNudge)
	{
		if (updateNudge && _lastTurn is { } turn && ReferenceEquals(_cachedSession, manager) && _lastTurnRevision == manager.Revision)
		{
			return turn;
		}

		EnsureState(manager);
		EnsureRefs(manager);
		var current = config();
		var projection = manager.BuildProjectedMessages();
		var ids = manager.BuildProjectedMessageIds();
		var items = ItemsFor(manager, projection, ids);
		SyncBlocks(_state, items);
		var covered = _state.CoveredMessageIds();
		var recommendation = FoldRanges.Build(items, _state, current, covered);
		var rawTokens = FoldItems.SumTokens(items);
		var warnings = new List<string>();
		var view = FoldPrune.BuildView(items, _state, current, warnings, covered, recommendation.ZoneRefs);
		var viewTokens = FoldItems.SumTokens(view);
		if (FoldActions.ShouldTruncate(current, viewTokens))
		{
			view = FoldActions.Truncate(view, current, viewTokens);
			viewTokens = FoldItems.SumTokens(view);
		}

		var nudge = updateNudge
			? FoldNudge.Decide(_state, current, view, recommendation, viewTokens)
			: new FoldNudgeDecision(false, null, string.Empty, [], [], [], 0, 0, 0, 0, 0);
		var snapshot = new FoldTurn(_state, recommendation, nudge, items, view, rawTokens, viewTokens);
		if (updateNudge)
		{
			_lastTurn = snapshot;
			_lastTurnRevision = manager.Revision;
		}

		_status = StatusOf(_state, rawTokens, snapshot.ViewTokens);
		_statusInitialized = true;
		_statusRevision = manager.Revision;
		return snapshot;
	}

	/// <summary>工具改完状态后落盘并刷新缓存。</summary>
	public void Commit(FoldState state)
	{
		var manager = CurrentSession();
		if (manager is null)
		{
			throw new InvalidOperationException("No active session for context folding.");
		}

		var marker = FoldStore.Save(manager, state);
		lock (_gate)
		{
			_state = state;
			_cachedSession = manager;
			_foldMarker = marker;
			var branch = manager.GetBranch();
			_stateBranchCount = branch.Count;
			_stateLastEntryId = branch.Count > 0 ? branch[^1].Id : null;
			_lastTurn = null;
			_lastTurnRevision = -1;
			_statusInitialized = false;
			// 提交改变了视图；按新状态重算一次 raw/view，别让统计面板继续显示提交前的比值。
			_ = SnapshotLocked(manager, updateNudge: false);
		}
	}

	/// <summary>按条目 id 复用上一个修订的折叠条目，只有新消息与变了消息才重建。</summary>
	private List<FoldItem> ItemsFor(
		SessionManager manager,
		IReadOnlyList<Message> messages,
		IReadOnlyList<string?> entryIds)
	{
		if (!ReferenceEquals(_itemSession, manager))
		{
			_itemCache.Clear();
			_itemSession = manager;
		}

		return FoldItems.Build(messages, entryIds, _refs!, _itemCache, _seenKeys);
	}

	private SessionManager? CurrentSession() => session();

	private static void SyncBlocks(FoldState state, IReadOnlyList<FoldItem> items)
	{
		if (state.Blocks.Count == 0)
		{
			return;
		}

		var present = new HashSet<string>(items.Count, StringComparer.Ordinal);
		foreach (var item in items)
		{
			present.Add(item.Id);
		}

		foreach (var block in state.Blocks)
		{
			if (!block.Active)
			{
				continue;
			}

			// 块覆盖的条目全部离开投影（宿主压缩或分支改写）时停用；内容还在状态里，可解压。
			if (!block.EffectiveMessageIds.Any(present.Contains))
			{
				block.Active = false;
			}
		}
	}

	private static void AdvanceSurvival(FoldState state, int threshold)
	{
		if (threshold < 1)
		{
			return;
		}

		foreach (var block in state.Blocks)
		{
			if (!block.Active)
			{
				continue;
			}

			block.SurvivedCount++;
			if (block.SurvivedCount >= threshold)
			{
				block.OldGeneration = true;
			}
		}
	}
}
