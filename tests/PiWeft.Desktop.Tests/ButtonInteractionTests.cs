using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using System.Reflection;
using Xunit;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ButtonInteractionTests
{
	private sealed class TestButton : Button
	{
		public void RefreshState() => ResolveVisualState(snap: true);
	}

	[Theory]
	[InlineData(null)]
	[InlineData(AppStyles.PrimaryButton)]
	[InlineData(AppStyles.GhostButton)]
	[InlineData(AppStyles.SelectedButton)]
	[InlineData(AppStyles.CardButton)]
	[InlineData(AppStyles.CardMutedButton)]
	public void ButtonsUseHandCursorsOnlyWhileEnabled(string? styleName)
	{
		var button = new TestButton();
		if (styleName is not null) button.StyleName(styleName);
		var root = new Border().StyleSheet(AppStyles.Create()).Child(button);
		button.Measure(new Size(100, 40));
		Assert.Equal(CursorType.Hand, button.Cursor);
		button.IsEnabled(false);
		button.RefreshState();
		Assert.Equal(CursorType.Arrow, button.Cursor);
		button.IsEnabled(true);
		button.RefreshState();
		Assert.Equal(CursorType.Hand, button.Cursor);
		GC.KeepAlive(root);
	}

	[Fact]
	public void PrimaryButtonLabelsFollowTheColorOfTheStateTheyAreIn()
	{
		// 主按钮的标签不写死颜色，继承按钮的 Foreground：可用是反色、禁用是被压暗的次要色。
		// 写死 OnAccentText 的那一版在禁用时会把深色字压在深灰底上（设置页的「保存」、
		// 问询卡的「下一题」都栽在这条上），所以断言「跟着状态变」，不写死固定值。
		var label = new TextBlock().Text("next").FontSize(AppTheme.FontSizeCaption);
		var button = new TestButton().Content(label).StyleName(AppStyles.PrimaryButton);
		var root = new Border().StyleSheet(AppStyles.Create()).Child(button);
		button.Measure(new Size(200, 40));

		Assert.Equal(AppTheme.TextOnAccent, label.Foreground);

		button.IsEnabled(false);
		button.RefreshState();
		Assert.Equal(AppTheme.TextSubtle, label.Foreground);

		button.IsEnabled(true);
		button.RefreshState();
		Assert.Equal(AppTheme.TextOnAccent, label.Foreground);
		GC.KeepAlive(root);
	}

	[Fact]
	public void AccentSegmentKeepsAccentBackgroundAndDimsOnlyTheGlyph()
	{
		var glyph = new GlyphElement();
		var button = new TestButton().Content(new Grid().Children(glyph)).StyleName(AppStyles.AccentSegmentButton);
		var root = new Border().StyleSheet(AppStyles.Create()).Child(button);
		button.Measure(new Size(80, 40));

		Assert.Equal(AppTheme.Accent, button.Background);
		Assert.Equal(AppTheme.TextOnAccent, glyph.Foreground);

		// 禁用时底色仍与主按钮同色，只有箭头降为次要色；换回深灰会在白底主按钮旁切出异色块。
		button.IsEnabled(false);
		button.RefreshState();
		Assert.Equal(AppTheme.Accent, button.Background);
		Assert.Equal(AppTheme.TextSubtle, glyph.Foreground);
		GC.KeepAlive(root);
	}

	[Fact]
	public void SendButtonAndItsSegmentKeepTheAccentFaceWhileHovered()
	{
		// 发送键与旁边的箭、中断键拼成一块强调底：悬停时任何一段变色或变淡都会把整块断开。
		var send = new TestButton().StyleName(AppStyles.SendButton);
		var segment = new TestButton().StyleName(AppStyles.SendSegmentButton);
		var root = new Border().StyleSheet(AppStyles.Create()).Child(send);
		var segmentRoot = new Border().StyleSheet(AppStyles.Create()).Child(segment);
		send.Measure(new Size(120, 40));
		segment.Measure(new Size(28, 40));

		Hover(send);
		Hover(segment);
		Assert.Equal(AppTheme.Accent, send.Background);
		Assert.Equal(AppTheme.Accent, segment.Background);
		Assert.Equal(1.0, send.Opacity);
		Assert.Equal(1.0, segment.Opacity);
		GC.KeepAlive(root);
		GC.KeepAlive(segmentRoot);
	}

	[Fact]
	public void GhostButtonDimsItsContentInsteadOfShowingADisabledPlate()
	{
		// 运行中模型与思考档都禁用：工具条里一块灰底比待读的铭牌更抢眼，禁用只压淡内容。
		var button = new TestButton().StyleName(AppStyles.GhostButton);
		var root = new Border().StyleSheet(AppStyles.Create()).Child(button);
		button.Measure(new Size(120, 40));
		Assert.Equal(1.0, button.Opacity);

		button.IsEnabled(false);
		button.RefreshState();
		Assert.Equal(0, button.Background.A);
		Assert.Equal(0.55, button.Opacity);

		button.IsEnabled(true);
		button.RefreshState();
		Assert.Equal(1.0, button.Opacity);
		GC.KeepAlive(root);
	}

	[Theory]
	[InlineData(AppStyles.ChangedFileChip)]
	[InlineData(AppStyles.SelectedButton)]
	public void DisabledChipKeepsItsOwnFace(string styleName)
	{
		// 已配置的模型 chip 会禁用：同排 chip 里不能突然多出一块框架禁用灰，选中项也不能丢选中底。
		var button = new TestButton().StyleName(styleName);
		var root = new Border().StyleSheet(AppStyles.Create()).Child(button);
		button.Measure(new Size(120, 40));
		var normal = button.Background;

		button.IsEnabled(false);
		button.RefreshState();
		Assert.Equal(normal, button.Background);
		Assert.Equal(0.6, button.Opacity);

		button.IsEnabled(true);
		button.RefreshState();
		Assert.Equal(1.0, button.Opacity);
		GC.KeepAlive(root);
	}

	[Fact]
	public void QuietButtonKeepsItsTransparentBackgroundWhileHovered()
	{
		// 页脚入口要安静：悬停不浮出一块底色，否则鼠标扫过四个图标时整行在闪。
		var button = new TestButton().StyleName(AppStyles.QuietButton);
		var root = new Border().StyleSheet(AppStyles.Create()).Child(button);
		button.Measure(new Size(44, 40));
		var normal = button.Background;

		Hover(button);
		Assert.Equal(normal, button.Background);
		Assert.Equal(0, normal.A);
		GC.KeepAlive(root);
	}

	// MewUI 没有给外部程序集留悬停入口：用反射走窗口自己的状态链，再重算一次样式。
	private static void Hover(TestButton button)
	{
		typeof(UIElement).GetMethod("SetMouseOver", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(button, [true]);
		Assert.True(button.IsMouseOver);
		button.RefreshState();
	}

	[Fact]
	public void ExplicitCursorOverridesTheButtonStyle()
	{
		var button = new Button().Cursor(CursorType.Arrow);
		var root = new Border().StyleSheet(AppStyles.Create()).Child(button);
		button.Measure(new Size(100, 40));
		Assert.Equal(CursorType.Arrow, button.Cursor);
		GC.KeepAlive(root);
	}
}
