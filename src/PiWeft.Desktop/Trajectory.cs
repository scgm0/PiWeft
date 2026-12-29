using System.Buffers;
using System.Globalization;
using System.Text;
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

	/// 轮内最早的有效记录时间；复用轮不再逐条扫描，域端点直接取这里的缓存值。
	internal long MinStartedAt { get; init; }

	/// 轮内最晚的结束时间；无结束时间的进行中记录由 <see cref="InFlight"/> 覆盖。
	internal long MaxEndedAt { get; init; }
}

internal sealed class TrajectoryModel
{
	private readonly TurnRecords _records;

	internal TrajectoryModel(
		IReadOnlyList<TrajectoryTurn> turns,
		int recordCount,
		long domainStart,
		long domainEnd,
		int firstChangedTurn = 0,
		bool hasInFlight = false)
	{
		Turns = turns;
		DomainStart = domainStart;
		DomainEnd = domainEnd;
		FirstChangedTurn = firstChangedTurn;
		HasInFlight = hasInFlight;
		_recordCount = recordCount;
		_records = new TurnRecords(turns, recordCount);
	}

	private readonly int _recordCount;

	public IReadOnlyList<TrajectoryTurn> Turns { get; }

	/// 跨轮扁平的只读视图：不复制 13k 条引用，按轮遍历走源轮自己的记录表。
	public IReadOnlyList<TrajectoryRecord> Records => _records;

	public int RecordCount => _recordCount;

	public long DomainStart { get; }

	public long DomainEnd { get; }

	/// 前多少轮与上一次投影是同一批对象；0 表示全量换了（分支切换/首次构建）。
	public int FirstChangedTurn { get; }

	public bool HasInFlight { get; }

	public static TrajectoryModel Empty { get; } = new([], 0, 0, 0);

	public TrajectoryModel WithDomainEnd(long domainEnd) =>
		new(Turns, _recordCount, DomainStart, domainEnd, FirstChangedTurn, HasInFlight);

	/// 增量投影的复用契约：前 <see cref="FirstChangedTurn"/> 轮必须仍是上一份模型的同一批对象。
	public bool ReusesPrefixOf(TrajectoryModel previous)
	{
		var count = FirstChangedTurn;
		if (count <= 0 || count > Turns.Count || previous.Turns.Count < count)
		{
			return false;
		}

		for (var index = 0; index < count; index++)
		{
			if (!ReferenceEquals(previous.Turns[index], Turns[index]))
			{
				return false;
			}
		}

		return true;
	}

	private sealed class TurnRecords(IReadOnlyList<TrajectoryTurn> turns, int count) : IReadOnlyList<TrajectoryRecord>
	{
		public int Count => count;

		public TrajectoryRecord this[int index]
		{
			get
			{
				if ((uint)index >= (uint)count)
				{
					throw new ArgumentOutOfRangeException(nameof(index));
				}

				foreach (var turn in turns)
				{
					var records = turn.Records;
					if (index < records.Count)
					{
						return records[index];
					}

					index -= records.Count;
				}

				throw new ArgumentOutOfRangeException(nameof(index));
			}
		}

		public IEnumerator<TrajectoryRecord> GetEnumerator()
		{
			foreach (var turn in turns)
			{
				foreach (var record in turn.Records)
				{
					yield return record;
				}
			}
		}

		System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
	}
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

	private readonly TrajectoryPromptState? _base;
	private string _content;
	private OrderedDictionary<string, string>? _sections;
	private Dictionary<string, Tool>? _tools;
	private string _previousText = string.Empty;
	private List<string> _previousTools = [];
	private OrderedDictionary<string, string>? _previousSections;
	private int _emitted;
	private long _version;

	public TrajectoryPromptReplay(TrajectoryPromptState? state = null)
	{
		_base = state;
		_content = state?.Content ?? string.Empty;
		if (state is { Emitted: true })
		{
			// 只有尾部真的追加系统消息时才需要上一次文本与字典副本。
			// 流式每秒尾重建若在这里重渲染整份提示词，会白抄几十 KB 并分配两个字典。
			_emitted = 1;
			_version = 1;
		}
	}

	public long Version => _version;

	/// 应用一条普通系统消息（节补丁与工具增量），返回实际变化后的快照。
	public TrajectoryPromptSnapshot? ApplySystemMessage(SystemMessage system)
	{
		EnsureMutable();
		// 与新格式一致：content 只有非空时才替换，sections 按名字覆盖/null 删除。
		if (system.Text.Length > 0)
		{
			_content = system.Text;
		}

		ApplySections(_sections!, system.Sections);
		ApplyTools(_tools!, system, clear: false);
		_version++;
		return TakeSnapshot("update");
	}

	/// 压缩检查点的 systemMessage 是完整快照：替换整份装载后再取快照。
	public TrajectoryPromptSnapshot? ApplyCompactionSnapshot(SystemMessage snapshot)
	{
		EnsureMutable();
		_content = snapshot.Text;
		if (snapshot.Sections is not null)
		{
			_sections!.Clear();
			ApplySections(_sections, snapshot.Sections);
		}

		if (snapshot.ToolsAdded is not null)
		{
			_tools!.Clear();
			ApplyTools(_tools, snapshot, clear: true);
		}

		_version++;
		return TakeSnapshot("snapshot");
	}

	/// 取当前装载的不可变副本，交轮尾保存；只有 Version 变了才需要取。
	public TrajectoryPromptState TakeState()
	{
		EnsureMutable();
		var sections = new OrderedDictionary<string, string>(StringComparer.Ordinal);
		CopySections(_sections!, sections);
		return new TrajectoryPromptState
		{
			Content = _content,
			Sections = sections,
			Tools = new Dictionary<string, Tool>(_tools!, StringComparer.Ordinal),
			Emitted = _emitted > 0,
		};
	}

	private void EnsureMutable()
	{
		if (_sections is not null)
		{
			return;
		}

		_sections = new OrderedDictionary<string, string>(StringComparer.Ordinal);
		_tools = new Dictionary<string, Tool>(StringComparer.Ordinal);
		if (_base is { } state)
		{
			foreach (var (name, value) in state.Sections)
			{
				_sections[name] = value;
			}

			foreach (var (name, tool) in state.Tools)
			{
				_tools[name] = tool;
			}
		}

		if (_emitted > 0)
		{
			_previousText = RenderText(_content, _sections);
			_previousTools = SortedToolNames(_tools);
			_previousSections = new OrderedDictionary<string, string>(StringComparer.Ordinal);
			CopySections(_sections, _previousSections);
		}
		else
		{
			_previousSections = new OrderedDictionary<string, string>(StringComparer.Ordinal);
		}
	}

	private static void ApplySections(OrderedDictionary<string, string> target, Dictionary<string, string?>? sections)
	{
		if (sections is not { Count: > 0 })
		{
			return;
		}

		foreach (var (name, value) in sections)
		{
			if (value is null)
			{
				target.Remove(name);
			}
			else
			{
				target[name] = value;
			}
		}
	}

	private static void ApplyTools(Dictionary<string, Tool> tools, SystemMessage system, bool clear)
	{
		if (!clear && system.ToolsRemoved is { Count: > 0 } removed)
		{
			foreach (var tool in removed)
			{
				tools.Remove(tool.Name);
			}
		}

		if (system.ToolsAdded is { Count: > 0 } added)
		{
			foreach (var tool in added)
			{
				if (tool.Name.Length > 0)
				{
					tools[tool.Name] = tool;
				}
			}
		}

		if (clear && system.ToolsRemoved is { Count: > 0 } after)
		{
			foreach (var tool in after)
			{
				tools.Remove(tool.Name);
			}
		}
	}

	private TrajectoryPromptSnapshot? TakeSnapshot(string updateKind)
	{
		var sections = _sections!;
		var text = RenderText(_content, sections);
		var tools = SortedToolNames(_tools!);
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
			HashSet<string> previousTools = [with(StringComparer.Ordinal), .. _previousTools];
			HashSet<string> currentTools = [with(StringComparer.Ordinal), .. tools];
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

			foreach (var (name, value) in sections)
			{
				if (!_previousSections!.TryGetValue(name, out var previous))
				{
					sectionsAdded.Add(name);
				}
				else if (!string.Equals(previous, value, StringComparison.Ordinal))
				{
					sectionsUpdated.Add(name);
				}
			}

			foreach (var name in _previousSections!.Keys)
			{
				if (!sections.ContainsKey(name))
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
		_previousSections!.Clear();
		CopySections(sections, _previousSections);
		return snapshot;
	}

	private static void CopySections(OrderedDictionary<string, string> source, OrderedDictionary<string, string> target)
	{
		foreach (var (name, value) in source)
		{
			target[name] = value;
		}
	}

	private static List<string> SortedToolNames(IReadOnlyDictionary<string, Tool> tools) =>
		[with(capacity: Math.Min(tools.Count, MaxTools)), .. tools.Keys.OrderBy(static name => name, StringComparer.Ordinal).Take(MaxTools)];

	private static string RenderText(string content, OrderedDictionary<string, string> sections)
	{
		var builder = new StringBuilder();
		AppendPart(builder, content);
		foreach (var value in sections.Values)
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
		int reuseCount,
		IReadOnlyDictionary<long, ChatThinkingTiming>? thinkingTimings = null)
	{
		var draft = new Draft(busy, reuse, reuseCount, thinkingTimings);
		for (var index = Math.Max(0, startIndex); index < entries.Count; index++)
		{
			draft.Add(entries[index], index);
		}

		AddLiveRows(draft, liveRows);
		return draft.Complete(now);
	}

	/// 只刷新流式尾：条目没变时复用最后一轮的已落盘记录，只替换末尾的流式记录。
	internal static TrajectoryModel BuildLiveTail(
		IReadOnlyList<ChatEntry>? liveRows,
		long now,
		IReadOnlyList<TrajectoryTurn> previousTurns)
	{
		var previous = previousTurns[^1];
		var records = new List<TrajectoryRecord>(previous.Records.Count + 2);
		foreach (var record in previous.Records)
		{
			if (record.Live is null)
			{
				records.Add(record);
			}
		}

		if (liveRows is not null)
		{
			for (var index = liveRows.Count - 1; index >= 0; index--)
			{
				var row = liveRows[index];
				if (!row.IsStreaming)
				{
					break;
				}

				AddLiveRecord(records, row, row.Timestamp, previous.Index);
			}
		}

		var updated = Draft.FinalizeTurn(previous with { Records = records }, busy: true);
		List<TrajectoryTurn> turns = [with(capacity: previousTurns.Count)];
		for (var index = 0; index < previousTurns.Count - 1; index++)
		{
			turns.Add(previousTurns[index]);
		}

		turns.Add(updated);
		var total = 0;
		var anyInFlight = false;
		var max = 0L;
		var min = long.MaxValue;
		foreach (var turn in turns)
		{
			total += turn.Records.Count;
			if (turn.MinStartedAt > 0)
			{
				min = Math.Min(min, turn.MinStartedAt);
			}

			max = Math.Max(max, turn.MaxEndedAt);
			anyInFlight |= turn.InFlight;
		}

		if (min == long.MaxValue)
		{
			min = now;
		}

		if (max == 0)
		{
			max = now;
		}

		var domainEnd = anyInFlight ? Math.Max(max, now) : max;
		return new TrajectoryModel(turns, total, min, domainEnd, previousTurns.Count - 1, anyInFlight);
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

	private static void AddLiveRecord(List<TrajectoryRecord> records, ChatEntry row, long at, int turnIndex)
	{
		// 落盘与流式行可能同时存在一帧：同时间戳的助手/思考记录已经在了就不再补。
		foreach (var record in records)
		{
			if ((record.Kind is TrajectoryKind.Assistant or TrajectoryKind.Thinking) && record.StartedAt == at)
			{
				return;
			}
		}

		if (row.ThinkingLength > 0)
		{
			var thinkingStart = row.ThinkingStartedAt ?? at;
			var thinkingEnd = row.ThinkingEndedAt ?? (row.IsThinking ? (long?)null : at);
			records.Add(new TrajectoryRecord
			{
				Id = $"live:{at}:thinking",
				Kind = TrajectoryKind.Thinking,
				Lane = TrajectoryLane.Model,
				TurnIndex = turnIndex,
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
			records.Add(new TrajectoryRecord
			{
				Id = $"live:{at}:assistant",
				Kind = TrajectoryKind.Assistant,
				Lane = TrajectoryLane.Model,
				TurnIndex = turnIndex,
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

	private sealed class Draft
	{
		private readonly bool _busy;
		private readonly List<TrajectoryTurn> _turns;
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
		private int _firstChangedTurn;
		private bool _sawUser;

		public Draft(
			bool busy,
			IReadOnlyList<TrajectoryTurn>? reuse = null,
			int reuseCount = 0,
			IReadOnlyDictionary<long, ChatThinkingTiming>? thinkingTimings = null)
		{
			_busy = busy;
			_thinkingTimings = thinkingTimings;
			_reusedTurnCount = reuse is null ? 0 : Math.Clamp(reuseCount, 0, reuse.Count);
			_firstChangedTurn = _reusedTurnCount;
			_turns = [with(capacity: _reusedTurnCount + 1)];
			if (reuse is not null)
			{
				for (var index = 0; index < _reusedTurnCount; index++)
				{
					var turn = reuse[index];
					_turns.Add(turn);
					_sawUser |= turn.HasUser;
				}

				_promptState = _reusedTurnCount > 0 ? reuse[_reusedTurnCount - 1].PromptState : null;
			}

			_prompt = new TrajectoryPromptReplay(_promptState);
			_promptVersion = _prompt.Version;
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
			// 行摘要只展示前 96 字，最多为空白异常输入扫 64K；不要为一轮摘要解码整篇用户正文。
			var text = TrajectoryText.ContentText(user.Content, 64 * 1024);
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
			// 旧会话可能落过 DSML/XML 工具标记残片；轨迹摘要与检查器详情统一读清理后的副本。
			var source = DsmlMarkup.IsTarget(assistant.Model, assistant.Provider)
				? DsmlMarkup.Clean(assistant)
				: assistant;
			var pending = assistant.StopReason == StopReason.Pending;
			if (HasUsage(assistant.Usage))
			{
				// 用量按消息记账，不按可见行：只有思考/工具、没有正文的请求同样消耗 token，
				// 轮头的「输入→输出」不能只统计有正文的那几句。
				_turnInputTokens += assistant.Usage.Input;
				_turnOutputTokens += assistant.Usage.Output;
				_turnReasoningTokens += assistant.Usage.Reasoning ?? 0;
			}

			var thinking = TrajectoryText.ThinkingSummary(source.Content, SummaryLimit);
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
					Source = source,
				});
			}

			var text = TrajectoryText.BlocksSummary(source.Content, SummaryLimit);
			var images = TrajectoryText.ImageCount(source.Content);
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
					Source = source,
				});
			}

			var index = 0;
			foreach (var block in source.Content)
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
					Source = source,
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
					Source = source,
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

			EnsureTurn(row.Timestamp, -1);
			AddLiveRecord(_current, row, row.Timestamp, _turns.Count);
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
				var before = _turns[index];
				var after = FinalizeTurn(before, _busy);
				if (ReferenceEquals(before, after))
				{
					continue;
				}

				_turns[index] = after;
				if (index < _reusedTurnCount && index < _firstChangedTurn)
				{
					// 转为空闲时复用轮可能收口悬挂工具：从被改动的最早轮起重新广播。
					_firstChangedTurn = index;
				}
			}
		}

		internal static TrajectoryTurn FinalizeTurn(TrajectoryTurn turn, bool busy)
		{
			if (!busy)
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
			var minStart = long.MaxValue;
			foreach (var record in turn.Records)
			{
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

			var cachedMin = minStart == long.MaxValue ? 0 : minStart;
			long? endedAtValue = inFlight ? null : end;
			var duration = !inFlight && turn.StartedAt > 0 && end >= turn.StartedAt
				? end - turn.StartedAt
				: (double?)null;
			if (turn.EndedAt == endedAtValue && turn.InFlight == inFlight && turn.DurationMs == duration &&
				turn.MinStartedAt == cachedMin && turn.MaxEndedAt == end)
			{
				return turn;
			}

			return turn with
			{
				EndedAt = endedAtValue,
				InFlight = inFlight,
				DurationMs = duration,
				MinStartedAt = cachedMin,
				MaxEndedAt = end,
			};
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
				MinStartedAt = minStart == long.MaxValue ? 0 : minStart,
				MaxEndedAt = end,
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
			var anyInFlight = false;
			var max = 0L;
			var min = long.MaxValue;
			foreach (var turn in _turns)
			{
				total += turn.Records.Count;
				if (turn.MinStartedAt > 0)
				{
					min = Math.Min(min, turn.MinStartedAt);
				}

				max = Math.Max(max, turn.MaxEndedAt);
				anyInFlight |= turn.InFlight;
			}

			if (min == long.MaxValue)
			{
				min = now;
			}

			if (max == 0)
			{
				max = now;
			}

			// 进行中的记录把概览右端伸到 now：时间线的开区间看得见，账本自身仍不写时长。
			var domainEnd = anyInFlight ? Math.Max(max, now) : max;
			return new TrajectoryModel(_turns, total, min, domainEnd, _firstChangedTurn, anyInFlight);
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
	private bool _busy;
	private IReadOnlyDictionary<long, ChatThinkingTiming>? _thinkingTimings;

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

		// 条目没变、仍在跑：最后一轮里只有末尾的流式记录在长，
		// 复用已落盘记录，不再把整轮几十条工具调用摘要每秒重造一遍。
		if (entries.Count == _entryCount && busy && _busy &&
			ReferenceEquals(_thinkingTimings, thinkingTimings) && _model.Turns.Count > 0)
		{
			_model = TrajectoryBuilder.BuildLiveTail(liveRows, now, _model.Turns);
			return _model;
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
		_model = TrajectoryBuilder.BuildTail(entries, startIndex, liveRows, now, busy, _model.Turns, reuseCount, thinkingTimings);
		_entryCount = entries.Count;
		_lastEntry = entries.Count > 0 ? entries[^1] : null;
		_busy = busy;
		_thinkingTimings = thinkingTimings;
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
		_busy = busy;
		_thinkingTimings = thinkingTimings;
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
			if (block is not ThinkingContent thinking || thinking.ThinkingLength == 0)
			{
				continue;
			}

			var space = builder is { Length: > 0 } ? 1 : 0;
			var remaining = limit - (builder?.Length ?? 0) - space;
			if (remaining <= 0)
			{
				break;
			}

			var summary = SummarizeThinking(thinking, remaining);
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

	private static string SummarizeThinking(ThinkingContent thinking, int limit)
	{
		const int WindowCharacters = 4096;
		const int MaxScanCharacters = 64 * 1024;
		var builder = new StringBuilder(limit + 1);
		var whitespace = false;
		var scanned = 0;
		var max = Math.Min(thinking.ThinkingLength, MaxScanCharacters);
		while (scanned < max)
		{
			var chunk = thinking.Slice(scanned, Math.Min(WindowCharacters, max - scanned));
			if (chunk.Length == 0)
			{
				break;
			}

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

		// 单块思考是常态：不必为整段再复制一份，有界读取只取前缀。
		if (blocks.Count == 1 && blocks[0] is ThinkingContent single)
		{
			return single.ThinkingLength <= maxCharacters
				? single.Thinking
				: single.Prefix(maxCharacters);
		}

		StringBuilder? builder = null;
		var remaining = maxCharacters;
		foreach (var block in blocks)
		{
			if (block is not ThinkingContent thinking || thinking.ThinkingLength == 0 || remaining <= 0)
			{
				continue;
			}

			var take = Math.Min(thinking.ThinkingLength, remaining);
			builder ??= new StringBuilder(Math.Min(maxCharacters, 4096));
			builder.Append(thinking.Prefix(take));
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
		// 手写紧凑前缀：Utf8JsonWriter 每次构造/Flush 的开销在长会话里被几千个工具调用放大
		// （实测 Debug 下 7k 次约 220ms）；这里直接走 JsonNode，写满预算就停。
		var limit = Math.Max(64, maxBytes);
		var chars = PooledArray<char>.Rent(limit);
		var bytes = PooledArray<byte>.Rent(limit);
		try
		{
			var length = 0;
			WriteJsonNode(node, chars.AsSpan(0, limit), ref length, limit);
			if (length > 0 && char.IsHighSurrogate(chars[length - 1]))
			{
				length--;
			}

			// UTF-16 转 UTF-8 时按完整字符截断到字节上限，不需要事后清替换符。
			_ = System.Text.Unicode.Utf8.FromUtf16(chars.AsSpan(0, length), bytes.AsSpan(0, limit), out _, out var written);
			return Encoding.UTF8.GetString(bytes, 0, written);
		}
		finally
		{
			PooledArray<char>.Return(chars);
			PooledArray<byte>.Return(bytes);
		}
	}

	internal static void WriteJsonNode(System.Text.Json.Nodes.JsonNode? node, Span<char> buffer, ref int length, int limit)
	{
		if (length >= limit)
		{
			return;
		}

		switch (node)
		{
			case null:
				WriteRaw(buffer, ref length, limit, "null");
				return;

			case System.Text.Json.Nodes.JsonObject obj:
			{
				Append(buffer, ref length, limit, '{');
				var first = true;
				foreach (var (name, value) in obj)
				{
					if (length >= limit)
					{
						return;
					}

					if (!first)
					{
						Append(buffer, ref length, limit, ',');
					}

					first = false;
					WriteJsonString(buffer, ref length, limit, name);
					if (length >= limit)
					{
						return;
					}

					Append(buffer, ref length, limit, ':');
					WriteJsonNode(value, buffer, ref length, limit);
				}

				Append(buffer, ref length, limit, '}');
				return;
			}

			case System.Text.Json.Nodes.JsonArray array:
			{
				Append(buffer, ref length, limit, '[');
				var first = true;
				foreach (var item in array)
				{
					if (length >= limit)
					{
						return;
					}

					if (!first)
					{
						Append(buffer, ref length, limit, ',');
					}

					first = false;
					WriteJsonNode(item, buffer, ref length, limit);
				}

				Append(buffer, ref length, limit, ']');
				return;
			}

			case System.Text.Json.Nodes.JsonValue value:
			{
				if (value.TryGetValue<string>(out var text))
				{
					WriteJsonString(buffer, ref length, limit, text);
					return;
				}

				if (value.TryGetValue<bool>(out var flag))
				{
					WriteRaw(buffer, ref length, limit, flag ? "true" : "false");
					return;
				}

				if (value.TryGetValue<long>(out var integer))
				{
					Span<char> number = stackalloc char[32];
					integer.TryFormat(number, out var digits, default, CultureInfo.InvariantCulture);
					WriteRaw(buffer, ref length, limit, number[..digits]);
					return;
				}

				if (value.TryGetValue<double>(out var real))
				{
					Span<char> number = stackalloc char[32];
					real.TryFormat(number, out var digits, default, CultureInfo.InvariantCulture);
					WriteRaw(buffer, ref length, limit, number[..digits]);
					return;
				}

				if (value.TryGetValue<decimal>(out var money))
				{
					Span<char> number = stackalloc char[48];
					money.TryFormat(number, out var digits, default, CultureInfo.InvariantCulture);
					WriteRaw(buffer, ref length, limit, number[..digits]);
					return;
				}

				if (value.TryGetValue<System.Text.Json.JsonElement>(out var element))
				{
					if (element.ValueKind == JsonValueKind.String)
					{
						WriteJsonString(buffer, ref length, limit, element.GetString() ?? string.Empty);
						return;
					}

					WriteRaw(buffer, ref length, limit, element.GetRawText());
					return;
				}

				WriteRaw(buffer, ref length, limit, value.ToJsonString());
				return;
			}

			default:
				WriteRaw(buffer, ref length, limit, node.ToJsonString());
				return;
		}
	}

	private const string HexDigits = "0123456789ABCDEF";

	private static void WriteJsonString(Span<char> buffer, ref int length, int limit, ReadOnlySpan<char> text)
	{
		Append(buffer, ref length, limit, '"');
		for (var index = 0; index < text.Length; index++)
		{
			if (length >= limit)
			{
				return;
			}

			var character = text[index];
			switch (character)
			{
				case '"':
					WriteRaw(buffer, ref length, limit, "\\\"");
					break;
				case '\\':
					WriteRaw(buffer, ref length, limit, "\\\\");
					break;
				case '\b':
					WriteRaw(buffer, ref length, limit, "\\b");
					break;
				case '\f':
					WriteRaw(buffer, ref length, limit, "\\f");
					break;
				case '\n':
					WriteRaw(buffer, ref length, limit, "\\n");
					break;
				case '\r':
					WriteRaw(buffer, ref length, limit, "\\r");
					break;
				case '\t':
					WriteRaw(buffer, ref length, limit, "\\t");
					break;
				default:
					// 与 JavaScriptEncoder.UnsafeRelaxedJsonEscaping 对齐：控制字符、行分隔符与 UTF-16 代理项写成 \uXXXX。
					if (character < 0x20 || char.IsSurrogate(character) || character is '\u2028' or '\u2029')
					{
						WriteUnicodeEscape(buffer, ref length, limit, character);
					}
					else
					{
						Append(buffer, ref length, limit, character);
					}
					break;
			}
		}

		if (length < limit)
		{
			Append(buffer, ref length, limit, '"');
		}
	}

	private static void WriteUnicodeEscape(Span<char> buffer, ref int length, int limit, char character)
	{
		WriteRaw(buffer, ref length, limit, "\\u");
		Append(buffer, ref length, limit, HexDigits[(character >> 12) & 0xF]);
		Append(buffer, ref length, limit, HexDigits[(character >> 8) & 0xF]);
		Append(buffer, ref length, limit, HexDigits[(character >> 4) & 0xF]);
		Append(buffer, ref length, limit, HexDigits[character & 0xF]);
	}

	private static void Append(Span<char> buffer, ref int length, int limit, char value)
	{
		if (length < limit)
		{
			buffer[length++] = value;
		}
	}

	private static void WriteRaw(Span<char> buffer, ref int length, int limit, ReadOnlySpan<char> text)
	{
		var take = Math.Min(text.Length, limit - length);
		if (take <= 0)
		{
			return;
		}

		text[..take].CopyTo(buffer[length..]);
		length += take;
	}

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

	/// 把输出前缀直接写进目标缓冲，供搜索建索引与其它有界消费方复用；不物化中间字符串。
	internal static int CopyOutput(TrajectoryRecord record, int maxCharacters, Span<char> destination)
	{
		if (maxCharacters <= 0 || destination.Length == 0)
		{
			return 0;
		}

		var limit = Math.Min(maxCharacters, destination.Length);
		if (record.Kind == TrajectoryKind.Thinking)
		{
			if (record.Live is { } live)
			{
				return CopyStream(live.ThinkingSource, Math.Min(live.ThinkingLength, limit), destination);
			}

			return CopyThinkingBlocks((record.Source as AssistantMessage)?.Content, limit, destination);
		}

		if (record.Kind == TrajectoryKind.Tool)
		{
			return record.Result is { } result ? CopyTextBlocks(result.Content, limit, destination) : 0;
		}

		if (record.Kind == TrajectoryKind.Assistant && record.Live is { } liveRow)
		{
			return CopyStream(liveRow.BodyText, Math.Min(liveRow.TextLength, limit), destination);
		}

		if (record.Kind == TrajectoryKind.SystemPrompt && record.Prompt is { } prompt)
		{
			return CopyString(prompt.Text, limit, destination);
		}

		return record.Source switch
		{
			AssistantMessage assistant => CopyTextBlocks(assistant.Content, limit, destination),
			ToolResultMessage result => CopyTextBlocks(result.Content, limit, destination),
			SystemMessage system => CopyString(SystemPromptText(system, limit), limit, destination),
			UserMessage user => CopyContent(user.Content, limit, destination),
			_ => 0,
		};
	}

	private static int CopyStream(StreamText text, int count, Span<char> destination)
	{
		var take = Math.Min(count, destination.Length);
		if (take <= 0)
		{
			return 0;
		}

		text.CopyTo(0, take, destination[..take]);
		return take;
	}

	private static int CopyString(string text, int limit, Span<char> destination)
	{
		if (text.Length == 0)
		{
			return 0;
		}

		var take = Math.Min(Math.Min(text.Length, limit), destination.Length);
		if (take > 0)
		{
			text.AsSpan(0, take).CopyTo(destination);
		}

		return take;
	}

	private static int CopyTextBlocks(IReadOnlyList<ContentBlock>? blocks, int limit, Span<char> destination)
	{
		if (blocks is null || blocks.Count == 0)
		{
			return 0;
		}

		var written = 0;
		for (var index = 0; index < blocks.Count && written < limit; index++)
		{
			if (blocks[index] is not TextContent text || text.TextLength == 0)
			{
				continue;
			}

			var remaining = limit - written;
			var take = Math.Min(text.TextLength, remaining);
			written += text.CopyPrefix(take, destination[written..]);
		}

		return written;
	}

	private static int CopyThinkingBlocks(IReadOnlyList<ContentBlock>? blocks, int limit, Span<char> destination)
	{
		if (blocks is null || blocks.Count == 0)
		{
			return 0;
		}

		var written = 0;
		for (var index = 0; index < blocks.Count && written < limit; index++)
		{
			if (blocks[index] is not ThinkingContent thinking || thinking.ThinkingLength == 0)
			{
				continue;
			}

			var remaining = limit - written;
			var take = Math.Min(thinking.ThinkingLength, remaining);
			written += thinking.CopyPrefix(take, destination[written..]);
		}

		return written;
	}

	private static int CopyContent(MessageContent content, int limit, Span<char> destination)
	{
		if (content.IsText)
		{
			return CopyString(content.Text ?? string.Empty, limit, destination);
		}

		return CopyTextBlocks(content.Blocks, limit, destination);
	}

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
/// 文档保留原大小写，匹配走 OrdinalIgnoreCase：省掉建索引时 14M 字符的逐字小写化。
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
		// 固定 2048 字符的栈上缓冲：不再为每条记录长一个 StringBuilder、
		// 再做几乎等长的 ToString + ToLowerInvariant 双份临时串。
		Span<char> buffer = stackalloc char[DocumentLimit];
		var length = 0;
		Add(buffer, ref length, record.Summary, 128);
		Add(buffer, ref length, record.Detail, 512);
		Add(buffer, ref length, record.ToolName, 128);
		Add(buffer, ref length, record.ToolCallId, 128);
		Add(buffer, ref length, record.CustomType, 128);
		Add(buffer, ref length, record.Provider, 128);
		Add(buffer, ref length, record.ModelId, 128);
		Add(buffer, ref length, record.ThinkingLevel, 64);
		Add(buffer, ref length, record.Status, 64);
		Add(buffer, ref length, record.RelatedId, 128);
		Add(buffer, ref length, record.Note, 256);
		if (record.Prompt is { } prompt)
		{
			Add(buffer, ref length, string.Join(' ', prompt.Tools), 256);
			Add(buffer, ref length, prompt.Text, 768);
		}

		if (record.Call is { } call)
		{
			if (call.ArgumentsError is { Length: > 0 } error)
			{
				Add(buffer, ref length, error, 512);
			}
			else
			{
				AddJson(buffer, ref length, call.Arguments, 1024);
			}
		}

		AddOutput(buffer, ref length, record, 1024);
		return new string(buffer[..length]);
	}

	private static void AddJson(Span<char> buffer, ref int length, System.Text.Json.Nodes.JsonNode node, int limit)
	{
		if (length >= DocumentLimit || limit <= 0)
		{
			return;
		}

		var start = length;
		if (length > 0)
		{
			buffer[length++] = '\n';
		}

		var space = Math.Min(limit, DocumentLimit - length);
		if (space <= 0)
		{
			length = start;
			return;
		}

		var written = 0;
		TrajectoryText.WriteJsonNode(node, buffer.Slice(length, space), ref written, space);
		if (written == 0)
		{
			length = start;
			return;
		}

		length += written;
	}

	private static void AddOutput(Span<char> buffer, ref int length, TrajectoryRecord record, int limit)
	{
		if (length >= DocumentLimit || limit <= 0)
		{
			return;
		}

		var start = length;
		if (length > 0)
		{
			buffer[length++] = '\n';
		}

		var space = Math.Min(limit, DocumentLimit - length);
		if (space <= 0)
		{
			length = start;
			return;
		}

		var written = TrajectoryText.CopyOutput(record, space, buffer.Slice(length, space));
		if (written == 0)
		{
			length = start;
			return;
		}

		length += written;
	}

	private static void Add(Span<char> buffer, ref int length, string? text, int limit)
	{
		if (string.IsNullOrEmpty(text) || length >= DocumentLimit || limit <= 0)
		{
			return;
		}

		if (length > 0)
		{
			buffer[length++] = '\n';
		}

		var space = Math.Min(limit, DocumentLimit - length);
		if (space <= 0)
		{
			return;
		}

		var take = Math.Min(text.Length, space);
		if (take > 0 && take < text.Length && char.IsHighSurrogate(text[take - 1]))
		{
			take--;
		}

		text.AsSpan(0, take).CopyTo(buffer[length..]);
		length += take;
	}

	public static bool Matches(string document, IReadOnlyList<string> terms)
	{
		// 索引循环：foreach 接口会为每条记录装箱一个数组枚举器，13k 条搜索一次多出 400 KB。
		for (var index = 0; index < terms.Count; index++)
		{
			if (!document.Contains(terms[index], StringComparison.OrdinalIgnoreCase))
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
