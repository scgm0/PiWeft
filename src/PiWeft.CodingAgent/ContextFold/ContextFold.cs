using System.Diagnostics.CodeAnalysis;
using PiWeft.Ai;
using PiWeft.CodingAgent.Compaction;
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
public sealed class FoldEngine(
	Func<SessionManager?> session,
	Func<FoldConfig> config,
	Func<(IReadOnlyList<Message> Messages, IReadOnlyList<string?> EntryIds)>? projection = null)
{
	private readonly Lock _gate = new();

	/// <summary>工具侧把“读快照→应用→落盘”当成一次事务时用的锁。</summary>
	public Lock SyncRoot { get; } = new();
	private FoldState? _state;
	private FoldRefMap? _refs;
	private SessionManager? _cachedSession;
	private SessionManager? _refsSession;
	private long _refsRevision = -1;
	private int _refsEntryCount;
	private string? _refsLastEntryId;
	private long _lastTurnRevision = -1;
	private readonly Dictionary<string, FoldItem> _itemCache = new(StringComparer.Ordinal);
	private int _syntheticCacheKeys;
	private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
	private readonly HashSet<string> _presentIds = new(StringComparer.Ordinal);
	private SessionManager? _itemSession;
	private FoldStatus? _status;
	private bool _statusInitialized;
	private long _statusRevision = -1;

	/// 测试与诊断用：真正落到整份重算的次数。缓存命中时不该增长。
	internal long StatusRecomputes;

	/// <summary>诊断用：工具/状态路径完整重算的累计次数；Commit 不再触发它。</summary>
	internal long SnapshotBuilds;

	/// <summary>诊断用：完整推荐表构建次数；提交后的统计缓存刷新未触发截断时不该增长。</summary>
	internal long RecommendationBuilds;
	private FoldTurn? _lastTurn;
	private IReadOnlyList<FoldItem>? _lastRawItems;
	private long _lastRawItemsRevision = -1;
	private FoldBlock[]? _statusBlocks;
	private FoldState? _statusBlocksState;
	private int _stateBranchCount;
	private string? _stateLastEntryId;
	private int _usageAnchorCutoffIndex;
	private bool _skipUsageAnchorOnce;
	private bool _metaDirty;
	private string _lastDecisionReason = string.Empty;
	private string _lastFoldFailure = string.Empty;

	private readonly record struct NudgeMark(
		long Baseline,
		long LastNudgeShown,
		long LastPerMessage,
		long LastT1FirePending,
		bool T1HarvestStall,
		int TerminalStreak,
		bool TerminalEscapeFired,
		int TierCount,
		long Tier1,
		long Tier2,
		long Tier3,
		int EstimateHoldStreak);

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

	/// <summary>最近一次请求的 nudge 决策原因，供 acp_status 与诊断读取。</summary>
	public string LastDecisionReason
	{
		get
		{
			lock (_gate)
			{
				return _lastDecisionReason;
			}
		}
	}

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
		_cachedSession = manager;
		_stateBranchCount = branch.Count;
		_stateLastEntryId = branch.Count > 0 ? branch[^1].Id : null;
		// 换会话、切分支或重载状态后，旧会话的界面/锚定/失败提示缓存全部作废。
		_lastTurn = null;
		_lastTurnRevision = -1;
		_status = null;
		_statusInitialized = false;
		_statusRevision = -1;
		_statusBlocks = null;
		_statusBlocksState = null;
		_usageAnchorValiditySession = null;
		_usageAnchorValidityRevision = -1;
		_usageAnchorValid = false;
		_usageAnchorCutoffIndex = 0;
		// 重开或切分支后最后一条 usage 可能属于旧投影，先按估算跑一轮，等下一份实测 usage。
		_skipUsageAnchorOnce = true;
		_lastDecisionReason = string.Empty;
		_lastFoldFailure = string.Empty;
		_lastRawItems = null;
		_lastRawItemsRevision = -1;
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
			var generationChanged = AdvanceSurvival(_state, current.PromotionThreshold);
			var covered = _state.CoveredMessageIds();

			var recommendation = BuildRecommendation(items, _state, current, covered);
			var built = BuildViewCore(manager, _state, current, items, covered, recommendation);
			var view = built.View;
			var viewTokens = built.ViewTokens;

			var nudgeMark = CaptureNudgeMark(_state.Nudge);
			var nudge = FoldNudge.Decide(_state, current, view, recommendation, viewTokens);
			_lastDecisionReason = nudge.Reason;
			if (generationChanged || nudgeMark != CaptureNudgeMark(_state.Nudge))
			{
				_metaDirty = true;
			}

			_skipUsageAnchorOnce = false;
			_lastRawItems = items;
			RecordCacheUsage(_state, view);

			nudgeText = FoldNudge.Render(nudge, _state, current, view, items, viewTokens);
			if (nudgeText.Length > 0 && _lastFoldFailure.Length > 0)
			{
				nudgeText = $"Previous compress attempt failed; fix and retry: {_lastFoldFailure}\n\n{nudgeText}";
				_lastFoldFailure = string.Empty;
			}

			turn = new FoldTurn(_state, recommendation, nudge, items, view, built.RawTokens, viewTokens);
			// 修订号只读一次：两次读取之间若又追加了条目，这一轮的数值就配上了更新的修订号，
			// 界面会拿旧快照当新的。
			var revision = manager.Revision;
			_lastTurn = turn;
			_lastTurnRevision = revision;
			_lastRawItemsRevision = revision;
			_status = StatusOf(_state, turn.RawTokens, turn.ViewTokens);
			_statusInitialized = true;
			_statusRevision = revision;
		}

		if (Volatile.Read(ref _metaDirty))
		{
			TryPersistMeta(manager);
		}

		var rendered = RenderItems(turn.View, extraCapacity: 1);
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

	/// <summary>缓存保温用：只渲染请求视图，不注入 nudge，不推进 nudge 节流与存活计数；投影缺失的块仍会停用。</summary>
	public IReadOnlyList<Message> WarmView(IReadOnlyList<Message> messages, IReadOnlyList<string?> entryIds)
	{
		var manager = CurrentSession();
		if (manager is null)
		{
			return messages;
		}

		IReadOnlyList<FoldItem> view;
		lock (_gate)
		{
			EnsureState(manager);
			EnsureRefs(manager);
			_cachedSession = manager;

			var current = config();
			var items = ItemsFor(manager, messages, entryIds);
			SyncBlocks(_state, items);
			var covered = _state.CoveredMessageIds();
			// 保温不需要推荐；真到截断线时公共构建函数再算推荐表拿硬保护工具。
			view = BuildViewCore(manager, _state, current, items, covered, recommendation: null).View;
		}

		return RenderItems(view, extraCapacity: 0);
	}

	private static List<Message> RenderItems(IReadOnlyList<FoldItem> view, int extraCapacity)
	{
		List<Message> rendered = [with(capacity: view.Count + extraCapacity)];
		foreach (var item in view)
		{
			// 有引用的条目优先走 Tagged 缓存：命中时连 ViewMessage 的占位符克隆都不用再分配。
			var message = item.Ref is { Length: > 0 } reference && item.Kind != FoldKind.Summary
				? item.Tagged(reference, item.Tokens, FoldText.TypeName(item))
				: FoldCcr.ViewMessage(item);
			if (message is not null)
			{
				rendered.Add(message);
			}
		}

		return rendered;
	}

	/// <summary>压缩被拒后记下回执，下一次 nudge 把它带给模型修复。</summary>
	public void NoteCompressFailure(string receipt)
	{
		lock (_gate)
		{
			var trimmed = receipt.Trim();
			_lastFoldFailure = trimmed.Length > 600 ? trimmed[..600] + "…" : trimmed;
		}
	}

	/// <summary>成功提交后清掉旧的失败提示。</summary>
	public void ClearCompressFailure()
	{
		lock (_gate)
		{
			_lastFoldFailure = string.Empty;
		}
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

			EnsureState(manager);
			var revision = manager.Revision;
			// 提交折叠状态只改视图，原始投影条目没变；桌面提交后的统计刷新复用这份条目重算视图，
			// 不重建投影与完整推荐表。
			if (ReferenceEquals(_cachedSession, manager) &&
				_lastRawItems is { } rawItems &&
				_lastRawItemsRevision == revision &&
				_state is { } cached)
			{
				SyncBlocks(cached, rawItems);
				var current = config();
				var covered = cached.CoveredMessageIds();
				var built = BuildViewCore(manager, cached, current, rawItems, covered, recommendation: null);
				// 构建期间若有新条目，旧视图不能挂在旧修订号上冒充最新；回退完整快照。
				if (manager.Revision != revision)
				{
					StatusRecomputes++;
					_ = SnapshotLocked(manager);
					return _status;
				}

				RecordCacheUsage(cached, built.View);
				_status = StatusOf(cached, built.RawTokens, built.ViewTokens);
				_statusInitialized = true;
				_statusRevision = revision;
				return _status;
			}

			// 重开或换会话时没有上一轮请求的数值：先按当前分支算一次完整快照，
			// 但不能顺手改 nudge 节流，否则界面看一眼就会把该注入的提示吞掉。
			StatusRecomputes++;
			_ = SnapshotLocked(manager);
			return _status;
		}
	}

	private FoldStatus? StatusOf(FoldState state, long rawTokens, long viewTokens)
	{
		if (state.Blocks.Count == 0)
		{
			return null;
		}

		if (_statusBlocks is null || !ReferenceEquals(_statusBlocksState, state) || _statusBlocks.Length != state.Blocks.Count)
		{
			_statusBlocks = [.. state.Blocks];
			_statusBlocksState = state;
		}

		var active = 0;
		var retired = 0;
		foreach (var block in state.Blocks)
		{
			if (!block.Active)
			{
				continue;
			}

			active++;
			if (block.Retired)
			{
				retired++;
			}
		}

		return new FoldStatus(
			active - retired,
			state.Blocks.Count,
			state.TokensCompressed,
			rawTokens,
			viewTokens,
			state.CompressionCount,
			retired,
			_statusBlocks,
			state.PrefixRewriteTokens,
			state.LastCacheReadTokens,
			state.LastCacheWriteTokens);
	}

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
			return SnapshotLocked(manager);
		}
	}

	private FoldTurn SnapshotLocked(SessionManager manager)
	{
		EnsureState(manager);
		EnsureRefs(manager);
		SnapshotBuilds++;
		// 先读修订号再把数值配给它：构建期间发生追加时缓存旧数值配旧修订，下一轮自动重算，
		// 不会出现旧快照被当成新修订的缓存命中。
		var revision = manager.Revision;
		var current = config();
		// 与 Transform 用同一份带宿主提示词的投影，统计与 acp_status 的 token 口径才一致。
		IReadOnlyList<Message> projected;
		IReadOnlyList<string?> ids;
		if (projection is { } build)
		{
			(projected, ids) = build();
		}
		else
		{
			projected = manager.BuildProjectedMessages();
			ids = manager.BuildProjectedMessageIds();
		}

		var items = ItemsFor(manager, projected, ids);
		_lastRawItems = items;
		SyncBlocks(_state, items);
		var covered = _state.CoveredMessageIds();
		var recommendation = BuildRecommendation(items, _state, current, covered);
		var built = BuildViewCore(manager, _state, current, items, covered, recommendation);
		RecordCacheUsage(_state, built.View);
		var snapshot = new FoldTurn(_state, recommendation, EmptyNudge, items, built.View, built.RawTokens, built.ViewTokens);
		_lastRawItemsRevision = revision;
		_status = StatusOf(_state, built.RawTokens, built.ViewTokens);
		_statusInitialized = true;
		_statusRevision = revision;
		return snapshot;
	}

	private static readonly FoldNudgeDecision EmptyNudge = new(false, null, string.Empty, [], [], [], 0, 0, 0, 0, 0);

	private readonly record struct FoldViewResult(IReadOnlyList<FoldItem> View, long RawTokens, long ViewTokens);

	// 请求、保温、快照与提交后的统计刷新共用同一套保护区/截断/usage 校正，避免算出差值。
	private FoldViewResult BuildViewCore(
		SessionManager manager,
		FoldState state,
		FoldConfig current,
		IReadOnlyList<FoldItem> items,
		IReadOnlySet<string> covered,
		FoldRecommendation? recommendation)
	{
		var warnings = new List<string>();
		// 没有推荐表时保护区仍必须真算：空集合会把最近区的大输出也换掉。
		var zoneRefs = recommendation is not null
			? recommendation.ZoneRefs
			: FoldProtect.ComputeProtectedRefs(items, state, current, covered);
		var view = FoldPrune.BuildView(items, state, current, warnings, covered, zoneRefs);
		var rawPure = FoldItems.SumTokens(items);
		var viewPure = FoldItems.SumTokens(view);
		var delta = MeasureUsageDelta(manager, view, viewPure, current) ?? 0;
		var rawTokens = Math.Max(0, rawPure + delta);
		var viewTokens = Math.Max(0, viewPure + delta);
		if (FoldActions.ShouldTruncate(current, viewTokens))
		{
			view = FoldActions.Truncate(view, current, viewTokens, TruncateProtection(recommendation ?? BuildRecommendation(items, state, current, covered)));
			viewPure = FoldItems.SumTokens(view);
			viewTokens = Math.Max(0, viewPure + delta);
		}

		return new FoldViewResult(view, rawTokens, viewTokens);
	}

	private FoldRecommendation BuildRecommendation(
		IReadOnlyList<FoldItem> items,
		FoldState state,
		FoldConfig current,
		IReadOnlySet<string> covered)
	{
		RecommendationBuilds++;
		return FoldRanges.Build(items, state, current, covered);
	}

	/// <summary>工具改完状态后落盘并刷新缓存。</summary>
	public void Commit(FoldState state)
	{
		var manager = CurrentSession();
		if (manager is null)
		{
			throw new InvalidOperationException("No active session for context folding.");
		}

		var previousViewTokens = _lastTurn?.ViewTokens ?? _status?.ViewTokens ?? 0;
		if (previousViewTokens > 0)
		{
			state.PrefixRewriteTokens += previousViewTokens;
		}

		// 在落盘前一次取齐缓存条目、会话身份、修订号与分支尾；Save 可能写盘较慢，
		// 期间若有并发追加，下面用这些值核对，不能把旧条目直接标成新修订。
		IReadOnlyList<FoldItem>? rawItems = null;
		long rawRevision = -1;
		var rawBranchCount = -1;
		string? rawLastEntryId = null;
		lock (_gate)
		{
			var revision = manager.Revision;
			if (ReferenceEquals(_cachedSession, manager) &&
				_lastRawItems is { } cached &&
				_lastRawItemsRevision == revision)
			{
				var rawBranch = manager.GetBranch();
				rawItems = cached;
				rawRevision = revision;
				rawBranchCount = rawBranch.Count;
				rawLastEntryId = rawBranch.Count > 0 ? rawBranch[^1].Id : null;
			}
		}

		var marker = FoldStore.Save(manager, state);
		lock (_gate)
		{
			var branch = manager.GetBranch();
			var rawCurrent = rawItems is not null &&
				ReferenceEquals(_cachedSession, manager) &&
				ReferenceEquals(_lastRawItems, rawItems) &&
				RawStillCurrent(branch, marker, rawRevision, rawBranchCount, rawLastEntryId, manager.Revision);
			var lastRawItems = rawCurrent ? rawItems : null;
			_state = state;
			_cachedSession = manager;
			_stateBranchCount = branch.Count;
			_stateLastEntryId = branch.Count > 0 ? branch[^1].Id : null;
			_lastTurn = null;
			_lastTurnRevision = -1;
			_statusInitialized = false;
			_metaDirty = false;
			// 提交改变了前缀：所有已存在 assistant 的 usage 都测于旧投影，不能只看最新一条；
			// 记住原始投影的最大引用号，下次锚点必须来自更晚的新消息。
			// 原始投影不因折叠提交改变，直接用最近一次快照的条目，省掉一次整份投影加视图重建。
			if (lastRawItems is not null)
			{
				_usageAnchorCutoffIndex = LastRefIndex(lastRawItems);
				_skipUsageAnchorOnce = false;
				// 只有本次快照或去重路径追加/未追加，原始投影没变，缓存的原始条目仍对应当前投影。
				_lastRawItemsRevision = manager.Revision;
			}
			else
			{
				_usageAnchorCutoffIndex = 0;
				_skipUsageAnchorOnce = true;
				_lastRawItems = null;
				_lastRawItemsRevision = -1;
			}
		}
	}

	/// <summary>把 nudge 节流与块存活状态写进轻量 meta 条目，重启后不丢提示状态。</summary>
	private void TryPersistMeta(SessionManager manager)
	{
		try
		{
			lock (SyncRoot)
			{
				lock (_gate)
				{
					if (!ReferenceEquals(_cachedSession, manager) || _state is null)
					{
						_metaDirty = false;
						return;
					}

					FoldStore.SaveMeta(manager, _state);
					_metaDirty = false;
					// meta 条目也会推进会话修订号；它不改投影与界面数值，缓存的快照仍是最新的。
					var revision = manager.Revision;
					if (_lastTurn is not null)
					{
						_lastTurnRevision = revision;
					}

					if (_lastRawItems is not null)
					{
						_lastRawItemsRevision = revision;
					}

					if (_statusInitialized)
					{
						_statusRevision = revision;
					}
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
		{
			// 提示状态持久化失败不影响当前请求；下一次成功提交会带完整快照。
		}
	}

	/// <summary>
	/// 用最后一条可用助手用量校正折叠后的 token 估算。CCR/截断在视图里换过文本、
	/// 重开或提交改了前缀时跳过，避免把旧的 usage 当当前请求大小。
	/// </summary>
	private long? MeasureUsageDelta(SessionManager manager, IReadOnlyList<FoldItem> view, long pureView, FoldConfig config)
	{
		if (_skipUsageAnchorOnce || pureView <= 0 || config.CcrEnabled || view.Any(static item => item.IsMasked))
		{
			return null;
		}

		if (!UsageAnchorValid(manager))
		{
			return null;
		}

		var anchorIndex = -1;
		AssistantMessage? anchor = null;
		for (var index = view.Count - 1; index >= 0; index--)
		{
			if (view[index].Message is AssistantMessage assistant && IsUsableUsage(assistant))
			{
				anchorIndex = index;
				anchor = assistant;
				break;
			}
		}

		if (anchor is null || anchorIndex < 0)
		{
			return null;
		}

		var anchorItem = view[anchorIndex];
		if (_usageAnchorCutoffIndex > 0 &&
			(anchorItem.Ref is not { Length: > 0 } anchorReference ||
				!FoldRefs.TryParse(anchorReference, out var anchorReferenceIndex) ||
				anchorReferenceIndex <= _usageAnchorCutoffIndex))
		{
			return null;
		}

		var measured = ContextTokens.CalculateContextTokens(anchor.Usage);
		if (measured <= 0)
		{
			return null;
		}

		long trailing = 0;
		for (var index = anchorIndex + 1; index < view.Count; index++)
		{
			trailing += view[index].Tokens;
		}

		var delta = measured + trailing - pureView;
		if (Math.Abs(delta) > Math.Max(4_000, pureView / 2))
		{
			return null;
		}

		return delta;
	}

	private static bool IsUsableUsage(AssistantMessage assistant) =>
		assistant.StopReason is not (StopReason.Aborted or StopReason.Error) &&
		ContextTokens.CalculateContextTokens(assistant.Usage) > 0;

	private static void RecordCacheUsage(FoldState state, IReadOnlyList<FoldItem> view)
	{
		for (var index = view.Count - 1; index >= 0; index--)
		{
			if (view[index].Message is AssistantMessage assistant && IsUsableUsage(assistant))
			{
				state.LastCacheReadTokens = assistant.Usage.CacheRead;
				state.LastCacheWriteTokens = assistant.Usage.CacheWrite;
				return;
			}
		}
	}

	private SessionManager? _usageAnchorValiditySession;
	private long _usageAnchorValidityRevision = -1;
	private bool _usageAnchorValid;

	private bool UsageAnchorValid(SessionManager manager)
	{
		var revision = manager.Revision;
		if (ReferenceEquals(_usageAnchorValiditySession, manager) && _usageAnchorValidityRevision == revision)
		{
			return _usageAnchorValid;
		}

		var lastRelevant = manager.FindFromLeaf(static entry => entry switch
		{
			CompactionEntry or ContextEditEntry => true,
			CustomEntry { CustomType: FoldStore.EntryType } => true,
			SessionMessageEntry { Message: AssistantMessage assistant } => IsUsableUsage(assistant),
			_ => false,
		});
		_usageAnchorValid = lastRelevant is SessionMessageEntry { Message: AssistantMessage };
		_usageAnchorValiditySession = manager;
		_usageAnchorValidityRevision = revision;
		return _usageAnchorValid;
	}

	private static IReadOnlySet<string> TruncateProtection(FoldRecommendation recommendation)
	{
		if (recommendation.ProtectedIds.Count == 0)
		{
			return recommendation.ZoneRefs;
		}

		var result = new HashSet<string>(recommendation.ZoneRefs, StringComparer.Ordinal);
		result.UnionWith(recommendation.ProtectedIds);
		return result;
	}

	private static bool RawStillCurrent(
		IReadOnlyList<SessionEntry> branch,
		string marker,
		long rawRevision,
		int rawBranchCount,
		string? rawLastEntryId,
		long currentRevision)
	{
		if (branch.Count == rawBranchCount)
		{
			return currentRevision == rawRevision &&
				string.Equals(branch.Count > 0 ? branch[^1].Id : null, rawLastEntryId, StringComparison.Ordinal);
		}

		// 本次 Save 最多追加一条自己的快照；别的条目或额外修订说明有并发追加。
		if (branch.Count != rawBranchCount + 1 || currentRevision != rawRevision + 1)
		{
			return false;
		}

		if (rawBranchCount > 0 &&
			!string.Equals(branch[rawBranchCount - 1].Id, rawLastEntryId, StringComparison.Ordinal))
		{
			return false;
		}

		return string.Equals(branch[rawBranchCount].Id, marker, StringComparison.Ordinal);
	}

	private static int LastRefIndex(IReadOnlyList<FoldItem> items)
	{
		var last = 0;
		for (var index = 0; index < items.Count; index++)
		{
			if (items[index].Ref is { Length: > 0 } reference &&
				FoldRefs.TryParse(reference, out var refIndex) &&
				refIndex > last)
			{
				last = refIndex;
			}
		}

		return last;
	}

	private static NudgeMark CaptureNudgeMark(FoldNudgeState nudge) =>
		new(
			nudge.BaselineTokens,
			nudge.LastNudgeShownTokens,
			nudge.LastPerMessageNudgeTokens,
			nudge.LastT1FirePending,
			nudge.T1HarvestStall,
			nudge.TerminalStreak,
			nudge.TerminalEscapeFired,
			nudge.LastShownByTier.Count,
			nudge.LastShownByTier.GetValueOrDefault(1),
			nudge.LastShownByTier.GetValueOrDefault(2),
			nudge.LastShownByTier.GetValueOrDefault(3),
			nudge.EstimateHoldStreak);

	/// <summary>按条目 id 复用上一个修订的折叠条目，只有新消息与变了消息才重建。</summary>
	private List<FoldItem> ItemsFor(
		SessionManager manager,
		IReadOnlyList<Message> messages,
		IReadOnlyList<string?> entryIds)
	{
		if (!ReferenceEquals(_itemSession, manager))
		{
			_itemCache.Clear();
			_syntheticCacheKeys = 0;
			_itemSession = manager;
		}

		return FoldItems.Build(messages, entryIds, _refs!, _itemCache, _seenKeys, ref _syntheticCacheKeys);
	}

	private SessionManager? CurrentSession() => session();

	private void SyncBlocks(FoldState state, IReadOnlyList<FoldItem> items)
	{
		if (state.Blocks.Count == 0)
		{
			return;
		}

		var hasActive = false;
		foreach (var block in state.Blocks)
		{
			if (block.Active)
			{
				hasActive = true;
				break;
			}
		}

		if (!hasActive)
		{
			return;
		}

		var present = _presentIds;
		present.Clear();
		for (var index = 0; index < items.Count; index++)
		{
			present.Add(items[index].Id);
		}

		foreach (var block in state.Blocks)
		{
			if (!block.Active)
			{
				continue;
			}

			// 块覆盖的条目全部离开投影（宿主压缩或分支改写）时停用；内容还在状态里，可解压。
			var stillPresent = false;
			foreach (var id in block.EffectiveMessageIds)
			{
				if (present.Contains(id))
				{
					stillPresent = true;
					break;
				}
			}

			if (!stillPresent)
			{
				block.Active = false;
			}
		}
	}

	private static bool AdvanceSurvival(FoldState state, int threshold)
	{
		if (threshold < 1)
		{
			return false;
		}

		var changed = false;
		foreach (var block in state.Blocks)
		{
			if (!block.Active)
			{
				continue;
			}

			block.SurvivedCount++;
			if (block.SurvivedCount >= threshold && !block.OldGeneration)
			{
				block.OldGeneration = true;
				changed = true;
			}
		}

		return changed;
	}
}
