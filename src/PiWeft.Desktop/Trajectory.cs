using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using PiWeft.CodingAgent.Compatibility;
using PiWeft.CodingAgent.Session;

namespace PiWeft.Desktop;

/// 轨迹账本的泳道：一条会话在时间轴上同时有「用户输入 / 模型回复 / 工具执行 / 过程事件」四条线。
/// 与 PiDeck 的会话轨迹同一口径（输入 / 模型 / 工具 / 过程）。
internal enum TrajectoryLane
{
	Input,
	Model,
	Tools,
	Process,
}

internal enum TrajectoryKind
{
	User,
	Assistant,
	Thinking,
	Tool,
	Error,
	SystemPrompt,
	ModelChange,
	ThinkingChange,
	Compaction,
	BranchSummary,
	Usage,
	Custom,
	SessionInfo,
	ContextEdit,
	InternalPrompt,
	Label,
	Unknown,
}

/// 账本里的一行。只保存渲染与检查器需要的最小字段：正文/工具结果这类大对象保留源引用，
/// 摘要按前缀就地生成，不把整份历史复制进轨迹模型（长会话里工具输出动辄几十 KB）。
internal sealed class TrajectoryRecord
{
	public required string Id { get; init; }

	public required TrajectoryKind Kind { get; init; }

	public required TrajectoryLane Lane { get; init; }

	public int TurnIndex { get; internal set; }

	public required string Summary { get; init; }

	public long StartedAt { get; internal set; }

	public long? EndedAt { get; internal set; }

	public double? DurationMs { get; internal set; }

	public string? Status { get; internal set; }

	public bool IsError { get; internal set; }

	public string? ToolName { get; init; }

	public string? ToolCallId { get; init; }

	public string? CustomType { get; init; }

	public string? Provider { get; init; }

	public string? ModelId { get; init; }

	public string? ThinkingLevel { get; init; }

	public Usage? Usage { get; init; }

	public long? TokensBefore { get; init; }

	public bool IsInitialPrompt { get; init; }

	public string? Detail { get; init; }

	/// 过程记录关联的条目 id：压缩的保留起点、分支摘要的来源、上下文编辑/书签的目标。
	public string? RelatedId { get; init; }

	public bool? FromHook { get; init; }

	public string? Note { get; init; }

	internal TrajectoryPromptSnapshot? Prompt { get; init; }

	/// 保留源条目引用：按需回读的扩展数据（折叠快照）只在检查器打开时读取，不拖慢每秒重建。
	internal SessionEntry? Entry { get; init; }

	internal Message? Source { get; init; }

	internal ToolCall? Call { get; init; }

	internal ToolResultMessage? Result { get; set; }

	internal ChatEntry? Live { get; set; }

	public bool InFlight => EndedAt is null;
}

internal sealed record TrajectoryTurn(
	int Index,
	long StartedAt,
	long? EndedAt,
	bool InFlight,
	double? DurationMs,
	IReadOnlyList<TrajectoryRecord> Records)
{
	public long InputTokens { get; init; }

	public long OutputTokens { get; init; }

	public long ReasoningTokens { get; init; }

	public int ToolCalls { get; init; } = -1;

	public int SourceStartIndex { get; init; } = -1;

	public bool HasUser { get; init; }

	public bool HasSystemPrompt { get; init; }

	/// 本轮结束时的提示词装载状态；尾部增量重建从这里接着重放，旧轮共享同一份不可变状态。
	internal TrajectoryPromptState? PromptState { get; init; }
}

internal sealed record TrajectoryModel(
	IReadOnlyList<TrajectoryTurn> Turns,
	IReadOnlyList<TrajectoryRecord> Records,
	long DomainStart,
	long DomainEnd)
{
	public static TrajectoryModel Empty { get; } = new([], [], 0, 0);
}

/// 轨迹页的数据源：当前分支的会话条目（事实）+ 聊天投影的流式尾行（还没落盘的部分）。
/// 会话文件是唯一权威；流式行只补「正在写的那一句」，落盘后自然消失。
internal readonly record struct TrajectorySource(
	IReadOnlyList<SessionEntry> Entries,
	IReadOnlyList<ChatEntry> LiveRows,
	bool Busy,
	IReadOnlyDictionary<long, ChatThinkingTiming>? ThinkingTimings = null,
	long ThinkingTimingsRevision = 0);

/// 一次系统提示词快照：按会话顺序重放 system 条目与压缩检查点得到。
/// 与 PiDeck 同口径：初始/更新/压缩快照只在装载真的变化时产出，带相对上一份的节与工具差量。
internal sealed record TrajectoryPromptSnapshot(
	string Kind,
	string Text,
	bool Truncated,
	IReadOnlyList<string> Tools)
{
	public IReadOnlyList<string> ToolsAdded { get; init; } = [];

	public IReadOnlyList<string> ToolsRemoved { get; init; } = [];

	public IReadOnlyList<string> SectionsAdded { get; init; } = [];

	public IReadOnlyList<string> SectionsUpdated { get; init; } = [];

	public IReadOnlyList<string> SectionsRemoved { get; init; } = [];
}

/// 轮尾的不可变提示词装载：增量重建尾部时从这里继续重放，不重读前面的系统消息。
internal sealed class TrajectoryPromptState
{
	public required string Content { get; init; }

	public required IReadOnlyDictionary<string, string> Sections { get; init; }

	public required IReadOnlyDictionary<string, Tool> Tools { get; init; }

	public required bool Emitted { get; init; }
}

/// 提示词重放器：节覆盖/删除、工具增删，压缩检查点用完整快照重置。
internal sealed class TrajectoryPromptReplay
{
	private const int MaxPromptCharacters = 96_000;

	private const int MaxPromptBytes = 262_144;

	private const int MaxTools = 200;

	private string _content;
	private readonly OrderedDictionary<string, string> _sections = new(StringComparer.Ordinal);
	private readonly Dictionary<string, Tool> _tools = new(StringComparer.Ordinal);
	private string _previousText = string.Empty;
	private List<string> _previousTools = [];
	private readonly OrderedDictionary<string, string> _previousSections = new(StringComparer.Ordinal);
	private int _emitted;
	private long _version;

	public TrajectoryPromptReplay(TrajectoryPromptState? state = null)
	{
		_content = state?.Content ?? string.Empty;
		if (state is not null)
		{
			foreach (var (name, value) in state.Sections)
			{
				_sections[name] = value;
			}
		}

		if (state is not null)
		{
			foreach (var (name, tool) in state.Tools)
			{
				_tools[name] = tool;
			}
		}

		if (state is { Emitted: true })
		{
			_emitted = 1;
			_version = 1;
			_previousText = RenderText();
			_previousTools = SortedToolNames();
			CopySections(_sections, _previousSections);
		}
	}

	public long Version => _version;

	/// 应用一条普通系统消息（节补丁与工具增量），返回实际变化后的快照。
	public TrajectoryPromptSnapshot? ApplySystemMessage(SystemMessage system)
	{
		// 与新格式一致：content 只有非空时才替换，sections 按名字覆盖/null 删除。
		if (system.Text.Length > 0)
		{
			_content = system.Text;
		}

		ApplySections(system.Sections);
		ApplyTools(system, clear: false);
		_version++;
		return TakeSnapshot("update");
	}

	/// 压缩检查点的 systemMessage 是完整快照：替换整份装载后再取快照。
	public TrajectoryPromptSnapshot? ApplyCompactionSnapshot(SystemMessage snapshot)
	{
		_content = snapshot.Text;
		if (snapshot.Sections is not null)
		{
			_sections.Clear();
			ApplySections(snapshot.Sections);
		}

		if (snapshot.ToolsAdded is not null)
		{
			_tools.Clear();
			ApplyTools(snapshot, clear: true);
		}

		_version++;
		return TakeSnapshot("snapshot");
	}

	/// 取当前装载的不可变副本，交轮尾保存；只有 Version 变了才需要取。
	public TrajectoryPromptState TakeState()
	{
		var sections = new OrderedDictionary<string, string>(StringComparer.Ordinal);
		CopySections(_sections, sections);
		return new TrajectoryPromptState
		{
			Content = _content,
			Sections = sections,
			Tools = new Dictionary<string, Tool>(_tools, StringComparer.Ordinal),
			Emitted = _emitted > 0,
		};
	}

	private void ApplySections(Dictionary<string, string?>? sections)
	{
		if (sections is not { Count: > 0 })
		{
			return;
		}

		foreach (var (name, value) in sections)
		{
			if (value is null)
			{
				_sections.Remove(name);
			}
			else
			{
				_sections[name] = value;
			}
		}
	}

	private void ApplyTools(SystemMessage system, bool clear)
	{
		if (!clear && system.ToolsRemoved is { Count: > 0 } removed)
		{
			foreach (var tool in removed)
			{
				_tools.Remove(tool.Name);
			}
		}

		if (system.ToolsAdded is { Count: > 0 } added)
		{
			foreach (var tool in added)
			{
				if (tool.Name.Length > 0)
				{
					_tools[tool.Name] = tool;
				}
			}
		}

		if (clear && system.ToolsRemoved is { Count: > 0 } after)
		{
			foreach (var tool in after)
			{
				_tools.Remove(tool.Name);
			}
		}
	}

	private TrajectoryPromptSnapshot? TakeSnapshot(string updateKind)
	{
		var text = RenderText();
		var tools = SortedToolNames();
		var unchanged = _emitted > 0 &&
			string.Equals(text, _previousText, StringComparison.Ordinal) &&
			tools.SequenceEqual(_previousTools, StringComparer.Ordinal);
		if (unchanged)
		{
			return null;
		}

		var kind = _emitted == 0 ? "initial" : updateKind;
		List<string> toolsAdded = [];
		List<string> toolsRemoved = [];
		List<string> sectionsAdded = [];
		List<string> sectionsUpdated = [];
		List<string> sectionsRemoved = [];
		if (_emitted > 0)
		{
			var previousTools = new HashSet<string>(_previousTools, StringComparer.Ordinal);
			var currentTools = new HashSet<string>(tools, StringComparer.Ordinal);
			foreach (var name in tools)
			{
				if (!previousTools.Contains(name))
				{
					toolsAdded.Add(name);
				}
			}

			foreach (var name in _previousTools)
			{
				if (!currentTools.Contains(name))
				{
					toolsRemoved.Add(name);
				}
			}

			foreach (var (name, value) in _sections)
			{
				if (!_previousSections.TryGetValue(name, out var previous))
				{
					sectionsAdded.Add(name);
				}
				else if (!string.Equals(previous, value, StringComparison.Ordinal))
				{
					sectionsUpdated.Add(name);
				}
			}

			foreach (var name in _previousSections.Keys)
			{
				if (!_sections.ContainsKey(name))
				{
					sectionsRemoved.Add(name);
				}
			}
		}

		var clipped = TrajectoryText.TruncatePrompt(text, MaxPromptCharacters, MaxPromptBytes);
		var snapshot = new TrajectoryPromptSnapshot(kind, clipped.Text, clipped.Truncated, tools)
		{
			ToolsAdded = toolsAdded,
			ToolsRemoved = toolsRemoved,
			SectionsAdded = sectionsAdded,
			SectionsUpdated = sectionsUpdated,
			SectionsRemoved = sectionsRemoved,
		};
		_emitted++;
		_previousText = text;
		_previousTools = tools;
		_previousSections.Clear();
		CopySections(_sections, _previousSections);
		return snapshot;
	}

	private static void CopySections(OrderedDictionary<string, string> source, OrderedDictionary<string, string> target)
	{
		foreach (var (name, value) in source)
		{
			target[name] = value;
		}
	}

	private List<string> SortedToolNames() =>
		[.. _tools.Keys.OrderBy(static name => name, StringComparer.Ordinal).Take(MaxTools)];

	private string RenderText()
	{
		var builder = new StringBuilder();
		AppendPart(builder, _content);
		foreach (var value in _sections.Values)
		{
			AppendPart(builder, value);
		}

		return builder.ToString();
	}

	private static void AppendPart(StringBuilder builder, string text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}

		if (builder.Length > 0)
		{
			builder.Append("\n\n");
		}

		builder.Append(text);
	}
}

/// 从 pi 会话分支构建轨迹。规则与 PiDeck 的 buildTrajectory 对齐：
/// 用户消息开轮；思考/回复/工具归入当前轮；工具调用与结果按 callId 合并成一条记录；
/// 过程条目（模型切换、思考档位、压缩、扩展）按文件顺序落入当前轮；
/// 进行中的记录不伪造结束时间，时间列显示「进行中」。
internal static class TrajectoryBuilder
{
	private const int SummaryLimit = 96;

	public static TrajectoryModel Build(
		IReadOnlyList<SessionEntry>? entries,
		IReadOnlyList<ChatEntry>? liveRows,
		long now,
		bool busy = false,
		IReadOnlyDictionary<long, ChatThinkingTiming>? thinkingTimings = null)
	{
		var draft = new Draft(busy, thinkingTimings: thinkingTimings);
		if (entries is not null)
		{
			for (var index = 0; index < entries.Count; index++)
			{
				draft.Add(entries[index], index);
			}
		}

		AddLiveRows(draft, liveRows);
		return draft.Complete(now);
	}

	/// 增量重建：复用 <paramref name="reuse"/> 里已收口的轮，只从 <paramref name="startIndex"/> 开始
	/// 重建尾部（通常是最后一轮）。数据源是 append-only 分支时，流式每秒的刷新从
	/// O(整份历史) 降到 O(最后一轮)。
	internal static TrajectoryModel BuildTail(
		IReadOnlyList<SessionEntry> entries,
		int startIndex,
		IReadOnlyList<ChatEntry>? liveRows,
		long now,
		bool busy,
		IReadOnlyList<TrajectoryTurn> reuse,
		IReadOnlyDictionary<long, ChatThinkingTiming>? thinkingTimings = null)
	{
		var draft = new Draft(busy, reuse, thinkingTimings);
		for (var index = Math.Max(0, startIndex); index < entries.Count; index++)
		{
			draft.Add(entries[index], index);
		}

		AddLiveRows(draft, liveRows);
		return draft.Complete(now);
	}

	private static void AddLiveRows(Draft draft, IReadOnlyList<ChatEntry>? liveRows)
	{
		if (liveRows is null)
		{
			return;
		}

		// 流式行总在投影尾部：从后往前遇到第一条已落盘的行就停，空闲时是 O(1)。
		for (var index = liveRows.Count - 1; index >= 0; index--)
		{
			var row = liveRows[index];
			if (!row.IsStreaming)
			{
				break;
			}

			draft.AddLive(row);
		}
	}

	private sealed class Draft
	{
		private readonly bool _busy;
		private readonly List<TrajectoryTurn> _turns = [];
		private readonly List<TrajectoryRecord> _current = [];
		private readonly List<TrajectoryRecord> _leading = [];
		private readonly Dictionary<string, TrajectoryRecord> _calls = new(StringComparer.Ordinal);
		private readonly IReadOnlyDictionary<long, ChatThinkingTiming>? _thinkingTimings;
		private long _turnStartedAt;
		private long _lastTime;
		private long _turnInputTokens;
		private long _turnOutputTokens;
		private long _turnReasoningTokens;
		private int _currentStartIndex = -1;
		private int _leadingStartIndex = -1;
		private int _entryIndex = -1;
		private readonly int _reusedTurnCount;
		private readonly TrajectoryPromptReplay _prompt;
		private TrajectoryPromptState? _promptState;
		private long _promptVersion;
		private bool _sawUser;

		public Draft(
			bool busy,
			IReadOnlyList<TrajectoryTurn>? reuse = null,
			IReadOnlyDictionary<long, ChatThinkingTiming>? thinkingTimings = null)
		{
			_busy = busy;
			_thinkingTimings = thinkingTimings;
			_promptState = reuse is { Count: > 0 } ? reuse[^1].PromptState : null;
			_prompt = new TrajectoryPromptReplay(_promptState);
			_promptVersion = _prompt.Version;
			if (reuse is null)
			{
				return;
			}

			_turns.AddRange(reuse);
			_reusedTurnCount = reuse.Count;
			foreach (var turn in reuse)
			{
				_sawUser |= turn.HasUser;
			}
		}

		public void Add(SessionEntry entry, int entryIndex)
		{
			_entryIndex = entryIndex;
			var at = EntryTime(entry);
			if (at > 0)
			{
				_lastTime = at;
			}

			switch (entry)
			{
				case SessionMessageEntry message:
					AddMessage(message.Message, entry.Id, at);
					break;

				case ModelChangeEntry change:
					AddProcess(entry.Id, TrajectoryKind.ModelChange, at,
						$"{change.Provider}/{change.ModelId}".Trim('/'),
						provider: change.Provider, modelId: change.ModelId);
					break;

				case ThinkingLevelChangeEntry change:
					AddProcess(entry.Id, TrajectoryKind.ThinkingChange, at, change.ThinkingLevel);
					break;

				case CompactionEntry compaction:
					AddProcess(entry.Id, TrajectoryKind.Compaction, at,
						TrajectoryText.Summarize(compaction.Summary, SummaryLimit), tokensBefore: compaction.TokensBefore,
						detail: compaction.Summary, usage: compaction.Usage,
						relatedId: compaction.FirstKeptEntryId, fromHook: compaction.FromHook);
					// 压缩检查点保存的是压缩边界处的完整提示词：它替代之前所有系统消息，
					// 是独立的提示词快照记录，不能混进压缩摘要里。
					if (compaction.SystemMessage is { } checkpoint)
					{
						var snapshot = _prompt.ApplyCompactionSnapshot(checkpoint);
						if (snapshot is not null)
						{
							AddProcess($"{entry.Id}:snapshot", TrajectoryKind.SystemPrompt, at,
								TrajectoryText.PromptSummary(snapshot), detail: snapshot.Kind, prompt: snapshot);
						}
					}
					break;

				case BranchSummaryEntry branch:
					AddProcess(entry.Id, TrajectoryKind.BranchSummary, at,
						TrajectoryText.Summarize(branch.Summary, SummaryLimit), detail: branch.Summary,
						usage: branch.Usage, relatedId: branch.FromId, fromHook: branch.FromHook);
					break;

				case UsageEntry usage:
					AddProcess(entry.Id, TrajectoryKind.Usage, at,
						usage.Kind.Length > 0
							? usage.Kind
							: $"{TrajectoryFormat.CompactTokens(usage.Usage.Input)}→{TrajectoryFormat.CompactTokens(usage.Usage.Output)}",
						usage: usage.Usage, provider: usage.Provider, modelId: usage.Model, note: usage.Note);
					break;

				case CustomEntry custom:
					var lazy = custom.IsLazyData;
					var data = lazy ? null : custom.Data;
					AddProcess(entry.Id, TrajectoryKind.Custom, at,
						lazy
							? Strings.TrajectoryCustomLazy(custom.CustomType)
							: TrajectoryText.CustomSummary(custom.CustomType, data),
						customType: custom.CustomType,
						detail: data?.ToJsonString(PiJson.NodeOptions), entry: custom);
					break;

				case CustomMessageEntry custom when custom.CustomType == PiWeftProtocol.ContinueGenerationRole:
					// 空标记没有正文：写清楚它是哪一类过程，免得轨迹里只剩一行「—」。
					AddProcess(entry.Id, TrajectoryKind.Custom, at, Strings.ContinueRequested,
						customType: custom.CustomType);
					break;

				case CustomMessageEntry custom:
					AddProcess(entry.Id, TrajectoryKind.Custom, at,
						TrajectoryText.ContentSummary(custom.Content, SummaryLimit), customType: custom.CustomType,
						detail: TrajectoryText.ContentText(custom.Content));
					break;

				case SessionInfoEntry info:
					AddProcess(entry.Id, TrajectoryKind.SessionInfo, at,
						info.Name ?? Strings.TrajectorySessionUnnamed);
					break;

				case ContextEditEntry edit:
					var replacement = edit.Replacement is { } content ? TrajectoryText.ContentText(content) : string.Empty;
					AddProcess(entry.Id, TrajectoryKind.ContextEdit, at,
						replacement.Length > 0
							? TrajectoryText.Summarize(replacement, SummaryLimit)
							: edit.TargetId,
						detail: replacement, relatedId: edit.TargetId);
					break;

				case LabelEntry label:
					AddProcess(entry.Id, TrajectoryKind.Label, at,
						label.Label ?? Strings.TrajectoryLabelCleared, relatedId: label.TargetId);
					break;

				case UnknownSessionEntry unknown:
					AddProcess(entry.Id, TrajectoryKind.Unknown, at, unknown.Type);
					break;
			}
		}

		private void AddMessage(Message message, string entryId, long at)
		{
			var stamp = at > 0 ? at : message.Timestamp;
			switch (message)
			{
				case SystemMessage system:
					AddSystemPrompt(system, entryId, stamp);
					return;

				case UserMessage user:
					AddUser(user, entryId, stamp);
					return;

				case AssistantMessage assistant:
					AddAssistant(assistant, entryId, stamp);
					return;

				case ToolResultMessage result:
					AddToolResult(result, entryId, stamp);
					return;
			}
		}

		private void AddUser(UserMessage user, string entryId, long at)
		{
			var text = TrajectoryText.ContentText(user.Content);
			var images = TrajectoryText.ImageCount(user.Content);
			if (!user.Display)
			{
				// 扩展注入的内部上下文（目标模式 / 计划模式）参与模型上下文，但不是用户发起的一轮：
				// 作为过程记录保留，不拆轮，也不冒充「初始提示」。
				EnsureTurn(at, _entryIndex);
				_current.Add(new TrajectoryRecord
				{
					Id = $"internal:{entryId}",
					Kind = TrajectoryKind.InternalPrompt,
					Lane = TrajectoryLane.Process,
					Summary = TrajectoryText.Summarize(TrajectoryText.WithImages(text, images), SummaryLimit),
					StartedAt = at,
					EndedAt = at,
					CustomType = user.CustomType,
					Detail = user.CustomType,
					Source = user,
				});
				return;
			}

			StartTurn(at, _entryIndex);
			var initial = !_sawUser;
			_sawUser = true;
			_current.Add(new TrajectoryRecord
			{
				Id = $"user:{entryId}",
				Kind = TrajectoryKind.User,
				Lane = TrajectoryLane.Input,
				Summary = TrajectoryText.Summarize(TrajectoryText.WithImages(text, images), SummaryLimit),
				StartedAt = at,
				EndedAt = at,
				IsInitialPrompt = initial,
				Source = user,
			});
		}

		private void AddAssistant(AssistantMessage assistant, string entryId, long at)
		{
			EnsureTurn(at, _entryIndex);
			var pending = assistant.StopReason == StopReason.Pending;
			if (HasUsage(assistant.Usage))
			{
				// 用量按消息记账，不按可见行：只有思考/工具、没有正文的请求同样消耗 token，
				// 轮头的「输入→输出」不能只统计有正文的那几句。
				_turnInputTokens += assistant.Usage.Input;
				_turnOutputTokens += assistant.Usage.Output;
				_turnReasoningTokens += assistant.Usage.Reasoning ?? 0;
			}

			var thinking = TrajectoryText.ThinkingSummary(assistant.Content, SummaryLimit);
			if (thinking.Length > 0)
			{
				ChatThinkingTiming? timing = null;
				if (_thinkingTimings is not null &&
					_thinkingTimings.TryGetValue(assistant.Timestamp, out var recordedTiming))
				{
					timing = recordedTiming;
				}

				// pi 的会话文件不保存思考段起止；当前进程从 thinking_start/end 事件补，
				// 历史重开没有就退回发生时刻，不把整条回复的耗时复制到思考行上。
				var thinkingStart = timing?.StartedAt > 0 ? timing.Value.StartedAt : at;
				long? thinkingEnd = timing?.EndedAt;
				if (thinkingEnd is null && !pending)
				{
					thinkingEnd = at;
				}

				_current.Add(new TrajectoryRecord
				{
					Id = $"thinking:{entryId}",
					Kind = TrajectoryKind.Thinking,
					Lane = TrajectoryLane.Model,
					Summary = thinking,
					StartedAt = thinkingStart,
					EndedAt = thinkingEnd,
					DurationMs = timing is { } span && span.EndedAt >= span.StartedAt
						? span.EndedAt - span.StartedAt
						: null,
					Source = assistant,
				});
			}

			var text = TrajectoryText.BlocksSummary(assistant.Content, SummaryLimit);
			var images = TrajectoryText.ImageCount(assistant.Content);
			if (text.Length > 0 || images > 0)
			{
				var duration = assistant.DurationMs;
				long? ended = null;
				double? measured = null;
				if (!pending)
				{
					if (duration is > 0)
					{
						ended = at + (long)duration.Value;
						measured = duration;
					}
					else
					{
						ended = at;
					}
				}

				_current.Add(new TrajectoryRecord
				{
					Id = $"assistant:{entryId}",
					Kind = TrajectoryKind.Assistant,
					Lane = TrajectoryLane.Model,
					Summary = TrajectoryText.Summarize(TrajectoryText.WithImages(text, images), SummaryLimit),
					StartedAt = at,
					EndedAt = ended,
					DurationMs = measured,
					Status = assistant.StopReason.ToWire(),
					Provider = assistant.Provider,
					ModelId = assistant.Model,
					ThinkingLevel = assistant.ThinkingLevel,
					Usage = HasUsage(assistant.Usage) ? assistant.Usage : null,
					Source = assistant,
				});
			}

			var index = 0;
			foreach (var block in assistant.Content)
			{
				if (block is not ToolCall call)
				{
					continue;
				}

				var startedAt = at + (long)(assistant.DurationMs ?? 0);
				if (startedAt <= 0)
				{
					startedAt = at;
				}

				var record = new TrajectoryRecord
				{
					Id = $"tool:{entryId}:{call.Id}:{index}",
					Kind = TrajectoryKind.Tool,
					Lane = TrajectoryLane.Tools,
					Summary = TrajectoryText.ToolSummary(call),
					StartedAt = startedAt,
					EndedAt = null,
					Status = "running",
					ToolName = call.Name,
					ToolCallId = call.Id,
					Call = call,
					Source = assistant,
				};
				index++;
				_current.Add(record);
				if (call.Id.Length > 0)
				{
					_calls[call.Id] = record;
				}
			}

			if (assistant.StopReason == StopReason.Error && assistant.ErrorMessage is { Length: > 0 } error)
			{
				_current.Add(new TrajectoryRecord
				{
					Id = $"error:{entryId}",
					Kind = TrajectoryKind.Error,
					Lane = TrajectoryLane.Model,
					Summary = TrajectoryText.Summarize(error, SummaryLimit),
					StartedAt = at,
					EndedAt = at,
					IsError = true,
					Detail = error,
					Source = assistant,
				});
			}
		}

		private void AddToolResult(ToolResultMessage result, string entryId, long at)
		{
			if (result.ToolCallId.Length > 0 && _calls.TryGetValue(result.ToolCallId, out var tool))
			{
				tool.Result = result;
				tool.EndedAt = at;
				tool.DurationMs = result.DurationMs;
				tool.Status = result.IsError ? "error" : "done";
				tool.IsError = result.IsError;
				// 工具的真实起止是「结果时刻 − 实测耗时」。用助手消息时间推算会把整段生成时间算进工具，
				// 模型写完正文才执行工具，长回复的工具条会被拉成几十秒。
				if (result.DurationMs is > 0 && at > 0)
				{
					tool.StartedAt = at - (long)result.DurationMs.Value;
				}

				return;
			}

			// 没有对应调用（旧的导入会话只留结果）：仍然给一条证据，不把结果吞掉。
			EnsureTurn(at, _entryIndex);
			var started = result.DurationMs is > 0 && at > 0 ? at - (long)result.DurationMs.Value : at;
			_current.Add(new TrajectoryRecord
			{
				Id = $"tool-result:{entryId}",
				Kind = TrajectoryKind.Tool,
				Lane = TrajectoryLane.Tools,
				Summary = TrajectoryText.BlocksSummary(result.Content, SummaryLimit),
				StartedAt = started,
				EndedAt = at,
				DurationMs = result.DurationMs,
				Status = result.IsError ? "error" : "done",
				IsError = result.IsError,
				ToolName = result.ToolName.Length > 0 ? result.ToolName : null,
				ToolCallId = result.ToolCallId,
				Result = result,
			});
		}

		private void AddSystemPrompt(SystemMessage system, string entryId, long at)
		{
			// 装载没变的重复系统消息不留空记录；首个提示词与每次真实变更各产出一条快照。
			var snapshot = _prompt.ApplySystemMessage(system);
			if (snapshot is null)
			{
				return;
			}

			AddProcess(entryId, TrajectoryKind.SystemPrompt, at,
				TrajectoryText.PromptSummary(snapshot),
				detail: snapshot.Kind, source: system, prompt: snapshot);
		}

		private void AddProcess(string entryId, TrajectoryKind kind, long at, string summary,
			string? customType = null, string? detail = null, Usage? usage = null, long? tokensBefore = null,
			Message? source = null, string? provider = null, string? modelId = null, string? relatedId = null,
			bool? fromHook = null, string? note = null, TrajectoryPromptSnapshot? prompt = null,
			SessionEntry? entry = null)
		{
			var stamp = at > 0 ? at : _lastTime;
			var record = new TrajectoryRecord
			{
				Id = $"process:{entryId}",
				Kind = kind,
				Lane = TrajectoryLane.Process,
				Summary = summary,
				StartedAt = stamp,
				// 过程条目是时间点（模型切换、压缩、扩展调用），没有可测区间。
				EndedAt = stamp,
				CustomType = customType,
				Detail = detail,
				Usage = usage,
				TokensBefore = tokensBefore,
				Provider = provider,
				ModelId = modelId,
				RelatedId = relatedId,
				FromHook = fromHook,
				Note = note,
				Prompt = prompt,
				Entry = entry,
				Source = source,
			};
			if (_current.Count > 0)
			{
				if (_currentStartIndex < 0 && _entryIndex >= 0)
				{
					_currentStartIndex = _entryIndex;
				}

				_current.Add(record);
			}
			else
			{
				if (_leadingStartIndex < 0 && _entryIndex >= 0)
				{
					_leadingStartIndex = _entryIndex;
				}

				// 会话开头的模型切换/系统提示先压着：首条用户消息一到就并进第 1 轮，
				// 避免账本漂出「第 0 轮」这种会话文件里不存在的分组。
				_leading.Add(record);
			}
		}

		public void AddLive(ChatEntry row)
		{
			// 只补流式那一行：已落盘的历史由会话条目负责，ChatViewModel 投影里重复的行不再算一遍。
			if (!row.IsStreaming || row.Role != ChatRole.Assistant)
			{
				return;
			}

			var at = row.Timestamp;
			EnsureTurn(at, -1);
			// 落盘与流式行可能同时存在一帧：同时间戳的助手/思考记录已经在了就不再补。
			if (_current.Any(record => (record.Kind is TrajectoryKind.Assistant or TrajectoryKind.Thinking) &&
				record.StartedAt == at))
			{
				return;
			}

			if (row.ThinkingLength > 0)
			{
				var thinkingStart = row.ThinkingStartedAt ?? at;
				var thinkingEnd = row.ThinkingEndedAt ?? (row.IsThinking ? (long?)null : at);
				_current.Add(new TrajectoryRecord
				{
					Id = $"live:{at}:thinking",
					Kind = TrajectoryKind.Thinking,
					Lane = TrajectoryLane.Model,
					Summary = TrajectoryText.Summarize(row.ThinkingSource, SummaryLimit),
					StartedAt = thinkingStart,
					EndedAt = thinkingEnd,
					DurationMs = row.ThinkingStartedAt is { } startedAt && row.ThinkingEndedAt is { } endedAt &&
						endedAt >= startedAt
						? endedAt - startedAt
						: null,
					Live = row,
				});
			}

			if (row.TextLength > 0 || row.Images.Count > 0)
			{
				_current.Add(new TrajectoryRecord
				{
					Id = $"live:{at}:assistant",
					Kind = TrajectoryKind.Assistant,
					Lane = TrajectoryLane.Model,
					Summary = TrajectoryText.WithImages(
						TrajectoryText.Summarize(row.BodyText, SummaryLimit),
						row.Images.Count),
					StartedAt = at,
					EndedAt = null,
					Status = "pending",
					Live = row,
				});
			}
		}

		private void StartTurn(long at, int entryIndex)
		{
			// 会话开头的系统提示 / 内部注入先并进这一轮：它们不是独立的一轮，
			// 只有已经出现助手/思考/工具/错误记录时才说明那是一段真实的先行回合。
			if (_current.Count > 0 && !HasWorkRecords(_current))
			{
				if (_currentStartIndex >= 0 && (_leadingStartIndex < 0 || _currentStartIndex < _leadingStartIndex))
				{
					_leadingStartIndex = _currentStartIndex;
				}

				_leading.InsertRange(0, _current);
				_current.Clear();
				_currentStartIndex = -1;
			}

			Flush();
			if (_leading.Count > 0)
			{
				_current.AddRange(_leading);
				_leading.Clear();
				_currentStartIndex = _leadingStartIndex;
				_leadingStartIndex = -1;
			}
			else
			{
				_currentStartIndex = entryIndex;
			}

			_turnStartedAt = at > 0 ? at : _lastTime;
			_turnInputTokens = 0;
			_turnOutputTokens = 0;
			_turnReasoningTokens = 0;
		}

		private void EnsureTurn(long at, int entryIndex)
		{
			if (_current.Count > 0)
			{
				if (_currentStartIndex < 0 && entryIndex >= 0)
				{
					_currentStartIndex = entryIndex;
				}

				return;
			}

			if (_leading.Count > 0)
			{
				_current.AddRange(_leading);
				_leading.Clear();
				_currentStartIndex = _leadingStartIndex;
				_leadingStartIndex = -1;
			}
			else
			{
				_currentStartIndex = entryIndex;
			}

			_turnStartedAt = at > 0 ? at : _lastTime;
			_turnInputTokens = 0;
			_turnOutputTokens = 0;
			_turnReasoningTokens = 0;
		}

		private static bool HasWorkRecords(List<TrajectoryRecord> records)
		{
			foreach (var record in records)
			{
				// 纯思考回复、错误也是真实的一轮输出；只有系统提示 / 过程注入才应并入下一轮。
				if (record.Kind is TrajectoryKind.User or TrajectoryKind.Assistant or TrajectoryKind.Thinking
					or TrajectoryKind.Tool or TrajectoryKind.Error)
				{
					return true;
				}
			}

			return false;
		}

		/// 收口后再算一轮的结束与耗时：工具结果晚于下一个用户消息到达时，把它记回上一轮；
		/// 会话空闲时仍挂着无结果工具（进程退出/中断）统一收成「已中断」，不永久显示进行中。
		private void FinalizeTurns()
		{
			// 会话仍在跑时，复用轮已经收口，不再逐条扫描；只有本轮新建的轮需要收口。
			// 转为空闲时再补一次全量收口（把中断留下的无结果工具标成「已中断」）。
			var start = _busy ? _reusedTurnCount : 0;
			for (var index = start; index < _turns.Count; index++)
			{
				_turns[index] = FinalizeTurn(_turns[index]);
			}
		}

		private TrajectoryTurn FinalizeTurn(TrajectoryTurn turn)
		{
			if (!_busy)
			{
				foreach (var record in turn.Records)
				{
					if (record.EndedAt is not null)
					{
						continue;
					}

					record.EndedAt = record.StartedAt > 0 ? record.StartedAt : turn.StartedAt;
					record.DurationMs = null;
					if (record.Status is "running" or "pending")
					{
						record.Status = "stopped";
					}
				}
			}

			var inFlight = false;
			var end = 0L;
			foreach (var record in turn.Records)
			{
				if (record.EndedAt is { } endedAt)
				{
					end = Math.Max(end, endedAt);
				}
				else
				{
					inFlight = true;
				}
			}

			var duration = !inFlight && turn.StartedAt > 0 && end >= turn.StartedAt
				? end - turn.StartedAt
				: (double?)null;
			return turn with { EndedAt = inFlight ? null : end, InFlight = inFlight, DurationMs = duration };
		}

		private void Flush()
		{
			if (_current.Count == 0)
			{
				return;
			}

			var index = _turns.Count;
			var toolCalls = 0;
			var inFlight = false;
			var hasUser = false;
			var hasSystem = false;
			var userStart = 0L;
			var minStart = long.MaxValue;
			var end = 0L;
			foreach (var record in _current)
			{
				record.TurnIndex = index;
				if (record.Kind == TrajectoryKind.Tool)
				{
					toolCalls++;
				}

				if (record.Kind == TrajectoryKind.User)
				{
					hasUser = true;
				}
				else if (record.Kind == TrajectoryKind.SystemPrompt)
				{
					hasSystem = true;
				}

				if (record.Kind == TrajectoryKind.User && record.StartedAt > 0)
				{
					userStart = record.StartedAt;
				}

				if (record.StartedAt > 0)
				{
					minStart = Math.Min(minStart, record.StartedAt);
				}

				if (record.EndedAt is { } endedAt)
				{
					end = Math.Max(end, endedAt);
				}
				else
				{
					inFlight = true;
				}
			}

			// 轮从「用户的提问」开始：会话开头的模型切换/系统提示比首条用户消息早，
			// 但它们属于同一轮的准备阶段，不能把轮起点拉到几小时前。
			var start = userStart > 0 ? userStart
				: _turnStartedAt > 0 ? _turnStartedAt
				: minStart == long.MaxValue ? 0 : minStart;
			var duration = !inFlight && start > 0 && end >= start ? end - start : (double?)null;
			if (_prompt.Version != _promptVersion)
			{
				// 只有提示词真的被这条分支上的系统消息碰过才抄一份状态；没变的轮共享上一份。
				_promptState = _prompt.TakeState();
				_promptVersion = _prompt.Version;
			}

			_turns.Add(new TrajectoryTurn(index, start, inFlight ? null : end, inFlight, duration, [.. _current])
			{
				InputTokens = _turnInputTokens,
				OutputTokens = _turnOutputTokens,
				ReasoningTokens = _turnReasoningTokens,
				ToolCalls = toolCalls,
				SourceStartIndex = _currentStartIndex,
				HasUser = hasUser,
				HasSystemPrompt = hasSystem,
				PromptState = _promptState,
			});
			_current.Clear();
			_currentStartIndex = -1;
			_turnStartedAt = 0;
			_turnInputTokens = 0;
			_turnOutputTokens = 0;
			_turnReasoningTokens = 0;
		}

		public TrajectoryModel Complete(long now)
		{
			Flush();

			if (_leading.Count > 0)
			{
				// 正常情况下 leading 只在首条用户消息前出现；这里同时兜住尾部的纯过程条目，
				// 不让它们因为「没有 current」而消失。
				_current.AddRange(_leading);
				_leading.Clear();
				_currentStartIndex = _leadingStartIndex;
				_leadingStartIndex = -1;
				Flush();
			}

			FinalizeTurns();
			var total = 0;
			foreach (var turn in _turns)
			{
				total += turn.Records.Count;
			}

			var records = new List<TrajectoryRecord>(total);
			var anyInFlight = false;
			long min = long.MaxValue;
			long max = long.MinValue;
			foreach (var turn in _turns)
			{
				foreach (var record in turn.Records)
				{
					records.Add(record);
					if (record.StartedAt > 0)
					{
						min = Math.Min(min, record.StartedAt);
					}

					if (record.EndedAt is { } ended)
					{
						max = Math.Max(max, ended);
					}
					else
					{
						anyInFlight = true;
					}
				}
			}

			if (min == long.MaxValue)
			{
				min = now;
			}

			if (max == long.MinValue)
			{
				max = now;
			}

			// 进行中的记录把概览右端伸到 now：时间线的开区间看得见，账本自身仍不写时长。
			var domainEnd = anyInFlight ? Math.Max(max, now) : max;
			return new TrajectoryModel(_turns, records, min, domainEnd);
		}
	}

	private static long EntryTime(SessionEntry entry)
	{
		// 消息条目自己的 Timestamp 才是「请求开始」（assistant）或「结果时刻」（toolResult）；
		// 条目 Timestamp 是落盘时刻，拿它算耗时会把整段回复错算到工具上。
		if (entry is SessionMessageEntry { Message.Timestamp: > 0 } message)
		{
			return message.Message.Timestamp;
		}

		if (DateTimeOffset.TryParse(entry.Timestamp, CultureInfo.InvariantCulture,
			DateTimeStyles.RoundtripKind, out var parsed))
		{
			return parsed.ToUnixTimeMilliseconds();
		}

		return 0;
	}

	private static bool HasUsage(Usage usage) =>
		usage.Input > 0 || usage.Output > 0 || usage.CacheRead > 0 || usage.CacheWrite > 0 || usage.Reasoning > 0;
}

/// 会话轨迹的增量投影：分支是 append-only 的，每秒流式刷新只需要重建最后一轮，
/// 之前的轮（及其摘要、工具结果、用量）直接复用。分支切换 / 重写时回退到全量构建。
internal sealed class TrajectoryProjector
{
	private int _entryCount;
	private SessionEntry? _lastEntry;
	private TrajectoryModel _model = TrajectoryModel.Empty;
	private bool _primed;

	public TrajectoryModel Project(
		IReadOnlyList<SessionEntry> entries,
		IReadOnlyList<ChatEntry>? liveRows,
		long now,
		bool busy,
		IReadOnlyDictionary<long, ChatThinkingTiming>? thinkingTimings = null)
	{
		if (!_primed)
		{
			return Reset(entries, liveRows, now, busy, thinkingTimings);
		}

		// 只认「在老快照后面追加」：条目对象是 ImmutableList 里的同一批引用；
		// 分支切换 / 会话重载会换掉前缀，直接全量最稳。
		var appendOnly = entries.Count >= _entryCount &&
			(_entryCount == 0 || (_lastEntry is not null && ReferenceEquals(entries[_entryCount - 1], _lastEntry)));
		if (!appendOnly)
		{
			return Reset(entries, liveRows, now, busy, thinkingTimings);
		}

		var lastTurn = _model.Turns.Count > 0 ? _model.Turns[^1] : null;
		var startIndex = lastTurn?.SourceStartIndex ?? -1;
		if (startIndex < 0 || startIndex >= entries.Count)
		{
			return Reset(entries, liveRows, now, busy, thinkingTimings);
		}

		// 结果落在更早的轮（工具调用不在最后一轮）时，尾重建会把结果错记成孤立工具：
		// 这种少见情况回退全量，保证工具调用与结果仍然合并。
		for (var index = _entryCount; index < entries.Count; index++)
		{
			if (entries[index] is SessionMessageEntry { Message: ToolResultMessage { ToolCallId.Length: > 0 } result } &&
				!ContainsToolCall(lastTurn, result.ToolCallId))
			{
				return Reset(entries, liveRows, now, busy, thinkingTimings);
			}
		}

		var reuseCount = _model.Turns.Count - 1;
		var reuse = new TrajectoryTurn[reuseCount];
		for (var index = 0; index < reuseCount; index++)
		{
			reuse[index] = _model.Turns[index];
		}

		_model = TrajectoryBuilder.BuildTail(entries, startIndex, liveRows, now, busy, reuse, thinkingTimings);
		_entryCount = entries.Count;
		_lastEntry = entries.Count > 0 ? entries[^1] : null;
		return _model;
	}

	private TrajectoryModel Reset(
		IReadOnlyList<SessionEntry> entries,
		IReadOnlyList<ChatEntry>? liveRows,
		long now,
		bool busy,
		IReadOnlyDictionary<long, ChatThinkingTiming>? thinkingTimings)
	{
		_model = TrajectoryBuilder.Build(entries, liveRows, now, busy, thinkingTimings);
		_entryCount = entries.Count;
		_lastEntry = entries.Count > 0 ? entries[^1] : null;
		_primed = true;
		return _model;
	}

	public void Invalidate()
	{
		_primed = false;
	}

	private static bool ContainsToolCall(TrajectoryTurn? turn, string callId)
	{
		if (turn is null)
		{
			return false;
		}

		foreach (var record in turn.Records)
		{
			if (string.Equals(record.ToolCallId, callId, StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}
}

internal abstract record TrajectoryLedgerItem(string Key)
{
	public sealed record Record(TrajectoryRecord Value) : TrajectoryLedgerItem(Value.Id);

	public sealed record Group(IReadOnlyList<TrajectoryRecord> Records) : TrajectoryLedgerItem($"group:{Records[0].Id}");
}

internal readonly record struct TrajectoryTurnSummary(
	int Steps,
	int ToolCalls,
	long InputTokens,
	long OutputTokens,
	long ReasoningTokens,
	double? DurationMs);

internal static class TrajectoryLedger
{
	public const int ToolGroupLimit = 8;

	public const int TurnWindowStep = 3;

	public static TrajectoryTurnSummary Summarize(TrajectoryTurn turn)
	{
		var tools = turn.ToolCalls >= 0 ? turn.ToolCalls : CountTools(turn.Records);
		long input = turn.InputTokens;
		long output = turn.OutputTokens;
		long reasoning = turn.ReasoningTokens;
		if (input == 0 && output == 0 && reasoning == 0)
		{
			// 直接构造 TrajectoryTurn 的调用方（测试/外部投影）没有轮级合计时退回记录求和。
			foreach (var record in turn.Records)
			{
				if (record.Usage is { } usage)
				{
					input += usage.Input;
					output += usage.Output;
					reasoning += usage.Reasoning ?? 0;
				}
			}
		}

		return new TrajectoryTurnSummary(turn.Records.Count, tools, input, output, reasoning, turn.DurationMs);
	}

	private static int CountTools(IReadOnlyList<TrajectoryRecord> records)
	{
		var count = 0;
		foreach (var record in records)
		{
			if (record.Kind == TrajectoryKind.Tool)
			{
				count++;
			}
		}

		return count;
	}

	public static IReadOnlyList<TrajectoryLedgerItem> Fold(IReadOnlyList<TrajectoryRecord> records, int limit = ToolGroupLimit)
	{
		var items = new List<TrajectoryLedgerItem>();
		var run = new List<TrajectoryRecord>();
		foreach (var record in records)
		{
			if (record.Kind == TrajectoryKind.Tool)
			{
				run.Add(record);
				continue;
			}

			FlushRun(items, run, limit);
			items.Add(new TrajectoryLedgerItem.Record(record));
		}

		FlushRun(items, run, limit);
		return items;
	}

	private static void FlushRun(List<TrajectoryLedgerItem> items, List<TrajectoryRecord> run, int limit)
	{
		if (run.Count == 0)
		{
			return;
		}

		if (run.Count > limit)
		{
			items.Add(new TrajectoryLedgerItem.Group([.. run]));
		}
		else
		{
			foreach (var record in run)
			{
				items.Add(new TrajectoryLedgerItem.Record(record));
			}
		}

		run.Clear();
	}

	public static TrajectoryRecord? Peek(IReadOnlyList<TrajectoryRecord> records) =>
		records.FirstOrDefault(static record => record.Kind == TrajectoryKind.User);

	public static HashSet<int> DefaultFoldedTurns(IReadOnlyList<TrajectoryTurn> turns) =>
		[.. turns.Take(Math.Max(0, turns.Count - 1)).Select(static turn => turn.Index)];

	public static IReadOnlyList<TrajectoryTurn> Window(IReadOnlyList<TrajectoryTurn> turns, int window)
	{
		var count = Math.Clamp(window, 1, Math.Max(1, turns.Count));
		if (turns.Count == 0)
		{
			return [];
		}

		var start = Math.Max(0, turns.Count - count);
		var result = new List<TrajectoryTurn>(turns.Count - start);
		for (var index = start; index < turns.Count; index++)
		{
			result.Add(turns[index]);
		}

		return result;
	}
}

internal static class TrajectoryFormat
{
	public static string CompactTokens(long value)
	{
		if (value >= 10_000)
		{
			return $"{Math.Round(value / 1000.0, MidpointRounding.AwayFromZero):0}k";
		}

		if (value >= 1_000)
		{
			return $"{value / 1000.0:0.0}k";
		}

		return value.ToString(CultureInfo.InvariantCulture);
	}

	/// 会话轨迹的耗时读数：与步骤行同一口径（500ms / 1.2s / 1m04s / 24h24m56s）。
	public static string Duration(double milliseconds) => Strings.FormatDuration(milliseconds);

	public static string Clock(long unixMs) => unixMs > 0
		? DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime()
			.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
		: "—";

	public static string Time(long unixMs) => unixMs > 0
		? DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime()
			.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
		: "—";
}

internal static class TrajectoryText
{
	public const int SummaryLimit = 96;

	public static string Summarize(string? text, int limit = SummaryLimit)
	{
		if (string.IsNullOrEmpty(text))
		{
			return string.Empty;
		}

		var builder = new StringBuilder(Math.Min(text.Length, limit + 1));
		var whitespace = false;
		foreach (var character in text)
		{
			if (char.IsWhiteSpace(character))
			{
				whitespace = builder.Length > 0;
				continue;
			}

			if (whitespace && builder.Length > 0)
			{
				builder.Append(' ');
			}

			whitespace = false;
			builder.Append(character);
			if (builder.Length >= limit)
			{
				return FinishSummary(builder, limit);
			}
		}

		return builder.ToString();
	}

	/// <param name="maxCharacters">最多取的字符数。检查器只显示前两万字，大段工具输出不能先整篇物化。</param>
	public static string BlocksText(IReadOnlyList<ContentBlock>? blocks, int maxCharacters = int.MaxValue)
	{
		if (blocks is null || blocks.Count == 0 || maxCharacters <= 0)
		{
			return string.Empty;
		}

		// 单块是常态：直接返回原文或前缀，省一次整段复制。
		if (blocks.Count == 1 && blocks[0] is TextContent single && single.TextLength > 0)
		{
			return single.TextLength <= maxCharacters ? single.Text : single.Prefix(maxCharacters);
		}

		StringBuilder? builder = null;
		var remaining = maxCharacters;
		foreach (var block in blocks)
		{
			if (block is not TextContent text || text.TextLength == 0 || remaining <= 0)
			{
				continue;
			}

			var take = Math.Min(text.TextLength, remaining);
			var piece = take == text.TextLength ? text.Text : text.Prefix(take);
			builder ??= new StringBuilder(Math.Min(maxCharacters, 4096));
			builder.Append(piece);
			remaining -= piece.Length;
		}

		return builder?.ToString() ?? string.Empty;
	}

	public static string BlocksSummary(IReadOnlyList<ContentBlock>? blocks, int limit = SummaryLimit)
	{
		if (blocks is null || blocks.Count == 0)
		{
			return string.Empty;
		}

		// 延迟正文（大段工具输出）整篇物化只为取几十个字符不划算：每块只解一段有界前缀。
		// 预算按「每个摘要字符最多扫这么多原文字符」估，够跳过缩进与空行；
		// 全是空白的块可能因此摘要偏短，这就是这个上界的代价。
		const int ScanBudgetPerCharacter = 64;

		StringBuilder? builder = null;
		foreach (var block in blocks)
		{
			if (block is not TextContent text || text.TextLength == 0)
			{
				continue;
			}

			// Summarize 只在凑满 limit 个可见字符时停下来，不会复制整篇正文；
			// 这样「大量换行」的正文也不会因为前缀太短而摘要偏短。
			var space = builder is { Length: > 0 } ? 1 : 0;
			var remaining = limit - (builder?.Length ?? 0) - space;
			if (remaining <= 0)
			{
				break;
			}

			var window = text.Prefix(Math.Min(text.TextLength, remaining * ScanBudgetPerCharacter));
			var summary = Summarize(window, remaining);
			if (summary.Length == 0)
			{
				continue;
			}
			if (builder is null)
			{
				if (summary.Length >= limit)
				{
					return summary;
				}

				builder = new StringBuilder(limit + 1);
				builder.Append(summary);
			}
			else
			{
				if (summary.Length > 0 && space > 0)
				{
					builder.Append(' ');
				}

				builder.Append(summary);
			}

			if (builder.Length >= limit)
			{
				if (builder.Length > limit)
				{
					builder.Length = limit;
				}

				break;
			}
		}

		return builder?.ToString() ?? string.Empty;
	}

	public static string ThinkingSummary(IReadOnlyList<ContentBlock>? blocks, int limit = SummaryLimit)
	{
		if (blocks is null || blocks.Count == 0)
		{
			return string.Empty;
		}

		StringBuilder? builder = null;
		foreach (var block in blocks)
		{
			if (block is not ThinkingContent thinking || thinking.Thinking.Length == 0)
			{
				continue;
			}

			var space = builder is { Length: > 0 } ? 1 : 0;
			var remaining = limit - (builder?.Length ?? 0) - space;
			if (remaining <= 0)
			{
				break;
			}

			var summary = Summarize(thinking.Thinking, remaining);
			if (builder is null)
			{
				if (summary.Length >= limit)
				{
					return summary;
				}

				builder = new StringBuilder(limit + 1);
				builder.Append(summary);
			}
			else
			{
				if (summary.Length > 0 && space > 0)
				{
					builder.Append(' ');
				}

				builder.Append(summary);
			}

			if (builder.Length >= limit)
			{
				if (builder.Length > limit)
				{
					builder.Length = limit;
				}

				break;
			}
		}

		return builder?.ToString() ?? string.Empty;
	}

	public static string Summarize(StreamText text, int limit = SummaryLimit)
	{
		if (text.Length == 0)
		{
			return string.Empty;
		}

		// 延迟正文的 At(index) 每次都要解码整块正文，逐字符扫是 O(n²)。按窗口取前缀，
		// 每块只解一次；总量封顶，避免全空白的异常输入把整篇解出来。
		const int WindowCharacters = 4096;
		const int MaxScanCharacters = 64 * 1024;
		var builder = new StringBuilder(limit + 1);
		var whitespace = false;
		var scanned = 0;
		while (scanned < text.Length && scanned < MaxScanCharacters)
		{
			var chunk = text.Slice(scanned, Math.Min(WindowCharacters, text.Length - scanned));
			foreach (var character in chunk)
			{
				if (char.IsWhiteSpace(character))
				{
					whitespace = builder.Length > 0;
					continue;
				}

				if (whitespace && builder.Length > 0)
				{
					builder.Append(' ');
				}

				whitespace = false;
				builder.Append(character);
				if (builder.Length >= limit)
				{
					return FinishSummary(builder, limit);
				}
			}

			scanned += chunk.Length;
		}

		return builder.ToString();
	}

	private static string FinishSummary(StringBuilder builder, int limit)
	{
		builder.Length = Math.Max(0, limit - 1);
		if (builder.Length >= 2 &&
			char.IsHighSurrogate(builder[builder.Length - 2]) && char.IsLowSurrogate(builder[builder.Length - 1]))
		{
			builder.Length -= 2;
		}
		else if (builder.Length > 0 && char.IsHighSurrogate(builder[builder.Length - 1]))
		{
			builder.Length--;
		}

		builder.Append('…');
		return builder.ToString();
	}

	private static void AppendPrefix(StringBuilder builder, string text, int maxLength)
	{
		if (builder.Length >= maxLength || text.Length == 0)
		{
			return;
		}

		builder.Append(text.AsSpan(0, Math.Min(text.Length, maxLength - builder.Length)));
	}

	public static string ThinkingText(IReadOnlyList<ContentBlock>? blocks, int maxCharacters = int.MaxValue)
	{
		if (blocks is null || blocks.Count == 0 || maxCharacters <= 0)
		{
			return string.Empty;
		}

		// 单块思考是常态：不必为整段再复制一份。
		if (blocks.Count == 1 && blocks[0] is ThinkingContent single)
		{
			return single.Thinking.Length <= maxCharacters ? single.Thinking : single.Thinking[..maxCharacters];
		}

		StringBuilder? builder = null;
		var remaining = maxCharacters;
		foreach (var block in blocks)
		{
			if (block is not ThinkingContent thinking || thinking.Thinking.Length == 0 || remaining <= 0)
			{
				continue;
			}

			var take = Math.Min(thinking.Thinking.Length, remaining);
			builder ??= new StringBuilder(Math.Min(maxCharacters, 4096));
			builder.Append(thinking.Thinking.AsSpan(0, take));
			remaining -= take;
		}

		return builder?.ToString() ?? string.Empty;
	}

	public static string ContentText(MessageContent content) => content.IsText
		? content.Text ?? string.Empty
		: BlocksText(content.Blocks);

	/// 有界取正文：搜索与大段输出检查只取前缀，不为几十 KB 的正文整篇复制。
	public static string ContentText(MessageContent content, int maxCharacters)
	{
		if (maxCharacters <= 0)
		{
			return string.Empty;
		}

		return content.IsText
			? Prefix(content.Text ?? string.Empty, maxCharacters)
			: BlocksText(content.Blocks, maxCharacters);
	}

	public static string ContentSummary(MessageContent content, int limit = SummaryLimit) => content.IsText
		? Summarize(content.Text, limit)
		: BlocksSummary(content.Blocks, limit);

	public static int ImageCount(MessageContent content) => CountImages(content.Blocks);

	public static int ImageCount(IReadOnlyList<ContentBlock>? blocks) => CountImages(blocks);

	private static int CountImages(IReadOnlyList<ContentBlock>? blocks) => blocks?.Count(static block => block is ImageContent) ?? 0;

	public static string WithImages(string text, int imageCount)
	{
		if (imageCount <= 0)
		{
			return text;
		}

		return text.Length > 0
			? $"{text} · {Strings.TrajectoryImages(imageCount)}"
			: Strings.TrajectoryImages(imageCount);
	}

	public static string ToolSummary(ToolCall call)
	{
		var arguments = call.Arguments;
		var detail = call.Name switch
		{
			"bash" or "terminal" => JsonString(arguments, "command"),
			"read" or "write" or "edit" => JsonString(arguments, "path", "file_path", "filePath"),
			"grep" or "find" or "ls" => JsonString(arguments, "pattern", "path"),
			_ => null,
		};

		if (detail is { Length: > 0 })
		{
			return Summarize(detail);
		}

		if (call.ArgumentsError is { Length: > 0 } error)
		{
			return Summarize(error);
		}

		return Summarize(JsonPrefix(arguments));
	}

	/// 摘要/搜索只需要 JSON 前缀：最后一轮每秒重放时，几十 KB 的 codemode/扩展参数
	/// 不能每次都整篇序列化只为取 96 个字符或一段检索文本。
	internal static string JsonPrefix(System.Text.Json.Nodes.JsonNode node, int maxBytes = 4096)
	{
		var buffer = new BoundedBuffer(Math.Max(64, maxBytes));
		try
		{
			using var writer = new Utf8JsonWriter(buffer, CompactJson);
			node.WriteTo(writer);
		}
		catch (BufferTruncatedException)
		{
			// 截断就是目的：已写入的前缀足够生成摘要。
		}

		var text = Encoding.UTF8.GetString(buffer.Written);
		// 截断点落在多字节字符中间时，去掉解码器补的替换符。
		return text.EndsWith('\uFFFD') ? text[..^1] : text;
	}

	private static readonly JsonWriterOptions CompactJson = new()
	{
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		SkipValidation = true,
	};

	/// 限制字节数的 UTF-8 缓冲：超出上限时中断序列化，只留下可读前缀。
	private sealed class BoundedBuffer(int limit) : IBufferWriter<byte>
	{
		private byte[] _buffer = new byte[Math.Min(limit, 512)];
		private int _length;

		public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

		public void Advance(int count)
		{
			if (_length + count <= limit)
			{
				_length += count;
				return;
			}

			_length = limit;
			throw new BufferTruncatedException();
		}

		public Memory<byte> GetMemory(int sizeHint = 0) => Rent(sizeHint);

		public Span<byte> GetSpan(int sizeHint = 0) => Rent(sizeHint).Span;

		private Memory<byte> Rent(int sizeHint)
		{
			if (sizeHint <= 0)
			{
				sizeHint = 512;
			}

			// 给 writer 留出写满一整块的空间，超出上限的字节在 Advance 时丢弃。
			if (_buffer.Length - _length < sizeHint)
			{
				Array.Resize(ref _buffer, Math.Max(Math.Max(_length + sizeHint, _buffer.Length * 2), 512));
			}

			return _buffer.AsMemory(_length);
		}
	}

	private sealed class BufferTruncatedException : Exception;

	private static string? JsonString(System.Text.Json.Nodes.JsonObject arguments, params ReadOnlySpan<string> names)
	{
		foreach (var name in names)
		{
			if (arguments[name] is System.Text.Json.Nodes.JsonValue value &&
				value.TryGetValue<string>(out var text) && text.Length > 0)
			{
				return text;
			}
		}

		return null;
	}

	public static string CustomSummary(string customType, System.Text.Json.Nodes.JsonNode? data)
	{
		var payload = data is null ? string.Empty : Summarize(JsonPrefix(data), SummaryLimit);
		if (payload.Length == 0)
		{
			return customType;
		}

		return customType.Length > 0 ? $"{customType} · {payload}" : payload;
	}

	public static string SystemPromptSummary(SystemMessage system, int limit = SummaryLimit)
	{
		var builder = new StringBuilder(limit * 3);
		// 只带撤回的中段条目正文为空：补一句说明，时间线上才不会出现空行。
		if (system.Text.Length == 0 && system.Sections is { Count: > 0 })
		{
			var retracted = system.Sections.Where(static pair => pair.Value is null).Select(static pair => pair.Key).ToList();
			if (retracted.Count == system.Sections.Count && retracted.Count > 0)
			{
				return Summarize(string.Join("\n", retracted.Select(static name => $"retracted {name}")), limit);
			}
		}

		AppendPrefix(builder, system.Text, limit * 3);
		if (builder.Length < limit * 3 && system.Sections is { Count: > 0 } sections)
		{
			foreach (var (_, value) in sections)
			{
				if (string.IsNullOrEmpty(value))
				{
					continue;
				}

				if (builder.Length > 0)
				{
					builder.Append("\n\n");
				}

				AppendPrefix(builder, value, limit * 3);
				if (builder.Length >= limit * 3)
				{
					break;
				}
			}
		}

		return Summarize(builder.ToString(), limit);
	}

	public static string SystemPromptText(SystemMessage system, int maxCharacters = int.MaxValue)
	{
		if (maxCharacters <= 0)
		{
			return string.Empty;
		}

		var builder = new StringBuilder(Math.Min(system.Text.Length, maxCharacters));
		AppendPrefix(builder, system.Text, maxCharacters);
		if (system.Sections is { Count: > 0 } sections)
		{
			foreach (var (name, value) in sections)
			{
				if (string.IsNullOrEmpty(value))
				{
					continue;
				}

				if (builder.Length >= maxCharacters)
				{
					break;
				}

				if (builder.Length > 0)
				{
					builder.AppendLine().AppendLine();
				}

				builder.Append("## ").Append(name).AppendLine();
				AppendPrefix(builder, value, maxCharacters);
			}
		}

		return builder.ToString();
	}

	/// 单份提示词快照的字符/字节双上限裁剪，只在完整 Unicode 码点边界切。
	/// 字符上限不够单独用：CJK 一个字三字节，按字符截会把载荷放大到三倍。
	internal static (string Text, bool Truncated) TruncatePrompt(string text, int maxCharacters, int maxBytes)
	{
		if (text.Length == 0)
		{
			return (string.Empty, false);
		}

		var index = 0;
		var units = 0;
		var bytes = 0;
		while (index < text.Length)
		{
			var width = char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])
				? 2
				: 1;
			var codePoint = width == 2
				? char.ConvertToUtf32(text[index], text[index + 1])
				: text[index];
			var size = codePoint < 0x80 ? 1 : codePoint < 0x800 ? 2 : codePoint < 0x10000 ? 3 : 4;
			if (units + width > maxCharacters || bytes + size > maxBytes)
			{
				break;
			}

			units += width;
			bytes += size;
			index += width;
		}

		return index >= text.Length ? (text, false) : (text[..index], true);
	}

	public static string PromptSummary(TrajectoryPromptSnapshot snapshot, int limit = SummaryLimit)
	{
		var parts = new List<string>
		{
			Strings.TrajectoryPromptMeta(snapshot.Text.Length, snapshot.Tools.Count),
		};
		if (snapshot.Kind != "initial")
		{
			var sections = Strings.TrajectoryPromptChange(
				Strings.TrajectoryFieldSections,
				JoinNames(snapshot.SectionsAdded),
				JoinNames(snapshot.SectionsUpdated),
				JoinNames(snapshot.SectionsRemoved));
			var tools = Strings.TrajectoryPromptChange(
				Strings.TrajectoryFieldTools,
				JoinNames(snapshot.ToolsAdded),
				string.Empty,
				JoinNames(snapshot.ToolsRemoved));
			if (sections.Length > 0)
			{
				parts.Add(sections);
			}

			if (tools.Length > 0)
			{
				parts.Add(tools);
			}
		}

		return Summarize(string.Join(" · ", parts), limit);
	}

	private static string JoinNames(IReadOnlyList<string> names) =>
		names.Count == 0 ? string.Empty : string.Join(",", names);

	internal static string Prefix(string text, int maxCharacters)
	{
		if (maxCharacters <= 0 || text.Length == 0)
		{
			return string.Empty;
		}

		return text.Length <= maxCharacters ? text : text[..maxCharacters];
	}

	public static string InputOf(TrajectoryRecord record) => record switch
	{
		{ Kind: TrajectoryKind.Tool, Call: { } call } => call.ArgumentsError is { Length: > 0 } error
			? error
			: call.Arguments.ToJsonString(PiJson.NodeOptions),
		{ Source: UserMessage user } => ContentText(user.Content),
		_ => string.Empty,
	};

	/// <param name="maxCharacters">最多取的字符数。检查器先取有界前缀，复制时才要全文。</param>
	public static string OutputOf(TrajectoryRecord record, int maxCharacters = int.MaxValue)
	{
		if (record.Kind == TrajectoryKind.Thinking)
		{
			if (record.Live is { } live)
			{
				return live.ThinkingSource.Slice(0, Math.Min(live.ThinkingLength, maxCharacters));
			}

			return ThinkingText((record.Source as AssistantMessage)?.Content, maxCharacters);
		}

		if (record.Kind == TrajectoryKind.Tool)
		{
			return record.Result is { } result ? BlocksText(result.Content, maxCharacters) : string.Empty;
		}

		if (record.Kind == TrajectoryKind.Assistant && record.Live is { } liveRow)
		{
			return liveRow.BodyText.Slice(0, Math.Min(liveRow.TextLength, maxCharacters));
		}

		if (record.Kind == TrajectoryKind.SystemPrompt && record.Prompt is { } prompt)
		{
			return Prefix(prompt.Text, maxCharacters);
		}

		return record.Source switch
		{
			AssistantMessage assistant => BlocksText(assistant.Content, maxCharacters),
			ToolResultMessage result => BlocksText(result.Content, maxCharacters),
			SystemMessage system => SystemPromptText(system, maxCharacters),
			UserMessage user => ContentText(user.Content, maxCharacters),
			_ => string.Empty,
		};
	}
}

/// 轨迹搜索：多词 AND、大小写不敏感，每个记录只索引有界前缀。
/// 长会话里整段工具输出可能几十 KB；为所有记录存全文会把搜索索引变成几十 MB 的副本。
internal static class TrajectorySearch
{
	public const int DocumentLimit = 2048;

	public static string[] Terms(string query)
	{
		var parts = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 0)
		{
			return [];
		}

		var terms = new List<string>(parts.Length);
		foreach (var part in parts)
		{
			var normalized = part.ToLowerInvariant();
			if (!terms.Contains(normalized, StringComparer.Ordinal))
			{
				terms.Add(normalized);
			}
		}

		return [.. terms];
	}

	public static string Document(TrajectoryRecord record)
	{
		var builder = new StringBuilder(256);
		void Add(string? text, int limit)
		{
			if (string.IsNullOrEmpty(text) || builder.Length >= DocumentLimit || limit <= 0)
			{
				return;
			}

			if (builder.Length > 0)
			{
				builder.Append('\n');
			}

			var take = Math.Min(text.Length, Math.Min(limit, DocumentLimit - builder.Length));
			if (take > 0 && take < text.Length && char.IsHighSurrogate(text[take - 1]))
			{
				take--;
			}

			builder.Append(text, 0, take);
		}

		Add(record.Summary, 128);
		Add(record.Detail, 512);
		Add(record.ToolName, 128);
		Add(record.ToolCallId, 128);
		Add(record.CustomType, 128);
		Add(record.Provider, 128);
		Add(record.ModelId, 128);
		Add(record.ThinkingLevel, 64);
		Add(record.Status, 64);
		Add(record.RelatedId, 128);
		Add(record.Note, 256);
		if (record.Prompt is { } prompt)
		{
			Add(string.Join(' ', prompt.Tools), 256);
			Add(prompt.Text, 768);
		}

		if (record.Call is { } call)
		{
			if (call.ArgumentsError is { Length: > 0 } error)
			{
				Add(error, 512);
			}
			else
			{
				Add(TrajectoryText.JsonPrefix(call.Arguments, 1024), 1024);
			}
		}

		Add(TrajectoryText.OutputOf(record, 1024), 1024);
		return builder.ToString().ToLowerInvariant();
	}

	public static bool Matches(string document, IReadOnlyList<string> terms)
	{
		foreach (var term in terms)
		{
			if (!document.Contains(term, StringComparison.Ordinal))
			{
				return false;
			}
		}

		return true;
	}
}

/// 概览时间区间：与记录区间相交即命中；进行中的记录一直延伸到区间之后。
internal readonly record struct TrajectoryTimeRange(long Start, long End)
{
	public static TrajectoryTimeRange Between(long start, long end) =>
		start <= end ? new(start, end) : new(end, start);

	public bool Overlaps(TrajectoryRecord record)
	{
		if (record.StartedAt <= 0)
		{
			return false;
		}

		var ended = record.EndedAt ?? long.MaxValue;
		return record.StartedAt <= End && ended >= Start;
	}
}
