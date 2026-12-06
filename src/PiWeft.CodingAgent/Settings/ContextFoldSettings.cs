namespace PiWeft.CodingAgent.Settings;

/// <summary>
/// 上下文折叠策略，对应 <c>settings.contextFold</c>。默认值与 billion-context 的
/// <c>defaultConfig</c> 相同；JSON 里只写要改的键。
/// </summary>
public sealed record ContextFoldSettings
{
	/// <summary>是否启用 tier-2 / tier-3 蒸馏。</summary>
	public bool TiersEnabled { get; init; } = true;

	/// <summary>是否注册块生命周期工具（retire / restore / rewrite）。</summary>
	public bool BlockOpsEnabled { get; init; }

	/// <summary>用精简提示词包替换完整压缩规则与工具说明。</summary>
	public bool LeanPrompts { get; init; }

	/// <summary>tier-1 块数量触发 tier-2 蒸馏。</summary>
	public int Tier2Trigger { get; init; } = 1000;

	/// <summary>tier-2 块数量触发 tier-3 凝结。</summary>
	public int Tier3Trigger { get; init; } = 2000;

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
	public long GrowthFloor { get; init; } = 50_000;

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

	/// <summary>紧急提醒线。</summary>
	public double EmergencyThresholdPct { get; init; } = 0.95;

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
}

/// <summary><c>settings.contextFold</c> 的读侧形状；未配置的键为 <see langword="null"/>。</summary>
public sealed record ContextFoldFile
{
	public bool? TiersEnabled { get; init; }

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
}
