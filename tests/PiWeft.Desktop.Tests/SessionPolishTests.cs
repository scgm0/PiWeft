using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using PiWeft.Markdown;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class SessionPolishTests
{
	private static KeyEventArgs Press(UIElement element, Key key, ModifierKeys modifiers = ModifierKeys.None)
	{
		var args = new KeyEventArgs(key, 0, modifiers);
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [args]);
		return args;
	}

	private static void Pump(UIElement view, double width = 960, double height = 720)
	{
		view.Measure(new Size(width, height));
		view.Arrange(new Rect(0, 0, width, height));
	}

	[Fact]
	public void ProcessTypographyTracksChatFontSize()
	{
		var original = new DesktopPreference
		{
			ChatFontSize = ReadingPreferences.FontSize,
			ReadingWidth = ReadingPreferences.Width,
			ChatLineHeight = ReadingPreferences.LineHeight,
		};
		var row = new TextBlock().ProcessRowText();
		var detail = new TextBlock().ProcessDetailText();
		var body = new TextBlock().BodyText();
		try
		{
			ReadingPreferences.Apply(original with { ChatFontSize = 16 });
			Assert.Equal(14, row.FontSize);
			Assert.Equal(14, detail.FontSize);
			Assert.Equal(16, body.FontSize);

			ReadingPreferences.Apply(original with { ChatFontSize = 22 });
			Assert.Equal(20, row.FontSize);
			Assert.Equal(20, detail.FontSize);
			Assert.Equal(22, body.FontSize);
			Assert.Equal(20, AppTheme.FontSizeChatRow);
			Assert.Equal(20, AppTheme.FontSizeChatDetail);

			ReadingPreferences.Apply(original with { ChatFontSize = 14 });
			Assert.Equal(14, row.FontSize);
			Assert.Equal(14, detail.FontSize);
			Assert.Equal(14, body.FontSize);
		}
		finally
		{
			ReadingPreferences.Apply(original);
		}
	}

	[Fact]
	public void ExpandedThinkingUsesUnifiedProcessFontAndFollowsPreference()
	{
		var original = new DesktopPreference
		{
			ChatFontSize = ReadingPreferences.FontSize,
			ReadingWidth = ReadingPreferences.Width,
			ChatLineHeight = ReadingPreferences.LineHeight,
		};
		var baseline = original with { ChatFontSize = 16 };
		using var guard = new TextFocusScrollGuard(new ScrollViewer());
		var entry = new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = string.Empty,
			Thinking = "思考正文",
			EntryId = "entry/1",
			Timestamp = 1,
		};
		var view = new AssistantMessageView(entry, _ => { }, guard);
		try
		{
			ReadingPreferences.Apply(baseline);
			view.View.Measure(new Size(560, 240));
			view.View.Arrange(new Rect(0, 0, 560, 240));
			Find<Expander>(view.View).Single().IsExpanded = true;
			var markdown = Find<MarkdownView>(view.View).Single();
			Assert.Equal(14, markdown.FontSize);

			ReadingPreferences.Apply(baseline with { ChatFontSize = 22 });
			Assert.Equal(20, markdown.FontSize);
		}
		finally
		{
			UiLifetime.Release(view.View);
			ReadingPreferences.Apply(original);
		}
	}

	[Fact]
	public void IconButtonNamesFollowHoverHintsUnlessExplicitlySet()
	{
		var button = AppIcons.Button("copy", Strings.CopyMessage, static () => { });
		Assert.Equal(Strings.CopyMessage, AutomationProperties.GetName(button));

		HoverHints.Set(button, Strings.CopyCodeTooltip);
		Assert.Equal(Strings.CopyCodeTooltip, AutomationProperties.GetName(button));

		AutomationProperties.SetName(button, "explicit name");
		HoverHints.Set(button, "next hint");
		Assert.Equal("explicit name", AutomationProperties.GetName(button));
	}

	[Fact]
	public void CopyFeedbackFlipsToCopiedThenRestoresAndReportsFailures()
	{
		var previous = CopyFeedback.CopyOverrideForTest;
		Toasts.ClearRecent();
		try
		{
			CopyFeedback.CopyOverrideForTest = static text => text != "missing";
			var button = CopyFeedback.Button("copy tip", () => CopyFeedback.TryCopy("payload"));
			ImagePreviewTests.Click(button);
			Assert.True(CopyFeedback.ShowsCopied(button));
			Assert.Equal(Strings.Copied, AutomationProperties.GetName(button));

			CopyFeedback.ResetForTest(button);
			Assert.False(CopyFeedback.ShowsCopied(button));
			Assert.Equal("copy tip", AutomationProperties.GetName(button));

			var textButton = CopyFeedback.TextButton("Copy page", () => CopyFeedback.TryCopy("page"));
			ImagePreviewTests.Click(textButton);
			Assert.True(CopyFeedback.ShowsCopied(textButton));
			CopyFeedback.ResetForTest(textButton);

			var failed = CopyFeedback.Button("fail tip", () => CopyFeedback.TryCopy("missing"));
			ImagePreviewTests.Click(failed);
			Assert.False(CopyFeedback.ShowsCopied(failed));
			Assert.Contains(Toasts.Recent, item =>
				item.Message == Strings.ClipboardUnavailable && item.Kind == ToastKind.Error);

			Toasts.ClearRecent();
			var noop = CopyFeedback.Button("noop tip", static () => null);
			ImagePreviewTests.Click(noop);
			Assert.False(CopyFeedback.ShowsCopied(noop));
			Assert.Empty(Toasts.Recent);
		}
		finally
		{
			CopyFeedback.CopyOverrideForTest = previous;
			Toasts.ClearRecent();
		}
	}

	[Fact]
	public void ComposerHistoryMergesRuntimeAndSessionPromptsWithDeduplication()
	{
		using var session = ConversationPerformanceTests.CreateSession(3);
		using var tab = new SessionTab(session, [session.Model], "history");
		tab.RememberSentPromptForTests("!skip-command");
		tab.RememberSentPromptForTests("runtime newer");
		tab.RememberSentPromptForTests("question 2");

		Assert.Equal(["question 2", "runtime newer", "question 1", "question 0"], tab.ComposerHistoryForTests());
	}

	[Fact]
	public void ComposerHistoryCapsAtFiftyNewestPrompts()
	{
		using var session = ConversationPerformanceTests.CreateSession(0);
		using var tab = new SessionTab(session, [session.Model], "history-limit");
		for (int index = 0; index < 60; index++)
		{
			tab.RememberSentPromptForTests($"prompt {index}");
		}

		var history = tab.ComposerHistoryForTests();
		Assert.Equal(50, history.Count);
		Assert.Equal("prompt 59", history[0]);
		Assert.Equal("prompt 10", history[^1]);
	}

	[Fact]
	public void ComposerHistoryStepsThroughPromptsAndRestoresDraftOnDownAndEscape()
	{
		using var session = ConversationPerformanceTests.CreateSession(3);
		using var tab = new SessionTab(session, [session.Model], "history-keys");
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		var composer = Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);
		composer.Text = "draft";
		composer.MoveCaret(5, false);

		Assert.True(Press(composer, Key.Up).Handled);
		Assert.Equal("question 2", composer.Text);
		Assert.Equal(composer.Text.Length, composer.CaretPosition);

		Press(composer, Key.Up);
		Assert.Equal("question 1", composer.Text);
		Press(composer, Key.Down);
		Assert.Equal("question 2", composer.Text);
		Press(composer, Key.Down);
		Assert.Equal("draft", composer.Text);
		Assert.Equal(5, composer.CaretPosition);
		Assert.Equal(-1, tab.ComposerHistoryIndexForTests);

		Press(composer, Key.Up);
		Assert.Equal("question 2", composer.Text);
		Press(composer, Key.Escape);
		Assert.Equal("draft", composer.Text);
		Assert.Equal(5, composer.CaretPosition);
		Assert.Equal(-1, tab.ComposerHistoryIndexForTests);
	}

	[Fact]
	public void ComposerHistoryIgnoresSelectionModifiersAndOnlyUsesVisualEdges()
	{
		var single = new MultiLineTextBox().Text("first\nsecond");
		ConversationPerformanceTests.Layout(single, 240, 120);
		single.MoveCaret(0, false);
		Assert.True(ComposerHistory.IsCaretOnVisualEdge(single, top: true));
		Assert.False(ComposerHistory.IsCaretOnVisualEdge(single, top: false));
		single.MoveCaret("first\n".Length, false);
		Assert.False(ComposerHistory.IsCaretOnVisualEdge(single, top: true));
		Assert.True(ComposerHistory.IsCaretOnVisualEdge(single, top: false));

		var wrapped = new MultiLineTextBox().Wrap(true).Text(new string('a', 300));
		ConversationPerformanceTests.Layout(wrapped, 80, 200);
		wrapped.MoveCaret(3, false);
		Assert.True(ComposerHistory.IsCaretOnVisualEdge(wrapped, top: true));
		Assert.False(ComposerHistory.IsCaretOnVisualEdge(wrapped, top: false));
		wrapped.MoveCaret(290, false);
		Assert.False(ComposerHistory.IsCaretOnVisualEdge(wrapped, top: true));
		Assert.True(ComposerHistory.IsCaretOnVisualEdge(wrapped, top: false));

		using var session = ConversationPerformanceTests.CreateSession(3);
		using var tab = new SessionTab(session, [session.Model], "history-ignore");
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		var composer = Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);

		composer.Text = "draft";
		composer.Select(0, 2);
		Press(composer, Key.Up);
		Assert.Equal("draft", composer.Text);
		Assert.Equal(-1, tab.ComposerHistoryIndexForTests);

		composer.Select(5, 0);
		Press(composer, Key.Up, ModifierKeys.Control);
		Assert.Equal("draft", composer.Text);
		Assert.Equal(-1, tab.ComposerHistoryIndexForTests);
	}

	[Fact]
	public void InSessionFilterMatchesToolArgumentsPatchLabelAndChangedFiles()
	{
		Assert.True(SessionTab.Matches(new ChatEntry
		{
			Role = ChatRole.Tool,
			Text = string.Empty,
			ToolArguments = """{"command":"git status"}""",
		}, "git status"));
		Assert.True(SessionTab.Matches(new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = string.Empty,
			Label = "scout report",
		}, "scout"));
		Assert.True(SessionTab.Matches(new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = string.Empty,
			Patch = "diff --git a/a.txt b/a.txt",
		}, "a/a.txt"));
		Assert.True(SessionTab.Matches(new ChatEntry
		{
			Role = ChatRole.Assistant,
			Text = string.Empty,
			ChangedFiles = [new ChatFileChange("src/demo.cs", 1, 2, 1, "+ changed")],
		}, "demo.cs"));
	}

	[Fact]
	public void ComposerHistoryInvalidatesCacheWhenPromptRemembered()
	{
		using var session = ConversationPerformanceTests.CreateSession(1);
		using var tab = new SessionTab(session, [session.Model], "history-cache");
		Assert.Equal(["question 0"], tab.ComposerHistoryForTests());
		tab.RememberSentPromptForTests("new prompt");
		Assert.Equal(["new prompt", "question 0"], tab.ComposerHistoryForTests());
	}

	[Fact]
	public void ComposerHistoryRecallKeepsUndoHistory()
	{
		using var session = ConversationPerformanceTests.CreateSession(1);
		using var tab = new SessionTab(session, [session.Model], "history-undo");
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		var composer = Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);
		composer.Text = "draft";
		composer.MoveCaret(5, false);
		Press(composer, Key.Up);
		Assert.Equal("question 0", composer.Text);
		Press(composer, Key.Escape);
		Assert.Equal("draft", composer.Text);
		composer.Undo();
		Assert.Equal("question 0", composer.Text);
		composer.Undo();
		Assert.Equal("draft", composer.Text);
	}

	[Fact]
	public void SearchActivityGlyphUsesAFixedSlotWhileLoading()
	{
		var glyph = new SearchActivityGlyph();
		glyph.SetLoading(true);
		Assert.True(glyph.Loading);
		Assert.Equal(1, glyph.Progress);
		glyph.SetLoading(false);
		Assert.False(glyph.Loading);
		Assert.Equal(0, glyph.Progress);
	}

	[Fact]
	public async Task SessionSearchPaletteShowsActivityWhileTheFullListIsLoading()
	{
		var owner = new Border();
		using var window = new Window().Content(owner);
		var pending = new TaskCompletionSource<IReadOnlyList<SessionListItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
		var palette = new SessionSearchPalette(() => [], static _ => { }, null, () => pending.Task);

		palette.Show(owner);
		Assert.True(palette.ActivityLoading);
		palette.Hide();
		Assert.False(palette.ActivityLoading);

		pending.SetResult([]);
		await Task.Delay(50);
	}
}
