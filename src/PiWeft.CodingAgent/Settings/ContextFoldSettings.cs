using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;

namespace PiWeft.CodingAgent.Settings;

/// <summary>按 <c>provider/modelId</c> 覆盖上下文折叠参数；未填的字段沿用基础设置。</summary>
public sealed record ContextFoldModelOverride
{
	/// <summary>是否启用 tier-2 / tier-3 蒸馏。</summary>
	public bool? TiersEnabled { get; init; }

	/// <summary>是否把已消费的大工具结果换成零模型确定性 stub。</summary>
	public bool? DeterministicFoldEnabled { get; init; }

	/// <summary>零模型确定性 stub 的最小工具结果 token 数。</summary>
	public int? DeterministicFoldMinToolTokens { get; init; }

	/// <summary>是否注册块生命周期工具。</summary>
	public bool? BlockOpsEnabled { get; init; }

	/// <summary>是否使用精简提示词包。</summary>
	public bool? LeanPrompts { get; init; }

	/// <summary>tier-1 块数量触发 tier-2 蒸馏。</summary>
	public int? Tier2Trigger { get; init; }

	/// <summary>tier-2 块数量触发 tier-3 凝结。</summary>
	public int? Tier3Trigger { get; init; }

	/// <summary>一级摘要 token 达到增长门的多少倍时按体积触发二级蒸馏。</summary>
	public double? Tier2GrowthMultiplier { get; init; }

	/// <summary>最近区保留的消息条数。</summary>
	public int? PreserveRecentMessages { get; init; }

	/// <summary>最近区保留的 token 数。</summary>
	public int? PreserveRecentTokens { get; init; }

	/// <summary>一段区间可折叠所需的最小真实字符数。</summary>
	public int? MinCompressRange { get; init; }

	/// <summary>单条摘要的字符上限。</summary>
	public int? MaxSummaryLength { get; init; }

	/// <summary>摘要的字符下限。</summary>
	public int? MinSummaryLength { get; init; }

	/// <summary>增长门下限。</summary>
	public long? GrowthFloor { get; init; }

	/// <summary>增长门上限。</summary>
	public long? GrowthCap { get; init; }

	/// <summary>自适应增长门的最小值。</summary>
	public long? MinGrowthFloor { get; init; }

	/// <summary>自适应增长门的比例。</summary>
	public double? GrowthRatio { get; init; }

	/// <summary>有效增长下限的比例。</summary>
	public double? MinGrowthRatio { get; init; }

	/// <summary>进入 nudge 考虑的最低窗口占比。</summary>
	public double? MinContextLimitPct { get; init; }

	/// <summary>高压提醒线。</summary>
	public double? MaxContextLimitPct { get; init; }

	/// <summary>紧急提醒线。</summary>
	public double? EmergencyThresholdPct { get; init; }

	/// <summary>应急截断线。</summary>
	public double? TruncateThreshold { get; init; }

	/// <summary>块存活多少轮后算老世代。</summary>
	public int? PromotionThreshold { get; init; }

	/// <summary>每条摘要机械追加的用户原话条数上限。</summary>
	public int? PreserveAnchorMessages { get; init; }

	/// <summary>原话锚点的 token 预算。</summary>
	public int? PreserveAnchorTokens { get; init; }

	/// <summary>压缩前做窄语法约束审计。</summary>
	public bool? AuditConstraints { get; init; }

	/// <summary>是否把大体积工具结果换成可回取占位符。</summary>
	public bool? CcrEnabled { get; init; }

	/// <summary>触发占位符的最小工具结果 token 数。</summary>
	public int? CcrMinToolTokens { get; init; }

	/// <summary>占位符里保留的单行预览字符数。</summary>
	public int? CcrMaxHeadChars { get; init; }

	/// <summary>硬保护工具名列表。</summary>
	public IReadOnlyList<string>? ProtectedTools { get; init; }

	/// <summary>只保护最新一次调用的工具名列表。</summary>
	public IReadOnlyList<string>? ProtectedLatestTools { get; init; }

	/// <summary>不参与最近区保护的大输出工具；null 用内置名单。</summary>
	public IReadOnlyList<string>? NeverPreserveRecentTools { get; init; }

	/// <summary>从内置最近区例外名单里减掉的工具名。</summary>
	public IReadOnlyList<string>? PreserveRecentTools { get; init; }
}

/// <summary>
/// 上下文折叠策略，对应 <c>settings.contextFold</c>。参数面来自 billion-context，
/// 默认增长门与紧急线按 PiWeft 行为调整；JSON 里只写要改的键。
/// </summary>
public sealed record ContextFoldSettings
{
	/// <summary>是否启用 tier-2 / tier-3 蒸馏。</summary>
	public bool TiersEnabled { get; init; } = true;

	/// <summary>是否把已消费的大工具结果换成零模型确定性 stub。</summary>
	public bool DeterministicFoldEnabled { get; init; }

	/// <summary>零模型确定性 stub 的最小工具结果 token 数。</summary>
	public int DeterministicFoldMinToolTokens { get; init; } = 2_000;

	/// <summary>是否注册块生命周期工具（retire / restore / rewrite）。</summary>
	public bool BlockOpsEnabled { get; init; }

	/// <summary>用精简提示词包替换完整压缩规则与工具说明。</summary>
	public bool LeanPrompts { get; init; }

	/// <summary>tier-1 块数量触发 tier-2 蒸馏。</summary>
	public int Tier2Trigger { get; init; } = 1000;

	/// <summary>tier-2 块数量触发 tier-3 凝结。</summary>
	public int Tier3Trigger { get; init; } = 2000;

	/// <summary>一级摘要 token 达到增长门的多少倍时按体积触发二级蒸馏。</summary>
	public double Tier2GrowthMultiplier { get; init; } = 1.5;

	/// <summary>最近区保留的消息条数。</summary>
	public int PreserveRecentMessages { get; init; } = 3;

	/// <summary>最近区保留的 token 数。</summary>
	public int PreserveRecentTokens { get; init; } = 5_000;

	/// <summary>一段区间可折叠所需的最小真实字符数。</summary>
	public int MinCompressRange { get; init; } = 5_000;

	/// <summary>单条摘要的字符上限。</summary>
	public int MaxSummaryLength { get; init; } = 20_000;

	/// <summary>摘要的字符下限；多区间按合计算。</summary>
	public int MinSummaryLength { get; init; } = 50;

	/// <summary>增长门下限（token）；自适应值夹在 floor 与 cap 之间。</summary>
	public long GrowthFloor { get; init; } = 20_000;

	/// <summary>增长门上限（token）。</summary>
	public long GrowthCap { get; init; } = 50_000;

	/// <summary>自适应增长门的最小值。</summary>
	public long MinGrowthFloor { get; init; } = 20_000;

	/// <summary>自适应增长门的比例。</summary>
	public double GrowthRatio { get; init; } = 0.05;

	/// <summary>有效增长下限的比例。</summary>
	public double MinGrowthRatio { get; init; } = 0.45;

	/// <summary>进入 nudge 考虑的最低窗口占比。</summary>
	public double MinContextLimitPct { get; init; } = 0.45;

	/// <summary>高压提醒线。</summary>
	public double MaxContextLimitPct { get; init; } = 0.75;

	/// <summary>紧急提醒线；默认低于截断线，先提醒再截断。</summary>
	public double EmergencyThresholdPct { get; init; } = 0.90;

	/// <summary>应急截断线。</summary>
	public double TruncateThreshold { get; init; } = 0.95;

	/// <summary>块存活多少轮后算老世代。</summary>
	public int PromotionThreshold { get; init; } = 5;

	/// <summary>每条摘要机械追加的用户原话条数上限。</summary>
	public int PreserveAnchorMessages { get; init; } = 4;

	/// <summary>原话锚点的 token 预算。</summary>
	public int PreserveAnchorTokens { get; init; } = 960;

	/// <summary>压缩前做窄语法约束审计。</summary>
	public bool AuditConstraints { get; init; } = true;

	/// <summary>把大体积工具结果换成可回取占位符。</summary>
	public bool CcrEnabled { get; init; }

	/// <summary>触发占位符的最小工具结果 token 数。</summary>
	public int CcrMinToolTokens { get; init; } = 4_000;

	/// <summary>占位符里保留的单行预览字符数。</summary>
	public int CcrMaxHeadChars { get; init; } = 96;

	/// <summary>硬保护的工具名，支持尾部 <c>*</c> 前缀匹配。</summary>
	public IReadOnlyList<string> ProtectedTools { get; init; } = [];

	/// <summary>只保护最新一次调用的工具名。</summary>
	public IReadOnlyList<string> ProtectedLatestTools { get; init; } = [];

	/// <summary>不参与最近区保护的大输出工具；<see langword="null"/> 用内置名单。</summary>
	public IReadOnlyList<string>? NeverPreserveRecentTools { get; init; }

	/// <summary>从内置最近区例外名单里减掉的名字。</summary>
	public IReadOnlyList<string> PreserveRecentTools { get; init; } = [];

	/// <summary>默认不占最近区保护名额的大输出工具；<see langword="null"/> 时用这份名单。</summary>
	public static IReadOnlyList<string> DefaultNeverPreserveRecentTools => FoldProtect.NeverPreserveRecentTools;

	/// <summary>按 <c>provider/modelId</c> 覆盖参数。</summary>
	public IReadOnlyDictionary<string, ContextFoldModelOverride> ModelOverrides { get; init; } =
		new Dictionary<string, ContextFoldModelOverride>(StringComparer.Ordinal);

	/// <summary>返回当前模型对应的折叠策略。</summary>
	public ContextFoldSettings ForModel(Model? model)
	{
		if (model is null || !ModelOverrides.TryGetValue($"{model.Provider}/{model.Id}", out var value))
		{
			return this;
		}

		return this with
		{
			TiersEnabled = value.TiersEnabled ?? TiersEnabled,
			BlockOpsEnabled = value.BlockOpsEnabled ?? BlockOpsEnabled,
			LeanPrompts = value.LeanPrompts ?? LeanPrompts,
			Tier2Trigger = value.Tier2Trigger ?? Tier2Trigger,
			Tier3Trigger = value.Tier3Trigger ?? Tier3Trigger,
			Tier2GrowthMultiplier = value.Tier2GrowthMultiplier ?? Tier2GrowthMultiplier,
			PreserveRecentMessages = value.PreserveRecentMessages ?? PreserveRecentMessages,
			PreserveRecentTokens = value.PreserveRecentTokens ?? PreserveRecentTokens,
			MinCompressRange = value.MinCompressRange ?? MinCompressRange,
			MaxSummaryLength = value.MaxSummaryLength ?? MaxSummaryLength,
			MinSummaryLength = value.MinSummaryLength ?? MinSummaryLength,
			GrowthFloor = value.GrowthFloor ?? GrowthFloor,
			GrowthCap = value.GrowthCap ?? GrowthCap,
			MinGrowthFloor = value.MinGrowthFloor ?? MinGrowthFloor,
			GrowthRatio = value.GrowthRatio ?? GrowthRatio,
			MinGrowthRatio = value.MinGrowthRatio ?? MinGrowthRatio,
			MinContextLimitPct = value.MinContextLimitPct ?? MinContextLimitPct,
			MaxContextLimitPct = value.MaxContextLimitPct ?? MaxContextLimitPct,
			EmergencyThresholdPct = value.EmergencyThresholdPct ?? EmergencyThresholdPct,
			TruncateThreshold = value.TruncateThreshold ?? TruncateThreshold,
			PromotionThreshold = value.PromotionThreshold ?? PromotionThreshold,
			PreserveAnchorMessages = value.PreserveAnchorMessages ?? PreserveAnchorMessages,
			PreserveAnchorTokens = value.PreserveAnchorTokens ?? PreserveAnchorTokens,
			AuditConstraints = value.AuditConstraints ?? AuditConstraints,
			CcrEnabled = value.CcrEnabled ?? CcrEnabled,
			CcrMinToolTokens = value.CcrMinToolTokens ?? CcrMinToolTokens,
			CcrMaxHeadChars = value.CcrMaxHeadChars ?? CcrMaxHeadChars,
			DeterministicFoldEnabled = value.DeterministicFoldEnabled ?? DeterministicFoldEnabled,
			DeterministicFoldMinToolTokens = value.DeterministicFoldMinToolTokens ?? DeterministicFoldMinToolTokens,
			ProtectedTools = value.ProtectedTools is { } protectedTools ? [.. protectedTools] : ProtectedTools,
			ProtectedLatestTools = value.ProtectedLatestTools is { } protectedLatest ? [.. protectedLatest] : ProtectedLatestTools,
			NeverPreserveRecentTools = value.NeverPreserveRecentTools is { } neverPreserve ? [.. neverPreserve] : NeverPreserveRecentTools,
			PreserveRecentTools = value.PreserveRecentTools is { } preserveRecent ? [.. preserveRecent] : PreserveRecentTools,
		};
	}
}

/// <summary><c>settings.contextFold</c> 的读侧形状；未配置的键为 <see langword="null"/>。</summary>
public sealed record ContextFoldFile
{
	public bool? TiersEnabled { get; init; }

	public double? Tier2GrowthMultiplier { get; init; }

	public bool? DeterministicFoldEnabled { get; init; }

	public int? DeterministicFoldMinToolTokens { get; init; }

	public bool? BlockOpsEnabled { get; init; }

	public bool? LeanPrompts { get; init; }

	public int? Tier2Trigger { get; init; }

	public int? Tier3Trigger { get; init; }

	public int? PreserveRecentMessages { get; init; }

	public int? PreserveRecentTokens { get; init; }

	public int? MinCompressRange { get; init; }

	public int? MaxSummaryLength { get; init; }

	public int? MinSummaryLength { get; init; }

	public long? GrowthFloor { get; init; }

	public long? GrowthCap { get; init; }

	public long? MinGrowthFloor { get; init; }

	public double? GrowthRatio { get; init; }

	public double? MinGrowthRatio { get; init; }

	public double? MinContextLimitPct { get; init; }

	public double? MaxContextLimitPct { get; init; }

	public double? EmergencyThresholdPct { get; init; }

	public double? TruncateThreshold { get; init; }

	public int? PromotionThreshold { get; init; }

	public int? PreserveAnchorMessages { get; init; }

	public int? PreserveAnchorTokens { get; init; }

	public bool? AuditConstraints { get; init; }

	public bool? CcrEnabled { get; init; }

	public int? CcrMinToolTokens { get; init; }

	public int? CcrMaxHeadChars { get; init; }

	public List<string>? ProtectedTools { get; init; }

	public List<string>? ProtectedLatestTools { get; init; }

	public List<string>? NeverPreserveRecentTools { get; init; }

	public List<string>? PreserveRecentTools { get; init; }

	public Dictionary<string, ContextFoldModelOverrideFile>? ModelOverrides { get; init; }
}

/// <summary><c>contextFold.modelOverrides</c> 的文件形状；未配置的键为 <see langword="null"/>。</summary>
public sealed record ContextFoldModelOverrideFile
{
	public bool? TiersEnabled { get; init; }

	public double? Tier2GrowthMultiplier { get; init; }

	public bool? DeterministicFoldEnabled { get; init; }

	public int? DeterministicFoldMinToolTokens { get; init; }

	public bool? BlockOpsEnabled { get; init; }

	public bool? LeanPrompts { get; init; }

	public int? Tier2Trigger { get; init; }

	public int? Tier3Trigger { get; init; }

	public int? PreserveRecentMessages { get; init; }

	public int? PreserveRecentTokens { get; init; }

	public int? MinCompressRange { get; init; }

	public int? MaxSummaryLength { get; init; }

	public int? MinSummaryLength { get; init; }

	public long? GrowthFloor { get; init; }

	public long? GrowthCap { get; init; }

	public long? MinGrowthFloor { get; init; }

	public double? GrowthRatio { get; init; }

	public double? MinGrowthRatio { get; init; }

	public double? MinContextLimitPct { get; init; }

	public double? MaxContextLimitPct { get; init; }

	public double? EmergencyThresholdPct { get; init; }

	public double? TruncateThreshold { get; init; }

	public int? PromotionThreshold { get; init; }

	public int? PreserveAnchorMessages { get; init; }

	public int? PreserveAnchorTokens { get; init; }

	public bool? AuditConstraints { get; init; }

	public bool? CcrEnabled { get; init; }

	public int? CcrMinToolTokens { get; init; }

	public int? CcrMaxHeadChars { get; init; }

	public List<string>? ProtectedTools { get; init; }

	public List<string>? ProtectedLatestTools { get; init; }

	public List<string>? NeverPreserveRecentTools { get; init; }

	public List<string>? PreserveRecentTools { get; init; }
}
