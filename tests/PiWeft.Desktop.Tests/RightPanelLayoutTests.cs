using Xunit;

namespace PiWeft.Desktop.Tests;

/// 右侧面板与主区并排时的宽度门槛：侧栏 + 面板 + 4 DIP 分隔条之后，
/// 主区至少还要有 MinChatWidth，否则输入区只剩几个图标。
public sealed class RightPanelLayoutTests
{
	public static TheoryData<double, double, bool> Cases => new()
	{
		// 900 宽 + 280 侧栏：面板只剩 616，两个最小值 760 都放不下。
		{ 900, 280, false },
		// 同一窗口收起侧栏就能放下。
		{ 900, 0, true },
		// 1124 - 280 - 4 = 840，刚好够 480 + 360。
		{ 1124, 280, true },
		// 1120 - 280 - 4 = 836，差 4 DIP 也不开，避免把面板压到最小宽度以下。
		{ 1120, 280, false },
		// 客户端宽度尚未测量或窗口最小化时为 0，不当作“能放下”。
		{ 0, 0, false },
	};

	[Theory]
	[MemberData(nameof(Cases))]
	public void RightPanelNeedsRoomForChatAndPanel(double clientWidth, double sidebarWidth, bool expected) =>
		Assert.Equal(expected, MainWindow.FitsRightPanel(clientWidth, sidebarWidth));
}
