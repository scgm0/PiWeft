namespace PiWeft.Desktop;

public static partial class Strings
{
	// 轨迹页（右侧面板的会话复盘）
	public const string Trajectory = "轨迹";
	public const string TrajectoryFoldAll = "全部折叠";
	public const string TrajectoryUnfoldAll = "全部展开";
	public const string TrajectoryLoadOlder = "加载更早记录";
	public const string TrajectoryEmptyTitle = "还没有轨迹记录";
	public const string TrajectoryEmptyHint = "发送第一条消息后，这里按轮记录输入、模型、工具与过程。";
	public const string TrajectoryInspectHint = "点选一条记录查看输入、输出和耗时";
	public const string TrajectoryInFlight = "进行中";
	public const string TrajectoryUnknownDuration = "—";
	public const string TrajectoryCopy = "复制";
	public const string TrajectoryTextTruncated = "…（已截断，复制可获取全文）";
	public const string TrajectorySearchPlaceholder = "搜索轨迹…";
	public const string TrajectoryClearSearch = "清除搜索";
	public const string TrajectoryClearRange = "清除区间";
	public const string TrajectoryNoMatchesTitle = "没有匹配的轨迹记录";
	public const string TrajectoryNoMatchesHint = "换个关键词，或清除时间区间后再看。";

	// 泳道
	public const string TrajectoryLaneInput = "输入";
	public const string TrajectoryLaneModel = "模型";
	public const string TrajectoryLaneTools = "工具";
	public const string TrajectoryLaneProcess = "过程";

	// 记录种类
	public const string TrajectoryKindUser = "用户";
	public const string TrajectoryKindInitialPrompt = "初始提示";
	public const string TrajectoryKindAssistant = "助手";
	public const string TrajectoryKindThinking = "思考";
	public const string TrajectoryKindTool = "工具";
	public const string TrajectoryKindError = "错误";
	public const string TrajectoryKindSystemPrompt = "系统提示词";
	public const string TrajectoryKindSystemPromptInitial = "初始提示词";
	public const string TrajectoryKindSystemPromptUpdate = "提示词更新";
	public const string TrajectoryKindSystemPromptSnapshot = "提示词快照";
	public const string TrajectoryKindModelChange = "模型切换";
	public const string TrajectoryKindThinkingChange = "思考档位";
	public const string TrajectoryKindCompaction = "压缩";
	public const string TrajectoryKindBranchSummary = "分支摘要";
	public const string TrajectoryKindUsage = "用量记录";
	public const string TrajectoryKindCustom = "扩展过程";
	public const string TrajectoryKindSessionInfo = "会话信息";
	public const string TrajectoryKindContextEdit = "上下文编辑";
	public const string TrajectoryKindInternalPrompt = "内部注入";
	public const string TrajectoryKindLabel = "书签";
	public const string TrajectoryKindUnknown = "未知记录";

	// 工具与助手状态
	public const string TrajectoryStatusDone = "完成";
	public const string TrajectoryStatusRunning = "运行中";
	public const string TrajectoryStatusError = "失败";
	public const string TrajectoryStatusPending = "进行中";
	public const string TrajectoryStatusLength = "达到长度上限";
	public const string TrajectoryStatusToolUse = "调用工具";
	public const string TrajectoryStatusAborted = "已中止";
	public const string TrajectoryStatusDeferred = "延后";
	public const string TrajectoryStatusStopped = "已中断";

	// 检查器字段
	public const string TrajectoryFieldTime = "时间";
	public const string TrajectoryFieldDuration = "耗时";
	public const string TrajectoryFieldStatus = "状态";
	public const string TrajectoryFieldCallId = "调用 ID";
	public const string TrajectoryFieldTool = "工具";
	public const string TrajectoryFieldModel = "模型";
	public const string TrajectoryFieldThinkingLevel = "思考档位";
	public const string TrajectoryFieldCustomType = "过程类型";
	public const string TrajectoryFieldInputTokens = "输入 tokens";
	public const string TrajectoryFieldOutputTokens = "输出 tokens";
	public const string TrajectoryFieldCacheRead = "缓存读取";
	public const string TrajectoryFieldCacheWrite = "缓存写入";
	public const string TrajectoryFieldReasoningTokens = "推理 tokens";
	public const string TrajectoryFieldTokensBefore = "压缩前 tokens";
	public const string TrajectoryFieldInput = "入参";
	public const string TrajectoryFieldOutput = "输出";
	public const string TrajectoryFieldThinking = "思考";
	public const string TrajectoryFieldResult = "结果";
	public const string TrajectoryFieldPrompt = "提示词";
	public const string TrajectoryFieldDetail = "详情";
	public const string TrajectoryFieldSummary = "摘要";
	public const string TrajectoryFieldReplacement = "替换内容";
	public const string TrajectoryFieldUserContent = "输入";
	public const string TrajectoryFieldEndTime = "结束时间";
	public const string TrajectoryFieldThroughput = "输出速度";
	public const string TrajectoryFieldRelatedCompaction = "保留起点";
	public const string TrajectoryFieldRelatedBranch = "来源条目";
	public const string TrajectoryFieldRelatedTarget = "目标条目";
	public const string TrajectoryFieldHook = "来自钩子";
	public const string TrajectoryFieldNote = "备注";
	public const string TrajectoryFieldSections = "章节";
	public const string TrajectoryFieldTools = "工具";
	public const string TrajectoryFieldPromptChanges = "变更";
	public const string TrajectoryFieldImages = "图片";
	public const string TrajectoryPromptTruncated = "提示词超过快照上限，后续内容已截断。";
	public const string TrajectorySessionUnnamed = "未命名会话";
	public const string TrajectoryLabelCleared = "已清除书签";
	public const string TrajectoryAnswerUnanswered = "未作答";
	public const string TrajectoryLazyUnreadable = "无法读取这条扩展快照的正文。";
	public static string TrajectoryImages(int count) => $"[{count} 张图片]";
	public static string TrajectoryTurns(int count) => $"{count} 轮";
	public static string TrajectoryRecords(int count) => $"{count} 条记录";
	public static string TrajectoryTurn(int index) => $"第 {index} 轮";
	public static string TrajectoryTurnStats(int steps, int tools) => $"{steps} 条 · {tools} 工具";
	public static string TrajectoryTokenPair(long input, long output) =>
		$"{TrajectoryFormat.CompactTokens(input)}→{TrajectoryFormat.CompactTokens(output)}";
	public static string TrajectoryGroup(int steps, int tools) => $"{steps} 个步骤 · {tools} 个工具调用，点击展开";
	public static string TrajectoryFilteredRecords(int matched, int total) => $"{matched} / {total} 条记录";
	public static string TrajectoryCustomLazy(string customType) =>
		customType.Length > 0 ? $"{customType} · 按需读取" : "按需读取";
	public static string TrajectoryPromptMeta(int chars, int tools) => $"{chars} 字符 · {tools} 工具";
	public static string TrajectoryPromptChange(string label, string added, string updated, string removed)
	{
		var parts = new List<string>(3);
		if (added.Length > 0) parts.Add($"+{added}");
		if (updated.Length > 0) parts.Add($"~{updated}");
		if (removed.Length > 0) parts.Add($"-{removed}");
		return parts.Count == 0 ? string.Empty : $"{label} {string.Join(" ", parts)}";
	}

	public static string TrajectoryThroughput(double tokensPerSecond) =>
		FormattableString.Invariant($"{tokensPerSecond:0.0} tok/s");
}
