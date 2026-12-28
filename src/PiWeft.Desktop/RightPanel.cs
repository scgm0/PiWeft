using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

public enum RightPanelSection
{
	Files,
	Git,
	Trajectory,
	Checkpoints,
}

/// 会话的右侧功能面板（对齐 PiDeck 的右侧 Dock）：顶部一条页签条，
/// 下面按分段挂文件浏览器、Git 或检查点；收起只是隐藏。
/// 每个会话各有一个面板，内容跟着会话的工作目录走，默认收起。
/// 视图按需创建，切走分段或停用会话时释放并重建；有未保存草稿时保留。
/// 面板放在主窗口最右侧的定宽栏里，由默认分隔条拖拽调宽，宽度是窗口级偏好（<see cref="DesktopPreference.RightPanelWidth"/>）。
public sealed class RightPanel : IDisposable
{
	private readonly Func<string> _cwd;
	private readonly Grid _host = new();
	private readonly Border _view;
	private readonly Border _header;
	private readonly List<TabView> _tabs = [];
	private readonly Dictionary<RightPanelSection, UIElement> _views = [];
	private readonly GitCommitAssistant? _gitAssistant;
	private readonly Action? _openGitSettings;
	// 隔离副本可能属于另一个团队成员的目录：面板只发「开个会话」的意图，建会话归主窗口。
	private readonly Action<string>? _openSessionIn;
	// 差异浮层的「引用到输入框」落到当前会话的 composer。
	private readonly Action<string>? _quoteToComposer;
	// 删除副本前问主窗口占用情况；面板自己看不到其它标签。
	private readonly Func<string, bool>? _worktreeInUse;
	private readonly DispatcherTimer _trajectoryTimer = new(TimeSpan.FromSeconds(1));
	private Func<TrajectorySource>? _trajectorySource;
	private FileBrowserView? _files;
	private GitView? _git;
	private TrajectoryView? _trajectory;
	private CheckpointsView? _checkpoints;
	private RightPanelSection _section;
	private double _headerRightInset = AppTheme.Space1;
	private bool _open;
	private bool _compactTabs;
	private bool _disposed;

	public RightPanel(
		Func<string> cwd,
		GitCommitAssistant? gitAssistant = null,
		Action? openGitSettings = null,
		RightPanelSection section = RightPanelSection.Files,
		Action<string>? openSessionIn = null,
		Action<string>? quoteToComposer = null,
		Func<string, bool>? worktreeInUse = null,
		Action<UIElement>? attachTitleBarDrag = null)
	{
		_cwd = cwd;
		_gitAssistant = gitAssistant;
		_openGitSettings = openGitSettings;
		_openSessionIn = openSessionIn;
		_quoteToComposer = quoteToComposer;
		_worktreeInUse = worktreeInUse;
		_section = section;

		var tabs = new StackPanel()
			.Orientation(Orientation.Horizontal)
			.Spacing(2)
			.VerticalAlignment(VerticalAlignment.Center);

		// 顺序固定为「文件 → Git → 轨迹 → 检查点」：文件是打开面板最常用的入口，
		// 轨迹是需要盯着的会话复盘面，检查点是最低频的回退动作。
		foreach (var option in new[]
		{
			(Section: RightPanelSection.Files, Icon: "file-text", Title: Strings.FileBrowser),
			(Section: RightPanelSection.Git, Icon: "git-branch", Title: Strings.SidebarGit),
			(Section: RightPanelSection.Trajectory, Icon: "activity", Title: Strings.Trajectory),
			(Section: RightPanelSection.Checkpoints, Icon: "clock", Title: Strings.Checkpoints),
		})
		{
			var icon = new Image()
				.Width(14)
				.Height(14)
				.VerticalAlignment(VerticalAlignment.Center);
			var label = new TextBlock()
				.FontSize(AppTheme.FontSizeCaption)
				.VerticalAlignment(VerticalAlignment.Center);
			var button = new Button()
				.StyleName(AppStyles.SegmentButton)
				.Height(26)
				.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space2, 0))
				.HoverTip(option.Title)
				.Content(new StackPanel()
					.Orientation(Orientation.Horizontal)
					.Spacing(5)
					.VerticalAlignment(VerticalAlignment.Center)
					.Children(icon, label))
				.OnClick(() => Show(option.Section));

			tabs.Children(button);
			_tabs.Add(new TabView(option.Section, option.Icon, button, icon, label));
		}

		// 面板自己不放收起键：唤醒 / 收起统一由标题栏上那个跟着面板左缘走的键负责。
		// 页签条与主标题栏同高（40），这样面板列从窗口顶部开始，右侧与主区共用一行窗框。
		_header = new Border { ClipToBounds = true }
			.StyleName(AppStyles.RightPanelHeader)
			.Height(AppTheme.TitleBarHeight)
			.Padding(new Thickness(AppTheme.Space2, 0, _headerRightInset, 0))
			.Child(tabs);
		// 面板页签条与左右两段标题栏拼成连续窗框：空白处同样拖动窗口，双击最大化/还原。
		attachTitleBarDrag?.Invoke(_header);

		_host.ClipToBounds = true;

		_view = new Border()
			.StyleName(AppStyles.RightPanel)
			.IsVisible(false)
			.Child(new DockPanel()
				.LastChildFill()
				.Children(_header.DockTop(), _host));

		// 窄面板（下限 360）放不下四个「图标 + 文字」页签，低于阈值只留图标，
		// 完整名称放在悬停提示里。窗口按钮的右上角预留宽度不变，免得页签钻到按钮下面。
		_view.SizeChanged += args => UpdateTabDensity(args.NewSize.Width);
		UpdateTabs();
		_trajectoryTimer.Tick += TickTrajectory;
	}

	/// 绑定轨迹数据源（会话分支 + 聊天流式尾行）。放在构造之后单独绑定：
	/// 会话标签页要先构造自己的 ChatViewModel，右侧面板才能拿到它。
	internal void BindTrajectory(Func<TrajectorySource> source) => _trajectorySource = source;

	public UIElement View => _view;

	/// 页签条右侧预留的宽度：窗口按钮浮在面板列右上角（X11 自绘 / Win 原生），
	/// 避让后三段页签不会被按钮压住。由主窗口在窗框刷新时统一写入。
	public void SetHeaderRightInset(double inset)
	{
		if (Math.Abs(_headerRightInset - inset) <= 0.5)
		{
			return;
		}

		_headerRightInset = inset;
		_header.Padding(new Thickness(AppTheme.Space2, 0, inset, 0));
	}

	public RightPanelSection Section => _section;

	public bool IsOpen => _open;

	/// 面板里没有用户未保存的输入或在途操作时，可以随标签页一起卸载。
	internal bool CanSuspend =>
		_files?.IsEditing != true &&
		_git?.HasPendingWork != true &&
		_checkpoints?.HasPendingWork != true;

	/// 当前分段是否持有已创建的视图（供释放/恢复路径核对）。
	internal bool HasCurrentView => _views.ContainsKey(_section);

	public void Show(RightPanelSection section)
	{
		if (_disposed)
		{
			return;
		}

		// 换到别的分段时，上一段的浮层跟着收起。
		if (section != RightPanelSection.Git) _git?.HideOverlays();
		_section = section;
		_open = true;
		var created = EnsureView(section);
		_view.IsVisible(true);
		UpdateTabs();

		// 新建的视图在构造时已经读过一遍；只有切回已有分段才需要重新取状态。
		if (!created)
		{
			Refresh();
		}

		// 轨迹页是唯一要边跑边看的分段：面板开着时每秒推一次进度，切走或收起就停。
		_trajectoryTimer.Stop();
		if (section == RightPanelSection.Trajectory)
		{
			_trajectoryTimer.Start();
		}

		// 切到晚些才看的页签时把其它分段视图释放：轨迹模型和 Git 列表都不小，下次打开再重建。
		ReleaseInactiveViews();
	}

	public void Close()
	{
		if (_disposed)
		{
			return;
		}

		_open = false;
		_trajectoryTimer.Stop();
		_view.IsVisible(false);
		_git?.HideOverlays();
		// 收起后视图不可见，和停用标签一样释放；有草稿或在途操作时 CanSuspend 会拦住。
		ReleaseInactiveViews(includeCurrent: true);
	}

	/// 面板被切走或整体收进时收掉挂在窗口上的浮层（Git 的文件差异）。
	internal void HideOverlays() => _git?.HideOverlays();

	/// 切回先前因停用而释放了视图的会话时，按原分段和开合状态重建视图。
	internal void RestoreOpenView()
	{
		if (_disposed || !_open || _views.ContainsKey(_section))
		{
			return;
		}

		Show(_section);
	}

	/// 释放不可见的分段视图；有未提交草稿或在途 git 操作时不动。
	/// <param name="includeCurrent">停用整个标签页时当前分段也不可见，一并释放。</param>
	internal void ReleaseInactiveViews(bool includeCurrent = false)
	{
		if (_disposed || !CanSuspend || _views.Count == 0)
		{
			return;
		}

		List<RightPanelSection>? doomed = null;
		foreach (var section in _views.Keys)
		{
			// 面板开着且当前就在这一段：保留可见视图，收起面板或切走时才释放。
			if (!includeCurrent && _open && section == _section)
			{
				continue;
			}

			(doomed ??= []).Add(section);
		}

		if (doomed is null)
		{
			return;
		}

		foreach (var section in doomed)
		{
			if (_views.Remove(section, out var view))
			{
				ReleaseView(section, view);
			}
		}
	}

	// TrajectoryView.Dispose 自己释放 View；其余视图由面板统一释放。一个视图只有一个释放者。
	private void ReleaseView(RightPanelSection section, UIElement view)
	{
		_host.Remove(view);
		view.IsVisible(false);
		switch (section)
		{
			case RightPanelSection.Files:
				_files?.Dispose();
				_files = null;
				break;
			case RightPanelSection.Git:
				_git?.HideOverlays();
				_git?.Dispose();
				_git = null;
				break;
			case RightPanelSection.Trajectory:
				_trajectoryTimer.Stop();
				_trajectory?.Dispose();
				_trajectory = null;
				return;
			case RightPanelSection.Checkpoints:
				_checkpoints?.Dispose();
				_checkpoints = null;
				break;
		}

		UiLifetime.Release(view);
	}

	public void SelectFirstGitChangeForSmoke() => _git?.SelectFirstChangeForSmoke();

	public void OpenGitWorktreeEditorForSmoke() => _git?.OpenWorktreeEditorForSmoke();

	public void OpenGitWorktreeCompareForSmoke(string baseRef) => _git?.OpenWorktreeCompareForSmoke(baseRef);

	public void SetGitCompareLensForSmoke(GitReviewLayer layer) => _git?.SetCompareLensForSmoke(layer);

	public void ExpandGitCommitForSmoke() => _git?.ExpandFirstCommitForSmoke();

	public void GenerateGitSummaryForSmoke() => _git?.GenerateSummaryForSmoke();

	public void ReportGitSummaryForSmoke() => _git?.ReportSummaryForSmoke();

	public void ReportGitGraphGeometryForSmoke() => _git?.ReportGraphGeometryForSmoke();

	public void ReportCheckpointsForSmoke() => _checkpoints?.ReportForSmoke();

	public void SelectTrajectoryRecordForSmoke() => _trajectory?.SelectForSmoke();

	public void ReportTrajectoryForSmoke() => _trajectory?.ReportForSmoke();

	public void ExpandFirstCheckpointDiffForSmoke() => _checkpoints?.ExpandFirstDiffForSmoke();


	/// 会话进入或退出副本后重读当前目录；已建的视图立刻刷新，没建的等打开时按新目录构造。
	internal void WorkingDirectoryChanged()
	{
		if (_disposed)
		{
			return;
		}

		_files?.ResetCwd();
		_git?.ResetCwd();
		_checkpoints?.Refresh();
		if (_open)
		{
			Refresh();
		}
	}

	public void Refresh(bool auto = false)
	{
		if (_disposed || !_open)
		{
			return;
		}

		switch (_section)
		{
			case RightPanelSection.Files:
				_files?.Refresh();
				break;

			case RightPanelSection.Git:
				// 自动刷新不动正在写的提交框：重建会把焦点与半句草稿一起吞掉。
				if (auto) _git?.RefreshAuto();
				else _git?.Refresh();
				break;

			case RightPanelSection.Trajectory:
				_trajectory?.Refresh();
				break;

			case RightPanelSection.Checkpoints:
				_checkpoints?.Refresh();
				break;
		}
	}

	private void TickTrajectory()
	{
		if (_disposed || !_open || _section != RightPanelSection.Trajectory)
		{
			_trajectoryTimer.Stop();
			return;
		}

		// 面板跟着会话切换只切可见性（不 Close）：隐藏时跳过取数，切回来下一次秒表继续，
		// 不必在 MainWindow 里为「活动会话变了」再加一条恢复路径。
		if (!_view.IsVisible)
		{
			return;
		}

		_trajectory?.Refresh();
	}

	public void ApplyTheme()
	{
		AppStyles.ApplyTextColors((Element)View);
		_files?.ApplyTheme();
		_git?.ApplyTheme();
		_trajectory?.ApplyTheme();
		_checkpoints?.ApplyTheme();
		UpdateTabs();
	}

	private bool EnsureView(RightPanelSection section)
	{
		var created = false;
		if (!_views.ContainsKey(section))
		{
			UIElement view = section switch
			{
				RightPanelSection.Files => (_files = new FileBrowserView(_cwd)).View,
				RightPanelSection.Git => (_git = new GitView(
					_cwd,
					_gitAssistant,
					_openGitSettings,
					openSessionIn: _openSessionIn,
					quoteToComposer: _quoteToComposer,
					worktreeInUse: _worktreeInUse)).View,
				RightPanelSection.Trajectory => (_trajectory = new TrajectoryView(ProjectTrajectory)).View,
				// 检查点跟随 Git 面板选中的仓库：放弃子仓库改动时打的快照要能在这一节里找回。
				_ => (_checkpoints = new CheckpointsView(() => _git?.CurrentRepositoryPath ?? _cwd())).View,
			};

			_views[section] = view;
			_host.Children(view);
			created = true;
		}

		foreach (var (key, view) in _views)
		{
			view.IsVisible(key == section);
		}

		return created;
	}

	private void UpdateTabs()
	{
		foreach (var tab in _tabs)
		{
			var active = tab.Section == _section;
			tab.Button.StyleName(active ? AppStyles.SegmentButtonActive : AppStyles.SegmentButton);
			tab.Label.IsVisible(!_compactTabs);
			tab.Button.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space2, 0));
			if (tab.Button.Content is StackPanel content)
			{
				content.Spacing(_compactTabs ? 0 : 5);
			}

			tab.Label.Text(TitleFor(tab.Section));
			if (active)
			{
				tab.Label.PrimaryText();
			}
			else
			{
				tab.Label.MutedText();
			}

			tab.Icon.Source(AppIcons.Get(tab.IconName, active ? AppTheme.TextPrimary : AppTheme.TextMuted));
		}
	}

	private void UpdateTabDensity(double width)
	{
		var compact = width > 0 && width < 410;
		if (compact == _compactTabs)
		{
			return;
		}

		_compactTabs = compact;
		UpdateTabs();
	}

	private TrajectorySource ProjectTrajectory() => _trajectorySource?.Invoke() ?? new TrajectorySource([], [], false);

	private static string TitleFor(RightPanelSection section) => section switch
	{
		RightPanelSection.Git => Strings.SidebarGit,
		RightPanelSection.Trajectory => Strings.Trajectory,
		RightPanelSection.Checkpoints => Strings.Checkpoints,
		_ => Strings.FileBrowser,
	};

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_trajectoryTimer.Stop();
		foreach (var (section, view) in _views.ToArray())
		{
			ReleaseView(section, view);
		}

		_views.Clear();
		// diff 浮层挂在窗口的 OverlayLayer 上，不属于面板可视树：不在这里收掉，
		// 关掉会话后整窗遮罩与卡片会继续盖在新会话上。
		_git?.HideOverlays();
		_git?.Dispose();
		_git = null;
		_trajectory = null;
		_files = null;
		_checkpoints = null;
		UiLifetime.Release(_view);
	}

	private sealed record TabView(
		RightPanelSection Section,
		string IconName,
		Button Button,
		Image Icon,
		TextBlock Label);
}
