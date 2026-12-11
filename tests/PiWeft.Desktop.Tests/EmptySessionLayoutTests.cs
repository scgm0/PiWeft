using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class EmptySessionLayoutTests
{
	private const double Width = 960;
	private const double Height = 720;

	[Fact]
	public void EmptySessionCentersTheComposerUnderThePrompt()
	{
		using var session = ConversationPerformanceTests.CreateSession(0);
		using var tab = new SessionTab(session, [session.Model], "empty");
		ConversationPerformanceTests.Layout(tab.View, Width, Height);

		var composer = Composer(tab);
		var column = Column(composer);
		var prompt = Find<TextBlock>(tab.View).Single(text => text.Text == Strings.WelcomeTitle);

		// 提示文本在输入框上方，两者同属居中的那一列。
		Assert.True(prompt.Bounds.Bottom <= composer.Bounds.Y);
		Assert.True(column.Bounds.Y <= prompt.Bounds.Y);
		Assert.InRange(column.Bounds.Y, (Height - column.Bounds.Height) / 2 - 1, (Height - column.Bounds.Height) / 2 + 1);
	}

	[Fact]
	public void SessionWithHistoryDocksTheComposerToTheBottom()
	{
		using var session = ConversationPerformanceTests.CreateSession(1);
		using var tab = new SessionTab(session, [session.Model], "history");
		ConversationPerformanceTests.Layout(tab.View, Width, Height);

		Assert.True(Composer(tab).Bounds.Y > Height * 0.7);
	}

	[Fact]
	public void ScrollToLatestIsAFloatingBottomCenterButton()
	{
		using var session = ConversationPerformanceTests.CreateSession(20);
		using var tab = new SessionTab(session, [session.Model], "history");
		ConversationPerformanceTests.Layout(tab.View, Width, Height);

		var button = Find<Button>(tab.View).Single(candidate => HoverHints.Text(candidate) == Strings.ScrollToLatest);
		// 圆钮与投影合成一个整体：ShadowDecorator 画阴影并排布这个唯一子级，不再分两块独立录制。
		var floating = Assert.IsAssignableFrom<ShadowDecorator>(button.Parent);
		// 宿主每轮 arrange 都按正文区的实时 Bounds 摆位，位置不靠外部同步。
		// 子级必须由 Panel 摆放：非 Panel 的宿主手工从绝对矩形挂子级时，保留合成会按面板槽位裁掉子级，
		// 圆钮就只剩下半个（实测稳定复现「半圆」）。
		var host = Assert.IsAssignableFrom<Panel>(floating.Parent);

		Assert.Equal(36, button.Width, 1);
		Assert.Equal(36, button.Height, 1);
		Assert.True(button.IsVisible);
		Assert.Equal(0, floating.Opacity);
		Assert.False(button.IsHitTestVisible);

		var area = host.Bounds;
		Assert.True(area.Width > 0 && area.Height > 0);
		Assert.Equal(area.X + area.Width / 2, button.Bounds.X + button.Bounds.Width / 2, 1);
		Assert.Equal(area.Bottom + FloatingOverlap, button.Bounds.Bottom, 1);

		// 隐藏期间也必须参与布局；重新出现并换过尺寸后，图标中心仍与 36 DIP 圆钮中心重合，
		// 且圆钮跟着正文区一起移动（旧实现要等一次 SizeChanged 同步 margin 才对）。
		floating.Opacity = 1;
		ConversationPerformanceTests.Layout(tab.View, Width - 260, Height);
		ConversationPerformanceTests.Layout(tab.View, Width - 260, Height - 120);
		ConversationPerformanceTests.Layout(tab.View, Width, Height);
		var icon = Find<Image>(button).Single();
		Assert.Equal(button.Bounds.X + button.Bounds.Width / 2, icon.Bounds.X + icon.Bounds.Width / 2, 1);
		Assert.Equal(button.Bounds.Y + button.Bounds.Height / 2, icon.Bounds.Y + icon.Bounds.Height / 2, 1);

		area = host.Bounds;
		Assert.Equal(area.X + area.Width / 2, button.Bounds.X + button.Bounds.Width / 2, 1);
		Assert.Equal(area.Bottom + FloatingOverlap, button.Bounds.Bottom, 1);

		// 命中：只有圆钮吃事件，浮层其余区域照常落到正文。
		floating.Opacity = 1;
		button.IsHitTestVisible = true;
		ConversationPerformanceTests.Layout(tab.View, Width, Height);
		var center = new Point(button.Bounds.X + button.Bounds.Width / 2, button.Bounds.Y + button.Bounds.Height / 2);
		Assert.NotNull(host.HitTest(center));
		Assert.Null(host.HitTest(new Point(area.X + 10, center.Y)));

		floating.Opacity = 0;
		button.IsHitTestVisible = false;
		ConversationPerformanceTests.Layout(tab.View, Width, Height);
		Assert.Null(host.HitTest(center));
	}

	private const double FloatingOverlap = 3;

	[Fact]
	public void NarrowComposerKeepsTheModeChipAndTheModelButtonApart()
	{
		using var session = ConversationPerformanceTests.CreateSession(0);
		using var tab = new SessionTab(session, [session.Model], "narrow");
		tab.SelectModeForTests(ComposerMode.Plan);
		ConversationPerformanceTests.Layout(tab.View, 800, 720);

		var chip = tab.ModeChipForTests;
		var model = tab.ModelButtonForTests;
		Assert.True(chip.IsVisible);
		Assert.True(model.IsVisible);

		// 窄窗口下控件可以换行，但不能互相压住点击区域。
		var overlap = chip.Bounds.Right > model.Bounds.Left &&
			chip.Bounds.Left < model.Bounds.Right &&
			chip.Bounds.Bottom > model.Bounds.Top &&
			chip.Bounds.Top < model.Bounds.Bottom;
		Assert.False(overlap);
	}

	[Fact]
	public void NarrowComposerTrimsTheModelInsteadOfOverlappingTheSendButton()
	{
		using var session = ConversationPerformanceTests.CreateSession(0);
		using var tab = new SessionTab(session, [session.Model], "narrow");
		ConversationPerformanceTests.Layout(tab.View, 480, 720);

		var model = tab.ModelButtonForTests;
		var send = tab.SendButtonForTests;
		Assert.True(send.Bounds.Width > 0);
		// 模型铭牌只许省略，不许盖到发送键上；两条边界可以相接但不能交叉。
		Assert.True(model.Bounds.Right <= send.Bounds.Left,
			$"model.Right={model.Bounds.Right}, send.Left={send.Bounds.Left}");
		Assert.True(send.Bounds.Right <= tab.View.Bounds.Width);
	}

	[Fact]
	public void ComposerNeverShowsTheWorkspacePath()
	{
		using var session = ConversationPerformanceTests.CreateSession(0);
		using var tab = new SessionTab(session, [session.Model], "empty");
		ConversationPerformanceTests.Layout(tab.View, Width, Height);

		Assert.DoesNotContain(Find<TextBlock>(tab.View), text => text.Text == session.Cwd);
	}

	private static MultiLineTextBox Composer(SessionTab tab) =>
		Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);

	private static StackPanel Column(Element composer)
	{
		StackPanel? column = null;
		for (var element = composer.Parent; element is not null; element = element.Parent)
		{
			if (element is StackPanel panel) column = panel;
		}

		return column ?? throw new InvalidOperationException("composer is not inside a column");
	}
}
