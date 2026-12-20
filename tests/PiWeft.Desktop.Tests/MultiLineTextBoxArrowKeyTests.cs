using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

/// 多行输入框沿用控件自身的方向键行为：移动光标，不交给平滑滚动控制器改视口偏移。
[Collection("mewui-controls")]
public sealed class MultiLineTextBoxArrowKeyTests
{
	[Fact]
	public void StandaloneTextBoxMovesCaretWithArrowKeysInsteadOfScrolling()
	{
		var text = new MultiLineTextBox()
			.Text(string.Join("\n", Enumerable.Range(0, 200).Select(i => $"Line {i}")))
			.SmoothScrolling();
		ConversationPerformanceTests.Layout(text, 240, 120);
		using var smooth = SmoothScroll.For(text);
		text.MoveCaret(0, false);

		var down = new KeyEventArgs(Key.Down, 0);
		Press(text, down);

		Assert.True(down.Handled);
		Assert.True(text.CaretPosition > 0);
		Assert.False(smooth.IsAnimating);
		Assert.Equal(0, text.VerticalOffset);

		var up = new KeyEventArgs(Key.Up, 0);
		Press(text, up);

		Assert.True(up.Handled);
		Assert.Equal(0, text.CaretPosition);
		Assert.Equal(0, text.VerticalOffset);
	}

	[Fact]
	public void ShiftArrowKeysExtendSelectionInsteadOfScrolling()
	{
		var text = new MultiLineTextBox().Text("first\nsecond\nthird").SmoothScrolling();
		ConversationPerformanceTests.Layout(text, 240, 120);
		using var smooth = SmoothScroll.For(text);
		text.MoveCaret("first".Length, false);

		var down = new KeyEventArgs(Key.Down, 0, ModifierKeys.Shift);
		Press(text, down);

		Assert.True(down.Handled);
		Assert.True(text.SelectionLength > 0);
		Assert.True(text.CaretPosition > "first".Length);
		Assert.False(smooth.IsAnimating);
		Assert.Equal(0, text.VerticalOffset);
	}

	[Fact]
	public void SessionComposerMovesCaretOnArrowKeys()
	{
		using var session = ConversationPerformanceTests.CreateSession(0);
		using var tab = new SessionTab(session, [session.Model], "arrow-keys");
		tab.SetComposerTextForTests("first\nsecond\nthird");
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		var composer = Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);
		composer.MoveCaret(0, false);

		Press(composer, new KeyEventArgs(Key.Down, 0));

		Assert.True(composer.CaretPosition > 0);
		Assert.Equal(0, composer.SelectionLength);
		Assert.False(SmoothScroll.For(composer).IsAnimating);
		Assert.Equal(0, composer.VerticalOffset);
	}

	[Fact]
	public void WelcomeInputMovesCaretOnArrowKeys()
	{
		var surface = new WelcomeSurface();
		surface.Input.Text = "first\nsecond\nthird";
		ConversationPerformanceTests.Layout(surface.View, 960, 720);
		surface.Input.MoveCaret(0, false);

		Press(surface.Input, new KeyEventArgs(Key.Down, 0));

		Assert.True(surface.Input.CaretPosition > 0);
		Assert.Equal(0, surface.Input.SelectionLength);
		Assert.False(SmoothScroll.For(surface.Input).IsAnimating);
		Assert.Equal(0, surface.Input.VerticalOffset);
	}

	private static void Press(UIElement element, KeyEventArgs args) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [args]);
}
