using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// 侧栏一行的展示数据。标题与状态分开存：模板按「标题 + 右侧状态 / 时间」排，
/// 不再从一段拼接文本里拆。换主题或子代理状态变化时只换数据、重绑同一行。
/// 时间与悬停提示不进数据：它们只在行真正绑定时算一次，折叠项目里的几百条会话
/// 不必为看不到的文字付格式化和分配。
internal closed record SidebarRowData;

/// 会话行：标题、右侧状态 / 时间、置顶标记与左侧状态点。
/// <paramref name="Status"/> 为空表示没有要报的状态，右侧让位给时间。
internal sealed record SidebarSessionRow(
	SessionListItem Item,
	string Title,
	string Status,
	string StatusDetail,
	string? StatusRole,
	string ChildCounts,
	bool Pinned) : SidebarRowData
{
	/// 右侧单列只放一样东西：有状态时报状态，没有时报时间。
	public string Meta(string time) => Status.Length > 0 ? Status : time;

	public string Tooltip(string time)
	{
		var text = Title;
		if (StatusDetail.Length > 0)
		{
			text += $"\n{StatusDetail}";
		}

		if (ChildCounts.Length > 0)
		{
			text += $"\n{ChildCounts}";
		}

		return $"{text}\n{time}";
	}
}

/// 项目行：名称、右侧会话数与写入数、置顶标记与左侧活动点。
internal sealed record SidebarProjectRow(
	string Cwd,
	string Title,
	int Count,
	int Writers,
	string? StatusRole,
	bool Pinned) : SidebarRowData
{
	/// 右侧单列：会话数与「N 在写」合并成一条，没有可写的项就留空。
	public string Meta
	{
		get
		{
			var count = Count > 1 ? Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
			var writing = Writers > 0 ? Strings.ProjectWritingShort(Writers) : string.Empty;
			return (count, writing) switch
			{
				("", "") => string.Empty,
				("", _) => writing,
				(_, "") => count,
				_ => $"{count} · {writing}",
			};
		}
	}

	public string Tooltip
	{
		get
		{
			var text = Cwd.Length > 0 ? $"{Title}\n{Cwd}" : Title;
			if (Count > 0)
			{
				text += $"\n{Strings.ProjectSessions(Count)}";
			}

			return Writers > 0 ? $"{text} · {Strings.ProjectWriting(Writers)}" : text;
		}
	}
}

/// 侧栏相对时间的口径。只被可见行调用；数据层不再为折叠行预生成时间字符串。
internal static class SidebarTime
{
	/// 只到「刚刚 / 几分钟 / 几小时 / 几天 / 几个月」：固定宽度的右侧单列里，
	/// 完整日期会把标题挤掉一截。
	public static string Ago(DateTimeOffset time)
	{
		var delta = DateTimeOffset.UtcNow - time;
		return delta switch
		{
			{ TotalMinutes: < 1 } => Strings.TimeJustNow,
			{ TotalHours: < 1 } => Strings.SidebarTimeMinutes((int)delta.TotalMinutes),
			{ TotalDays: < 1 } => Strings.SidebarTimeHours((int)delta.TotalHours),
			{ TotalDays: < 30 } => Strings.SidebarTimeDays((int)delta.TotalDays),
			_ => Strings.SidebarTimeMonths(Math.Max(1, (int)(delta.TotalDays / 30))),
		};
	}
}

/// 侧栏行模板。两种行共用一套结构：
/// 左侧图标 / 置顶标 / 活动点 + 标题，右侧是状态或时间；
/// 「⋯」在行悬停时顶替右侧单列出现，静止时不占宽度，标题因此多出一截。
internal sealed class SidebarRowView
{
	/// 右侧单列宽度：最长的「12 分钟」「2 子代理」都在这个宽度里。
	internal const double MetaWidth = 58;

	private const double DotSize = 6;

	/// 行内容窄于这个宽度时，项目行让计数列先让位给标题与「+」；
	/// 会话行的时间/状态仍保留，计数对项目名更不重要。
	private const double CompactMetaBelow = 190;

	private readonly DockPanel _root;
	private readonly Button _more;
	private readonly Button _newSession;
	private readonly Image _folder;
	private readonly Image _pin;
	private readonly Border _dot;
	private readonly TextBlock _title;
	private readonly TextBlock _meta;
	private bool _hasMeta;
	private bool _compact;
	private readonly Action<SidebarProjectRow>? _projectClick;
	private readonly Action<SidebarProjectRow>? _newSessionClick;

	public SidebarRowView(
		Action<Button, SidebarRowData> moreClick,
		Action<FrameworkElement, SidebarRowData> contextMenu,
		Action<SidebarProjectRow>? projectClick = null,
		Action<SidebarProjectRow>? newSessionClick = null)
	{
		_projectClick = projectClick;
		_newSessionClick = newSessionClick;
		_folder = AppIcons.Icon("folder-open", AppStyles.RoleSubtle, 14)
			.Margin(new Thickness(0, 0, 6, 0))
			.IsVisible(false);
		_pin = AppIcons.Icon("star", AppStyles.RoleAccent, 12)
			.Margin(new Thickness(0, 0, 5, 0))
			.IsVisible(false);
		// 活动点是状态语义，不是装饰：颜色只在运行 / 等待 / 失败三态出现，
		// 其余行不占这 6 DIP，标题左侧也不会凭空多一截内边距。
		_dot = new Border()
			.Width(DotSize)
			.Height(DotSize)
			.CornerRadius(DotSize / 2)
			.Margin(new Thickness(0, 0, 6, 0))
			.VerticalAlignment(VerticalAlignment.Center)
			.IsVisible(false)
			.WithTheme((theme, dot) => dot.Background = StatusColor(theme, dot.Tag as string));

		_title = new TextBlock()
			.FontSize(AppTheme.FontSizeControl)
			.PrimaryText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.VerticalAlignment(VerticalAlignment.Center);

		_meta = new TextBlock()
			.Width(MetaWidth)
			.FontSize(AppTheme.FontSizeMicro)
			.FontFamily(AppTheme.MonoFont)
			.SubtleText()
			.TextAlignment(TextAlignment.Right)
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.VerticalAlignment(VerticalAlignment.Center)
			.IsVisible(false);

		Button more = null!;
		more = IconButton("ellipsis", Strings.MoreActions,
				() => moreClick(more, Data ?? throw new InvalidOperationException("row has no data")))
			.IsVisible(false);
		more.MinHeight = 0;
		more.Width(22);
		more.Height(22);
		more.Padding(Thickness.Zero);
		// DockPanel 的停靠子项默认顶对齐；固定高度的按钮不显式居中会比标题高半行。
		more.VerticalAlignment = VerticalAlignment.Center;
		_more = more;

		// 项目行右缘常显的「+」：项目是新会话的主要落点，藏在右键菜单里等于没有入口。
		// 只对项目行出现；会话行的新建入口在顶部「新建」。
		Button newSession = null!;
		newSession = IconButton("plus", Strings.ProjectMenuNewSession,
				() =>
				{
					if (Data is SidebarProjectRow project) _newSessionClick?.Invoke(project);
				})
			.IsVisible(false);
		newSession.MinHeight = 0;
		newSession.Width(22);
		newSession.Height(22);
		newSession.Padding(Thickness.Zero);
		newSession.VerticalAlignment = VerticalAlignment.Center;
		_newSession = newSession;

		// 图标与标题放进 Grid：最后一列是 Star，标题才会按剩余宽度截断；
		// 横向 StackPanel 会给 TextBlock 自己想要的整宽，长标题会顶出侧栏。
		var leading = new Grid()
			.Columns("auto,auto,auto,*")
			.Children(
				_folder.Column(0),
				_pin.Column(1),
				_dot.Column(2),
				_title.Column(3));

		// 「+」固定在行尾，悬停时「⋯」出现在它左侧：两个入口都稳定在各自位置，
		// 不随悬停左右跳。静止时右侧仍显示计数/时间，标题宽度只让出 22 DIP。
		var root = new DockPanel().LastChildFill()
			.Children(_newSession.DockRight(), _more.DockRight(), _meta.DockRight(), leading);
		root.OnMouseDown(args =>
		{
			Diagnostics.NoteInput();
			// 右键直接开同一份菜单：⋯ 只在悬停时出现，右键是第二入口。
			if (args.Button == MouseButton.Right && Data is { } data)
			{
				args.Handled = true;
				contextMenu(root, data);
			}
			else if (args.Button == MouseButton.Left && Data is SidebarProjectRow project && _projectClick is not null)
			{
				// 项目行没有「打开」这一步：整行点一下就是展开 / 收起，和左侧的箭头一致。
				// 不拦下来会落到 TreeView 的选中逻辑，行变灰但什么都不发生。
				args.Handled = true;
				_projectClick(project);
			}
		});
		root.SizeChanged += args => ApplyCompactWidth(args.NewSize.Width);
		root.MouseEnter += _ => ApplyHover(true);
		root.MouseLeave += _ => ApplyHover(false);
		// 模板上下文只能注册 UIElement，行视图挂在 Tag 上供绑定时取回。
		root.Tag = this;
		_root = root;
	}

	/// 行尾小按钮：图标放进一格 Grid 再交给 Button，图标在 22×22 的按钮里居中，
	/// 不依赖 ContentControl 对单个 Image 的对齐处理。
	private static Button IconButton(string icon, string tooltip, Action onClick) =>
		new Button()
			.Content(new Grid().Children(
				AppIcons.Icon(icon, AppStyles.RoleSubtle, 14)
					.HorizontalAlignment(HorizontalAlignment.Center)
					.VerticalAlignment(VerticalAlignment.Center)))
			.Ghost()
			.OnClick(onClick)
			.HoverTip(tooltip);

	public FrameworkElement View => _root;

	public SidebarRowData? Data { get; private set; }

	internal bool MoreVisible => _more.IsVisible;

	internal bool NewSessionVisible => _newSession.IsVisible;

	internal Button NewSessionButton => _newSession;

	internal bool MetaVisible => _meta.IsVisible;

	internal bool PinVisible => _pin.IsVisible;

	internal bool FolderVisible => _folder.IsVisible;

	internal bool DotVisible => _dot.IsVisible;

	internal string TitleText => _title.Text ?? string.Empty;

	internal string MetaText => _meta.Text ?? string.Empty;

	public void Bind(SidebarRowData data)
	{
		Data = data;
		switch (data)
		{
			case SidebarSessionRow session:
				var time = SidebarTime.Ago(session.Item.Modified);
				_folder.IsVisible(false);
				_newSession.IsVisible(false);
				_title.Text(session.Title).FontWeight(FontWeight.Normal);
				_pin.IsVisible(session.Pinned);
				ApplyStatus(session.StatusRole);
				_hasMeta = true;
				_meta.Text(session.Meta(time));
				_root.HoverTip(session.Tooltip(time));
				break;

			case SidebarProjectRow project:
				_folder.IsVisible(true);
				_newSession.IsVisible(_newSessionClick is not null && project.Cwd.Length > 0);
				_newSession.HoverTip(Strings.ProjectNewSession(project.Title));
				_title.Text(project.Title).FontWeight(FontWeight.Medium);
				_pin.IsVisible(project.Pinned);
				ApplyStatus(project.StatusRole);
				_hasMeta = project.Meta.Length > 0;
				_meta.Text(project.Meta);
				_root.HoverTip(project.Tooltip);
				break;
		}

		ApplyHover(_root.IsMouseOver);
	}

	private void ApplyStatus(string? role)
	{
		_dot.Tag = role;
		_dot.IsVisible(role is not null);
		if (role is not null)
		{
			_dot.Background = AppStyles.ColorForRole(role);
		}
	}

	/// 悬停时「⋯」顶替右侧单列：时间 / 状态先让位，按钮再出现，
	/// 两样东西始终不并排，窄侧栏的标题也不会被按钮压住。
	internal void ApplyHover(bool hot)
	{
		_more.IsVisible(hot);
		// 项目行在窄列里放弃计数，把宽度留给项目名和常显的「+」；
		// 计数仍完整写在悬停提示里。
		_meta.IsVisible(!hot && _hasMeta && !(_compact && _newSession.IsVisible));
	}

	/// 行宽变化时重算紧凑态；宽度为 0 时按宽态处理，避免尚未布局的单测误判。
	internal void ApplyCompactWidth(double width)
	{
		var compact = width > 0 && width < CompactMetaBelow;
		if (compact == _compact)
		{
			return;
		}

		_compact = compact;
		ApplyHover(_root.IsMouseOver);
	}

	private static Color StatusColor(Theme theme, string? role)
	{
		var palette = AppTheme.For(theme);
		return role switch
		{
			AppStyles.RoleWarning => palette.Warning,
			AppStyles.RoleError => palette.Error,
			AppStyles.RoleInfo => palette.Info,
			_ => palette.Info,
		};
	}
}
