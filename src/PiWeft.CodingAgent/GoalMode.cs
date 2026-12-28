using System.Text;
using System.Text.Json.Nodes;
using PiWeft.CodingAgent.Compatibility;

namespace PiWeft.CodingAgent;

/// 目标模式的状态。<see cref="Phase"/> 取 <c>active</c> / <c>paused</c> / <c>blocked</c> / <c>complete</c>。
public sealed record GoalState(
	bool Enabled,
	string Phase,
	string Objective,
	int RoundsStarted,
	int MaxRounds,
	string? BlockReason,
	string? BlockCode = null,
	int ConsecutiveFailures = 0,
	long MaxTokens = 0,
	long TokensAtStart = 0,
	long ElapsedMs = 0,
	long ActiveSince = 0,
	string? ErrorDetail = null)
{
	public const string Active = "active";
	public const string Paused = "paused";
	public const string Blocked = "blocked";
	public const string Complete = "complete";

	public static GoalState Initial { get; } = new(false, Paused, string.Empty, 0, GoalMode.DefaultMaxRounds, null);

	/// 只有「启用 + active + 有目标」才续轮。
	public bool Running => Enabled && Phase == Active && Objective.Length > 0;
}

/// 目标模式：围绕一条 objective 自动续轮，直到 <c>GOAL_COMPLETE</c> / <c>GOAL_BLOCKED:</c> / 轮次上限。
/// 与 PiDeck 的 <c>pi-deck-goal-mode.ts</c> 同一套标记、文案与 widget 行格式。
public static partial class GoalMode
{
	public const string Marker = PiDeckProtocol.GoalModeMarker;

	/// 状态快照条目：跨重启只恢复为 paused，不自动续跑。
	public const string EntryType = PiDeckProtocol.GoalEntryType;

	/// 续轮指令的消息角色。不写进会话，只在本次运行里当 follow-up 交给模型。
	public const string ContinueRole = PiWeftProtocol.GoalContinueRole;

	public const string WidgetKey = PiDeckProtocol.GoalWidgetKey;

	public const int DefaultMaxRounds = 32;

	/// 目标停在轮次上限：界面据此把「恢复」换成「再加 N 轮」。
	public const string RoundLimitCode = "round-limit";

	/// 「再加 N 轮」每次加的量。界面文案与实现共用，别各写一份。
	public const int ExtraRounds = 10;

	/// 同一类失败连续这么多轮才阻塞。单次网络抖动先重试，别把整条目标停在一次错误上。
	public const int MaxConsecutiveFailures = 3;

	/// 目标累计 token 达到预算：界面据此提示「加预算」。
	public const string TokenLimitCode = "token-limit";

	/// 本轮没有任何助手回复：目标落 paused，避免空转烧轮次。
	public const string EmptyResponseCode = "empty-response";

	/// 模型请求失败达到上限。
	public const string RequestFailedCode = "request-failed";

	/// 输出达到长度上限。
	public const string OutputLimitCode = "output-limit";

	/// 模型在正文里报告阻塞（GOAL_BLOCKED: 原因）。
	public const string ReportedBlockCode = "reported";

	/// 内置阻塞码对应的展示文案；未知或模型给出的原因原样返回。
	public static string DisplayBlockReason(GoalState state)
	{
		var fallback = state.BlockReason is { Length: > 0 } raw ? raw : "blocked";
		return state.BlockCode switch
		{
			RoundLimitCode => $"达到轮次上限（{state.MaxRounds}）",
			TokenLimitCode => $"达到 token 预算（{state.MaxTokens}）",
			EmptyResponseCode => "本轮没有助手回复",
			RequestFailedCode => "请求失败",
			OutputLimitCode => "输出长度达到上限",
			_ => fallback,
		};
	}

	public static bool TryStripMarker(string text, out string objective)
	{
		if (!text.StartsWith(Marker, StringComparison.Ordinal))
		{
			objective = text;
			return false;
		}

		objective = text[Marker.Length..].TrimStart();
		return true;
	}

	/// 终态标记：独占一行的 `GOAL_COMPLETE`，或 `GOAL_BLOCKED: 原因`。
	/// 代码块里的示例不算；正文里引用这两个词也不算，否则一句「完成后写 GOAL_COMPLETE」
	/// 会让目标提前结束。行可以包在 Markdown 粗体/行内代码里，也允许句末句号。
	public static (string Phase, string? Reason)? DetectTerminal(string text)
	{
		foreach (var line in MarkdownScan.Lines(text))
		{
			if (TryParseTerminalLine(line, out var phase, out var reason))
			{
				return (phase, reason);
			}
		}

		return null;
	}

	/// 判断并解析单行终态标记：供检测与展示剥离共用，避免两边口径漂移。
	private static bool TryParseTerminalLine(ReadOnlySpan<char> line, out string phase, out string? reason)
	{
		var trimmed = NormalizeTerminalLine(line);
		if (trimmed.SequenceEqual("GOAL_COMPLETE"))
		{
			phase = GoalState.Complete;
			reason = null;
			return true;
		}

		if (TryParseBlocked(trimmed, out var blockedReason))
		{
			phase = GoalState.Blocked;
			reason = blockedReason.Length > 0 ? blockedReason : "blocked";
			return true;
		}

		phase = string.Empty;
		reason = null;
		return false;
	}

	/// 去掉整行外层的 Markdown 粗体/行内代码与句末句号；只认包裹整行的格式，
	/// 不碰原因正文里的星号。
	private static ReadOnlySpan<char> NormalizeTerminalLine(ReadOnlySpan<char> line)
	{
		var span = line.Trim();
		span = UnwrapTerminal(span);
		span = span.TrimEnd(['.', '。']);
		return UnwrapTerminal(span).Trim();
	}

	private static ReadOnlySpan<char> UnwrapTerminal(ReadOnlySpan<char> span)
	{
		span = span.Trim();
		while (true)
		{
			if (span.Length >= 4 && span.StartsWith("**", StringComparison.Ordinal) && span.EndsWith("**", StringComparison.Ordinal))
			{
				span = span[2..^2].Trim();
			}
			else if (span.Length >= 4 && span.StartsWith("__", StringComparison.Ordinal) && span.EndsWith("__", StringComparison.Ordinal))
			{
				span = span[2..^2].Trim();
			}
			else if (span.Length >= 2 && span[0] == '`' && span[^1] == '`')
			{
				span = span[1..^1].Trim();
			}
			else
			{
				return span;
			}
		}
	}

	/// `GOAL_BLOCKED` 后可带空格再跟冒号；原因取到行尾，手工扫描避开每行正则。
	private static bool TryParseBlocked(ReadOnlySpan<char> line, out string reason)
	{
		const string marker = "GOAL_BLOCKED";
		reason = string.Empty;
		if (!line.StartsWith(marker, StringComparison.Ordinal))
		{
			return false;
		}

		var rest = line[marker.Length..].TrimStart();
		if (rest.IsEmpty || rest[0] != ':')
		{
			return false;
		}

		reason = rest[1..].Trim().ToString();
		return true;
	}

	/// 文本可能含终态标记：只做字面量快扫，按行裁决仍由 <see cref="StripTerminal"/> 负责。
	public static bool MightStripTerminal(string text) =>
		text.IndexOf("GOAL_COMPLETE", StringComparison.Ordinal) >= 0 ||
		text.IndexOf("GOAL_BLOCKED", StringComparison.Ordinal) >= 0;

	/// 延迟 UTF-8 正文的终态标记快扫：不解码成 UTF-16。
	public static bool MightStripTerminal(ReadOnlySpan<byte> utf8) =>
		utf8.IndexOf("GOAL_COMPLETE"u8) >= 0 || utf8.IndexOf("GOAL_BLOCKED"u8) >= 0;

	/// 展示用：去掉回复里的终态标记行。标记仍参与状态判定，只是不该出现在正文里；
	/// 模型常把标记写在正文中间，所以按行扫全部匹配行，代码块里的行保留。
	public static string StripTerminal(string text)
	{
		if (text.Length == 0)
		{
			return text;
		}

		var builder = new StringBuilder(text.Length);
		var inFence = false;
		var removed = false;
		var start = 0;
		while (start < text.Length)
		{
			var newline = text.IndexOf('\n', start);
			var end = newline < 0 ? text.Length : newline;
			var line = text.AsSpan(start, end - start);
			if (!inFence && TryParseTerminalLine(line, out _, out _))
			{
				// 连行尾换行一起去掉：中间删一行不该留下空白行。
				removed = true;
			}
			else
			{
				if (MarkdownScan.IsFenceLine(line))
				{
					inFence = !inFence;
				}

				builder.Append(line);
				if (newline >= 0)
				{
					builder.Append('\n');
				}
			}

			if (newline < 0)
			{
				break;
			}

			start = newline + 1;
		}

		return removed ? builder.ToString().TrimEnd() : text;
	}

	/// 系统提示里的静态规则与目标全文：一次运行内不变，前缀缓存不失效。
	public static string Rules(string objective) =>
		"Rules:\n" +
		"- Work toward the objective. Prefer concrete tool use over asking the user.\n" +
		"- A goal round ends when you reply without calling tools; a plain-text reply still consumes one round.\n" +
		"- If work remains after a tool result, call the next tool in the same round instead of sending a status update.\n" +
		"- Before claiming completion, inspect the current workspace and tool results; do not rely on earlier narration.\n" +
		"- If the objective is fully achieved, end with the exact token GOAL_COMPLETE.\n" +
		"- If you are blocked by a concrete condition, end with GOAL_BLOCKED: <short reason>. Difficulty or uncertainty alone is not a blocker.\n" +
		"- Do not wait for extra confirmation once the next step is clear.\n\n" +
		$"Objective: {objective}";

	/// 每轮真正变化的只有轮次：单独一条隐藏消息，避免目标全文每轮重复进历史。
	public static string RoundLine(GoalState state) =>
		$"[GOAL MODE ACTIVE] Round: {state.RoundsStarted + 1}/{state.MaxRounds}";

	/// 旧续轮消息在投影里保留位置、内容改成这一句：直接删除会让 assistant 消息相邻，
	/// 也会让历史里的轮次标记整段消失。
	public const string FinishedRoundText = "[GOAL MODE ACTIVE] the previous round has finished.";

	/// 续轮指令带轮次，但不重复目标全文（目标在系统提示 section 里）。
	public static string ContinuationText(GoalState state) =>
		RoundLine(state) + "\n" +
		"Continue the current goal. Treat the current workspace, tool results, and session state as authoritative; " +
		"inspect them instead of assuming earlier narration is still current.\n" +
		"Make concrete progress in this round: after a tool result, call the next tool while work remains " +
		"instead of ending with a plain status update.\n" +
		"If done, write GOAL_COMPLETE. If blocked, write GOAL_BLOCKED: <reason>.";

	/// 目标开始或恢复时启动计时；已进行的累计耗时保留。
	public static GoalState StartElapsed(GoalState state, long nowMs)
	{
		var now = nowMs > 0 ? nowMs : 1;
		return state with { ActiveSince = now };
	}

	/// 暂停、阻塞或完成时把当前活动区间结算进累计耗时。
	public static GoalState SettleElapsed(GoalState state, long nowMs)
	{
		if (state.ActiveSince <= 0)
		{
			return state;
		}

		var delta = Math.Max(0, nowMs - state.ActiveSince);
		return state with
		{
			ElapsedMs = Math.Max(0, state.ElapsedMs) + delta,
			ActiveSince = 0,
		};
	}

	/// 当前累计耗时（含进行中的活动区间）。时钟回拨时只返回已累计的部分。
	public static long ElapsedAt(GoalState state, long nowMs)
	{
		var elapsed = Math.Max(0, state.ElapsedMs);
		if (state.Phase == GoalState.Active && state.ActiveSince > 0)
		{
			var delta = nowMs - state.ActiveSince;
			if (delta > 0)
			{
				elapsed += delta;
			}
		}

		return elapsed;
	}

	/// 文本状态与结束记录里的目标耗时读数，与桌面 <c>Strings.FormatDuration</c> 同一套秒/分/时档位。
	public static string FormatElapsed(long milliseconds)
	{
		var tenths = Math.Max(0, milliseconds) / 100;
		if (tenths < 600)
		{
			return tenths < 10 ? "0s" : $"{tenths / 10}.{tenths % 10}s";
		}

		var seconds = Math.Max(0, milliseconds) / 1000;
		if (seconds < 3600)
		{
			return $"{seconds / 60}m{seconds % 60:00}s";
		}

		return $"{seconds / 3600}h{seconds % 3600 / 60:00}m{seconds % 60:00}s";
	}

	/// widget 行格式与 PiDeck 的 <c>parsePiGoalWidget</c> 一致：首行 <c>phase · n/m</c>，
	/// 第二行目标全文，阻塞原因第三行；完成或无目标不占位。
	public static IReadOnlyList<string> WidgetLines(GoalState state)
	{
		if (state.Objective.Length == 0 || state.Phase == GoalState.Complete)
		{
			return [];
		}

		var head = $"{state.Phase} · {state.RoundsStarted}/{state.MaxRounds}";
		// 恢复出来的阻塞目标落 paused，但原因还在，widget 也照样显示。
		return state.BlockReason is { Length: > 0 } reason
			? [head, state.Objective, reason]
			: [head, state.Objective];
	}

	/// 目标全文只在变化时写：32 轮上限下每轮都写一份目标原文会堆满历史。
	/// 清除要显式写空目标（<paramref name="includeObjective"/> 为 true），读端才不会穿透到旧目标；
	/// 完成靠 <c>enabled:false</c> 在回溯时截断，不必重复目标。
	/// 预算字段总是显式写出 0：PiDeck 写回的条目会缺这些键，显式 0 让读端分得清「清空」与「宿主没写」。
	/// 阻塞原因/码只看最新条目，空值省略即可。
	public static JsonObject Encode(GoalState state, bool includeObjective = true)
	{
		var data = new JsonObject
		{
			["enabled"] = state.Enabled,
			["phase"] = state.Phase,
			["roundsStarted"] = state.RoundsStarted,
			["maxGoalRounds"] = state.MaxRounds,
			["consecutiveFailures"] = state.ConsecutiveFailures,
			["maxTokens"] = state.MaxTokens,
			["tokensAtStart"] = state.TokensAtStart,
			["elapsedMs"] = Math.Max(0, state.ElapsedMs),
		};
		if (!string.IsNullOrEmpty(state.BlockReason))
		{
			data["blockReason"] = state.BlockReason;
		}

		if (!string.IsNullOrEmpty(state.BlockCode))
		{
			data["blockCode"] = state.BlockCode;
		}

		if (!string.IsNullOrEmpty(state.ErrorDetail))
		{
			data["errorDetail"] = state.ErrorDetail;
		}

		if (includeObjective)
		{
			data["objective"] = state.Objective;
		}

		return data;
	}

	/// 从单条记录恢复，保留给只读一条条目的调用方。
	public static GoalState Decode(JsonNode? data) => Decode(data is null ? [] : [data]);

	/// 按分支顺序恢复目标。目标全文不是每条都写，得从尾部往回找最近一条带 objective 的记录；
	/// 遇到 <c>enabled:false</c> 立即截断，否则清除或完成之后重启会穿透到更早的目标（PiDeck #395）。
	/// 恢复出来的目标一律为 paused：重启后自动续跑等于绕过用户。
	public static GoalState Decode(IReadOnlyList<JsonNode?> entries)
	{
		if (entries.Count == 0)
		{
			return GoalState.Initial;
		}

		// 先定当前目标段：最后一条 enabled:false 之后才是活着的目标，
		// 预算字段回溯不能穿透到上一条目标的记录。
		var segmentStart = 0;
		for (var index = entries.Count - 1; index >= 0; index--)
		{
			if (entries[index] is JsonObject entry &&
				entry["enabled"] is JsonValue enabled &&
				enabled.TryGetValue<bool>(out var on) && !on)
			{
				segmentStart = index + 1;
				break;
			}
		}

		var objective = string.Empty;
		for (var index = entries.Count - 1; index >= segmentStart; index--)
		{
			if (entries[index] is JsonObject entry &&
				entry["objective"] is JsonValue value &&
				value.TryGetValue<string>(out var text))
			{
				objective = text;
				break;
			}
		}

		if (objective.Length == 0)
		{
			return GoalState.Initial;
		}

		var latest = entries[^1] as JsonObject;
		var rounds = latest?["roundsStarted"] is JsonValue roundsValue && roundsValue.TryGetValue<int>(out var started)
			? Math.Max(0, started)
			: 0;
		var max = latest?["maxGoalRounds"] is JsonValue maxValue && maxValue.TryGetValue<int>(out var limit) && limit > 0
			? limit
			: DefaultMaxRounds;
		var reason = latest?["blockReason"] is JsonValue reasonValue && reasonValue.TryGetValue<string>(out var reasonText)
			? reasonText
			: null;
		var code = latest?["blockCode"] is JsonValue codeValue && codeValue.TryGetValue<string>(out var codeText)
			? codeText
			: null;
		// PiDeck 的阻塞条目只有 blockReason，没有 blockCode：恢复出来后要能照常显示
		// 内置原因并按轮次上限给「+10 轮」，否则会在恢复后跑一轮又撞上限。
		code ??= InferBlockCode(reason);
		var errorDetail = latest?["errorDetail"] is JsonValue errorValue &&
			errorValue.TryGetValue<string>(out var errorText) && errorText.Length > 0
				? errorText
				: null;
		var failures = latest?["consecutiveFailures"] is JsonValue failuresValue &&
			failuresValue.TryGetValue<int>(out var failureCount) && failureCount > 0
				? failureCount
				: 0;
		// 预算字段 PiDeck 不认识：中间夹着 PiDeck 写回的条目时向前找最近一条 PiWeft 记录，
		// 但不跨 enabled:false 段，避免把上一条目标的预算带过来。
		var maxTokens = ReadLongField(entries, segmentStart, "maxTokens");
		var tokensAtStart = ReadLongField(entries, segmentStart, "tokensAtStart");
		var elapsedMs = ReadLongField(entries, segmentStart, "elapsedMs");

		return new GoalState(
			Enabled: true,
			Phase: GoalState.Paused,
			Objective: objective,
			RoundsStarted: rounds,
			MaxRounds: max,
			BlockReason: reason,
			BlockCode: code,
			ConsecutiveFailures: failures,
			MaxTokens: maxTokens,
			TokensAtStart: tokensAtStart,
			ElapsedMs: elapsedMs,
			ActiveSince: 0,
			ErrorDetail: errorDetail);
	}

	/// PiDeck 写回的阻塞条目没有 blockCode，按它固定的 blockReason 文案还原。
	private static string? InferBlockCode(string? reason)
	{
		if (string.IsNullOrEmpty(reason))
		{
			return null;
		}

		if (reason.StartsWith("reached max rounds", StringComparison.Ordinal))
		{
			return RoundLimitCode;
		}

		if (reason.StartsWith("reached token budget", StringComparison.Ordinal))
		{
			return TokenLimitCode;
		}

		return reason switch
		{
			"output length limit" => OutputLimitCode,
			"request failed" => RequestFailedCode,
			"empty assistant response" => EmptyResponseCode,
			_ => null,
		};
	}

	private static long ReadLongField(IReadOnlyList<JsonNode?> entries, int segmentStart, string name)
	{
		for (var index = entries.Count - 1; index >= segmentStart; index--)
		{
			if (entries[index] is JsonObject entry && entry.TryGetPropertyValue(name, out var node))
			{
				if (node is JsonValue value)
				{
					if (value.TryGetValue<long>(out var result))
					{
						return Math.Max(0, result);
					}

					if (value.TryGetValue<int>(out var intResult))
					{
						return Math.Max(0, intResult);
					}
				}

				return 0;
			}
		}

		return 0;
	}
}
