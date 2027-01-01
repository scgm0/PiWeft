using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PiWeft.CodingAgent.Subagents;

namespace PiWeft.Desktop;

internal static class ExecutionProcess
{
	/// 表头摘要只读正文开头的这么多字符。步骤摘要只留前 80 个非空白字符，这个窗口足够跳过大段
	/// 缩进与空行，又不至于为一行摘要把几十 KB 的工具输出解出来。
	internal const int SummaryPrefix = 4096;

	public static IReadOnlyList<ChatEntry> Project(IReadOnlyList<ChatEntry> entries, bool busy) =>
		ProjectRange(entries, 0, busy, out _);

	private static double? TurnDuration(double start, double end, double askWait)
	{
		if (!double.IsFinite(start) || !double.IsFinite(end) || end <= start)
			return null;
		var total = end - start - askWait;
		return total >= 0 && double.IsFinite(total) ? total : null;
	}

	/// Projects from <paramref name="start"/> and reports where the last user turn begins in the result.
	/// Turn boundaries are independent, so a streaming tail can be re-projected without rebuilding the
	/// historical prefix.
	internal static List<ChatEntry> ProjectRange(
		IReadOnlyList<ChatEntry> entries,
		int start,
		bool busy,
		out int lastTurnStart)
	{
		var rows = new List<ChatEntry>();
		var turn = new List<ChatEntry>();
		string? turnId = null;
		lastTurnStart = 0;
		for (var index = start; index < entries.Count; index++)
		{
			var entry = entries[index];
			// 模式状态独立一行：先收掉当前过程组，不把它塞进组里，也不假装开始新的一轮。
			if (entry.Role == ChatRole.System)
			{
				Flush(false);
				turnId = null;
				rows.Add(entry);
				continue;
			}

			if (entry.Role.IsTurnBoundary())
			{
				// 用户消息与继续生成收据都自己开一轮：前一轮要保独立，
				// 否则它的半截回答会被挤进下一轮的过程组。
				Flush(false);
				lastTurnStart = rows.Count;
				rows.Add(entry);
				turnId = entry.EntryId ?? entry.Role switch
				{
					ChatRole.User => $"user/{rows.Count}/{entry.Timestamp}",
					_ => $"notice/{rows.Count}/{entry.Timestamp}",
				};
			}
			// 回报不另起一轮：它触发了新的一次请求，但从用户视角仍是同一问一答里的一段，
			// 折进当前执行过程组当一步，避免时间线上冒出第二个「执行过程」。
			else turn.Add(entry);
		}
		Flush(busy);
		return rows;

		void Flush(bool live)
		{
			if (turn.Count == 0) return;
			// Most turns contain no tool calls; allocating a dictionary and a second list for
			// every tail projection was measurable GC churn during streaming. Compact the
			// already-owned turn list in place instead.
			Dictionary<string, int>? tools = null;
			int uniqueCount = 0;
			for (int read = 0; read < turn.Count; read++)
			{
				var entry = turn[read];
				if (entry.Role == ChatRole.Tool && entry.ToolCallId is { Length: > 0 } call)
				{
					if (tools is not null && tools.TryGetValue(call, out var index))
					{
						// Result replaces the pending call in place, retaining the group's identity.
						turn[index] = entry with
						{
							EntryId = turn[index].EntryId,
							ToolArguments = entry.ToolArguments ?? turn[index].ToolArguments ?? turn[index].Text,
						};
						continue;
					}
					(tools ??= new Dictionary<string, int>(StringComparer.Ordinal))[call] = uniqueCount;
				}
				turn[uniqueCount++] = entry;
			}
			if (uniqueCount < turn.Count)
			{
				turn.RemoveRange(uniqueCount, turn.Count - uniqueCount);
			}
			var unique = turn;
			var last = unique[^1];
			var answer = last.Role == ChatRole.Assistant && (last.TextLength > 0 || last.Images.Count > 0) ? last : null;
			var turnKey = turnId ?? unique[0].EntryId ?? unique[0].Timestamp.ToString();
			// 思考步骤的键必须跨「流式行 → 落盘后的最终行」稳定：源 EntryId 会从
			// live-assistant/... 变成会话条目 id，用轮次 + 序号代替。否则组键/步骤键
			// 在思考结束的瞬间变化，虚拟化行被重建、展开的思考也随之折叠。
			var thinkingSequence = 0;
			var process = new List<ChatEntry>(unique.Count);
			double? answerDuration = null;
			var turnStart = double.PositiveInfinity;
			var turnEnd = double.NegativeInfinity;
			var askWait = 0.0;
			foreach (var entry in unique)
			{
				if (entry.Role == ChatRole.Assistant)
				{
					answerDuration = entry.DurationMs;
					if (entry.Timestamp > 0)
					{
						turnStart = Math.Min(turnStart, entry.Timestamp);
						if (entry.DurationMs is > 0 and { } replyMs && double.IsFinite(replyMs))
							turnEnd = Math.Max(turnEnd, entry.Timestamp + replyMs);
					}
					else if (entry.ThinkingStartedAt is > 0 and { } assistantThinkingStart)
					{
						turnStart = Math.Min(turnStart, assistantThinkingStart);
						if (entry.ThinkingEndedAt is > 0 and { } assistantThinkingEnd)
							turnEnd = Math.Max(turnEnd, assistantThinkingEnd);
					}
				}
				if (entry.Role == ChatRole.Tool && entry.Timestamp > 0)
				{
					if (entry.IsStreaming && entry.ToolStartedAt is > 0 and { } toolStarted)
					{
						turnStart = Math.Min(turnStart, toolStarted);
					}
					else if (entry.DurationMs is >= 0 and { } toolMs && double.IsFinite(toolMs))
					{
						turnStart = Math.Min(turnStart, entry.Timestamp - toolMs);
					}
					else
					{
						turnStart = Math.Min(turnStart, entry.Timestamp);
					}

					if (!entry.IsStreaming)
					{
						turnEnd = Math.Max(turnEnd, entry.Timestamp);
						// AgentLoop 把 ask_question 等用户作答的时间算进了工具耗时，整轮墙钟不能把它算成执行时间。
						if (entry.ToolName is "ask_question" && entry.DurationMs is > 0 and { } waitMs && double.IsFinite(waitMs))
							askWait += waitMs;
					}
				}
				if (entry.ThinkingStartedAt is > 0 and { } thinkingStart)
				{
					turnStart = Math.Min(turnStart, thinkingStart);
					if (entry.ThinkingEndedAt is > 0 and { } thinkingEnd)
						turnEnd = Math.Max(turnEnd, thinkingEnd);
				}
				// 会话先落盘、视图模型的流式行还没收口时，同一条助手消息会同时以落盘行与流式行
				// 出现（时间戳相同）。只留流式那一行：落盘的那份否则会被当成中间回复折进过程组，
				// 同一段正文出现在组里和助手消息行两处，思考也会多出一步。
				if (!ReferenceEquals(entry, answer) && entry.Role == ChatRole.Assistant && !entry.IsStreaming &&
					answer is { IsStreaming: true, Timestamp: not 0 } && entry.Timestamp == answer.Timestamp)
				{
					continue;
				}
				if (entry.ThinkingLength > 0 || entry.IsThinking)
				{
					var step = entry with
					{
						EntryId = $"thinking/{turnKey}/{thinkingSequence++}", Text = string.Empty, Images = [], Compact = true,
						// 独立的 thinking_start/end 跨度优先（有正文的组合消息也用它）；
						// 历史会话没有这份事实时才退回整条回复的 DurationMs，且只在纯思考时可信。
						DurationMs = entry.ThinkingDurationMs is { } thinkingMs
							? thinkingMs
							: entry.TextLength == 0 && entry.Images.Count == 0 ? entry.DurationMs : null,
					};
					// 已收口的轮次不可能还在思考：中途插入的用户消息会把上一轮按 non-live 投影，
					// 留下 live 快照就会带着「正在思考…」和秒表被缓存进前缀，之后没人再更新这一行。
					if (!live && (step.IsThinking || step.IsStreaming))
						step = step with { IsThinking = false, IsStreaming = false };
					process.Add(step);
				}
				if (ReferenceEquals(entry, answer)) continue;
				if (entry.Role != ChatRole.Assistant || entry.TextLength > 0 || entry.Images.Count > 0)
				{
					// 组内步骤不显示轮末 chip（Compact）：清掉改动列表，省下每帧的补丁字符串比较。
					var item = entry.ThinkingLength == 0 && !entry.IsThinking
						? entry with { Compact = true, ChangedFiles = [] }
						: entry with { Thinking = string.Empty, IsThinking = false, Compact = true, ChangedFiles = [] };
					if (!live && item.IsStreaming)
						item = item.Role == ChatRole.Tool
							? item with { IsStreaming = false, IsStopped = true }
							: item with { IsStreaming = false };
					// 工具步骤用调用 id 作键，不用消息条目 id：流式消息落盘后
					// ChatViewModel 会换掉行 EntryId，否则组键/展开态会跟着重建。
					if (item.Role == ChatRole.Tool && item.ToolCallId is { Length: > 0 } toolCallId)
						item = item with { EntryId = $"tool/{toolCallId}" };
					process.Add(item);
				}
			}
			if (process.Count > 0)
				rows.Add(new ChatEntry
				{
					Role = ChatRole.Process, Text = string.Empty,
					EntryId = $"process/{turnKey}",
					Timestamp = unique[0].Timestamp, ProcessEntries = process, IsStreaming = live,
					// 总耗时 = 整轮墙钟（首个过程条目的起点到最后一个条目的结束），扣除 ask_question 用户等待；
					// 无时间戳的旧记录退回最终回复的 DurationMs。
					DurationMs = TurnDuration(turnStart, turnEnd, askWait) ?? answerDuration,
				});
			if (answer is not null)
			{
				var finalAnswer = answer.ThinkingLength == 0 && !answer.IsThinking
					? answer
					: answer with { Thinking = string.Empty, IsThinking = false };
				// 收口后的轮次不再显示「正在回复…」：live 快照被按 non-live 投影时也要落定。
				if (!live && finalAnswer.IsStreaming) finalAnswer = finalAnswer with { IsStreaming = false };
				rows.Add(finalAnswer);
			}
			turn.Clear();
		}
	}

	public readonly record struct Stats(int Tools, int Thinking, int Interim, int Errors, int Stopped)
	{
		/// 回报也算一步：统计口径与「能不能折进过程组」保持一致。
		public int Reports { get; init; }
	}

	public static Stats Count(IReadOnlyList<ChatEntry> entries)
	{
		var tools = 0;
		var thinking = 0;
		var interim = 0;
		var errors = 0;
		var stopped = 0;
		var reports = 0;
		// 索引循环：IReadOnlyList<T> 的 foreach 每帧都要分配一个接口枚举器。
		for (var index = 0; index < entries.Count; index++)
		{
			var entry = entries[index];
			if (entry.Role == ChatRole.Tool)
			{
				tools++;
			}

			if (entry.Role == ChatRole.Report)
			{
				reports++;
			}

			if (entry.ThinkingLength > 0 || entry.IsThinking)
			{
				thinking++;
			}

			if (entry.Role == ChatRole.Assistant && (entry.TextLength > 0 || entry.Images.Count > 0))
			{
				interim++;
			}

			if (entry.Role == ChatRole.Error || entry.IsError)
			{
				errors++;
			}

			if (entry.IsStopped)
			{
				stopped++;
			}
		}

		return new Stats(tools, thinking, interim, errors, stopped) { Reports = reports };
	}

	public static string Summary(IReadOnlyList<ChatEntry> entries)
	{
		var stats = Count(entries);
		if (stats.Tools + stats.Thinking + stats.Interim + stats.Errors == 0)
		{
			return string.Empty;
		}

		var builder = new System.Text.StringBuilder();
		Append("工具", stats.Tools);
		Append("思考", stats.Thinking);
		Append("中间回复", stats.Interim);
		Append("失败", stats.Errors);
		return builder.ToString();

		void Append(string label, int count)
		{
			if (count == 0)
			{
				return;
			}

			if (builder.Length > 0)
			{
				builder.Append("  ·  ");
			}

			builder.Append(label).Append(' ').Append(count);
		}
	}

	/// 组头结束态摘要：只列工具类别（PiDeck 同款，思考不计入；纯思考组由调用方给「已完成分析」）。
	/// 类别超过三个时收成「… 等」，否则组头会跟着工具种类无限变长。
	public static string GroupSummary(IReadOnlyList<ChatEntry> entries)
	{
		// 类别只有 8 种：用位掩码去重、栈上存下标，不再为每次组头变化分配 List + HashSet + string.Join。
		Span<int> picked = stackalloc int[3];
		var count = 0;
		var seen = 0;
		var truncated = false;
		for (var index = 0; index < entries.Count; index++)
		{
			var entry = entries[index];
			// 回报也是一步：不单列的话，含回报的组会被一句「执行了命令」概括掉。
			var kind = entry.Role switch
			{
				ChatRole.Report => ReportKind(entry),
				ChatRole.Tool => entry.ToolName switch
				{
					"read" => 0, "write" => 1, "edit" => 2, "bash" or "terminal" or "powershell" => 3,
					"grep" or "find" or "ls" => 4, "todo" => 5, "ask_question" => 6, _ => 7,
				},
				_ => -1,
			};
			if (kind < 0)
			{
				continue;
			}
			var bit = 1 << kind;
			if ((seen & bit) != 0) continue;
			seen |= bit;
			if (count < 3) picked[count++] = kind;
			else truncated = true;
		}

		if (count == 0) return string.Empty;
		// 最多三项，直接拼：类别顺序仍是首次出现的顺序。
		var summary = count switch
		{
			1 => Activities[picked[0]],
			2 => $"{Activities[picked[0]]}、{Activities[picked[1]]}",
			_ => $"{Activities[picked[0]]}、{Activities[picked[1]]}、{Activities[picked[2]]}",
		};
		return truncated ? Strings.ProcessGroupMore(summary) : summary;
	}

	// 与上面的 switch 分支一一对应（下标即类别号）。
	private static readonly string[] Activities =
	[
		"已读取文件", "已写入文件", "修改了文件", "执行了命令",
		"已搜索代码", "更新了计划", "已向你提问", "已调用工具",
		"收到子代理回报", "收到父会话消息", "收到子会话回报", "收到关联会话消息",
	];

	/// 回报的类别按行标题区分：关联会话消息不是子代理回报，不能都写成同一句话。
	private static int ReportKind(ChatEntry entry)
	{
		var label = entry.Label;
		if (label is null)
		{
			return 8;
		}

		if (label.StartsWith(Strings.ReportParentMessage, StringComparison.Ordinal)) return 9;
		if (label.StartsWith(Strings.ReportLinkedChild, StringComparison.Ordinal)) return 10;
		if (label.StartsWith(Strings.ReportLinkedMessage, StringComparison.Ordinal)) return 11;
		return 8;
	}

	public static string RunningLabel(IReadOnlyList<ChatEntry> entries)
	{
		// 组头跟着最新一步走：思考接在工具后面时，按最近一次工具报类别会让组头一直挂着
		// 「正在运行命令」，而组体最后一行已经是「正在思考…」。
		if (EndsWithThinking(entries))
		{
			return Strings.ProcessGroupThinking;
		}

		for (var index = entries.Count - 1; index >= 0; index--)
		{
			if (entries[index].Role == ChatRole.Tool)
			{
				return RunningLabelFor(entries[index].ToolName);
			}
		}

		return Strings.ProcessGroupAnalyzing;
	}

	/// 组只把工具与思考切成成员，最后一步是 Assistant 就是尚未收口的思考行。
	private static bool EndsWithThinking(IReadOnlyList<ChatEntry> entries) =>
		entries.Count > 0 && entries[^1].Role == ChatRole.Assistant;

	private static string RunningLabelFor(string? toolName) => toolName switch
	{
		"read" => Strings.ProcessGroupRead,
		"write" => Strings.ProcessGroupWrite,
		"edit" => Strings.ProcessGroupEdit,
		"bash" or "terminal" or "powershell" => Strings.ProcessGroupCommands,
		"grep" or "find" or "ls" => Strings.ProcessGroupSearch,
		"todo" => Strings.ProcessGroupTodo,
		"ask_question" => Strings.ProcessGroupAsk,
		_ => Strings.ProcessGroupTools,
	};

	public static string GroupIcon(IReadOnlyList<ChatEntry> entries)
	{
		if (EndsWithThinking(entries))
		{
			return "sparkles";
		}

		for (var index = entries.Count - 1; index >= 0; index--)
		{
			if (entries[index].Role == ChatRole.Tool)
			{
				return GroupIconFor(entries[index].ToolName);
			}
		}

		return "sparkles";
	}

	private static string GroupIconFor(string? toolName) => toolName switch
	{
		"read" => "file-text",
		"write" or "edit" => "square-pen",
		"bash" or "terminal" or "powershell" => "terminal",
		"grep" or "find" or "ls" => "search",
		"todo" => "list-checks",
		"ask_question" => "circle-question-mark",
		_ => "play",
	};

	public static string? RunningDetail(IReadOnlyList<ChatEntry> entries)
	{
		if (entries.Count == 0 || entries[^1] is not { Role: ChatRole.Tool } tool)
		{
			return null;
		}

		// ask_question 的正文是 JSON 题包，直接把第一题原文放到组头；读不到就只留「正在等待回答」。
		if (tool.ToolName is "ask_question")
		{
			return AskQuestionPreview(tool);
		}

		return ToolAction(tool, running: true);
	}

	private static string? AskQuestionPreview(ChatEntry entry)
	{
		if (entry.ToolArguments is not { Length: > 0 } arguments)
		{
			return null;
		}

		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(arguments);
		}
		catch (Exception error) when (error is JsonException or ArgumentException)
		{
			return null;
		}

		using (document)
		{
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				return null;
			}

			if (root.TryGetProperty("question", out var single) && single.ValueKind == JsonValueKind.String &&
				single.GetString() is { Length: > 0 } text)
			{
				return Strings.ToolDetail(text);
			}

			if (root.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
			{
				foreach (var item in questions.EnumerateArray())
				{
					if (item.ValueKind != JsonValueKind.Object ||
						!item.TryGetProperty("question", out var value) || value.ValueKind != JsonValueKind.String ||
						value.GetString() is not { Length: > 0 } question)
					{
						continue;
					}

					return Strings.ToolDetail(question);
				}
			}
		}

		return null;
	}

	public static string ToolAction(ChatEntry entry, bool running)
	{
		// ask_question 的参数是题包 JSON，行内只给第一题原文（读不到就不占位）。
		if (entry.ToolName is "ask_question")
		{
			return AskQuestionPreview(entry) ?? string.Empty;
		}

		if (entry.ToolName is "todo")
		{
			return ToolCallDetails.TodoPreview(entry.ToolArguments) ??
				Strings.ToolDetail(entry.ToolArguments is { Length: > 0 } todoArguments ? todoArguments : entry.TextPrefix(SummaryPrefix));
		}

		// 子代理工具：行内只给「委派谁 / 等谁 / 发给谁」，完整参数留在展开里。
		if (SubagentTools.IsName(entry.ToolName ?? string.Empty))
		{
			var target = SubagentActionDetail(entry);
			var action = entry.ToolName switch
			{
				SubagentTools.DelegateName => Strings.ToolActionDelegate,
				SubagentTools.WaitName => Strings.ToolActionSubagentWait,
				SubagentTools.ListName => Strings.ToolActionSubagentList,
				SubagentTools.ReadName => Strings.ToolActionSubagentRead,
				SubagentTools.SendName => Strings.ToolActionSubagentSend,
				_ => Strings.ToolActionSubagentStop,
			};

			return target.Length == 0 ? action : Strings.ToolAction(action, target, running);
		}

		var verb = entry.ToolName switch
		{
			"bash" or "terminal" or "powershell" => Strings.ToolActionExecute,
			"read" => Strings.ToolActionRead,
			"write" or "edit" => Strings.ToolActionEdit,
			"grep" or "find" or "ls" => Strings.ToolActionSearch,
			_ => null,
		};
		if (verb is null)
		{
			return Strings.ToolDetail(entry.ToolArguments is { Length: > 0 } arguments ? arguments : entry.TextPrefix(SummaryPrefix));
		}

		return Strings.ToolAction(verb, DetailPreview(entry), running);
	}

	/// <summary>子代理工具的行内摘要：delegate 给角色加任务首行，其余给目标名。</summary>
	private static string SubagentActionDetail(ChatEntry entry)
	{
		var arguments = entry.ToolArguments;
		if (arguments is not { Length: > 0 })
		{
			return Strings.ToolDetail(entry.TextPrefix(SummaryPrefix));
		}

		if (entry.ToolName == SubagentTools.DelegateName)
		{
			var agent = JsonField(arguments, "agent");
			var task = JsonField(arguments, "task");
			var label = JsonField(arguments, "label");
			if (agent is null) return Strings.ToolDetail(arguments);
			if (label is { Length: > 0 })
			{
				return Strings.ToolDetail($"{agent} · {label}");
			}

			return task is { Length: > 0 }
				? Strings.ToolDetail($"{agent} · {TaskLine(task)}")
				: Strings.ToolDetail(agent);
		}

		if (entry.ToolName == SubagentTools.WaitName)
		{
			var names = JsonStringArray(arguments, "names");
			var detail = names is { Length: > 0 } ? Strings.ToolDetail(names) : Strings.ToolActionSubagentWaitAll;
			return HasTrueFlag(arguments, "any")
				? $"{detail} · {Strings.ToolAnyOne}"
				: detail;
		}

		if (entry.ToolName == SubagentTools.ListName)
		{
			return string.Empty;
		}

		return Strings.ToolDetail(JsonField(arguments, "id") ?? arguments);
	}

	/// 任务首行：子代理的简短够用，多行 brief 在展开里看全文。
	private static string TaskLine(string task)
	{
		var span = task.AsSpan().Trim();
		var newline = span.IndexOfAny('\n', '\r');
		if (newline > 0)
		{
			span = span[..newline];
		}

		return span.Length <= 48 ? span.ToString() : string.Concat(span[..48], "…");
	}

	/// 读一个字符串数组字段，拼成逗号列表；非数组或空时返回 null。
	private static string? JsonStringArray(string arguments, string field)
	{
		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(arguments);
		}
		catch (Exception error) when (error is JsonException or ArgumentException)
		{
			return null;
		}

		using (document)
		{
			if (document.RootElement.ValueKind != JsonValueKind.Object ||
				!document.RootElement.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.Array)
			{
				return null;
			}

			var builder = new StringBuilder(32);
			foreach (var item in value.EnumerateArray())
			{
				if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } text)
				{
					continue;
				}

				if (builder.Length > 0) builder.Append(", ");
				builder.Append(text);
			}

			return builder.Length > 0 ? builder.ToString() : null;
		}
	}

	private static string DetailPreview(ChatEntry entry)
	{
		if (entry.ToolArguments is not { Length: > 0 } arguments)
		{
			return Strings.ToolDetail(entry.TextPrefix(SummaryPrefix));
		}

		if (entry.ToolName is "bash" or "terminal" or "powershell" && JsonField(arguments, "command") is { } command)
		{
			return Strings.ToolDetail(command);
		}

		if (entry.ToolName is "read" or "write" or "edit" or "grep" or "find" or "ls")
		{
			if (JsonField(arguments, "path", "file_path", "filePath", "pattern") is { } target)
			{
				return Strings.ToolDetail(target);
			}
		}

		return Strings.ToolDetail(arguments);
	}

	private static bool HasTrueFlag(string arguments, string name)
	{
		try
		{
			using var document = JsonDocument.Parse(arguments);
			return document.RootElement.ValueKind == JsonValueKind.Object &&
				document.RootElement.TryGetProperty(name, out var value) &&
				value.ValueKind == JsonValueKind.True;
		}
		catch (Exception error) when (error is JsonException or ArgumentException)
		{
			return false;
		}
	}

	/// 形参用 span，不用数组：这条路径在一次投影里会被每个工具条目调用一次，
	/// <c>params string[]</c> 每次调用都要分配一个小数组，而实参全是内联字面量。
	private static string? JsonField(string arguments, params ReadOnlySpan<string> names)
	{
		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(arguments);
		}
		catch (Exception error) when (error is JsonException or ArgumentException)
		{
			return null;
		}

		using (document)
		{
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				return null;
			}

			foreach (var name in names)
			{
				if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
					value.GetString() is { Length: > 0 } text)
				{
					return text;
				}
			}
		}

		return null;
	}
}

/// Keeps the projected history across streaming frames: only the last user turn is projected again
/// while its tail changes. The static <see cref="ExecutionProcess.Project"/> still does a full pass.
internal sealed class ExecutionProcessProjector
{
	private ChatEntry[] _source = [];
	// 前缀行复用同一块缓冲：尾投每帧只有当前轮在变，以前每帧都新分配一个「历史行数」长的数组。
	// 返回的 ArraySegment 只在本帧有效，消费端（行表）同步复制后再不接受旧引用。
	private ChatEntry[] _projected = [];
	private int _projectedCount;
	private int _lastBoundarySourceIndex = -1;
	private int _prefixRows;

	public int LastStablePrefix { get; private set; }

	public bool LastPrefixReused { get; private set; }

	public long TailPasses { get; private set; }

	public long FullPasses { get; private set; }

	public IReadOnlyList<ChatEntry> Project(IReadOnlyList<ChatEntry> entries, bool busy)
	{
		var lastBoundary = LastBoundaryIndex(entries);
		// 缓存能担保的前缀是「上一次投影时的最后一个轮次边界」之前的行：那些轮次早已定稿，
		// 投影结果与 busy 无关。因此 busy 翻转（回合开始/结束）与新边界都只需要从旧的
		// 边界重投尾部。长会话上一次全量要一百多毫秒，正好落在每回合的起止帧上。
		if (lastBoundary >= 0 && _lastBoundarySourceIndex >= 0 && lastBoundary >= _lastBoundarySourceIndex &&
			PrefixEquals(entries, _source, _lastBoundarySourceIndex))
		{
			// Turn boundaries are independent, so the rows of every earlier turn are still valid.
			TailPasses++;
			var tail = ExecutionProcess.ProjectRange(entries, _lastBoundarySourceIndex, busy, out var lastTurnStart);
			var needed = _prefixRows + tail.Count;
			if (_projected.Length < needed)
			{
				Array.Resize(ref _projected, Math.Max(needed, _projected.Length * 2));
			}

			CollectionsMarshal.AsSpan(tail).CopyTo(_projected.AsSpan(_prefixRows));
			_projectedCount = needed;
			// 消费端（时间线行表）手里还是上一帧的行。这一帧若把刚收口的一轮从尾部移进前缀，
			// 那些行是本次重新投影的，未必与上一帧同引用；只能先担保旧前缀，下一帧再担保整段。
			// 否则行表会跳过它们、继续用上一帧的流式快照，思考/工具秒表就停不下来。
			var stablePrefix = _prefixRows;
			if (lastBoundary != _lastBoundarySourceIndex)
			{
				// 新一轮开始：前一次的流式尾部随本轮定稿，从现在起由新边界担保。
				// lastTurnStart 是相对本次重投起点的行号，转成绝对前缀长度要加上旧前缀。
				_source = [.. entries];
				_prefixRows += lastTurnStart;
				_lastBoundarySourceIndex = lastBoundary;
			}
			LastStablePrefix = stablePrefix;
			LastPrefixReused = true;
			return new ArraySegment<ChatEntry>(_projected, 0, _projectedCount);
		}

		FullPasses++;
		var full = ExecutionProcess.ProjectRange(entries, 0, busy, out var lastTurnStartFull);
		_source = [.. entries];
		if (_projected.Length < full.Count)
		{
			Array.Resize(ref _projected, Math.Max(full.Count, 16));
		}

		CollectionsMarshal.AsSpan(full).CopyTo(_projected);
		_projectedCount = full.Count;
		_lastBoundarySourceIndex = lastBoundary;
		_prefixRows = lastBoundary >= 0 ? lastTurnStartFull : 0;
		LastStablePrefix = _prefixRows;
		LastPrefixReused = false;
		return new ArraySegment<ChatEntry>(_projected, 0, _projectedCount);
	}

	/// 尾投的起点必须和 <see cref="ExecutionProcess.ProjectRange"/> 认的轮次边界一致：
	/// 只认用户消息的话，继续生成的收据会把前缀盖到边界之后，尾投再把同一段铺一遍。
	private static int LastBoundaryIndex(IReadOnlyList<ChatEntry> entries)
	{
		for (var index = entries.Count - 1; index >= 0; index--)
		{
			if (entries[index].Role.IsTurnBoundary())
			{
				return index;
			}
		}

		return -1;
	}

	private static bool PrefixEquals(IReadOnlyList<ChatEntry> entries, ChatEntry[] source, int count)
	{
		if (source.Length < count || entries.Count < count)
		{
			return false;
		}

		for (var index = 0; index < count; index++)
		{
			if (!ReferenceEquals(entries[index], source[index]))
			{
				return false;
			}
		}

		return true;
	}
}
