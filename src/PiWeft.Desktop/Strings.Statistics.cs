namespace PiWeft.Desktop;

public static partial class Strings
{
	public const string ExecutionProcess = "执行过程";
	public const string ToolStopped = "已中断";
	public const string OutlineImageMessage = "图片消息";
	public const string ExecutionExpandHint = "展开或收起本轮思考、工具调用和中间回复；最终回答始终显示。";
	public const string ExecutionGroupHint = "展开或收起这组思考与工具调用。";
	// 吸顶标题的附属入口：只显示图标，悬停/聚焦时说明用途。
	public const string StepBackToStart = "回到这一步的开头";
	public static string ExecutionTotal(double milliseconds) => $"总耗时 {FormatDuration(milliseconds)}";

	// 过程组组头（PiDeck 同款）：最新一步是思考时给「正在思考」，否则按最近一次工具调用给「正在…」。
	public const string ProcessGroupThinking = "正在思考";
	public const string ProcessGroupAnalyzing = "正在分析请求";
	public const string ProcessGroupAnalyzed = "已完成分析";
	public const string ProcessGroupRead = "正在读取文件";
	public const string ProcessGroupSearch = "正在搜索代码";
	public const string ProcessGroupWrite = "正在写入文件";
	public const string ProcessGroupEdit = "正在编辑文件";
	public const string ProcessGroupCommands = "正在运行命令";
	public const string ProcessGroupTodo = "正在更新计划";
	public const string ProcessGroupAsk = "正在等待回答";
	public const string ProcessGroupTools = "正在调用工具";
	public static string ProcessGroupMore(string title) => $"{title} 等";

	public static string ToolAction(string verb, string detail, bool running) => running ? $"正在{verb} {detail}" : $"{verb} {detail}";
	public const string ToolActionExecute = "执行";
	public const string ToolActionRead = "读取";
	public const string ToolActionEdit = "修改";
	public const string ToolActionSearch = "搜索";
	public const string ToolActionDelegate = "委派";
	public const string ToolActionSubagentWait = "等待子代理";
	public const string ToolActionSubagentList = "列出子代理";
	public const string ToolActionSubagentRead = "读取子代理";
	public const string ToolActionSubagentSend = "通知子代理";
	public const string ToolActionSubagentStop = "停止子代理";
	public static string ToolTimeoutMilliseconds(long milliseconds) =>
		milliseconds >= 60000 ? $"{milliseconds / 60000} 分钟" : $"{milliseconds} 毫秒";
	public const string ToolActionSubagentWaitAll = "全部在跑的子代理";
	public const string ToolFieldAgent = "角色";
	public const string ToolFieldSubagentName = "名字";
	public const string ToolFieldSubagentNames = "等待目标";
	public const string ToolFieldSubagentTarget = "子代理";
	public const string ToolFieldTask = "任务";
	public const string ToolFieldMessage = "消息";

	public static string ToolContextMode(string mode) => mode switch
	{
		"fork" => "继承当前会话",
		"fresh" => "全新会话",
		_ => mode,
	};

	public const string SessionStatistics = "会话统计";
	public const string StatisticsUsage = "累计用量";
	public const string StatisticsLastReply = "上次模型回复";
	public const string StatisticsTiming = "累计计时";
	public const string StatisticsInputOutput = "输入 / 输出 token";
	public const string StatisticsCacheIO = "缓存读取 / 写入";
	public const string StatisticsCacheTotal = "缓存总量";
	public const string StatisticsLatestHit = "最新命中率";
	public const string StatisticsAverageHit = "会话平均命中率";
	public const string StatisticsWeightedHit = "累计加权命中率";
	public const string StatisticsCost = "累计费用";
	public const string StatisticsCny = "约合人民币";
	public const string StatisticsFold = "摘要块";
	public const string StatisticsFoldHint = "模型看到的是摘要块；原文仍在会话里，decompress 可还原。";
	public const string StatisticsFoldCompactHint = "手动压缩会让现有摘要块失效（上下文由 builtin:context-fold 接管）。";
	public const string StatisticsFoldAction = "折叠上下文";
	public const string StatisticsFoldActionHint = "让模型折叠已消费的区间；摘要由模型写，原文仍在会话里。";
	public const string StatisticsFoldNone = "未折叠";
	public const string StatisticsFoldNoneHint = "折叠已启用，还没有摘要块。用弹层底部的「折叠上下文」或命令面板让模型压缩旧区间。";
	public const string StatisticsDecompressBlockHint = "把这块覆盖的原文恢复到请求视图；原文很大时，下一次请求会占用更多上下文。";
	public const string StatisticsRollbackBlockHint = "恢复这块改写前的上一版摘要。";
	public const string StatisticsRetireBlockHint = "停用该块：摘要退出视图，覆盖的消息仍隐藏且可恢复。";
	public const string StatisticsRestoreBlockHint = "把停用的摘要块恢复到请求视图。";
	public const string StatisticsFoldDecision = "最近决策";
	public const string StatisticsFoldCache = "折叠缓存";
	public const string StatisticsFoldCacheHint = "折叠提交重写的估算前缀 token 合计；末次读/写来自最近一次助手用量。";
	public static string StatisticsRolledBack(string blockId) => $"已恢复 {blockId} 的上一版摘要。";
	public static string StatisticsRetired(string blockId) => $"已停用 {blockId} 的摘要。";
	public static string StatisticsRestored(string blockId) => $"已恢复 {blockId} 的摘要。";
	public const string StatisticsCopy = "复制统计";
	public const string StatisticsCopyHint = "复制当前弹层里的统计行";
	public const string StatisticsCopied = "统计已复制";
	public const string StatisticsFoldMore = "更早的摘要块";
	public const string StatisticsFoldMoreHint = "详情只列最近 100 块；更早的块仍可用 acp_status 查看。";
	public static string StatisticsFoldMoreValue(int count) => $"另有 {count} 块未列出";
	public static string StatisticsDecompressed(string blockId) => $"已解压 {blockId}，原文回到请求视图。";
	public const string FoldNoCandidates = "没有可折叠的区间：旧消息已在保护区或已被折叠。";
	public static string FoldContextPromptWithRanges(string ranges) =>
		$"折叠上下文：优先压缩这些已完成的区间：{ranges}。用 compress 工具一次调用可带多段；摘要保留结论、文件路径、错误原文和未完成事项，用中文。不要折最近三条、最后一条用户消息和当前问题。";
	public const string FoldContextPrompt = "折叠上下文：先调用 acp_status 查看可压缩区间，把已完成的旧区间压缩；摘要保留结论、文件路径、错误原文和未完成事项，用中文。不要折最近三条、最后一条用户消息和当前问题。";
	public const string StatisticsTurns = "当前分支轮次";
	public const string StatisticsMessages = "用户 / 助手消息";
	public const string StatisticsTools = "工具执行 / 失败";
	public const string StatisticsFirstToken = "首 token 延迟";
	public const string StatisticsReplyDuration = "回复总耗时";
	public const string StatisticsSpeedHintLabel = "生成速度";
	public const string StatisticsSessionSpeed = "会话均速";
	public const string StatisticsSessionEndToEndSpeed = "端到端均速";
	public const string StatisticsSessionSpeedHint = "各次有效回复的输出 token ÷ 首 token 到回复结束的活跃时长并集（重叠只算一次），不含工具执行与排队；不足 200 毫秒或整段送达的回复不入样本。";
	public const string StatisticsSessionEndToEndHint = "各次有效回复的输出 token ÷ 从请求发出到结束的活跃时长并集（重叠只算一次），含首 token 等待与重试；不含会话级 usage 条目。";
	public const string StatisticsEndToEndSpeed = "端到端速度";
	public const string StatisticsLlmDuration = "模型回复累计耗时";
	public const string StatisticsLlmDurationHint = "各次模型回复从请求到结束的耗时之和；含失败、中止与重试。";
	public const string StatisticsReplyDurationHint = "最近一条有效最终回复从请求发出到结束的墙钟耗时，含等待首 token、思考与工具执行。";
	public const string StatisticsToolDuration = "工具累计执行耗时";
	public const string StatisticsFirstTokenAverage = "平均首 token 延迟";
	public const string StatisticsMissing = "-";
	public const string CompactContext = "压缩上下文";
	public const string ContextUsed = "上下文已用";
	public const string StatisticsContextHint = "当前分支压缩/编辑后的上下文估算；超过窗口上限时保留实际百分比。";
	public const string StatisticsUsageHint = "整个会话文件累计，包含其它分支及摘要用量；不因压缩或导航清零。";
	public const string StatisticsHitHint = "缓存读取 ÷（输入 + 缓存读取 + 缓存写入），只统计有效的助手用量。";
	public const string StatisticsAverageHint = "每条有效助手消息命中率的算术平均。";
	public const string StatisticsFirstTokenHint = "模型请求发出到正文首个 delta；纯思考回复回退到首个思考 delta，旧记录不估算；失败、中止与空回复不计样本。";
	public const string StatisticsSpeedHint = "输出 token ÷ 首个非空 delta 到回复结束的时间，不含工具耗时；不足 200 毫秒或整段送达（每 delta 超过 50 token）不估算。";
	public const string StatisticsEndToEndHint = "最近一条有效最终回复的输出 token ÷ 本次模型请求从发出到结束的耗时；含首 token 等待，自动重试只计最后一次。";
	public const string StatisticsCnyHint = "按 1 USD = 7.2 CNY 估算，与 PiDeck 一致；不是实时汇率。";
	public const string StatisticsToolTimingHint = "各工具执行耗时之和；并行工具会重叠，不代表墙钟耗时。";
	public static string StatisticsSamples(int count) => $"{count} 条样本";
	public static string StatisticsTurnCount(int count) => $"{count} 轮";
}
