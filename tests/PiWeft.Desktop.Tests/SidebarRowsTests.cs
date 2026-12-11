using Aprillz.MewUI.Controls;
using PiWeft.Desktop;
using Xunit;

namespace PiWeft.Desktop.Tests;

/// 侧栏行的展示数据与模板：标题、右侧单列、悬停让位与置顶标记。
[Collection("mewui-controls")]
public sealed class SidebarRowsTests
{
	[Fact]
	public void SessionRowKeepsTheTitleCleanAndShowsStatusInTheMetaColumn()
	{
		var view = NewView();
		view.Bind(Session("长标题会话", status: "运行中", role: AppStyles.RoleInfo, time: "3 分钟", pinned: true));

		Assert.Equal("长标题会话", view.TitleText);
		Assert.Equal("运行中", view.MetaText);
		Assert.True(view.MetaVisible);
		Assert.True(view.DotVisible);
		Assert.True(view.PinVisible);
		Assert.False(view.FolderVisible);
		Assert.False(view.MoreVisible);
	}

	[Fact]
	public void StatusTakesTheColumnAndTimeIsTheFallback()
	{
		var view = NewView();
		view.Bind(Session("有状态", status: "待答", role: AppStyles.RoleWarning, time: "5 分钟"));
		Assert.Equal("待答", view.MetaText);

		view.Bind(Session("没状态", status: string.Empty, role: null, time: "5 分钟"));
		Assert.Equal("5 分钟", view.MetaText);
		Assert.False(view.DotVisible);
	}

	[Fact]
	public void HoverReplacesTheMetaColumnWithTheMoreButton()
	{
		var view = NewView();
		view.Bind(Session("会话", status: "运行中", role: AppStyles.RoleInfo, time: "刚刚"));

		view.ApplyHover(true);
		Assert.True(view.MoreVisible);
		Assert.False(view.MetaVisible);

		view.ApplyHover(false);
		Assert.False(view.MoreVisible);
		Assert.True(view.MetaVisible);
	}

	[Fact]
	public void ProjectRowShowsFolderPinAndCounts()
	{
		var view = NewView();
		view.Bind(new SidebarProjectRow("/work/piweft", "piweft", Count: 4, Writers: 2,
			StatusRole: AppStyles.RoleWarning, Pinned: true));

		Assert.Equal("piweft", view.TitleText);
		Assert.Equal("4 · 2 在写", view.MetaText);
		Assert.True(view.FolderVisible);
		Assert.True(view.PinVisible);
		Assert.True(view.DotVisible);
		Assert.False(view.MoreVisible);
	}

	[Fact]
	public void ProjectRowWithoutWritersShowsOnlyTheCount()
	{
		var view = NewView();
		view.Bind(new SidebarProjectRow("/work/piweft", "piweft", Count: 3, Writers: 0, StatusRole: null, Pinned: false));

		Assert.Equal("3", view.MetaText);
		Assert.False(view.PinVisible);
		Assert.False(view.DotVisible);
	}

	[Fact]
	public void RelativeTimeStaysCompactForTheMetaColumn()
	{
		var now = DateTimeOffset.UtcNow;

		Assert.Equal(Strings.TimeJustNow, MainWindow.TimeAgoShort(now));
		Assert.Equal(Strings.SidebarTimeMinutes(5), MainWindow.TimeAgoShort(now.AddMinutes(-5)));
		Assert.Equal(Strings.SidebarTimeHours(2), MainWindow.TimeAgoShort(now.AddHours(-2)));
		Assert.Equal(Strings.SidebarTimeDays(3), MainWindow.TimeAgoShort(now.AddDays(-3)));
		// 30 天以上折成月数：右侧单列放不下日期。
		Assert.Equal(Strings.SidebarTimeMonths(2), MainWindow.TimeAgoShort(now.AddDays(-61)));
	}

	[Fact]
	public void SessionTooltipCarriesStatusTimeAndChildCounts()
	{
		var row = Session("父会话", status: "运行中", role: AppStyles.RoleInfo, time: "2 分钟", childCounts: "2 子代理");

		Assert.Contains("父会话", row.Tooltip, StringComparison.Ordinal);
		Assert.Contains("运行中", row.Tooltip, StringComparison.Ordinal);
		Assert.Contains("2 子代理", row.Tooltip, StringComparison.Ordinal);
		Assert.Contains("2 分钟", row.Tooltip, StringComparison.Ordinal);
		// 无障碍文本与可见标题分开：置顶标记只在读屏一侧追加。
		Assert.Contains(Strings.PinnedMark, (row with { Pinned = true }).AccessibleText, StringComparison.Ordinal);
		Assert.DoesNotContain(Strings.PinnedMark, row.AccessibleText, StringComparison.Ordinal);
	}

	private static SidebarRowView NewView() => new((_, _) => { }, (_, _) => { });

	private static SidebarSessionRow Session(
		string title,
		string status,
		string? role,
		string time,
		string childCounts = "",
		bool pinned = false) =>
		new(
			new SessionListItem
			{
				Path = "/tmp/piweft-session.jsonl",
				Id = "01session",
				Name = title,
				Cwd = "/work/piweft",
			},
			title,
			status,
			status,
			role,
			time,
			childCounts,
			pinned);
}
