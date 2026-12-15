using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class RightPanelChromeTests
{
	[Fact]
	public void HeaderJoinsTitleBarDrag()
	{
		UIElement? zone = null;
		using var panel = new RightPanel(() => "/tmp", attachTitleBarDrag: element => zone = element);

		var header = Assert.IsType<Border>(zone);
		Assert.Equal(AppTheme.TitleBarHeight, header.Height);
		Assert.Contains(Find<Button>(header), static button => button.IsVisible);
	}

	[Fact]
	public void TabButtonsAreNotCaptionSurface()
	{
		using var panel = new RightPanel(() => "/tmp");
		var header = Find<Border>(panel.View).First(static border => border.Height == AppTheme.TitleBarHeight);
		var tabs = Assert.IsType<StackPanel>(header.Child);
		var button = Find<Button>(header).First();
		var label = Find<TextBlock>(button).First();

		// 页签容器本身仍是标题栏空白，按钮及其文字不能触发拖窗和双击最大化。
		Assert.True(MainWindow.IsCaptionPointerSource(header, header));
		Assert.True(MainWindow.IsCaptionPointerSource(header, tabs));
		Assert.False(MainWindow.IsCaptionPointerSource(header, button));
		Assert.False(MainWindow.IsCaptionPointerSource(header, label));
	}
}
