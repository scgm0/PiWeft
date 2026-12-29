using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ComposerLayoutTests
{
	private static MultiLineTextBox Composer(SessionTab tab) =>
		Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);

	private static SessionTab Tab()
	{
		var session = ConversationPerformanceTests.CreateSession(0);
		return new SessionTab(session, [session.Model], "layout");
	}

	[Fact]
	public void ComposerGrowsWithMultiLineDraftAndClampsAtTheMaxHeight()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		var singleLineHeight = composer.Bounds.Height;
		Assert.InRange(singleLineHeight, AppTheme.ComposerHeight - 0.5, AppTheme.ComposerHeight + 1);

		tab.SetComposerTextForTests(string.Join("\n", Enumerable.Range(0, 5).Select(i => $"Line {i}")));
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		var fiveLinesHeight = composer.Bounds.Height;
		Assert.True(fiveLinesHeight > singleLineHeight + 20, $"five lines={fiveLinesHeight}, single={singleLineHeight}");

		tab.SetComposerTextForTests(string.Join("\n", Enumerable.Range(0, 60).Select(i => $"Line {i}")));
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		Assert.Equal(AppTheme.ComposerMaxHeight, composer.Bounds.Height, 1);

		tab.SetComposerTextForTests("short");
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		Assert.Equal(singleLineHeight, composer.Bounds.Height, 1);
	}

	[Fact]
	public void ComposerPaneFillsTheReadingWidthInsteadOfShrinkingToTheToolbar()
	{
		using var tab = Tab();
		ConversationPerformanceTests.Layout(tab.View, 1400, 800);
		var composer = Composer(tab);
		var pane = Assert.IsType<Border>(composer.Parent!.Parent!.Parent);
		// 卡片与正文阅读列同宽同中心：两边不再各多出 16 留白。
		var expected = AppTheme.MessageMaxWidth + AppTheme.Space6;
		Assert.Equal(expected, pane.Bounds.Width, 1);
		Assert.Equal((1400 - expected) / 2, pane.Bounds.X, 1);
		Assert.Equal(AppTheme.MessageMaxWidth, composer.Bounds.Width, 1);

		ConversationPerformanceTests.Layout(tab.View, 760, 800);
		Assert.Equal(760 - 32, pane.Bounds.Width, 1);
		Assert.Equal(16, pane.Bounds.X, 1);
	}

	[Fact]
	public async Task SendingByClickingTheButtonReturnsFocusToTheComposer()
	{
		using var tab = Tab();
		_ = new Window().Content(tab.View);
		var composer = Composer(tab);
		tab.SetComposerTextForTests("focus");

		ImagePreviewTests.Click(tab.SendButtonForTests);
		await tab.PendingSend;

		Assert.True(composer.IsFocused);
	}

	[Fact]
	public void NarrowLayoutLowersTheMinimumHeightButStillGrows()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		tab.SetComposerTextForTests("draft");
		ConversationPerformanceTests.Layout(tab.View, 500, 420);
		Assert.Equal(56, composer.Bounds.Height, 1);

		tab.SetComposerTextForTests(string.Join("\n", Enumerable.Range(0, 8).Select(i => $"Line {i}")));
		ConversationPerformanceTests.Layout(tab.View, 500, 420);
		Assert.True(composer.Bounds.Height > 56, $"height={composer.Bounds.Height}");
		Assert.True(composer.Bounds.Height <= AppTheme.ComposerMaxHeight + 1);
	}
}
