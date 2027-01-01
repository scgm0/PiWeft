using System.Reflection;
using Aprillz.MewUI;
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
		view.Bind(Session("长标题会话", status: "运行中", role: AppStyles.RoleInfo, pinned: true));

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
		view.Bind(Session("有状态", status: "待答", role: AppStyles.RoleWarning));
		Assert.Equal("待答", view.MetaText);

		view.Bind(Session("没状态", status: string.Empty, role: null, modifiedMinutesAgo: 5));
		Assert.Equal("5 分钟", view.MetaText);
		Assert.False(view.DotVisible);
	}

	[Fact]
	public void HoverReplacesTheMetaColumnWithTheMoreButton()
	{
		var view = NewView();
		view.Bind(Session("会话", status: "运行中", role: AppStyles.RoleInfo));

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
	public void ProjectRowOffersANewSessionButtonAndSessionsDoNot()
	{
		var view = new SidebarRowView((_, _) => { }, (_, _) => { }, _ => { }, _ => { });
		view.Bind(new SidebarProjectRow("/work/piweft", "piweft", Count: 2, Writers: 0,
			StatusRole: null, Pinned: false));
		Assert.True(view.NewSessionVisible);

		view.Bind(Session("会话", status: string.Empty, role: null));
		Assert.False(view.NewSessionVisible);
	}

	[Fact]
	public void NewSessionButtonIsTheHitTargetAtTheRowRightEdge()
	{
		var view = new SidebarRowView((_, _) => { }, (_, _) => { }, _ => { }, _ => { });
		view.Bind(new SidebarProjectRow("/work/piweft", "piweft", Count: 2, Writers: 0,
			StatusRole: null, Pinned: false));
		ConversationPerformanceTests.Layout(view.View, 250, 36);
		var button = view.NewSessionButton;
		var bounds = (Rect)typeof(UIElement).GetMethod("GetBoundsInRoot", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(button, null)!;
		Assert.True(bounds.Width > 0 && bounds.Height > 0, $"button bounds={bounds}");
		var hit = view.View.HitTest(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2));
		Assert.True(ReferenceEquals(hit, button) || ReferenceEquals(hit, button.Content) ||
			(button.Content is Grid grid && grid.Children.Contains(hit)), $"hit={hit?.GetType().Name}");
	}

	[Fact]
	public void TreeViewRowKeepsTheNewSessionButtonHitTestable()
	{
		SidebarRowView? rowView = null;
		var project = new SidebarProjectRow("/work/piweft", "piweft", Count: 2, Writers: 0,
			StatusRole: null, Pinned: false);
		var tree = new TreeView();
		tree.ItemsLayout = new RowsLayout { ItemHeight = 36 };
		tree.ItemTemplate<TreeViewNode>(context =>
		{
			var view = new SidebarRowView((_, _) => { }, (_, _) => { }, _ => { }, _ => { });
			rowView = view;
			context.Register("row", view.View);
			return view.View;
		}, (_, node, _, context) =>
		{
			if (node.Tag is SidebarRowData data &&
				context.Get<FrameworkElement>("row") is { Tag: SidebarRowView view })
			{
				view.Bind(data);
			}
		});
		tree.ItemsSource([new TreeViewNode(project.Title, [], project)]);
		ConversationPerformanceTests.Layout(tree, 250, 200);

		Assert.NotNull(rowView);
		var button = rowView.NewSessionButton;
		var bounds = (Rect)typeof(UIElement).GetMethod("GetBoundsInRoot", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(button, null)!;
		var hit = tree.HitTest(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2));
		Assert.True(ReferenceEquals(hit, button) || ReferenceEquals(hit, button.Content) ||
			(button.Content is Grid grid && grid.Children.Contains(hit)),
			$"bounds={bounds} hit={hit?.GetType().Name}");
	}

	[Fact]
	public void NarrowProjectRowDropsTheCountButKeepsTheNewSessionButton()
	{
		var view = new SidebarRowView((_, _) => { }, (_, _) => { }, _ => { }, _ => { });
		view.Bind(new SidebarProjectRow("/work/piweft", "piweft", Count: 2, Writers: 0,
			StatusRole: null, Pinned: false));

		view.ApplyCompactWidth(150);
		Assert.True(view.MetaText.Length > 0);
		Assert.False(view.MetaVisible);
		Assert.True(view.NewSessionVisible);

		view.ApplyCompactWidth(250);
		Assert.True(view.MetaVisible);
	}

	[Fact]
	public void NewSessionButtonIsVerticallyCenteredInTheRow()
	{
		var view = new SidebarRowView((_, _) => { }, (_, _) => { }, _ => { }, _ => { });
		view.Bind(new SidebarProjectRow("/work/piweft", "piweft", Count: 2, Writers: 0,
			StatusRole: null, Pinned: false));
		ConversationPerformanceTests.Layout(view.View, 250, 36);

		var bounds = BoundsInRoot(view.NewSessionButton);
		Assert.Equal(18, bounds.Y + bounds.Height / 2, 1);

		// 图标自身也得居中，不能只让 22×22 的按钮居中、图标贴在上沿。
		var grid = Assert.IsType<Grid>(view.NewSessionButton.Content);
		var icon = Assert.IsType<Image>(grid.Children[0]);
		var iconBounds = BoundsInRoot(icon);
		Assert.Equal(18, iconBounds.Y + iconBounds.Height / 2, 1);
	}

	[Fact]
	public void NewSessionButtonUsesTheProjectAndDoesNotToggleTheRow()
	{
		SidebarProjectRow? created = null;
		var toggles = 0;
		var view = new SidebarRowView((_, _) => { }, (_, _) => { }, _ => toggles++, project => created = project);
		var row = new SidebarProjectRow("/work/piweft", "piweft", Count: 2, Writers: 0,
			StatusRole: null, Pinned: false);
		view.Bind(row);

		typeof(Button).GetMethod("RaiseClick", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(view.NewSessionButton, null);

		Assert.Same(row, created);
		Assert.Equal(0, toggles);
	}

	[Fact]
	public void LeftClickOnAProjectRowTogglesThroughTheCallback()
	{
		SidebarProjectRow? clicked = null;
		var view = NewView(project => clicked = project);
		var row = new SidebarProjectRow("/work/piweft", "piweft", Count: 2, Writers: 0,
			StatusRole: null, Pinned: false);
		view.Bind(row);

		var args = new MouseEventArgs(default, default, MouseButton.Left);
		InvokeMouseDown(view, args);

		Assert.True(args.Handled);
		Assert.Same(row, clicked);
	}

	[Fact]
	public void RightClickOnAProjectRowOpensTheMenuWithoutToggling()
	{
		var menu = 0;
		var toggles = 0;
		var view = new SidebarRowView((_, _) => { }, (_, _) => menu++, _ => toggles++);
		view.Bind(new SidebarProjectRow("/work/piweft", "piweft", Count: 2, Writers: 0,
			StatusRole: null, Pinned: false));

		var args = new MouseEventArgs(default, default, MouseButton.Right);
		InvokeMouseDown(view, args);

		Assert.True(args.Handled);
		Assert.Equal(1, menu);
		Assert.Equal(0, toggles);
	}

	[Fact]
	public void LeftClickOnASessionRowStillReachesTheTree()
	{
		var toggles = 0;
		var view = NewView(_ => toggles++);
		view.Bind(Session("会话", status: string.Empty, role: null));

		var args = new MouseEventArgs(default, default, MouseButton.Left);
		InvokeMouseDown(view, args);

		// 会话行不能拦左键：TreeView 还要靠这次按下选中并打开会话。
		Assert.False(args.Handled);
		Assert.Equal(0, toggles);
	}

	[Fact]
	public void RelativeTimeStaysCompactForTheMetaColumn()
	{
		var now = DateTimeOffset.UtcNow;

		Assert.Equal(Strings.TimeJustNow, SidebarTime.Ago(now));
		Assert.Equal(Strings.SidebarTimeMinutes(5), SidebarTime.Ago(now.AddMinutes(-5)));
		Assert.Equal(Strings.SidebarTimeHours(2), SidebarTime.Ago(now.AddHours(-2)));
		Assert.Equal(Strings.SidebarTimeDays(3), SidebarTime.Ago(now.AddDays(-3)));
		// 30 天以上折成月数：右侧单列放不下日期。
		Assert.Equal(Strings.SidebarTimeMonths(2), SidebarTime.Ago(now.AddDays(-61)));
	}

	[Fact]
	public void SessionTooltipCarriesStatusTimeAndChildCounts()
	{
		var row = Session("父会话", status: "运行中", role: AppStyles.RoleInfo, childCounts: "2 子代理");
		var tooltip = row.Tooltip("2 分钟");

		Assert.Contains("父会话", tooltip, StringComparison.Ordinal);
		Assert.Contains("运行中", tooltip, StringComparison.Ordinal);
		Assert.Contains("2 子代理", tooltip, StringComparison.Ordinal);
		Assert.Contains("2 分钟", tooltip, StringComparison.Ordinal);
	}

	[Fact]
	public void RoleTextReColorsWhenItsElementMissedTheThemeBroadcast()
	{
		// 虚拟化行容器回收进池后脱离视觉树，收不到窗口的主题广播；重挂载时 MewUI 只会调元素自己的主题回调。
		// 这里直接模拟那次回调，确认角色文本会按传入的主题重新取色，而不是停在构造时的旧值。
		var text = new TextBlock().Text("标题").PrimaryText();
		Assert.Equal(AppTheme.For(TestTheme(dark: true)).TextPrimary, text.Foreground);

		NotifyThemeChanged(text, TestTheme(dark: true), TestTheme(dark: false));

		Assert.Equal(AppPalette.Light.TextPrimary, text.Foreground);
	}

	[Fact]
	public void RecycledSidebarRowTitleAndMetaFollowTheNewThemeOnReattach()
	{
		var view = NewView();
		view.Bind(Session("会话", status: "运行中", role: AppStyles.RoleInfo));
		var title = (TextBlock)typeof(SidebarRowView)
			.GetField("_title", BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(view)!;
		var meta = (TextBlock)typeof(SidebarRowView)
			.GetField("_meta", BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(view)!;
		Assert.Equal(AppPalette.Dark.TextPrimary, title.Foreground);
		Assert.Equal(AppPalette.Dark.TextSubtle, meta.Foreground);

		NotifyThemeChanged(title, TestTheme(dark: true), TestTheme(dark: false));
		NotifyThemeChanged(meta, TestTheme(dark: true), TestTheme(dark: false));

		Assert.Equal(AppPalette.Light.TextPrimary, title.Foreground);
		Assert.Equal(AppPalette.Light.TextSubtle, meta.Foreground);
	}

	private static Theme TestTheme(bool dark) => new()
	{
		Name = dark ? "Dark" : "Light",
		Palette = new Palette(dark ? ThemeSeed.DefaultDark : ThemeSeed.DefaultLight, Color.FromRgb(128, 128, 128)),
		Metrics = ThemeMetrics.Default,
	};

	private static void NotifyThemeChanged(FrameworkElement element, Theme oldTheme, Theme newTheme) =>
		typeof(FrameworkElement).GetMethod("NotifyThemeChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [oldTheme, newTheme]);

	private static SidebarRowView NewView(Action<SidebarProjectRow>? projectClick = null) =>
		new((_, _) => { }, (_, _) => { }, projectClick);

	private static Rect BoundsInRoot(UIElement element) =>
		(Rect)typeof(UIElement).GetMethod("GetBoundsInRoot", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, null)!;

	private static void InvokeMouseDown(SidebarRowView view, MouseEventArgs args) =>
		typeof(UIElement).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(view.View, [args]);

	private static SidebarSessionRow Session(
		string title,
		string status,
		string? role,
		int modifiedMinutesAgo = 0,
		string childCounts = "",
		bool pinned = false) =>
		new(
			new SessionListItem
			{
				Path = "/tmp/piweft-session.jsonl",
				Id = "01session",
				Name = title,
				Cwd = "/work/piweft",
				Modified = DateTimeOffset.UtcNow.AddMinutes(-modifiedMinutesAgo),
			},
			title,
			status,
			status,
			role,
			childCounts,
			pinned);
}
