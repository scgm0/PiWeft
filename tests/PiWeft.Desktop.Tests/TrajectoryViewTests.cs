using System.Reflection;
using System.Text.Json.Nodes;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

/// 轨迹页的检查器：分隔条能像 Git 面板那样拖动，入参/结果文本在自己的视口里滚动
/// （曾经套了一层 ScrollViewer，滚轮被外层吃掉，表现为「有滚动条但滚不动」）。
[Collection("mewui-controls")]
public sealed class TrajectoryViewTests
{
	private const long Base = 1_700_000_000_000;

	private static string Iso(long unixMs) =>
		DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime
			.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

	private static TrajectoryView View()
	{
		var command = string.Join('\n', Enumerable.Range(0, 80).Select(static i => $"echo line-{i}"));
		var entries = new List<SessionEntry>
		{
			new SessionMessageEntry
			{
				Id = "user",
				Timestamp = Iso(Base),
				Message = new UserMessage { Content = MessageContent.FromText("run"), Timestamp = Base },
			},
			new SessionMessageEntry
			{
				Id = "assistant",
				ParentId = "user",
				Timestamp = Iso(Base + 100),
				Message = new AssistantMessage
				{
					Timestamp = Base + 100,
					StopReason = StopReason.ToolUse,
					Content =
					[
						new ToolCall
						{
							Id = "c1",
							Name = "bash",
							Arguments = new JsonObject { ["command"] = command },
						},
					],
				},
			},
			new SessionMessageEntry
			{
				Id = "result",
				ParentId = "assistant",
				Timestamp = Iso(Base + 400),
				Message = new ToolResultMessage
				{
					ToolCallId = "c1",
					ToolName = "bash",
					Timestamp = Base + 400,
					Content = [TextContent.Of("ok")],
				},
			},
		};

		return new TrajectoryView(() => new TrajectorySource(entries, [], false));
	}

	[Fact]
	public void InspectorKeepsGrowingWhileTheLiveRowStaysUnderTheSummaryBucket()
	{
		// 摘要签名按 64 字符分桶；检查器不能跟着停住，否则选中流式回复后正文再也不长。
		var body = new StreamingBuffer();
		body.Append("first");
		var timestamp = Base + 100;
		var live = Live(body, timestamp);
		var entries = new List<SessionEntry>
		{
			new SessionMessageEntry
			{
				Id = "user",
				Timestamp = Iso(Base),
				Message = new UserMessage { Content = MessageContent.FromText("run"), Timestamp = Base },
			},
		};
		var source = new TrajectorySource(entries, [live], true);
		using var view = new TrajectoryView(() => source);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		view.SelectForSmoke($"live:{timestamp}:assistant");
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("first", StringComparison.Ordinal));
		Assert.DoesNotContain(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("second", StringComparison.Ordinal));

		// 新快照仍在同一个 64 字符桶里：账本不重建，但检查器要拿到新正文。
		body.Append(" second");
		source = new TrajectorySource(entries, [Live(body, timestamp)], true);
		view.Refresh();
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("first second", StringComparison.Ordinal));
	}

	private static ChatEntry Live(StreamingBuffer body, long timestamp) => new()
	{
		Role = ChatRole.Assistant,
		Text = string.Empty,
		Timestamp = timestamp,
		IsStreaming = true,
		StreamedText = new StreamedText(body, 1),
	};

	[Fact]
	public void RefreshRebindsRealizedRowsInPlaceSoAPressSurvivesTheUpdate()
	{
		// 流式每秒重建账本时不能换 ItemsSource：RecycleAll 会在按下到松开之间摘掉行容器，
		// 鼠标捕获随之丢失，点击被吞，检查器永远选不中记录。
		var body = new StreamingBuffer();
		body.Append("first");
		var timestamp = Base + 100;
		var entries = new List<SessionEntry>
		{
			new SessionMessageEntry
			{
				Id = "user",
				Timestamp = Iso(Base),
				Message = new UserMessage { Content = MessageContent.FromText("run"), Timestamp = Base },
			},
		};
		var source = new TrajectorySource(entries, [Live(body, timestamp)], true);
		using var view = new TrajectoryView(() => source);
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		var ledger = Find<ItemsControl>(view.View).First();
		var rowsBefore = Find<Button>(ledger).ToList();
		Assert.NotEmpty(rowsBefore);
		Assert.Contains(rowsBefore, row => Find<TextBlock>(row).Any(text => text.Text.Contains("first", StringComparison.Ordinal)));

		// 跨过摘要签名的 64 字符分桶，触发一次完整重建。
		body.Append(new string('x', 70));
		source = new TrajectorySource(entries, [Live(body, timestamp)], true);
		view.Refresh();
		// 重建发生在布局前：已显示的行必须还在账本的树里，被回收摘掉就会丢掉鼠标捕获。
		var attached = Find<Button>(ledger).ToList();
		Assert.Contains(rowsBefore[0], attached);
		Assert.All(rowsBefore, row => Assert.Contains(row, attached));
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		var rowsAfter = Find<Button>(ledger).ToList();
		Assert.All(rowsBefore, row => Assert.Contains(row, rowsAfter));
		var liveRow = rowsAfter.First(row => Find<TextBlock>(row).Any(text => text.Text.Contains("first", StringComparison.Ordinal)));
		typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(liveRow, null);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<MultiLineTextBox>(view.View), box => box.Text.Contains("first", StringComparison.Ordinal));
	}

	[Fact]
	public void EmptySourceShowsACenteredHintInsteadOfEmptyLanes()
	{
		using var view = new TrajectoryView(() => new TrajectorySource([], [], false));
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryEmptyTitle);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryEmptyHint);
		Assert.False(view.InspectorHostForTests.IsVisible);
		Assert.DoesNotContain(Find<PaneSash>(view.View), sash => sash.IsVisible);
	}

	[Fact]
	public void InspectorSashResizesTheInspectorAndClampsTheHeight()
	{
		using var view = View();
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		var sash = Assert.Single(Find<PaneSash>(view.View));
		var before = view.InspectorHostForTests.Bounds.Height;
		Assert.Equal(view.InspectorHeightForTests, before, 0.5);
		Assert.True(sash.Bounds.Y < view.InspectorHostForTests.Bounds.Y);

		// 向上拖 120 DIP：分隔条上面那一段（账本）让高，检查器长高。
		view.SetInspectorHeightForTests(before + 120);
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		Assert.Equal(before + 120, view.InspectorHeightForTests, 0.5);
		Assert.Equal(before + 120, view.InspectorHostForTests.Bounds.Height, 0.5);
		Assert.True(sash.Bounds.Y < view.InspectorHostForTests.Bounds.Y);

		// 上限：面板高度里必须给表头/泳道/账本留出空间。
		view.SetInspectorHeightForTests(99_999);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.True(view.InspectorHostForTests.Bounds.Height <= TrajectoryView.MaxInspectorHeight + 0.5);
		Assert.True(view.InspectorHostForTests.Bounds.Height <= 820 - 260 + 0.5);

		// 下限：再矮也留得住几行参数。
		view.SetInspectorHeightForTests(1);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Equal(TrajectoryView.MinInspectorHeight, view.InspectorHostForTests.Bounds.Height, 0.5);
	}

	[Fact]
	public void InspectorTextSectionScrollsWithItsOwnWheel()
	{
		using var view = View();
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		view.SelectForSmoke();
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		var input = Find<MultiLineTextBox>(view.View)
			.First(box => box.Text.Contains("line-0", StringComparison.Ordinal));
		Assert.True(input.Bounds.Height <= 200.5, $"the input section must stay bounded: {input.Bounds.Height:0}");
		Assert.Equal(0, input.ScrollOffset.Y);

		// 滚轮落在文本上时由文本控件自己消费（内层还有余量时不把事件漏给检查器）。
		var wheel = new MouseWheelEventArgs(new Point(10, 10), new Point(10, 10), new Vector(0, -1));
		RaiseWheel(input, wheel);

		Assert.True(wheel.Handled, "the text section must consume the wheel");
		Assert.True(input.ScrollOffset.Y > 0, "the text section did not scroll");
	}

	private static SessionMessageEntry Msg(string id, long at, Message message) => new()
	{
		Id = id,
		Timestamp = Iso(at),
		Message = message,
	};

	private static SessionMessageEntry UserEntry(string id, long at, string text) =>
		Msg(id, at, new UserMessage { Content = MessageContent.FromText(text), Timestamp = at });

	private static SessionMessageEntry AssistantEntry(string id, long at, string text, double? duration = 50,
		Usage? usage = null) => Msg(id, at, new AssistantMessage
		{
			Timestamp = at,
			Content = [TextContent.Of(text)],
			DurationMs = duration,
			StopReason = StopReason.Stop,
			Usage = usage ?? new Usage(),
			Provider = "test",
			Model = "model",
		});

	private static void PressKey(UIElement element, Key key, ModifierKeys modifiers = ModifierKeys.None) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [new KeyEventArgs(key, 0, modifiers)]);

	[Fact]
	public void SearchFiltersAcrossAllTurnsAndEnterSelectsTheMatch()
	{
		var entries = new List<SessionEntry>();
		for (var turn = 0; turn < 4; turn++)
		{
			var at = Base + turn * 1000;
			entries.Add(UserEntry($"user-{turn}", at, $"question-{turn}"));
			entries.Add(AssistantEntry($"assistant-{turn}", at + 100, $"answer-{turn} marker-{turn}"));
		}

		using var view = new TrajectoryView(() => new TrajectorySource(entries, [], false));
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		var ledger = () => Find<ItemsControl>(view.View).First();
		Assert.DoesNotContain(Find<TextBlock>(ledger()), text => text.Text.Contains("marker-0", StringComparison.Ordinal));

		var search = Find<TextBox>(view.View).Single();
		search.Text = "ANSWER-0 marker-0";
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryFilteredRecords(1, 8));
		Assert.Contains(Find<TextBlock>(ledger()), text => text.Text == Strings.TrajectoryTurn(1));
		Assert.Contains(Find<TextBlock>(ledger()), text => text.Text.Contains("marker-0", StringComparison.Ordinal));

		search.Text = "ANSWER-0 missing";
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryNoMatchesTitle);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryFilteredRecords(0, 8));

		// Esc 清除搜索：回到尾部窗口与原始计数，旧轮记录重新隐藏。
		PressKey(search, Key.Escape);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryRecords(8));
		Assert.DoesNotContain(Find<TextBlock>(ledger()), text => text.Text.Contains("marker-0", StringComparison.Ordinal));
		Assert.Contains(Find<TextBlock>(ledger()), text => text.Text == Strings.TrajectoryTurn(4));

		// 重新搜索并按 Enter：选中第一条命中，检查器显示正文。
		search.Text = "ANSWER-0 marker-0";
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		PressKey(search, Key.Enter);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<MultiLineTextBox>(view.View), box => box.Text.Contains("answer-0 marker-0", StringComparison.Ordinal));
	}

	[Fact]
	public void StreamingRefreshWhileSearchingReindexesOnlyTheLiveTail()
	{
		var body = new StreamingBuffer();
		body.Append("alpha");
		var timestamp = Base + 1100;
		var entries = new List<SessionEntry>
		{
			UserEntry("user-0", Base, "first"),
			AssistantEntry("assistant-0", Base + 100, "reply"),
			UserEntry("user-1", Base + 1000, "second"),
		};
		var source = new TrajectorySource(entries, [Live(body, timestamp)], true);
		using var view = new TrajectoryView(() => source);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		var search = Find<TextBox>(view.View).Single();
		search.Text = "alpha";
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Equal(1, view.MatchedRecordCountForTests);

		body.Append(new string('x', 70));
		body.Append(" beta");
		source = new TrajectorySource(entries, [Live(body, timestamp)], true);
		view.Refresh();
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		search.Text = "beta";
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Equal(1, view.MatchedRecordCountForTests);
		PressKey(search, Key.Enter);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains(" beta", StringComparison.Ordinal));
	}

	[Fact]
	public void TimeRangeDragFiltersRecordsAndWheelAndDoubleClickManageTheRange()
	{
		var entries = new List<SessionEntry>();
		for (var turn = 0; turn < 4; turn++)
		{
			var at = Base + turn * 1000;
			entries.Add(UserEntry($"user-{turn}", at, $"question {turn}"));
			entries.Add(AssistantEntry($"assistant-{turn}", at + 100, $"answer {turn}"));
		}

		using var view = new TrajectoryView(() => new TrajectorySource(entries, [], false));
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		var model = view.ModelForTests;
		var overview = Assert.Single(Find<TrajectoryOverview>(view.View));
		var width = overview.Bounds.Width;
		Assert.True(width > 100, $"overview must have a laid-out width: {width:0}");
		double X(long at) => 8 + Math.Clamp(
			(at - model.DomainStart) / (double)Math.Max(1, model.DomainEnd - model.DomainStart), 0, 1) * Math.Max(1, width - 16);

		// 拖选第一轮助手段：时间区间只落在它身上，旧轮从尾部窗口外被拉进账本。
		overview.PointerDown(X(Base + 50), 5);
		overview.PointerMove(X(Base + 400));
		overview.PointerUp(X(Base + 400));
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		var selectedRange = view.RangeForTests;
		Assert.NotNull(selectedRange);
		Assert.InRange(selectedRange.Value.Start, Base + 20, Base + 100);
		Assert.InRange(selectedRange.Value.End, Base + 340, Base + 450);
		Assert.Equal(1, view.MatchedRecordCountForTests);
		Assert.Equal(2, view.LedgerRowCountForTests);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryFilteredRecords(1, 8));
		var ledger = Find<ItemsControl>(view.View).First();
		Assert.Contains(Find<TextBlock>(ledger), text => text.Text == Strings.TrajectoryTurn(1));
		Assert.DoesNotContain(Find<TextBlock>(ledger), text => text.Text == Strings.TrajectoryTurn(2));

		// 滚轮向上放大：区间变窄且仍落在原区间内。
		overview = Assert.Single(Find<TrajectoryOverview>(view.View));
		overview.WheelAt((X(selectedRange.Value.Start) + X(selectedRange.Value.End)) / 2, 1.0);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		var zoomed = view.RangeForTests;
		Assert.NotNull(zoomed);
		Assert.True(zoomed.Value.End - zoomed.Value.Start < selectedRange.Value.End - selectedRange.Value.Start,
			"wheel up must zoom into a narrower range");
		Assert.InRange(zoomed.Value.Start, selectedRange.Value.Start - 2, selectedRange.Value.End);
		Assert.InRange(zoomed.Value.End, selectedRange.Value.Start, selectedRange.Value.End + 2);

		// 双击清除区间：账本回到默认尾部三轮。
		overview = Assert.Single(Find<TrajectoryOverview>(view.View));
		overview.DoubleClick();
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Null(view.RangeForTests);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryRecords(8));
		ledger = Find<ItemsControl>(view.View).First();
		Assert.DoesNotContain(Find<TextBlock>(ledger), text => text.Text == Strings.TrajectoryTurn(1));
		Assert.Contains(Find<TextBlock>(ledger), text => text.Text == Strings.TrajectoryTurn(2));

		// 概览刻度点击仍按松开触发选中：展开对应轮并在检查器显示输入。
		overview = Assert.Single(Find<TrajectoryOverview>(view.View));
		var secondUser = view.ModelForTests.Turns[1].Records.First(static record => record.Kind == TrajectoryKind.User);
		overview.PointerDown(X(secondUser.StartedAt), 5);
		overview.PointerUp(X(secondUser.StartedAt));
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<MultiLineTextBox>(view.View), box => box.Text.Contains("question 1", StringComparison.Ordinal));
	}

	[Fact]
	public void IncrementalTailRefreshReachesNewTurnsAndOverviewTicksWithoutFullModelRebuild()
	{
		var entries = new List<SessionEntry>();
		for (var turn = 0; turn < 2; turn++)
		{
			var at = Base + turn * 1000;
			entries.Add(UserEntry($"user-{turn}", at, $"question {turn}"));
			entries.Add(AssistantEntry($"assistant-{turn}", at + 100, $"answer {turn}"));
		}

		var source = new TrajectorySource(entries, [], false);
		using var view = new TrajectoryView(() => source);
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		var before = view.ModelForTests;
		Assert.Equal(4, before.RecordCount);

		entries = [.. entries,
			UserEntry("user-2", Base + 2000, "question 2"),
			AssistantEntry("assistant-2", Base + 2100, "answer 2")];
		source = new TrajectorySource(entries, [], false);
		view.Refresh();
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		var after = view.ModelForTests;
		Assert.Equal(6, after.RecordCount);
		Assert.Equal(1, after.FirstChangedTurn);
		Assert.Same(before.Turns[0], after.Turns[0]);
		Assert.Same(before.Turns[0].Records[0], after.Turns[0].Records[0]);

		var overview = Assert.Single(Find<TrajectoryOverview>(view.View));
		var width = overview.Bounds.Width;
		Assert.True(width > 100, $"overview must be laid out: {width:0}");
		double X(long at) => 8 + Math.Clamp(
			(at - after.DomainStart) / (double)Math.Max(1, after.DomainEnd - after.DomainStart), 0, 1) * Math.Max(1, width - 16);
		var assistant = after.Turns[2].Records.First(static record => record.Kind == TrajectoryKind.Assistant);
		overview.PointerDown(X(assistant.StartedAt), 22);
		overview.PointerUp(X(assistant.StartedAt));
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("answer 2", StringComparison.Ordinal));
	}

	[Fact]
	public void InspectorShowsStructuredToolArgumentsAndPatch()
	{
		var arguments = new JsonObject
		{
			["path"] = "src/App.cs",
			["edits"] = new JsonArray(new JsonObject { ["oldText"] = "old", ["newText"] = "new" }),
		};
		var entries = new List<SessionEntry>
		{
			UserEntry("user", Base, "run"),
			Msg("assistant", Base + 100, new AssistantMessage
			{
				Timestamp = Base + 100,
				StopReason = StopReason.ToolUse,
				DurationMs = 2000,
				Usage = new Usage { Input = 100, Output = 50 },
				Provider = "test",
				Model = "model",
				Content =
				[
					TextContent.Of("editing"),
					new ToolCall { Id = "c1", Name = "edit", Arguments = arguments },
				],
			}),
			Msg("result", Base + 500, new ToolResultMessage
			{
				ToolCallId = "c1",
				ToolName = "edit",
				Timestamp = Base + 500,
				Content = [TextContent.Of("ok")],
				Details = new JsonObject { ["patch"] = JsonValue.Create("--- a/src/App.cs\n+++ b/src/App.cs\n@@ -1 +1 @@\n-old\n+new\n") },
			}),
		};

		using var view = new TrajectoryView(() => new TrajectorySource(entries, [], false));
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		view.SelectForSmoke("tool:assistant:c1:0");
		ConversationPerformanceTests.Layout(view.View, 420, 820);

		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.ToolFieldPath);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == "src/App.cs");
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.ToolFieldEdits);
		Assert.Contains(Find<MultiLineTextBox>(view.View), box => box.Text.Contains("+new", StringComparison.Ordinal));
		Assert.Contains(Find<MultiLineTextBox>(view.View), box => box.Text.Contains("ok", StringComparison.Ordinal));
		Assert.DoesNotContain(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("\"edits\"", StringComparison.Ordinal));

		view.SelectForSmoke("assistant:assistant");
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryFieldThroughput);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == "25.0 tok/s");
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryFieldEndTime);
	}

	[Fact]
	public void InspectorShowsPromptSnapshotsAndCompactionDetails()
	{
		var entries = new List<SessionEntry>
		{
			Msg("sys-initial", Base - 2000, new SystemMessage
			{
				Timestamp = Base - 2000,
				Sections = new Dictionary<string, string?> { ["preamble"] = "initial prompt body" },
				ToolsAdded = [new Tool { Name = "bash" }, new Tool { Name = "read" }],
			}),
			UserEntry("user-1", Base, "first"),
			AssistantEntry("assistant-1", Base + 100, "reply"),
			Msg("sys-update", Base + 200, new SystemMessage
			{
				Timestamp = Base + 200,
				Sections = new Dictionary<string, string?> { ["preamble"] = null, ["rules"] = "rule text", ["extra"] = "extra" },
				ToolsAdded = [new Tool { Name = "write" }],
			}),
			UserEntry("user-2", Base + 300, "second"),
			new CompactionEntry
			{
				Id = "compact",
				Timestamp = Iso(Base + 400),
				Summary = "压缩摘要正文",
				FirstKeptEntryId = "user-2",
				TokensBefore = 777,
				FromHook = true,
				SystemMessage = new SystemMessage
				{
					Timestamp = Base + 400,
					Content = MessageContent.FromText("checkpoint prompt"),
					Sections = new Dictionary<string, string?> { ["preamble"] = "reset" },
					ToolsAdded = [new Tool { Name = "read" }],
				},
			},
		};

		using var view = new TrajectoryView(() => new TrajectorySource(entries, [], false));
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		view.SelectForSmoke("process:sys-initial");
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryKindSystemPromptInitial);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryFieldTools);
		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("initial prompt body", StringComparison.Ordinal));
		Assert.Contains(Find<MultiLineTextBox>(view.View), box => box.Text.Contains("bash, read", StringComparison.Ordinal));

		view.SelectForSmoke("process:sys-update");
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryKindSystemPromptUpdate);
		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("章节 +rules, extra -preamble", StringComparison.Ordinal));
		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("rule text", StringComparison.Ordinal));

		view.SelectForSmoke("process:compact");
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryFieldRelatedCompaction);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == "user-2");
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryFieldHook);
		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("压缩摘要正文", StringComparison.Ordinal));

		view.SelectForSmoke("process:compact:snapshot");
		ConversationPerformanceTests.Layout(view.View, 420, 820);
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.TrajectoryKindSystemPromptSnapshot);
		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("checkpoint prompt", StringComparison.Ordinal));
		Assert.Contains(Find<MultiLineTextBox>(view.View),
			box => box.Text.Contains("reset", StringComparison.Ordinal));
	}

	private static void RaiseWheel(Element target, MouseWheelEventArgs args) =>
		typeof(UIElement).GetMethod("OnMouseWheel", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(target, [args]);
}
