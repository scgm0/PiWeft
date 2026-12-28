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

	[Fact]
	public void ClosingPanelReleasesCurrentViewAndKeepsSection()
	{
		var dir = Directory.CreateTempSubdirectory("piweft-panel-").FullName;
		try
		{
			using var panel = new RightPanel(() => dir);
			panel.Show(RightPanelSection.Trajectory);
			Assert.True(panel.HasCurrentView);
			panel.Close();
			Assert.False(panel.IsOpen);
			Assert.False(panel.HasCurrentView);
			Assert.Equal(RightPanelSection.Trajectory, panel.Section);
			panel.Show(panel.Section);
			Assert.True(panel.IsOpen);
			Assert.True(panel.HasCurrentView);
			Assert.Equal(RightPanelSection.Trajectory, panel.Section);
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public void ReleasingCurrentViewKeepsPanelStateAndRecreatesOnRestore()
	{
		var dir = Directory.CreateTempSubdirectory("piweft-panel-").FullName;
		try
		{
			using var panel = new RightPanel(() => dir);
			panel.Show(RightPanelSection.Files);
			Assert.True(panel.IsOpen);
			Assert.True(panel.HasCurrentView);
			panel.ReleaseInactiveViews();
			Assert.True(panel.HasCurrentView);
			panel.ReleaseInactiveViews(includeCurrent: true);
			Assert.False(panel.HasCurrentView);
			Assert.True(panel.IsOpen);
			Assert.Equal(RightPanelSection.Files, panel.Section);
			panel.RestoreOpenView();
			Assert.True(panel.HasCurrentView);
			Assert.True(panel.IsOpen);
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}
}
