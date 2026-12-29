using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using PiWeft.CodingAgent.Compatibility;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.Desktop.Tests;

public class TrajectoryTests
{
	private const long Base = 1_700_000_000_000;

	private static string Iso(long unixMs) =>
		DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime
			.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

	private static SessionMessageEntry Entry(string id, long at, Message message) => new()
	{
		Id = id,
		Timestamp = Iso(at),
		Message = message,
	};

	private static UserMessage User(string text, long at) => new() { Content = text, Timestamp = at };

	private static AssistantMessage Assistant(long at, IReadOnlyList<ContentBlock> content,
		double? duration = null, StopReason stop = StopReason.Stop, Usage? usage = null) => new()
	{
		Timestamp = at,
		Content = content,
		DurationMs = duration,
		StopReason = stop,
		Usage = usage ?? new Usage(),
		Provider = "test",
		Model = "model",
		ThinkingLevel = "medium",
	};

	private static ToolCall Call(string id, string name, JsonObject arguments) => new()
	{
		Id = id,
		Name = name,
		Arguments = arguments,
	};

	private static ToolResultMessage Result(string callId, long at, string text, double? duration = null, bool isError = false) => new()
	{
		ToolCallId = callId,
		ToolName = "bash",
		Timestamp = at,
		Content = [TextContent.Of(text)],
		DurationMs = duration,
		IsError = isError,
	};

	[Fact]
	public void UserMessageOpensTurnAndLeadingProcessEntriesJoinIt()
	{
		var entries = new List<SessionEntry>
		{
			new ModelChangeEntry { Id = "model", Timestamp = Iso(Base - 1000), Provider = "wd2", ModelId = "flash" },
			new ThinkingLevelChangeEntry { Id = "level", Timestamp = Iso(Base - 900), ThinkingLevel = "max" },
			Entry("user", Base, User("下一步推荐什么？", Base)),
			Entry("assistant", Base + 1000, Assistant(Base + 1000, [TextContent.Of("好的")], duration: 250)),
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 5000);

		var turn = Assert.Single(model.Turns);
		Assert.Equal(Base, turn.StartedAt);
		Assert.Equal(4, turn.Records.Count);
		Assert.Equal(TrajectoryKind.ModelChange, turn.Records[0].Kind);
		Assert.Equal(TrajectoryKind.ThinkingChange, turn.Records[1].Kind);
		Assert.Equal(TrajectoryKind.User, turn.Records[2].Kind);
		Assert.True(turn.Records[2].IsInitialPrompt);
		Assert.Equal(TrajectoryKind.Assistant, turn.Records[3].Kind);
		Assert.Equal(250, turn.Records[3].DurationMs);
		Assert.Equal(4, model.Records.Count);
	}

	[Fact]
	public void ToolCallAndResultMergeIntoOneRecordWithMeasuredDuration()
	{
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("查一下", Base)),
			Entry("assistant", Base + 100, Assistant(Base + 100,
				[
					new ThinkingContent { Thinking = "先看看目录" },
					TextContent.Of("我来查"),
					Call("c1", "bash", new JsonObject { ["command"] = "ls -la" }),
				],
				duration: 2000,
				stop: StopReason.ToolUse,
				usage: new Usage { Input = 1200, Output = 80, CacheRead = 400 })),
			Entry("result", Base + 3100, Result("c1", Base + 3100, "a.txt\nb.txt", duration: 950)),
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 6000);
		var turn = Assert.Single(model.Turns);
		Assert.Equal(new[]
		{
			TrajectoryKind.User, TrajectoryKind.Thinking, TrajectoryKind.Assistant, TrajectoryKind.Tool,
		}, turn.Records.Select(record => record.Kind));

		var tool = turn.Records[3];
		Assert.Equal("bash", tool.ToolName);
		Assert.Equal("c1", tool.ToolCallId);
		Assert.Equal("done", tool.Status);
		Assert.Equal(950, tool.DurationMs);
		Assert.Equal(Base + 2150, tool.StartedAt);
		Assert.Equal(Base + 3100, tool.EndedAt);
		Assert.Contains("ls -la", tool.Summary);

		var assistant = turn.Records[2];
		Assert.Equal(1200L, assistant.Usage!.Input);
		Assert.Equal(80L, assistant.Usage.Output);
		Assert.Equal("toolUse", assistant.Status);

		Assert.Equal(1, TrajectoryLedger.Summarize(turn).ToolCalls);
		Assert.Equal(1200L, TrajectoryLedger.Summarize(turn).InputTokens);
		Assert.Equal(80L, TrajectoryLedger.Summarize(turn).OutputTokens);
	}

	[Fact]
	public void PendingToolAndLiveAssistantStayInFlightWithoutFakeDurations()
	{
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("跑测试", Base)),
			Entry("assistant", Base + 100, Assistant(Base + 100,
				[Call("c1", "bash", new JsonObject { ["command"] = "npm test" })],
				duration: 500,
				stop: StopReason.Pending)),
		};
		var live = new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = "正在收尾",
			Timestamp = Base + 5000,
			IsStreaming = true,
		};

		var model = TrajectoryBuilder.Build(entries, [live], Base + 8000, busy: true);

		var tool = Assert.Single(model.Records, record => record.Kind == TrajectoryKind.Tool);
		Assert.True(tool.InFlight);
		Assert.Null(tool.DurationMs);

		var assistant = Assert.Single(model.Records, record => record.Kind == TrajectoryKind.Assistant);
		Assert.True(assistant.InFlight);
		Assert.Equal("正在收尾", assistant.Summary);
		Assert.True(Assert.Single(model.Turns).InFlight);
		Assert.Equal(Base + 8000, model.DomainEnd);
	}

	[Fact]
	public void IdleSessionClosesDanglingToolAsInterrupted()
	{
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("跑测试", Base)),
			Entry("assistant", Base + 100, Assistant(Base + 100,
				[Call("c1", "bash", new JsonObject { ["command"] = "npm test" })],
				duration: 500,
				stop: StopReason.ToolUse)),
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 8000);
		var tool = Assert.Single(model.Records, record => record.Kind == TrajectoryKind.Tool);
		Assert.False(tool.InFlight);
		Assert.Equal("stopped", tool.Status);
		Assert.Null(tool.DurationMs);
		Assert.False(Assert.Single(model.Turns).InFlight);
	}

	[Fact]
	public void LiveTailDoesNotDuplicatePersistedAssistantAtSameTimestamp()
	{
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("继续", Base)),
			Entry("assistant", Base + 100, Assistant(Base + 100, [TextContent.Of("已写完")], duration: 100)),
		};

		var model = TrajectoryBuilder.Build(entries,
			[new ChatEntry { Role = ChatRole.Assistant, Text = "已写完", Timestamp = Base + 100, IsStreaming = true }],
			Base + 1000);

		Assert.Single(model.Records, record => record.Kind == TrajectoryKind.Assistant);
	}

	[Fact]
	public void IncrementalProjectionMatchesFullBuildAcrossAppendsAndLiveTail()
	{
		var entries = new List<SessionEntry>
		{
			Entry("system-1", Base - 2000, new SystemMessage { Timestamp = Base - 2000, Content = "你是测试助手。" }),
			new ModelChangeEntry { Id = "model", Timestamp = Iso(Base - 1000), Provider = "wd2", ModelId = "flash" },
			Entry("user-1", Base, User("第一轮", Base)),
			Entry("assistant-1", Base + 100, Assistant(Base + 100,
				[
					new ThinkingContent { Thinking = "先看现状" },
					TextContent.Of("我来查"),
					Call("c1", "bash", new JsonObject { ["command"] = "ls" }),
				],
				duration: 500,
				stop: StopReason.ToolUse,
				usage: new Usage { Input = 1000, Output = 80, CacheRead = 200 })),
			Entry("result-1", Base + 700, Result("c1", Base + 700, "ok", duration: 200)),
		};

		var projector = new TrajectoryProjector();
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 2000, busy: true),
			projector.Project([.. entries], [], Base + 2000, busy: true));

		entries.Add(Entry("assistant-2", Base + 800, Assistant(Base + 800,
			[TextContent.Of("第一轮完成")], duration: 300, stop: StopReason.Stop,
			usage: new Usage { Input = 300, Output = 60 })));
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 2000, busy: true),
			projector.Project([.. entries], [], Base + 2000, busy: true));

		entries.Add(Entry("user-2", Base + 5000, User("第二轮", Base + 5000)));
		var afterSecondUser = projector.Project([.. entries], [], Base + 5500, busy: true);
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 5500, busy: true),
			afterSecondUser);

		entries.Add(Entry("assistant-3", Base + 5100, Assistant(Base + 5100,
			[Call("c2", "read", new JsonObject { ["path"] = "a.cs" })],
			duration: 400, stop: StopReason.ToolUse,
			usage: new Usage { Input = 500, Output = 40 })));
		var afterTailAppend = projector.Project([.. entries], [], Base + 6000, busy: true);
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 6000, busy: true),
			afterTailAppend);
		// 增量路径复用了已收口的第一轮，没有重建整份会话。
		Assert.Same(afterSecondUser.Turns[0], afterTailAppend.Turns[0]);

		entries.Add(Entry("result-2", Base + 5600, Result("c2", Base + 5600, "file", duration: 100)));
		var live = new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = "正在收尾",
			Timestamp = Base + 6000,
			IsStreaming = true,
		};
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [live], Base + 7000, busy: true),
			projector.Project([.. entries], [live], Base + 7000, busy: true));

		// 收口：live 行消失、会话空闲，最后一条挂着的工具要标成已中断，且复用轮不能重复收口出错。
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 8000, busy: false),
			projector.Project([.. entries], [], Base + 8000, busy: false));

		// 分支切换/截断：不是 append-only，投影器必须回退全量。
		var rewound = entries.Take(3).ToList();
		AssertSameModel(
			TrajectoryBuilder.Build(rewound, [], Base + 9000, busy: false),
			projector.Project(rewound, [], Base + 9000, busy: false));
	}

	[Fact]
	public void IncrementalProjectionRebuildsLateToolResultForEarlierTurn()
	{
		var entries = new List<SessionEntry>
		{
			Entry("user-1", Base, User("第一轮", Base)),
			Entry("assistant-1", Base + 100, Assistant(Base + 100,
				[Call("late", "bash", new JsonObject { ["command"] = "sleep 1" })],
				duration: 100, stop: StopReason.ToolUse)),
			Entry("user-2", Base + 2000, User("第二轮", Base + 2000)),
		};

		var projector = new TrajectoryProjector();
		projector.Project([.. entries], [], Base + 3000, busy: true);
		entries.Add(Entry("late-result", Base + 4000, Result("late", Base + 4000, "done", duration: 100)));
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 5000, busy: false),
			projector.Project([.. entries], [], Base + 5000, busy: false));
	}

	private static void AssertSameModel(TrajectoryModel expected, TrajectoryModel actual)
	{
		Assert.Equal(expected.Turns.Count, actual.Turns.Count);
		for (var index = 0; index < expected.Turns.Count; index++)
		{
			var left = expected.Turns[index];
			var right = actual.Turns[index];
			Assert.Equal(left.Index, right.Index);
			Assert.Equal(left.SourceStartIndex, right.SourceStartIndex);
			Assert.Equal(left.ToolCalls, right.ToolCalls);
			Assert.Equal(left.HasUser, right.HasUser);
			Assert.Equal(left.HasSystemPrompt, right.HasSystemPrompt);
			Assert.Equal(left.StartedAt, right.StartedAt);
			Assert.Equal(left.EndedAt, right.EndedAt);
			Assert.Equal(left.InFlight, right.InFlight);
			Assert.Equal(left.DurationMs, right.DurationMs);
			Assert.Equal(left.InputTokens, right.InputTokens);
			Assert.Equal(left.OutputTokens, right.OutputTokens);
			Assert.Equal(left.ReasoningTokens, right.ReasoningTokens);
			Assert.Equal(left.Records.Count, right.Records.Count);
			for (var recordIndex = 0; recordIndex < left.Records.Count; recordIndex++)
			{
				var expectedRecord = left.Records[recordIndex];
				var actualRecord = right.Records[recordIndex];
				Assert.Equal(expectedRecord.Id, actualRecord.Id);
				Assert.Equal(expectedRecord.Kind, actualRecord.Kind);
				Assert.Equal(expectedRecord.TurnIndex, actualRecord.TurnIndex);
				Assert.Equal(expectedRecord.Summary, actualRecord.Summary);
				Assert.Equal(expectedRecord.StartedAt, actualRecord.StartedAt);
				Assert.Equal(expectedRecord.EndedAt, actualRecord.EndedAt);
				Assert.Equal(expectedRecord.DurationMs, actualRecord.DurationMs);
				Assert.Equal(expectedRecord.Status, actualRecord.Status);
				Assert.Equal(expectedRecord.IsError, actualRecord.IsError);
				Assert.Equal(expectedRecord.IsInitialPrompt, actualRecord.IsInitialPrompt);
				Assert.Equal(expectedRecord.Detail, actualRecord.Detail);
				Assert.Equal(expectedRecord.ToolName, actualRecord.ToolName);
				Assert.Equal(expectedRecord.ToolCallId, actualRecord.ToolCallId);
				Assert.Equal(expectedRecord.Provider, actualRecord.Provider);
				Assert.Equal(expectedRecord.ModelId, actualRecord.ModelId);
				Assert.Equal(expectedRecord.ThinkingLevel, actualRecord.ThinkingLevel);
				Assert.Equal(expectedRecord.CustomType, actualRecord.CustomType);
				Assert.Equal(expectedRecord.TokensBefore, actualRecord.TokensBefore);
				Assert.Equal(expectedRecord.Usage?.Input, actualRecord.Usage?.Input);
				Assert.Equal(expectedRecord.Usage?.Output, actualRecord.Usage?.Output);
				Assert.Equal(expectedRecord.Usage?.Reasoning, actualRecord.Usage?.Reasoning);
				Assert.Equal(expectedRecord.RelatedId, actualRecord.RelatedId);
				Assert.Equal(expectedRecord.FromHook, actualRecord.FromHook);
				Assert.Equal(expectedRecord.Note, actualRecord.Note);
				AssertPromptEqual(expectedRecord.Prompt, actualRecord.Prompt);
			}

			Assert.Equal(left.PromptState?.Emitted, right.PromptState?.Emitted);
			Assert.Equal(left.PromptState?.Content, right.PromptState?.Content);
		}

		Assert.Equal(expected.Records.Count, actual.Records.Count);
		for (var index = 0; index < expected.Records.Count; index++)
		{
			Assert.Equal(expected.Records[index].Id, actual.Records[index].Id);
			Assert.Equal(expected.Records[index].TurnIndex, actual.Records[index].TurnIndex);
		}

		Assert.Equal(expected.DomainStart, actual.DomainStart);
		Assert.Equal(expected.DomainEnd, actual.DomainEnd);
	}

	private static void AssertPromptEqual(TrajectoryPromptSnapshot? expected, TrajectoryPromptSnapshot? actual)
	{
		if (expected is null)
		{
			Assert.Null(actual);
			return;
		}

		Assert.NotNull(actual);
		Assert.Equal(expected.Kind, actual.Kind);
		Assert.Equal(expected.Text, actual.Text);
		Assert.Equal(expected.Truncated, actual.Truncated);
		Assert.Equal(expected.Tools.ToArray(), actual.Tools.ToArray());
		Assert.Equal(expected.ToolsAdded.ToArray(), actual.ToolsAdded.ToArray());
		Assert.Equal(expected.ToolsRemoved.ToArray(), actual.ToolsRemoved.ToArray());
		Assert.Equal(expected.SectionsAdded.ToArray(), actual.SectionsAdded.ToArray());
		Assert.Equal(expected.SectionsUpdated.ToArray(), actual.SectionsUpdated.ToArray());
		Assert.Equal(expected.SectionsRemoved.ToArray(), actual.SectionsRemoved.ToArray());
	}

	[Fact]
	public void ThinkingRecordUsesIndependentStartAndEndWhenKnown()
	{
		var assistantAt = Base + 100;
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("检查思考耗时", Base)),
			Entry("assistant", assistantAt, Assistant(assistantAt,
				[new ThinkingContent { Thinking = "先分析一下" }, TextContent.Of("回答")],
				duration: 2000, stop: StopReason.Stop)),
		};
		var timings = new Dictionary<long, ChatThinkingTiming>
		{
			[assistantAt] = new(assistantAt + 250, assistantAt + 1250),
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 5000, busy: false, timings);
		var thinking = Assert.Single(model.Records, record => record.Kind == TrajectoryKind.Thinking);
		Assert.Equal(assistantAt + 250, thinking.StartedAt);
		Assert.Equal(assistantAt + 1250, thinking.EndedAt);
		Assert.Equal(1000, thinking.DurationMs);
	}

	[Fact]
	public void LiveThinkingRecordUsesEntryTiming()
	{
		var live = new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = "回答",
			Thinking = "先分析一下",
			IsStreaming = true,
			IsThinking = false,
			Timestamp = Base + 100,
			ThinkingStartedAt = Base + 220,
			ThinkingEndedAt = Base + 920,
		};

		var model = TrajectoryBuilder.Build([], [live], Base + 2000, busy: true);
		var thinking = Assert.Single(model.Records, record => record.Kind == TrajectoryKind.Thinking);
		Assert.Equal(Base + 220, thinking.StartedAt);
		Assert.Equal(Base + 920, thinking.EndedAt);
		Assert.Equal(700, thinking.DurationMs);
		Assert.True(Assert.Single(model.Records, record => record.Kind == TrajectoryKind.Assistant).InFlight);
	}

	[Fact]
	public void SummaryLimitHoldsForMultiBlockAndNewlineHeavyText()
	{
		var blocks = new ContentBlock[]
		{
			TextContent.Of("first"),
			TextContent.Of(new string('b', 500)),
		};

		var summary = TrajectoryText.BlocksSummary(blocks, 96);
		Assert.Equal(96, summary.Length);
		Assert.StartsWith("first", summary, StringComparison.Ordinal);

		var newlines = TrajectoryText.ThinkingSummary(
			[new ThinkingContent { Thinking = new string('\n', 300) + new string('c', 200) }], 96);
		Assert.Equal(96, newlines.Length);
		Assert.StartsWith("ccc", newlines, StringComparison.Ordinal);
	}

	[Fact]
	public void StreamTextSummaryMatchesThePlainStringForADeferredBody()
	{
		var body = string.Join('\n', Enumerable.Repeat("lorem ipsum dolor sit amet", 5000));
		var deferred = new StreamText(new DeferredText(
		[
			TextContent.FromUtf8(Encoding.UTF8.GetBytes(body), body.Length),
		]));

		Assert.Equal(TrajectoryText.Summarize(body, 96), TrajectoryText.Summarize(deferred, 96));
		Assert.Equal(
			TrajectoryText.Summarize("   " + body, 96),
			TrajectoryText.Summarize(new StreamText(new DeferredText(
			[
				TextContent.FromUtf8(Encoding.UTF8.GetBytes("   " + body), body.Length + 3),
			])), 96));
	}

	[Fact]
	public void SummaryDoesNotSplitSurrogatePairs()
	{
		var text = new string('a', 94) + "😀" + new string('b', 20);
		var summary = TrajectoryText.Summarize(text, 96);

		Assert.True(summary.Length <= 96);
		for (var index = 0; index < summary.Length; index++)
		{
			if (!char.IsSurrogate(summary[index]))
			{
				continue;
			}

			Assert.True(index + 1 < summary.Length && char.IsHighSurrogate(summary[index]) &&
				char.IsLowSurrogate(summary[index + 1]));
			index++;
		}
	}

	[Fact]
	public void FoldCollapsesOnlyLongConsecutiveToolRuns()
	{
		var records = new List<TrajectoryRecord>();
		for (var index = 0; index < 9; index++)
		{
			records.Add(ToolRecord($"tool-{index}"));
		}

		var folded = TrajectoryLedger.Fold(records);
		var group = Assert.IsType<TrajectoryLedgerItem.Group>(Assert.Single(folded));
		Assert.Equal(9, group.Records.Count);

		// 工具之间隔着思考/回复时不合并：读者要靠这些行看清模型的动作顺序。
		var mixed = new List<TrajectoryRecord>();
		for (var index = 0; index < 9; index++)
		{
			mixed.Add(ToolRecord($"tool-{index}"));
			if (index is 3 or 6)
			{
				mixed.Add(new TrajectoryRecord
				{
					Id = $"thinking-{index}",
					Kind = TrajectoryKind.Thinking,
					Lane = TrajectoryLane.Model,
					Summary = "plan",
					StartedAt = Base + index,
					EndedAt = Base + index,
				});
			}
		}

		var items = TrajectoryLedger.Fold(mixed);
		Assert.DoesNotContain(items, static item => item is TrajectoryLedgerItem.Group);
		Assert.Equal(11, items.Count);
	}

	[Fact]
	public void WindowKeepsTailTurnsAndDefaultFoldLeavesLastTurnOpen()
	{
		var turns = Enumerable.Range(0, 6)
			.Select(index => new TrajectoryTurn(index, Base + index, Base + index, false, 0,
				[UserRecord($"u{index}", Base + index)]))
			.ToList();

		var window = TrajectoryLedger.Window(turns, 3);
		Assert.Equal(new[] { 3, 4, 5 }, window.Select(turn => turn.Index));

		Assert.Equal(new[] { 0, 1, 2, 3, 4 }, TrajectoryLedger.DefaultFoldedTurns(turns).OrderBy(index => index));
		Assert.Equal(6, TrajectoryLedger.Window(turns, 99).Count);
	}

	[Theory]
	[InlineData(999.4, "999ms")]
	[InlineData(1500, "1.5s")]
	[InlineData(33_000, "33.0s")]
	[InlineData(272_000, "4m32s")]
	[InlineData(87_896_000, "24h24m56s")]
	public void DurationKeepsSecondPrecisionForLongTurns(double milliseconds, string expected) =>
		Assert.Equal(expected, TrajectoryFormat.Duration(milliseconds));

	[Fact]
	public void DurationSharesTheStepRowReading()
	{
		// 轨迹与步骤行必须同一口径，否则同一段耗时在两个面板里会写成两种样子。
		Assert.Equal(Strings.FormatDuration(59_999), TrajectoryFormat.Duration(59_999));
		Assert.Equal(Strings.FormatDuration(64_000), TrajectoryFormat.Duration(64_000));
		// 轨迹耗时来自会话文件，缺失或异常时也由同一个函数兜底（NaN/负数按 0 排版）。
		Assert.Equal(Strings.FormatDuration(0), TrajectoryFormat.Duration(double.NaN));
		Assert.Equal(Strings.FormatDuration(0), TrajectoryFormat.Duration(-1));
	}

	[Fact]
	public void ContinuationMarkerShowsAsANamedProcessRecord()
	{
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("question", Base)),
			Entry("answer", Base + 1000, Assistant(Base + 1000, [TextContent.Of("half")], stop: StopReason.Error)),
			new CustomMessageEntry
			{
				Id = "continue",
				Timestamp = Iso(Base + 2000),
				CustomType = PiWeftProtocol.ContinueGenerationRole,
				Content = MessageContent.Empty,
				Display = false,
			},
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 5000);

		// 空正文不能落成一行「—」：过程泳道直接写出它是继续生成。
		var record = Assert.Single(model.Records, static item => item.Kind == TrajectoryKind.Custom);
		Assert.Equal(Strings.ContinueRequested, record.Summary);
		Assert.Equal(PiWeftProtocol.ContinueGenerationRole, record.CustomType);
	}

	[Fact]
	public void ToolArgumentsAndCustomDataKeepChineseReadable()
	{
		// 轨迹面板直接显示这些 JSON：默认编码器会把中文写成 \uXXXX，复盘时只能看到转义。
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("问题", Base)),
			Entry("assistant", Base + 100, Assistant(Base + 100,
				[Call("c1", "todo", new JsonObject { ["action"] = "replace", ["text"] = "修复编码" })],
				duration: 100, stop: StopReason.ToolUse)),
			new CustomEntry
			{
				Id = "custom",
				Timestamp = Iso(Base + 200),
				CustomType = "pi-deck-todo",
				Data = new JsonObject { ["todos"] = new JsonArray(new JsonObject { ["text"] = "帧级取负" }) },
			},
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 1000);
		var tool = Assert.Single(model.Records, static item => item.Kind == TrajectoryKind.Tool);
		Assert.Contains("修复编码", TrajectoryText.InputOf(tool));
		Assert.DoesNotContain("\\u", TrajectoryText.InputOf(tool));

		var custom = Assert.Single(model.Records, static item => item.Kind == TrajectoryKind.Custom);
		Assert.Contains("帧级取负", custom.Detail);
		Assert.DoesNotContain("\\u", custom.Detail);
		Assert.Contains("帧级取负", custom.Summary);
	}

	[Fact]
	public void LargeOutputsReadOnlyThePrefixThatWillBeShown()
	{
		// 检查器只显示前两万字：大段工具输出/提示词不能为了一次展开整篇物化。
		var longText = new string('x', 50_000);
		var result = new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "bash",
			Timestamp = Base + 200,
			Content = [TextContent.Of(longText)],
		};
		var record = new TrajectoryRecord
		{
			Id = "tool",
			Kind = TrajectoryKind.Tool,
			Lane = TrajectoryLane.Tools,
			Summary = "bash",
			StartedAt = Base,
			EndedAt = Base + 1,
			Result = result,
		};

		Assert.Equal(10, TrajectoryText.OutputOf(record, 10).Length);
		Assert.Equal(longText, TrajectoryText.OutputOf(record));

		var system = new SystemMessage
		{
			Timestamp = Base,
			Content = MessageContent.FromText(longText),
			Sections = new Dictionary<string, string?> { ["tail"] = "section" },
		};
		Assert.Equal(10, TrajectoryText.SystemPromptText(system, 10).Length);
		Assert.Contains("## tail", TrajectoryText.SystemPromptText(system));

		// 多块拼接也按预算停：超出部分不再解码。
		var blocks = new ContentBlock[] { TextContent.Of("abc"), TextContent.Of("def") };
		Assert.Equal("abcd", TrajectoryText.BlocksText(blocks, 4));
		Assert.Equal("abcdef", TrajectoryText.BlocksText(blocks));
		Assert.Equal(4, TrajectoryText.ThinkingText(
			[new ThinkingContent { Thinking = "abcdef" }], 4).Length);
	}

	[Fact]
	public void LargeJsonArgumentsOnlySerializeTheSummaryPrefix()
	{
		// 最后一轮每秒重放：codemode 的整段代码/扩展状态不能为了一行摘要整篇序列化。
		var big = new string('x', 200_000);
		var call = Call("c1", "codemode", new JsonObject { ["code"] = big });
		var summary = TrajectoryText.ToolSummary(call);
		Assert.True(summary.Length <= TrajectoryText.SummaryLimit);
		Assert.Contains("code", summary);

		var custom = TrajectoryText.CustomSummary("pi-deck-todo",
			new JsonObject { ["text"] = new string('中', 10_000) });
		Assert.Contains("中", custom);
		Assert.DoesNotContain("\\u", custom);
		Assert.True(custom.Length <= TrajectoryText.SummaryLimit + "pi-deck-todo · ".Length);
	}

	[Fact]
	public void CompactTokensMatchesLedgerColumns()
	{
		Assert.Equal("265", TrajectoryFormat.CompactTokens(265));
		Assert.Equal("2.0k", TrajectoryFormat.CompactTokens(2048));
		Assert.Equal("12k", TrajectoryFormat.CompactTokens(12_345));
	}

	[Fact]
	public void PromptSnapshotsReplaySectionsToolsAndCompaction()
	{
		var initial = new SystemMessage
		{
			Timestamp = Base - 2000,
			Content = MessageContent.Empty,
			Sections = new Dictionary<string, string?> { ["preamble"] = "preamble", ["rules"] = "rule-a" },
			ToolsAdded = [new Tool { Name = "bash" }, new Tool { Name = "read" }],
		};
		var update = new SystemMessage
		{
			Timestamp = Base + 500,
			Content = MessageContent.Empty,
			Sections = new Dictionary<string, string?>
			{
				["preamble"] = null,
				["rules"] = "rule-b",
				["extra"] = "extra",
			},
			ToolsAdded = [new Tool { Name = "write" }],
			ToolsRemoved = [new ToolReference { Name = "read" }],
		};
		var duplicate = new SystemMessage
		{
			Timestamp = Base + 600,
			Content = MessageContent.Empty,
			Sections = new Dictionary<string, string?> { ["extra"] = "extra" },
			ToolsAdded = [new Tool { Name = "write" }],
		};
		var checkpoint = new SystemMessage
		{
			Timestamp = Base + 1500,
			Content = MessageContent.FromText("full prompt"),
			Sections = new Dictionary<string, string?> { ["preamble"] = "reset", ["rules"] = "rule-b" },
			ToolsAdded = [new Tool { Name = "read" }],
		};
		var entries = new List<SessionEntry>
		{
			Entry("sys-initial", Base - 2000, initial),
			Entry("user-1", Base, User("hi", Base)),
			Entry("assistant-1", Base + 100, Assistant(Base + 100, [TextContent.Of("answer")], duration: 50)),
			Entry("sys-update", Base + 500, update),
			Entry("sys-duplicate", Base + 600, duplicate),
			Entry("user-2", Base + 1000, User("again", Base + 1000)),
			new CompactionEntry
			{
				Id = "compact",
				Timestamp = Iso(Base + 1500),
				Summary = "压缩摘要",
				FirstKeptEntryId = "user-2",
				TokensBefore = 1234,
				Usage = new Usage { Input = 10, Output = 2 },
				FromHook = true,
				SystemMessage = checkpoint,
			},
			Entry("user-3", Base + 2000, User("after", Base + 2000)),
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 3000);
		var prompts = model.Records.Where(static record => record.Kind == TrajectoryKind.SystemPrompt)
			.OrderBy(static record => record.StartedAt).ToList();
		Assert.Equal(3, prompts.Count);
		Assert.DoesNotContain(model.Records, static record => record.Id == "process:sys-duplicate");

		var first = prompts[0];
		Assert.Equal("process:sys-initial", first.Id);
		Assert.Equal("initial", first.Detail);
		Assert.NotNull(first.Prompt);
		Assert.Equal("initial", first.Prompt.Kind);
		Assert.Equal("preamble\n\nrule-a", first.Prompt.Text);
		Assert.Equal(new[] { "bash", "read" }, first.Prompt.Tools);
		Assert.Empty(first.Prompt.SectionsAdded);
		Assert.Equal(Strings.TrajectoryPromptMeta(first.Prompt.Text.Length, 2), first.Summary);

		var changed = prompts[1];
		Assert.Equal("process:sys-update", changed.Id);
		Assert.Equal("update", changed.Detail);
		Assert.NotNull(changed.Prompt);
		Assert.Equal("update", changed.Prompt.Kind);
		Assert.Equal("rule-b\n\nextra", changed.Prompt.Text);
		Assert.Equal(new[] { "bash", "write" }, changed.Prompt.Tools);
		Assert.Equal(new[] { "extra" }, changed.Prompt.SectionsAdded);
		Assert.Equal(new[] { "rules" }, changed.Prompt.SectionsUpdated);
		Assert.Equal(new[] { "preamble" }, changed.Prompt.SectionsRemoved);
		Assert.Equal(new[] { "write" }, changed.Prompt.ToolsAdded);
		Assert.Equal(new[] { "read" }, changed.Prompt.ToolsRemoved);
		Assert.Contains("write", changed.Summary);
		Assert.True(changed.Summary.Length <= TrajectoryText.SummaryLimit);

		var compaction = Assert.Single(model.Records, static record => record.Kind == TrajectoryKind.Compaction);
		Assert.Equal("压缩摘要", compaction.Detail);
		Assert.Equal("user-2", compaction.RelatedId);
		Assert.True(compaction.FromHook);
		Assert.Equal(1234, compaction.TokensBefore);
		Assert.Equal(10, compaction.Usage!.Input);

		var snapshot = prompts[2];
		Assert.Equal("process:compact:snapshot", snapshot.Id);
		Assert.Equal("snapshot", snapshot.Detail);
		Assert.NotNull(snapshot.Prompt);
		Assert.Equal("snapshot", snapshot.Prompt.Kind);
		Assert.Equal("full prompt\n\nreset\n\nrule-b", snapshot.Prompt.Text);
		Assert.Equal(new[] { "read" }, snapshot.Prompt.Tools);
		Assert.Equal(new[] { "preamble" }, snapshot.Prompt.SectionsAdded);
		Assert.Empty(snapshot.Prompt.SectionsUpdated);
		Assert.Equal(new[] { "extra" }, snapshot.Prompt.SectionsRemoved);
		Assert.Equal(new[] { "read" }, snapshot.Prompt.ToolsAdded);
		Assert.Equal(new[] { "bash", "write" }, snapshot.Prompt.ToolsRemoved);
		Assert.Contains("preamble", snapshot.Summary);
	}

	[Fact]
	public void IncrementalProjectionMatchesFullBuildAcrossPromptUpdatesAndCompaction()
	{
		var entries = new List<SessionEntry>
		{
			Entry("sys-initial", Base - 2000, new SystemMessage
			{
				Timestamp = Base - 2000,
				Sections = new Dictionary<string, string?> { ["preamble"] = "preamble", ["rules"] = "rule-a" },
				ToolsAdded = [new Tool { Name = "bash" }],
			}),
			Entry("user-1", Base, User("第一轮", Base)),
			Entry("assistant-1", Base + 100, Assistant(Base + 100, [TextContent.Of("回答")], duration: 100)),
		};
		var projector = new TrajectoryProjector();
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 1000, busy: true),
			projector.Project([.. entries], [], Base + 1000, busy: true));

		entries.Add(Entry("sys-update", Base + 500, new SystemMessage
		{
			Timestamp = Base + 500,
			Sections = new Dictionary<string, string?> { ["rules"] = "rule-b", ["extra"] = "extra" },
			ToolsAdded = [new Tool { Name = "write" }],
		}));
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 1100, busy: true),
			projector.Project([.. entries], [], Base + 1100, busy: true));

		entries.Add(Entry("user-2", Base + 1200, User("第二轮", Base + 1200)));
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 1500, busy: true),
			projector.Project([.. entries], [], Base + 1500, busy: true));

		entries.Add(new CompactionEntry
		{
			Id = "compact",
			Timestamp = Iso(Base + 1600),
			Summary = "压缩摘要",
			FirstKeptEntryId = "user-2",
			TokensBefore = 900,
			Usage = new Usage { Input = 7, Output = 1 },
			FromHook = false,
			SystemMessage = new SystemMessage
			{
				Timestamp = Base + 1600,
				Content = MessageContent.FromText("checkpoint prompt"),
				Sections = new Dictionary<string, string?> { ["preamble"] = "reset" },
				ToolsAdded = [new Tool { Name = "read" }],
			},
		});
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 1700, busy: true),
			projector.Project([.. entries], [], Base + 1700, busy: true));

		entries.Add(Entry("user-3", Base + 1800, User("第三轮", Base + 1800)));
		AssertSameModel(
			TrajectoryBuilder.Build([.. entries], [], Base + 2000, busy: false),
			projector.Project([.. entries], [], Base + 2000, busy: false));
	}

	[Fact]
	public void PromptTextTruncationKeepsSurrogatePairsAndByteBudget()
	{
		var text = "a😀b";
		var (clippedChars, truncatedChars) = TrajectoryText.TruncatePrompt(text, 2, 100);
		Assert.Equal("a", clippedChars);
		Assert.True(truncatedChars);

		var (fitsCharBoundary, truncatedBoundary) = TrajectoryText.TruncatePrompt(text, 3, 100);
		Assert.Equal("a😀", fitsCharBoundary);
		Assert.True(truncatedBoundary);

		var (fitsBytes, truncatedBytes) = TrajectoryText.TruncatePrompt("ab😀", 100, 5);
		Assert.Equal("ab", fitsBytes);
		Assert.True(truncatedBytes);

		var (whole, truncatedWhole) = TrajectoryText.TruncatePrompt(text, 10, 100);
		Assert.Same(text, whole);
		Assert.False(truncatedWhole);
	}

	[Fact]
	public void SearchDocumentCoversBoundedPreviewsAndAllTerms()
	{
		var call = Call("c1", "bash", new JsonObject { ["command"] = "npm run build" });
		var result = Result("c1", Base + 10, "ERROR UniqueMarker near the start");
		var tool = new TrajectoryRecord
		{
			Id = "tool",
			Kind = TrajectoryKind.Tool,
			Lane = TrajectoryLane.Tools,
			Summary = "bash · npm run build",
			StartedAt = Base,
			EndedAt = Base + 10,
			ToolName = "bash",
			Call = call,
			Result = result,
		};
		var document = TrajectorySearch.Document(tool);
		Assert.True(TrajectorySearch.Matches(document, TrajectorySearch.Terms("NPM uniqueMarker")));
		Assert.True(TrajectorySearch.Matches(document, TrajectorySearch.Terms("build error")));
		Assert.False(TrajectorySearch.Matches(document, TrajectorySearch.Terms("npm missing")));

		var prompt = new TrajectoryRecord
		{
			Id = "prompt",
			Kind = TrajectoryKind.SystemPrompt,
			Lane = TrajectoryLane.Process,
			Summary = "提示词",
			StartedAt = Base,
			Prompt = new TrajectoryPromptSnapshot("initial", "You are helpful", false, ["read", "write"]),
		};
		Assert.True(TrajectorySearch.Matches(TrajectorySearch.Document(prompt),
			TrajectorySearch.Terms("HELPFUL read")));

		var chinese = new TrajectoryRecord
		{
			Id = "chinese",
			Kind = TrajectoryKind.Tool,
			Lane = TrajectoryLane.Tools,
			Summary = "todo",
			StartedAt = Base,
			Call = Call("c2", "todo", new JsonObject { ["text"] = "修复编码" }),
		};
		Assert.True(TrajectorySearch.Matches(TrajectorySearch.Document(chinese),
			TrajectorySearch.Terms("修复编码")));
	}

	[Fact]
	public void SearchDocumentIncludesLiveAssistantTextBeyondSummary()
	{
		var live = new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = new string('a', 200) + " liveUnique",
			Timestamp = Base,
			IsStreaming = true,
		};
		var model = TrajectoryBuilder.Build([], [live], Base + 100, busy: true);
		var assistant = Assert.Single(model.Records, static record => record.Kind == TrajectoryKind.Assistant);
		Assert.True(TrajectorySearch.Matches(TrajectorySearch.Document(assistant),
			TrajectorySearch.Terms("liveUnique")));
	}

	[Fact]
	public void TimeRangeOverlapsPointSpanAndInFlightRecords()
	{
		var point = ToolRecord("point");
		var span = new TrajectoryRecord
		{
			Id = "span",
			Kind = TrajectoryKind.Tool,
			Lane = TrajectoryLane.Tools,
			Summary = "span",
			StartedAt = Base + 100,
			EndedAt = Base + 500,
		};
		var inFlight = new TrajectoryRecord
		{
			Id = "in-flight",
			Kind = TrajectoryKind.Tool,
			Lane = TrajectoryLane.Tools,
			Summary = "in-flight",
			StartedAt = Base + 150,
		};

		Assert.Equal(new TrajectoryTimeRange(Base, Base + 10),
			TrajectoryTimeRange.Between(Base + 10, Base));
		Assert.True(new TrajectoryTimeRange(Base, Base + 100).Overlaps(point));
		Assert.False(new TrajectoryTimeRange(Base + 101, Base + 200).Overlaps(point));
		Assert.True(new TrajectoryTimeRange(Base + 400, Base + 600).Overlaps(span));
		Assert.False(new TrajectoryTimeRange(Base + 501, Base + 600).Overlaps(span));
		Assert.True(new TrajectoryTimeRange(Base + 1000, Base + 1100).Overlaps(inFlight));
		Assert.False(new TrajectoryTimeRange(Base, Base + 149).Overlaps(inFlight));
	}

	[Fact]
	public void ProcessEntriesKeepTheirSpecificDetails()
	{
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("q", Base)),
			new UsageEntry
			{
				Id = "usage",
				Timestamp = Iso(Base + 10),
				Kind = "subagent",
				Provider = "prov",
				Model = "model",
				Usage = new Usage { Input = 5, Output = 3 },
				Note = "note",
			},
			new BranchSummaryEntry
			{
				Id = "branch",
				Timestamp = Iso(Base + 20),
				FromId = "source-entry",
				Summary = "branch summary",
				Usage = new Usage { Input = 4 },
				FromHook = true,
			},
			new ContextEditEntry
			{
				Id = "edit",
				Timestamp = Iso(Base + 30),
				TargetId = "user",
				Replacement = MessageContent.FromText("replacement text"),
			},
			new LabelEntry { Id = "label", Timestamp = Iso(Base + 40), TargetId = "user", Label = null },
			new CustomEntry
			{
				Id = "custom",
				Timestamp = Iso(Base + 50),
				CustomType = "ext",
				Data = new JsonObject { ["x"] = "中文" },
			},
			new SessionInfoEntry { Id = "info", Timestamp = Iso(Base + 60), Name = null },
			new ModelChangeEntry { Id = "model", Timestamp = Iso(Base + 70), Provider = "prov", ModelId = "mod" },
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 100);
		var usage = model.Records.Single(static record => record.Kind == TrajectoryKind.Usage);
		Assert.Equal("prov", usage.Provider);
		Assert.Equal("model", usage.ModelId);
		Assert.Equal("note", usage.Note);
		Assert.Equal(5, usage.Usage!.Input);

		var branch = model.Records.Single(static record => record.Kind == TrajectoryKind.BranchSummary);
		Assert.Equal("source-entry", branch.RelatedId);
		Assert.True(branch.FromHook);
		Assert.Equal(4, branch.Usage!.Input);
		Assert.Equal("branch summary", branch.Detail);

		var edit = model.Records.Single(static record => record.Kind == TrajectoryKind.ContextEdit);
		Assert.Equal("user", edit.RelatedId);
		Assert.Equal("replacement text", edit.Summary);
		Assert.Equal("replacement text", edit.Detail);

		var label = model.Records.Single(static record => record.Kind == TrajectoryKind.Label);
		Assert.Equal("user", label.RelatedId);
		Assert.Equal(Strings.TrajectoryLabelCleared, label.Summary);

		var custom = model.Records.Single(static record => record.Kind == TrajectoryKind.Custom);
		Assert.Equal("ext", custom.CustomType);
		Assert.Contains("中文", custom.Detail);
		Assert.DoesNotContain("\\u", custom.Detail);

		var info = model.Records.Single(static record => record.Kind == TrajectoryKind.SessionInfo);
		Assert.Equal(Strings.TrajectorySessionUnnamed, info.Summary);

		var modelChange = model.Records.Single(static record => record.Kind == TrajectoryKind.ModelChange);
		Assert.Equal("prov/mod", modelChange.Summary);
		Assert.Equal("prov", modelChange.Provider);
		Assert.Equal("mod", modelChange.ModelId);
	}

	[Fact]
	public void LiveTailReusesPersistedTurnRecordsAndMatchesFullBuild()
	{
		var entries = new List<SessionEntry>
		{
			Entry("user-1", Base, User("first", Base)),
			Entry("assistant-1", Base + 100, Assistant(Base + 100, [TextContent.Of("reply one")], duration: 50)),
			Entry("user-2", Base + 1000, User("second", Base + 1000)),
			Entry("assistant-2", Base + 1100, Assistant(Base + 1100, [TextContent.Of("reply two")], duration: 50)),
		};
		var live = new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = "stream one",
			Timestamp = Base + 2000,
			IsStreaming = true,
		};
		var projector = new TrajectoryProjector();
		var first = projector.Project(entries, [live], Base + 2000, busy: true);
		var persisted = first.Turns[^1].Records.Where(static record => record.Live is null).ToArray();
		Assert.NotEmpty(persisted);

		// 条目没变、只在流式长文本：不应重造最后一轮里已落盘的数十条记录。
		live = live with { Text = "stream two grows across a summary bucket with enough extra characters" };
		var second = projector.Project(entries, [live], Base + 2500, busy: true);
		Assert.Equal(first.Turns.Count - 1, second.FirstChangedTurn);
		var reused = second.Turns[^1].Records.Where(static record => record.Live is null).ToArray();
		Assert.Equal(persisted.Length, reused.Length);
		for (var index = 0; index < persisted.Length; index++)
		{
			Assert.Same(persisted[index], reused[index]);
		}

		AssertSameModel(
			TrajectoryBuilder.Build(entries, [live], Base + 2500, busy: true),
			second);

		// 流式结束仍走同一条尾路径，但不能丢掉最后一条流式记录；条目落盘后全量一致。
		var stopped = projector.Project(entries, [], Base + 3000, busy: true);
		AssertSameModel(
			TrajectoryBuilder.Build(entries, [], Base + 3000, busy: true),
			stopped);
	}

	[Fact]
	public void JsonPrefixMatchesCompactJsonAndTruncatesWithinBudget()
	{
		var node = new JsonObject
		{
			["path"] = "src/中文.cs",
			["line"] = 42,
			["ratio"] = 0.5,
			["ok"] = true,
			["missing"] = null,
			["text"] = "a\nb\t\"q\"\\中😀",
			["html"] = "<a href=\"x\">&'</a>",
			["linesep"] = "a\u2028b\u2029c",
			["items"] = new JsonArray(1, "two", false, new JsonObject { ["k"] = "v" }),
		};
		Assert.Equal(node.ToJsonString(PiJson.NodeOptions), TrajectoryText.JsonPrefix(node, 4096));

		var big = new JsonObject { ["code"] = new string('x', 50_000) };
		var prefix = TrajectoryText.JsonPrefix(big, 4096);
		Assert.True(Encoding.UTF8.GetByteCount(prefix) <= 4096);
		Assert.Contains("\"code\":\"", prefix, StringComparison.Ordinal);
		Assert.Equal(4096, Encoding.UTF8.GetByteCount(prefix));
	}

	[Fact]
	public void CopyOutputMatchesOutputOfAndSearchKeepsCaseInsensitiveMatching()
	{
		var text = string.Concat(Enumerable.Repeat("中文输出 🚀 MixedCase\n", 1200));
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		Assert.True(block.IsTextDeferred);
		var record = new TrajectoryRecord
		{
			Id = "assistant",
			Kind = TrajectoryKind.Assistant,
			Lane = TrajectoryLane.Model,
			Summary = "MixedCase summary",
			StartedAt = Base,
			Source = new AssistantMessage
			{
				Timestamp = Base,
				Content = [block],
				StopReason = StopReason.Stop,
			},
		};

		foreach (var limit in new[] { 0, 1, 7, 1024, 4100, 9000 })
		{
			var buffer = new char[limit];
			var written = TrajectoryText.CopyOutput(record, limit, buffer);
			var expected = TrajectoryText.OutputOf(record, limit);
			Assert.Equal(expected, new string(buffer, 0, written));
		}

		var document = TrajectorySearch.Document(record);
		Assert.Contains("MixedCase", document, StringComparison.Ordinal);
		Assert.True(TrajectorySearch.Matches(document, TrajectorySearch.Terms("mixedcase")));
		Assert.True(TrajectorySearch.Matches(document, TrajectorySearch.Terms("MIXEDcase 中文")));

		var longUser = new string('x', 120) + "NeedleUser";
		var user = new TrajectoryRecord
		{
			Id = "user",
			Kind = TrajectoryKind.User,
			Lane = TrajectoryLane.Input,
			Summary = "x",
			StartedAt = Base,
			Source = new UserMessage { Content = MessageContent.FromText(longUser), Timestamp = Base },
		};
		var userBuffer = new char[1024];
		var userWritten = TrajectoryText.CopyOutput(user, 1024, userBuffer);
		Assert.Contains("NeedleUser", new string(userBuffer, 0, userWritten));
		Assert.True(TrajectorySearch.Matches(TrajectorySearch.Document(user), TrajectorySearch.Terms("needleuser")));
	}

	[Fact]
	public void DeepSeekDsmlLeakInThinkingAndTextIsStrippedFromRecordsAndOutput()
	{
		var leak = new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			ThinkingLevel = "medium",
			Timestamp = Base + 1000,
			Content =
			[
				new ThinkingContent { Thinking = "<｜DSML｜tool_calls>\n</｜DSML｜tool_calls>\n可见思考" },
				new TextContent { Text = "正常回复\n\n<invoke name=\"bash\">\n<parameter name=\"command\">ls</parameter>\n</invoke>" },
			],
			StopReason = StopReason.Stop,
			Usage = new Usage(),
		};
		var entries = new List<SessionEntry>
		{
			Entry("user", Base, User("下一步", Base)),
			Entry("assistant", Base + 1000, leak),
		};

		var model = TrajectoryBuilder.Build(entries, [], Base + 5000);

		var active = model.Records.Where(record => record.Kind is TrajectoryKind.Thinking or TrajectoryKind.Assistant).ToList();
		Assert.Equal(2, active.Count);
		Assert.DoesNotContain("DSML", string.Concat(active.Select(record => record.Summary)));
		Assert.DoesNotContain("invoke", string.Concat(active.Select(record => TrajectoryText.OutputOf(record))));
		Assert.Contains("可见思考", TrajectoryText.OutputOf(active[0]));
		Assert.Contains("正常回复", TrajectoryText.OutputOf(active[1]));
	}

	private static TrajectoryRecord ToolRecord(string id) => new()
	{
		Id = id,
		Kind = TrajectoryKind.Tool,
		Lane = TrajectoryLane.Tools,
		Summary = "ls",
		StartedAt = Base,
		EndedAt = Base + 1,
		Status = "done",
	};

	private static TrajectoryRecord UserRecord(string id, long at) => new()
	{
		Id = id,
		Kind = TrajectoryKind.User,
		Lane = TrajectoryLane.Input,
		Summary = id,
		StartedAt = at,
		EndedAt = at,
	};
}
