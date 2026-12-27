using PiWeft.Ai;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>摘要块层级：tier-1 压原文，tier-2 蒸馏 tier-1，tier-3 凝结 tier-2。</summary>
public enum FoldTier
{
	Tier1 = 1,

	Tier2 = 2,

	Tier3 = 3,
}

/// <summary>请求视图里一条可寻址消息的类型。</summary>
public enum FoldKind
{
	System,

	Text,

	Reasoning,

	ToolResult,

	Summary,

	Nudge,
}

/// <summary>
/// 一个压缩块。覆盖范围按会话条目 id 记录，引用号按会话文件追加顺序稳定发放。
/// </summary>
public sealed class FoldBlock
{
	public required string BlockId { get; init; }

	public required string RunId { get; init; }

	public FoldTier Tier { get; init; } = FoldTier.Tier1;

	public string? Topic { get; init; }

	public required string Summary { get; set; }

	private string? _summaryTokenSource;
	private long _summaryTokens;

	/// <summary>摘要 token 估算；按当前 Summary 引用缓存，避免每次请求重复扫 CJK 正文。</summary>
	public long SummaryTokens
	{
		get
		{
			var summary = Summary;
			if (!ReferenceEquals(_summaryTokenSource, summary))
			{
				_summaryTokens = Compaction.ContextTokens.EstimateTextTokens(summary);
				_summaryTokenSource = summary;
			}

			return _summaryTokens;
		}
	}

	/// <summary>本块直接折叠的条目 id。</summary>
	public List<string> DirectMessageIds { get; init; } = [];

	/// <summary>传递覆盖的全部条目 id（含被消费块的覆盖）。</summary>
	public List<string> EffectiveMessageIds { get; init; } = [];

	/// <summary>被本块消费的下级块 id。</summary>
	public List<string> DirectBlockIds { get; init; } = [];

	public long CompressedTokens { get; set; }

	public long CreatedAt { get; init; }

	public int SurvivedCount { get; set; }

	public bool OldGeneration { get; set; }

	/// <summary>摘要消息在请求视图里的副本；内容没变就复用，避免每轮重估 token。</summary>
	internal FoldItem? ViewItem { get; set; }

	internal string? ViewItemSummaryKey { get; set; }

	internal string? ViewItemTopicKey { get; set; }

	public bool Active { get; set; } = true;

	/// <summary>用户显式解压过的块，sync 不得把它重新激活。</summary>
	public bool Expanded { get; set; }

	/// <summary>摘要被 retire 后不再进入请求视图；覆盖的消息仍然隐藏。</summary>
	public bool Retired { get; set; }

	/// <summary>rewrite 前的摘要，保留一步回滚与审计。</summary>
	public string? PreviousSummary { get; set; }

	/// <summary>最近一次 rewrite 的时间（Unix 毫秒）。</summary>
	public long RewrittenAt { get; set; }

	public string? StartRef { get; init; }

	public string? EndRef { get; init; }

	public string? CompressCallId { get; init; }

	public FoldBlock Clone()
	{
		var clone = new FoldBlock
		{
			BlockId = BlockId,
			RunId = RunId,
			Tier = Tier,
			Topic = Topic,
			Summary = Summary,
			DirectMessageIds = [.. DirectMessageIds],
			EffectiveMessageIds = [.. EffectiveMessageIds],
			DirectBlockIds = [.. DirectBlockIds],
			CompressedTokens = CompressedTokens,
			CreatedAt = CreatedAt,
			SurvivedCount = SurvivedCount,
			OldGeneration = OldGeneration,
			Active = Active,
			Expanded = Expanded,
			Retired = Retired,
			PreviousSummary = PreviousSummary,
			RewrittenAt = RewrittenAt,
			StartRef = StartRef,
			EndRef = EndRef,
			CompressCallId = CompressCallId,
		};
		clone._summaryTokenSource = _summaryTokenSource;
		clone._summaryTokens = _summaryTokens;
		clone.ViewItem = ViewItem;
		clone.ViewItemSummaryKey = ViewItemSummaryKey;
		clone.ViewItemTopicKey = ViewItemTopicKey;
		return clone;
	}
}

/// <summary>nudge 的节流基线。只存跨轮需要的东西。</summary>
public sealed class FoldNudgeState
{
	public long BaselineTokens { get; set; }

	public long LastNudgeShownTokens { get; set; }

	public long LastPerMessageNudgeTokens { get; set; }

	public Dictionary<int, long> LastShownByTier { get; } = [];

	public int EstimateHoldStreak { get; set; }

	/// T1 提示发出时可折的 token 数；下一次 apply 用它判断收成是否达标。
	public long LastT1FirePending { get; set; }

	/// 上一次 T1 提示只折回不到一半的候选：T1 通道没在排水，仲裁可以让 T2/T3 先走。
	public bool T1HarvestStall { get; set; }

	/// 压力下连续没有可行压缩通道的轮数；达到 3 轮发一次 terminal escape。
	public int TerminalStreak { get; set; }

	/// terminal escape 已提示过；条件恢复或成功压缩后清零。
	public bool TerminalEscapeFired { get; set; }
}

/// <summary>一条模型可维护的持久观察，脱离消息折叠后仍注入视图。</summary>
public sealed record FoldObservation(string Id, string Text, string? Ref);

/// <summary>折叠状态：块账本 + 下一批 id + 累计统计。</summary>
public sealed class FoldState
{
	public List<FoldBlock> Blocks { get; } = [];

	/// <summary>被用户或模型钉住的消息条目 id；折叠、CCR 与截断都跳过它们。</summary>
	public List<string> PinnedMessageIds { get; } = [];

	/// <summary>跨折叠保留的观察与事实。</summary>
	public List<FoldObservation> Observations { get; } = [];

	public int NextObservationId { get; set; } = 1;

	/// <summary>观察视图条目缓存；键包含观察 id/ref/正文摘要与数量，账本一变就重建。</summary>
	internal FoldItem? ObservationViewCache { get; set; }

	internal long ObservationViewCacheKey { get; set; } = long.MinValue;

	/// <summary>用户或模型隐藏、不进入请求视图的消息条目 id。</summary>
	public List<string> HiddenMessageIds { get; } = [];

	public FoldNudgeState Nudge { get; } = new();

	public int NextBlockId { get; set; } = 1;

	public int NextRunId { get; set; } = 1;

	public long TokensCompressed { get; set; }

	public int CompressionCount { get; set; }

	/// <summary>历次提交折叠时被重写前缀的估算 token 合计。</summary>
	public long PrefixRewriteTokens { get; set; }

	/// <summary>最近一次请求的缓存命中读数。</summary>
	public long LastCacheReadTokens { get; set; }

	/// <summary>最近一次请求的缓存写入读数。</summary>
	public long LastCacheWriteTokens { get; set; }

	public IEnumerable<FoldBlock> ActiveBlocks => Blocks.Where(static block => block.Active);

	private Dictionary<string, FoldBlock>? _index;
	private Dictionary<string, FoldBlock>.AlternateLookup<ReadOnlySpan<char>> _spanIndex;
	private int _indexedBlocks;
	private HashSet<string>? _covered;
	private long _coveredFingerprint = -1;

	/// <summary>复制状态供单次操作提交；缓存条目在同一摘要/观察内容下继续复用。</summary>
	internal FoldState Clone()
	{
		var clone = new FoldState
		{
			NextBlockId = NextBlockId,
			NextRunId = NextRunId,
			TokensCompressed = TokensCompressed,
			CompressionCount = CompressionCount,
			PrefixRewriteTokens = PrefixRewriteTokens,
			LastCacheReadTokens = LastCacheReadTokens,
			LastCacheWriteTokens = LastCacheWriteTokens,
			NextObservationId = NextObservationId,
			ObservationViewCache = ObservationViewCache,
			ObservationViewCacheKey = ObservationViewCacheKey,
		};
		clone.Blocks.AddRange(Blocks.Select(static block => block.Clone()));
		clone.PinnedMessageIds.AddRange(PinnedMessageIds);
		clone.HiddenMessageIds.AddRange(HiddenMessageIds);
		clone.Observations.AddRange(Observations);
		clone.Nudge.BaselineTokens = Nudge.BaselineTokens;
		clone.Nudge.LastNudgeShownTokens = Nudge.LastNudgeShownTokens;
		clone.Nudge.LastPerMessageNudgeTokens = Nudge.LastPerMessageNudgeTokens;
		clone.Nudge.EstimateHoldStreak = Nudge.EstimateHoldStreak;
		clone.Nudge.LastT1FirePending = Nudge.LastT1FirePending;
		clone.Nudge.T1HarvestStall = Nudge.T1HarvestStall;
		clone.Nudge.TerminalStreak = Nudge.TerminalStreak;
		clone.Nudge.TerminalEscapeFired = Nudge.TerminalEscapeFired;
		foreach (var (tier, value) in Nudge.LastShownByTier)
		{
			clone.Nudge.LastShownByTier[tier] = value;
		}

		return clone;
	}

	/// <summary>按块 id 取块。块只追加、id 不变，所以按数量判断索引是否过期。</summary>
	public FoldBlock? BlockById(string blockId)
	{
		var trimmed = blockId.AsSpan().Trim();
		if (trimmed.IsEmpty)
		{
			return null;
		}

		EnsureIndex();
		if (_spanIndex.TryGetValue(trimmed, out var exact))
		{
			return exact;
		}

		// 工具调用里的块 id 允许简写：5、b5、b005 都指向 b5（本端口的规范是 b1、b2，不补零）。
		// 上游用 b001，这里两种写法都认，模型不必先复制 acp_status 里的编号。
		var digits = trimmed[0] is 'b' or 'B' ? trimmed[1..] : trimmed;
		if (digits.IsEmpty || digits.ContainsAnyExceptInRange('0', '9'))
		{
			return null;
		}

		var bare = digits.TrimStart('0');
		if (bare.IsEmpty)
		{
			bare = "0";
		}

		return FindExact(string.Concat("b", bare)) ??
			FindExact("b" + digits.ToString().PadLeft(3, '0'));
	}

	private void EnsureIndex()
	{
		if (_index is not null && _indexedBlocks == Blocks.Count)
		{
			return;
		}

		var index = new Dictionary<string, FoldBlock>(Blocks.Count, StringComparer.OrdinalIgnoreCase);
		foreach (var block in Blocks)
		{
			index[block.BlockId] = block;
		}

		_index = index;
		// 键是已 Trim 的块 id：调用方传进来的字符串不必再 Trim 一次分配。
		_spanIndex = index.GetAlternateLookup<ReadOnlySpan<char>>();
		_indexedBlocks = Blocks.Count;
	}

	private FoldBlock? FindExact(string blockId)
	{
		EnsureIndex();
		return _index!.TryGetValue(blockId, out var found) ? found : null;
	}

	/// <summary>
	/// 被块覆盖的条目 id。请求路径每轮都要这份集合，块多时就是几千个 id；
	/// 块只追加、覆盖不变，所以按块状态算一个指纹，没变就复用上一份。
	/// </summary>
	public HashSet<string> CoveredMessageIds()
	{
		// 滚动哈希而不是求和：块数与顺序都稳定，求和会被「两个块互换覆盖数」骗过。
		var fingerprint = 17L + Blocks.Count;
		foreach (var block in Blocks)
		{
			if (!block.Active)
			{
				continue;
			}

			fingerprint = (fingerprint * 31) + block.EffectiveMessageIds.Count;
			if (block.EffectiveMessageIds.Count > 0)
			{
				fingerprint = (fingerprint * 31) + block.EffectiveMessageIds[0].GetHashCode(StringComparison.Ordinal);
			}
		}
		if (_covered is { } cached && _coveredFingerprint == fingerprint)
		{
			return cached;
		}

		var covered = new HashSet<string>(StringComparer.Ordinal);
		foreach (var block in Blocks)
		{
			if (!block.Active)
			{
				continue;
			}

			foreach (var id in block.EffectiveMessageIds)
			{
				covered.Add(id);
			}
		}

		_covered = covered;
		_coveredFingerprint = fingerprint;
		return covered;
	}
}

/// <summary>
/// 请求视图里的一条消息。消息本体保留原对象，其余字段是折叠层的投影。
/// </summary>
public sealed class FoldItem
{
	public required string Id { get; init; }

	public string? Ref { get; set; }

	public Message? Message { get; init; }

	public FoldKind Kind { get; init; }

	private string? _text;

	/// <summary>可见文本。首次读取时才物化整段正文，避免每轮为所有历史消息拼字符串。</summary>
	public string Text
	{
		get => _text ??= Message is null ? string.Empty : FoldText.VisibleText(Message);
		init => _text = value;
	}

	/// <summary>可见文本的字符数；未物化时按块长度计算，不解码延迟存储的正文。</summary>
	public int TextLength => _text?.Length ?? (Message is null ? 0 : FoldText.TextLength(Message));

	/// <summary>视图里真正渲染的正文；CCR 占位符存在时它与消息原文不同。</summary>
	public string? MaskedText { get; init; }

	/// <summary>该条目已被换成占位符或截断视图；原文仍在 <see cref="Message"/> 上，可回取。</summary>
	public bool IsMasked => MaskedText is not null;

	/// <summary>占位符保留消息里的非文本块（截断视图）；CCR 占位符会整体换成文本。</summary>
	public bool MaskedPreserveBlocks { get; init; }

	/// <summary>视图被截断前的原消息；只有截断条目带，回取原文时用它。</summary>
	public Message? OriginalMessage { get; init; }

	/// <summary>确定性折叠占位符：无模型折叠大工具结果为可回取 stub。</summary>
	public bool MaskedDeterministic { get; init; }

	/// <summary>CCR 的大工具结果占位符；截断与确定性折叠不算在内。</summary>
	public bool IsCcrStored => IsMasked && !MaskedPreserveBlocks && !MaskedDeterministic;

	/// <summary>零模型确定性折叠 stub。</summary>
	public bool IsDeterministicStored => IsMasked && MaskedDeterministic;

	public string? ToolName { get; init; }

	public string? ToolCallId { get; init; }

	/// <summary>assistant 消息携带的工具调用 id（用于调用/结果配对）。</summary>
	public IReadOnlyList<string> ToolCallIds { get; init; } = [];

	public long Tokens { get; set; }

	public int Index { get; set; }

	public bool IsAuthoredUser { get; init; }

	public bool IsCompressTool { get; init; }

	public bool IsCheckpoint { get; init; }

	public string? SummaryOfBlockId { get; init; }

	public bool IsTool => Kind == FoldKind.ToolResult;

	public bool IsSynthetic => Kind is FoldKind.Summary or FoldKind.Nudge;

	/// <summary>确定性折叠 stub 副本；只由正文与体积决定，造一次就复用。</summary>
	internal FoldItem? DeterministicView { get; set; }

	/// <summary>ACP 标签的 type 字段缓存；工具结果每轮渲染都会用到。</summary>
	internal string? TypeNameCache { get; set; }

	/// <summary>CCR 占位符副本：占位符只由正文与体积决定，同一消息只需造一次。</summary>
	internal FoldItem? MaskedView { get; set; }

	/// <summary>造 <see cref="MaskedView"/> 时的前缀上限；设置改了就重建。</summary>
	internal int MaskedViewHeadChars { get; set; } = -1;

	// 大消息的标签副本不常驻：整段正文再留一份会让历史稳态堆接近翻倍，
	// 延迟存储的大正文也会因为贴标签被解成常驻 UTF-16。小消息仍缓存，避免每轮克隆。
	internal const int TaggedCacheMaxChars = 4096;

	private string? _tagReference;
	private string? _tagType;
	private long _tagTokens;
	private Message? _taggedMessage;

	/// <summary>
	/// 带 ACP 标签的消息。请求视图每轮都给每条消息贴标签，模型没看到的轮次之间
	/// 消息本体不变；不清缓存就等于每轮克隆整份历史，几百条消息就是几百个新对象。
	/// 键按字段比，不拼字符串：这条路径每轮每条消息都走一次。
	/// </summary>
	public Message? Tagged(string reference, long tokens, string type)
	{
		if (Message is null)
		{
			return null;
		}

		if (_taggedMessage is not null &&
			_tagTokens == tokens &&
			string.Equals(_tagReference, reference, StringComparison.Ordinal) &&
			string.Equals(_tagType, type, StringComparison.Ordinal))
		{
			return _taggedMessage;
		}

		// 视图正文可能已被 CCR 换成占位符：贴标签要贴在那份正文上。
		var view = FoldCcr.ViewMessage(this) ?? Message;
		var tagged = FoldText.WithTag(view, reference, tokens, type);
		_tagReference = reference;
		_tagType = type;
		_tagTokens = tokens;
		_taggedMessage = FoldText.FirstTaggedTextLength(view) <= TaggedCacheMaxChars ? tagged : null;
		return tagged;
	}

	/// <summary>丢弃标签副本；消息被覆盖、隐藏或截断后不再渲染，留着只会钉住整段正文。</summary>
	internal void ClearTaggedCache()
	{
		_taggedMessage = null;
		_tagReference = null;
		_tagType = null;
		_tagTokens = 0;
	}

	/// <summary>诊断用：当前是否持有标签副本。</summary>
	internal bool HasTaggedCache => _taggedMessage is not null;
}

/// <summary>折叠策略。参数面来自 billion-context；默认增长门与紧急线按 PiWeft 行为调整。</summary>
public sealed record FoldConfig
{
	public long ModelContextLimit { get; init; }

	public bool TiersEnabled { get; init; } = true;

	/// <summary>使用精简提示词包。</summary>
	public bool LeanPrompts { get; init; }

	/// <summary>tier-1 块数量触发 tier-2 蒸馏。默认 1000，等同于关闭计数触发。</summary>
	public int Tier2Trigger { get; init; } = 1000;

	public int Tier3Trigger { get; init; } = 2000;

	public double MaxContextLimitPct { get; init; } = 0.75;

	public double MinContextLimitPct { get; init; } = 0.45;

	public double GrowthRatio { get; init; } = 0.05;

	public long GrowthFloor { get; init; } = 20_000;

	public long GrowthCap { get; init; } = 50_000;

	public long MinGrowthFloor { get; init; } = 20_000;

	public double MinGrowthRatio { get; init; } = 0.45;

	/// <summary>紧急提醒线；默认低于截断线，保证硬截断前先给模型一次压缩机会。</summary>
	public double EmergencyThresholdPct { get; init; } = 0.90;

	/// <summary>一级摘要 token 达到增长门的多少倍时，按体积触发二级蒸馏。</summary>
	public double Tier2GrowthMultiplier { get; init; } = 1.5;

	public int PromotionThreshold { get; init; } = 5;

	public double TruncateThreshold { get; init; } = 0.95;

	public int MinCompressRangeChars { get; init; } = 5_000;

	public int MaxSummaryChars { get; init; } = 20_000;

	public int MinSummaryChars { get; init; } = 50;

	public int PreserveRecentMessages { get; init; } = 3;

	public int PreserveRecentTokens { get; init; } = 5_000;

	/// <summary>每条摘要机械追加的用户原话条数上限。</summary>
	public int PreserveAnchorMessages { get; init; } = 4;

	/// <summary>原话锚点的 token 预算；超出预算时先淘汰较早的引文。</summary>
	public int PreserveAnchorTokens { get; init; } = 960;

	/// <summary>压缩前做窄语法约束审计（开关极性翻转、引用不存在的消息号）。</summary>
	public bool AuditConstraints { get; init; } = true;

	/// <summary>大体积工具结果在进入视图时换成可回取占位符。</summary>
	public bool CcrEnabled { get; init; }

	/// <summary>触发占位符的最小工具结果 token 数。</summary>
	public int CcrMinToolTokens { get; init; } = 4_000;

	/// <summary>是否把已消费的大工具结果换成零模型确定性 stub。</summary>
	public bool DeterministicFoldEnabled { get; init; }

	/// <summary>零模型确定性 stub 的最小工具结果 token 数。</summary>
	public int DeterministicFoldMinToolTokens { get; init; } = 2_000;

	/// <summary>占位符里保留的单行预览字符数。</summary>
	public int CcrMaxHeadChars { get; init; } = 96;

	/// <summary>硬保护的工具名，支持尾部 <c>*</c> 前缀匹配。</summary>
	public IReadOnlyList<string> ProtectedTools { get; init; } = [];

	/// <summary>只保护最新一次调用的工具名（累计快照型工具）。</summary>
	public IReadOnlyList<string> ProtectedLatestTools { get; init; } = [];

	/// <summary>不参与“最近区”保护的大输出工具；<see langword="null"/> 用内置名单。</summary>
	public IReadOnlyList<string>? NeverPreserveRecentTools { get; init; }

	/// <summary>从 <see cref="NeverPreserveRecentTools"/> 里减掉的名字。</summary>
	public IReadOnlyList<string> PreserveRecentTools { get; init; } = [];

	public static FoldConfig Default(long modelContextLimit) => new() { ModelContextLimit = modelContextLimit };

	/// <summary>自适应增长门：窗口比例夹在 [floor, cap]，小窗口再封顶到窗口的 1/4，避免固定 50K 增长门永远到不了。</summary>
	public long ResolveGrowthTokens()
	{
		if (ModelContextLimit <= 0)
		{
			return GrowthFloor;
		}

		var configured = Math.Min(GrowthCap, Math.Max(GrowthFloor, (long)Math.Round(ModelContextLimit * GrowthRatio)));
		var windowCeiling = Math.Max(1, (long)Math.Round(ModelContextLimit * 0.25));
		return Math.Min(configured, windowCeiling);
	}

	/// <summary>有效增长下限不能高过增长门本身，否则 45% 提醒线在小窗口里永远达不到。</summary>
	public long ResolveGrowthFloor(long growthTokens) =>
		Math.Min(Math.Max(MinGrowthFloor, (long)(MinGrowthRatio * growthTokens)), Math.Max(1, growthTokens));

	public long ResolveMinPressureBenefit() =>
		Math.Max(5_000, (long)Math.Round(ModelContextLimit * 0.01));
}

/// <summary>一条可压缩区间。</summary>
public sealed record FoldRange(
	string StartRef,
	string EndRef,
	int Count,
	long Tokens,
	long Chars,
	int ToolPercent,
	int UserMessages,
	int StartIndex,
	int EndIndex,
	bool NoMergeBefore = false,
	bool BridgeableGapBefore = false);

/// <summary>一条受保护区间，只用于提示词展示。</summary>
public sealed record FoldProtectedRange(
	string StartRef,
	string EndRef,
	int Count,
	long Tokens,
	IReadOnlyList<string> Tools,
	int StartIndex,
	int EndIndex);

/// <summary>已解析的请求区间：保留消息、消费块、目标层级。</summary>
public sealed record FoldProjection(
	IReadOnlyList<string> RangeMessageIds,
	IReadOnlyList<string> DirectMessageIds,
	IReadOnlyList<string> EffectiveMessageIds,
	IReadOnlyList<string> ConsumedBlockIds,
	int StartIndex,
	int EndIndex,
	FoldTier TargetTier,
	bool IsBlockBoundary);

/// <summary>nudge 判定结果。</summary>
public sealed record FoldNudgeDecision(
	bool ShouldInject,
	FoldTier? Tier,
	string Reason,
	IReadOnlyList<FoldRange> Ranges,
	IReadOnlyList<FoldProtectedRange> ProtectedRanges,
	IReadOnlyList<FoldBlock> TierTargets,
	long GrowthSinceReference,
	long GrowthReference,
	long PendingTier1,
	long PendingTier2,
	long PendingTier3,
	bool Terminal = false);

/// <summary>折叠状态的只读快照，供界面与统计读取。</summary>
public sealed record FoldStatus(
	int ActiveBlocks,
	int TotalBlocks,
	long TokensCompressed,
	long RawTokens,
	long ViewTokens,
	int Compressions,
	int RetiredBlocks = 0,
	IReadOnlyList<FoldBlock>? Blocks = null,
	long PrefixRewriteTokens = 0,
	long LastCacheReadTokens = 0,
	long LastCacheWriteTokens = 0)
{
	/// <summary>
	/// 显示用上下文：原文估算包含已被折叠覆盖的历史，折叠视图才是实际请求的大小。
	/// 有真实 usage 锚点时不能换算，否则会把最后一次 usage 再减一次。
	/// </summary>
	public long EffectiveContextTokens(long tokens, bool hasUsageAnchor) =>
		!hasUsageAnchor && RawTokens > 0 && ViewTokens > 0
			? Math.Max(0, tokens - Math.Max(0, RawTokens - ViewTokens))
			: tokens;
}

/// <summary>一次 <c>compress</c> 的结果。</summary>
public sealed record FoldCompressResult(
	FoldState State,
	int BlocksCreated,
	long TokensCompressed,
	IReadOnlyList<string> Errors,
	IReadOnlyList<string> Warnings,
	bool Noop,
	IReadOnlyList<FoldBlock> Created,
	IReadOnlyList<string> Consumed);
