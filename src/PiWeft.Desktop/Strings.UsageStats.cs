namespace PiWeft.Desktop;

public static partial class Strings
{
	// ── 使用统计 ──────────────────────────────────────────────────────────
	public const string SettingsUsageStats = "使用统计";
	public const string SettingsGroupData = "数据与统计";
	public const string UsageStatsSourceHint = "来自本机会话历史。";
	public const string UsageStatsTruncatedHint = "部分会话未列入统计，结果可能不完整。";
	public const string UsageStatsLifetimeTotal = "累计 Token 数";
	public const string UsageStatsLifetimePeak = "峰值单日";
	public const string UsageStatsLifetimeCost = "累计费用";
	public const string UsageStatsLongestChat = "最长聊天时长";
	public const string UsageStatsCurrentStreak = "当前连续天数";
	public const string UsageStatsLongestStreak = "最长连续天数";
	public const string UsageStatsRangeTitle = "时间范围";
	public const string UsageStatsRangeAll = "全部";
	public const string UsageStatsRangeDay = "日";
	public const string UsageStatsRangeWeek = "周";
	public const string UsageStatsRangeMonth = "月";
	public const string UsageStatsRangeAllHint = "从第一份会话到今天。";
	public const string UsageStatsRangeDayHint = "按单个自然日看用量，可以往前翻。";
	public const string UsageStatsRangeWeekHint = "按自然周（周一起）看用量，可以往前翻。";
	public const string UsageStatsRangeMonthHint = "按自然月看用量，可以往前翻。";
	public const string UsageStatsPeriodPrevious = "上一段";
	public const string UsageStatsPeriodNext = "下一段";
	public const string UsageStatsPeriodToday = "今天";
	public const string UsageStatsPeriodTodayHint = "回到今天所在的日、周或月。";
	public const string UsageStatsAllTime = "全部时间";
	public const string UsageStatsEmptyTitle = "还没有可展示的数据";
	public const string UsageStatsEmptyDescription = "当前区间暂无可展示的用量数据。";
	public const string UsageStatsEmptyPeriodTitle = "这一段没有用量";
	public const string UsageStatsEmptyPeriodDescription = "换一段或回到今天看看。";
	public const string UsageStatsEmptyJump = "看最近一段";
	public const string UsageStatsEmptyJumpHint = "跳到最近一次有用量的区间。";
	public const string UsageStatsLoadingTitle = "正在统计中";
	public const string UsageStatsLoadingDescription = "正在读取本地会话历史，可能需要一点时间。";
	public const string UsageStatsError = "无法读取使用统计。请稍后重试。";
	public const string UsageStatsDailyChart = "每日 Token 趋势";
	public const string UsageStatsMonthlyChart = "每月 Token 趋势";
	public const string UsageStatsModelChart = "模型用量";
	public const string UsageStatsDetails = "用量明细";
	public const string UsageStatsDetailUsage = "用量";
	public const string UsageStatsDetailActivity = "活动";
	public const string UsageStatsDetailCost = "开销";
	public const string UsageStatsTotal = "合计 Token";
	public const string UsageStatsComparedToPrevious = "较上一段";
	public const string UsageStatsComparedToPreviousHint = "与同等长度的前一段比 Token 总量。";
	public const string UsageStatsDeltaNew = "新增";
	public const string UsageStatsUnknownModel = "未知模型";
	public const string UsageStatsNoModels = "区间内没有模型用量。";
	public const string UsageStatsInput = "输入 Token";
	public const string UsageStatsOutput = "输出 Token";
	public const string UsageStatsReasoning = "思考 Token";
	public const string UsageStatsReasoningHint = "供应商单独回报的思考 token；多数模型把它算在输出里。";
	public const string UsageStatsCacheRead = "缓存读取";
	public const string UsageStatsCacheWrite = "缓存写入";
	public const string UsageStatsCacheHit = "缓存命中率";
	public const string UsageStatsReplies = "模型回复";
	public const string UsageStatsTurns = "轮次";
	public const string UsageStatsSessions = "会话数";
	public const string UsageStatsSessionsHint = "有过用量的会话数；同一天多个模型不重复计。子代理会话单独算。";
	public const string UsageStatsActiveDays = "活跃天数";
	public const string UsageStatsCost = "费用";
	public const string UsageStatsCostEstimated = "其中按价格表估算";
	public const string UsageStatsCacheSaving = "缓存省下";
	public const string UsageStatsSubagent = "其中子代理";
	public const string UsageStatsSubagentHint = "子代理会话单独记的用量，已包含在上面的合计里。";
	public const string UsageStatsTotalHint = "整个本地会话历史累计；达到扫描上限时只含部分会话。";
	public const string UsageStatsPeakHint = "按自然日统计的最高 Token 用量。";
	public const string UsageStatsLongestChatHint = "单个会话内助手回复时长之和；没有时长记录时退回首末时间跨度。";
	public const string UsageStatsStreakHint = "今天还没使用不算中断，从昨天继续算。";
	public const string UsageStatsCacheHitHint = "缓存读取 ÷（输入 + 缓存读取 + 缓存写入）。";
	public const string UsageStatsRangeTotalHint = "供应商回报的总量；与输入、输出、缓存之和不一致时取较大值，避免少算。";
	public const string UsageStatsCostHint = "会话记录的 cost；缺失时按当前模型价格估算。";
	public const string UsageStatsCostEstimatedHint = "带 * 的费用里有按当前模型价格表估算的部分，换价格后会变。";
	public const string UsageStatsCacheSavingHint = "缓存读取按输入价计会多花的钱 =（输入价 − 缓存读价）× 缓存读取 token。只按当前价格表估算。";
	public const string UsageStatsTokenUnit = "tokens";
	public const string UsageStatsTooltip = "统计口径：助手回复里的 usage 加上会话级用量条目；压缩/分支摘要与工具结果的 usage 不计，和会话统计一致。轮次只计用户亲手消息；按本机时区归到自然日。";
	public const string UsageStatsHeatmapLow = "少";
	public const string UsageStatsHeatmapHigh = "多";
	public const string UsageStatsDayDetail = "当天明细";
	public const string UsageStatsDayDetailClose = "收起当天明细";
	public const string UsageStatsDayDetailEmpty = "当天没有用量记录。";
	public const string UsageStatsDayDetailSessions = "会话";
	public const string UsageStatsDayDetailModels = "模型";
	public const string UsageStatsDayDetailProjects = "项目";
	public const string UsageStatsCopy = "复制统计";
	public const string UsageStatsCopied = "已复制";
	public const string UsageStatsCopyFailed = "复制失败";
	public const string UsageStatsCopyHint = "把当前区间的摘要复制成文本。";
	public const string UsageStatsModelShare = "模型占比";
	public const string UsageStatsStackedHint = "柱子按模型分段，颜色与模型列表一致。";
	public const string UsageStatsOtherModels = "其他";
	public const string UsageStatsProviders = "供应商用量";
	public const string UsageStatsProviderShare = "按 token 排序";

	public static string UsageStatsSessionSummary(long sessions, long turns) => $"共 {sessions} 个会话，{turns} 轮。";

	public static string UsageStatsLastRefresh(string time) => $"最近刷新时间：{time}";

	public static string UsageStatsDailyChartHint(int days) => $"按天展示 Token 用量变化，共 {days} 天。";

	public static string UsageStatsMonthlyChartHint(int months) => $"按月展示 Token 用量变化，共 {months} 个月。";

	public static string UsageStatsModelUsage(string tokens, long replies) => $"{tokens} · {replies} 条回复";

	public static string UsageStatsHeatmapCell(string date, string tokens) => $"{date} · {tokens} tokens";

	public static string UsageStatsTrendCell(string date, string tokens, string cost) =>
		$"{date} · {tokens} tokens · {cost}";

	public static string UsageStatsTrendMonthCell(string month, string tokens, long replies, string cost) =>
		$"{month} · {tokens} tokens · {replies} 条回复 · {cost}";

	public static string UsageStatsPeakValue(string tokens, string? date) =>
		date is { Length: > 0 } ? $"峰值 {tokens} · {date}" : $"峰值 {tokens}";

	public static string UsageStatsDayDetailTitle(string date) => $"{date} 的用量";

	public static string UsageStatsCostBreakdown(string recorded, string estimated) =>
		$"实记 {recorded} · 估算 {estimated}";

	public static string UsageStatsPeriodWeek(string start, string end) => $"{start} – {end}";

	public static string UsageStatsPeriodMonth(int year, int month) => $"{year} 年 {month} 月";

	public static string UsageStatsCopyHeader(string period, string total, string cost, long sessions, long turns) =>
		$"使用统计 · {period} · {total} tokens · {cost} · {sessions} 个会话 · {turns} 轮";

	public static string UsageStatsCopyModel(string name, string tokens, string cost) => $"{name} · {tokens} · {cost}";
}
