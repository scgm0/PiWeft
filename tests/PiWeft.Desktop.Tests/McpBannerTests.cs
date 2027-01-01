using PiWeft.Desktop;
using Xunit;

namespace PiWeft.Desktop.Tests;

/// MCP 侧栏横幅文案：有错误报第一条，全部连上写汇总，没连到服务器时返回 null（不覆盖别的提示）。
public sealed class McpBannerTests
{
	[Fact]
	public void FirstErrorWinsOverTheConnectedSummary()
	{
		Assert.Equal("MCP：ardot-remote: MCP server returned 401: {\"error\":\"missing bearer token\"}",
			MainWindow.McpBannerText(["ardot-remote: MCP server returned 401: {\"error\":\"missing bearer token\"}", "other: down"], 1, 3));
	}

	[Fact]
	public void AllConnectedServersProduceTheSummary()
	{
		Assert.Equal(Strings.McpConnected(2, 5), MainWindow.McpBannerText([], 2, 5));
	}

	[Fact]
	public void NoServersLeaveTheBannerToOtherNotices()
	{
		Assert.Null(MainWindow.McpBannerText([], 0, 0));
	}
}
