using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Markdown;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;
using Xunit.Abstractions;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ConversationPerformanceTests(ITestOutputHelper output)
{
	[Fact]
	public void LongHistoryRealizesOnlyTheViewportAndCanBrowseBothEnds()
	{
		using var session = CreateSession(1000);
		GC.Collect();
		var allocated = GC.GetAllocatedBytesForCurrentThread();
		var started = Stopwatch.StartNew();
		using var tab = new SessionTab(session, [session.Model], "history");
		Layout(tab);
		output.WriteLine($"Open 2000 rows: {started.Elapsed.TotalMilliseconds:F2} ms; allocated {GC.GetAllocatedBytesForCurrentThread() - allocated:N0} bytes; Markdown views {Find<MarkdownView>(tab.View).Count()}");
		Assert.InRange(Find<MarkdownView>(tab.View).Count(), 1, 20);
		Assert.Contains(Find<MarkdownView>(tab.View), view => view.Source.Contains("answer 999", StringComparison.Ordinal));
		var scroll = Find<ScrollViewer>(tab.View).First();
		scroll.SetScrollOffsets(0, 0);
		Layout(tab);
		Assert.Contains(Find<MultiLineTextBox>(tab.View), view => view.Text == "question 0");
		Assert.InRange(Find<MarkdownView>(tab.View).Count(), 1, 20);
	}

	[Fact]
	public void SwitchingSessionTabsLeavesOnlyOneScrollToLatestOverlay()
	{
		using var firstSession = CreateSession(0);
		using var secondSession = CreateSession(0);
		using var first = new SessionTab(firstSession, [firstSession.Model], "first");
		using var second = new SessionTab(secondSession, [secondSession.Model], "second");
		using var window = new Window();
		var tabs = new TabControl();
		tabs.AddTab(new TabItem().Header(new TextBlock().Text("first")).Content(first.View));
		tabs.AddTab(new TabItem().Header(new TextBlock().Text("second")).Content(second.View));
		window.Content = tabs;

		Assert.Equal(1, window.OverlayLayer.Count);
		tabs.SelectedIndex = 1;
		Assert.Equal(1, window.OverlayLayer.Count);
		tabs.SelectedIndex = 0;
		Assert.Equal(1, window.OverlayLayer.Count);
	}

	[Fact]
	public void ThemeRefreshKeepsMarkdownSelectionAndExpandedToolContent()
	{
		using var session = CreateSession(0);
		session.Session.AppendMessage(new UserMessage { Content = MessageContent.FromText("question") });
		session.Session.AppendMessage(new ToolResultMessage { ToolName = "read", ToolCallId = "call", Content = [new TextContent { Text = "tool output" }] });
		session.Session.AppendMessage(new AssistantMessage { Content = [new TextContent { Text = "final answer" }] });
		using var tab = new SessionTab(session, [session.Model], "history");
		Layout(tab);
		var markdown = Find<MarkdownView>(tab.View).Single();
		markdown.SelectAll();
		var selected = markdown.SelectedText;
		for (var depth = 0; depth < 2; depth++)
			foreach (var expander in Find<Expander>(tab.View).ToArray()) expander.IsExpanded = true;
		var tool = Find<Expander>(tab.View).Last();
		tool.IsExpanded = true;
		var content = tool.Content;
		tab.ApplyTheme();
		Layout(tab);
		Assert.Same(markdown, Find<MarkdownView>(tab.View).Single());
		Assert.Equal(selected, markdown.SelectedText);
		Assert.True(tool.IsExpanded);
		Assert.Same(content, tool.Content);
	}

	[Fact]
	public void RecycledToolsRestoreExpansionAndReleaseTheirPreviousContent()
	{
		var rows = Enumerable.Range(0, 200).Select(i => new ChatEntry
		{
			Role = ChatRole.Tool, ToolName = "read", Text = $"tool {i}", EntryId = $"entry-{i}",
		}).ToArray();
		using var focus = new TextFocusScrollGuard(new ScrollViewer());
		using var timeline = new ConversationTimeline(entry => new ToolMessageView(entry, focus).View);
		timeline.SetEntries(rows);
		timeline.ScrollToIndex(0);
		Layout(timeline.View);
		// 折叠标题是「状态点 + 动词短语」的组合，按标题子树里的摘要文本定位这一行。
		var first = Find<Expander>(timeline.View).Single(expander => expander.Header is { } header &&
			Find<TextBlock>(header).Any(text => text.Text == "read") && Find<TextBlock>(header).Any(text => text.Text!.EndsWith("tool 0", StringComparison.Ordinal)));
		first.IsExpanded = true;
		var original = first.Content;
		Assert.Contains(Find<MultiLineTextBox>(original!), text => text.Text == "tool 0");
		timeline.ScrollToIndex(rows.Length - 1);
		Layout(timeline.View);
		timeline.PruneRecycled(); // Drain the release normally queued on the native dispatcher.
		Assert.DoesNotContain(Find<MultiLineTextBox>(timeline.View), text => text.Text == "tool 0");
		timeline.ScrollToIndex(0);
		Layout(timeline.View);
		var restored = Find<Expander>(timeline.View).Single(expander => expander.Content is not null);
		Assert.True(restored.IsExpanded);
		Assert.NotSame(original, restored.Content);
		Assert.Contains(Find<MultiLineTextBox>(restored.Content!), text => text.Text == "tool 0");
	}

	[Fact]
	public void RemovingARowRepaintsTheViewportButStreamingUpdatesDoNot()
	{
		// 行被移除时留下一块不再属于任何场景节点的像素（见 ConversationTimeline.SetEntries 的注释）：
		// 部分重绘和滚动都不会带走它，只能整视口重画。纯追加/原位更新不该付这次重画。
		using var focus = new TextFocusScrollGuard(new ScrollViewer());
		using var timeline = new ConversationTimeline(entry => new AssistantMessageView(entry, _ => { }, focus).View);
		var history = new ChatEntry { Role = ChatRole.Assistant, Text = "previous", EntryId = "previous" };
		var answer = new ChatEntry { Role = ChatRole.Assistant, Text = "answer", EntryId = "live-assistant/1", Timestamp = 1, IsStreaming = true };
		var tool = new ChatEntry { Role = ChatRole.Tool, ToolName = "bash", Text = "output", EntryId = "tool/1", ToolCallId = "call-1" };
		timeline.SetEntries([history, answer]);
		Layout(timeline.View);
		var before = timeline.RepaintOnStructuralChangeCount;
		// 流式原位更新：行没离开，不重画。
		timeline.SetEntries([history, answer with { Text = "answer grows" }], prefixReused: true);
		Layout(timeline.View);
		Assert.Equal(before, timeline.RepaintOnStructuralChangeCount);
		// 回答行被换成工具行（同一行数但行被替换）：要重画。
		timeline.SetEntries([history, tool], prefixReused: true);
		Layout(timeline.View);
		var replaced = timeline.RepaintOnStructuralChangeCount;
		Assert.True(replaced > before);
		// 工具行被移除（行数减少）：要重画。
		timeline.SetEntries([history], prefixReused: true);
		Layout(timeline.View);
		Assert.True(timeline.RepaintOnStructuralChangeCount > replaced);
	}

	[Fact]
	public void StreamingTailKeepsTheSelectedHistoryAndTheThinkingExpander()
	{
		using var focus = new TextFocusScrollGuard(new ScrollViewer());
		using var timeline = new ConversationTimeline(entry => new AssistantMessageView(entry, _ => { }, focus).View);
		var history = new ChatEntry { Role = ChatRole.Assistant, Text = "previous answer", EntryId = "previous" };
		var streaming = new ChatEntry { Role = ChatRole.Assistant, Text = "part", Thinking = "reasoning", IsStreaming = true, Timestamp = 1 };
		timeline.SetEntries([history, streaming]);
		Layout(timeline.View);
		var markdown = Find<MarkdownView>(timeline.View).Single(view => view.Source == "previous answer");
		markdown.SelectAll();
		var thinking = Find<Expander>(timeline.View).Last();
		thinking.IsExpanded = true;
		timeline.SetEntries([history, streaming with { Text = "partial answer" }]);
		Layout(timeline.View);
		Assert.Same(markdown, Find<MarkdownView>(timeline.View).Single(view => view.Source == "previous answer"));
		Assert.Equal("previous answer", markdown.SelectedText);
		Assert.Contains(Find<MarkdownView>(timeline.View), view => view.Source == "partial answer");
		Assert.True(thinking.IsExpanded);
		timeline.SetEntries([history, streaming with { Text = "completed answer", IsStreaming = false }]);
		Layout(timeline.View);
		// 历史回复、思考正文和完成后的回复各有一个 Markdown。
		Assert.Equal(3, Find<MarkdownView>(timeline.View).Count());
		Assert.Same(thinking, Find<Expander>(timeline.View).Last());
		Assert.True(thinking.IsExpanded);
	}

	[Fact]
	public void StreamingTailUpdatesItsRowWithoutResettingTheMeasuredExtent()
	{
		using var focus = new TextFocusScrollGuard(new ScrollViewer());
		using var timeline = new ConversationTimeline(entry => entry.Role == ChatRole.Assistant
			? new AssistantMessageView(entry, _ => { }, focus).View
			: new Border().Height(100).Child(new TextBlock().Text(entry.Text)));
		using var conversation = new ConversationScroll(timeline.Scroll, _ => { }, timeline);
		var history = Enumerable.Range(0, 20)
			.Select(i => new ChatEntry { Role = ChatRole.User, Text = $"history {i}", EntryId = $"h{i}" })
			.ToList();
		var streaming = new ChatEntry { Role = ChatRole.Assistant, Text = "part", IsStreaming = true, Timestamp = 1, EntryId = "live" };
		history.Add(streaming);
		timeline.SetEntries(history);
		Layout(timeline.View, 600, 500);
		var changes = new List<ItemsChange>();
		timeline.ItemsSource.Changed += changes.Add;
		var changed = streaming with { Text = string.Join("\n\n", Enumerable.Range(0, 40).Select(i => $"paragraph {i}")) };
		history[^1] = changed;
		timeline.SetEntries(history);
		// Streaming rows update in place: no Replace, so the virtualized presenter keeps its
		// measured height instead of collapsing the extent to the generic 120 estimate.
		Assert.DoesNotContain(changes, change => change.Kind == ItemsChangeKind.Replace);
		Layout(timeline.View, 600, 500);
		Assert.Contains(Find<MarkdownView>(timeline.View), view => view.Source.Contains("paragraph 39", StringComparison.Ordinal));
		Assert.True(conversation.Following);
		var smooth = SmoothScroll.For(timeline.Scroll);
		Assert.Equal(smooth.MaxVerticalOffset, timeline.Scroll.VerticalOffset, 1);
	}

	[Fact]
	public void NarrowLayoutLeavesRoomForLatestReplyWithoutChangingTheDraft()
	{
		using var session = CreateSession(60);
		using var tab = new SessionTab(session, [session.Model], "narrow");
		var composer = Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);
		composer.Text = "draft";
		composer.Select(1, 3);
		Layout(tab.View, 500, 420);
		Assert.Equal(56, composer.Bounds.Height, 1);
		Assert.Equal("draft", composer.Text);
		Assert.Equal(3, composer.SelectionLength);
		var scroll = Find<ScrollViewer>(tab.View).First();
		Assert.True(scroll.ViewportHeight >= 100);
		Assert.Contains(Find<MarkdownView>(tab.View), view => view.Source.Contains("answer 59", StringComparison.Ordinal));
	}

	[Fact]
	public void ReplyTallerThanTheViewportStillShowsItsTail()
	{
		using var session = CreateSession(40);
		var text = string.Join("\n\n", Enumerable.Range(0, 80).Select(i => $"Long reply paragraph {i}"));
		session.Session.AppendMessage(new AssistantMessage { Content = [new TextContent { Text = text }] });
		using var tab = new SessionTab(session, [session.Model], "long reply");
		Layout(tab.View, 500, 420);
		var scroll = Find<ScrollViewer>(tab.View).First();
		var reply = Find<MarkdownView>(tab.View).Single(view => view.Source == text);
		Assert.True(reply.ActualHeight > scroll.ViewportHeight);
		Assert.True(reply.Bounds.Top < scroll.Bounds.Bottom && reply.Bounds.Bottom > scroll.Bounds.Top);
		Assert.InRange(Find<MarkdownView>(tab.View).Count(), 1, 10);
	}

	[Fact]
	public void HiddenSessionTabDefersRenderingUntilSelectedAgain()
	{
		// 后台页签不投影、不建行：事件只留 pending，切回时补一帧。
		using var session = CreateSession(0);
		using var tab = new SessionTab(session, [session.Model], "hidden");
		Layout(tab.View);
		var stateChanges = 0;
		tab.StateChanged += _ => stateChanges++;
		tab.SetActive(false);
		tab.Chat.SmokeWaitingTurn("后台消息");
		// 状态点不能等切回才更新：隐藏页签也要走一次运行边沿。
		Assert.Equal(1, stateChanges);
		Layout(tab.View);
		Assert.DoesNotContain(Find<MultiLineTextBox>(tab.View), box => box.Text == "后台消息");
		tab.SetActive(true);
		Layout(tab.View);
		Assert.Contains(Find<MultiLineTextBox>(tab.View), box => box.Text == "后台消息");
	}

	[Fact]
	public void RevealTextFiltersToTheMatchingTurn()
	{
		using var session = CreateSession(5);
		using var tab = new SessionTab(session, [session.Model], "search");
		Layout(tab);

		tab.RevealText("answer 3");
		Layout(tab);

		Assert.Contains(Find<MarkdownView>(tab.View), view => view.Source.Contains("answer 3", StringComparison.Ordinal));
		Assert.DoesNotContain(Find<MultiLineTextBox>(tab.View), box => box.Text == "question 0");
	}

	internal static void Layout(SessionTab tab) => Layout(tab.View);

	internal static void Layout(UIElement view, double width = 960, double height = 720)
	{
		for (var i = 0; i < 8; i++)
		{
			// A window normally drains descendant layout requests. Drive them explicitly in this windowless fixture.
			foreach (var element in Find<UIElement>(view).ToArray()) element.InvalidateArrange();
			view.InvalidateMeasure();
			view.Measure(new Size(width, height));
			view.Arrange(new Rect(0, 0, width, height));
		}
	}

	internal static CodingAgentSession CreateSession(int turns)
	{
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		for (var i = 0; i < turns; i++)
		{
			manager.AppendMessage(new UserMessage { Content = MessageContent.FromText($"question {i}") });
			manager.AppendMessage(new AssistantMessage { Content = [new TextContent { Text = $"answer {i}\n\n```csharp\nvar value = {i};\n```" }] });
		}
		return new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = manager.Cwd, Session = manager, Model = FakeStreams.Model(), Tools = [], Skills = [], PromptTemplates = [],
			StreamFn = static (_, _, _) => throw new InvalidOperationException(), Persist = false,
		});
	}
}
