using System.Diagnostics;
using System.Text.Json.Nodes;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.Cli;
using PiWeft.Agent;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Models;
using PiWeft.CodingAgent.Resources;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Stats;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Subagents;
using PiWeft.CodingAgent.Themes;
using PiWeft.Mcp;
using PiWeft.JavaScript;
using ZLogger;

namespace PiWeft.Desktop;

/// 桌面外壳主窗口：自定义标题栏、左侧会话栏、多标签会话主区。
/// 每个标签是一个独立的 <see cref="SessionTab"/>（各自持有会话与输入区），因此可以并行开着多个会话。
/// 会话文件与 CLI、pi 完全互通。
public sealed partial class MainWindow : Window
{
	private const double SplitterWidth = 4;
	private const double SidebarMinMainWidth = 520;
	private const double MinWindowWidth = 880;
	private const double MinWindowHeight = 560;

	private readonly string _cwd;
	private readonly SessionCatalog _catalog = new();
	private CliArguments _arguments;
	private readonly List<object> _tabEntries = [];
	private McpConnection? _mcp;
	private IReadOnlyList<AgentTool> _mcpTools = [];
	private readonly SemaphoreSlim _mcpReconnectGate = new(1, 1);
	private int _mcpGeneration;
	private SettingsView? _settingsView;

	private SettingsDialog? _settingsDialog;

	/// 每个会话各有一个右侧面板（文件 / Git / 终端）：内容跟着会话的工作目录，
	/// 默认收起；宽度是窗口级偏好，切换会话时沿用。
	private readonly Dictionary<SessionTab, RightPanel> _sessionPanels = [];
	private double _rightPanelWidth = AppTheme.RightPanelWidth;
	private SplitPanel _panelSplit = null!;
	private Grid _panelHost = null!;
	private SessionTab? _lastSessionTab;
	private CommandPalette? _palette;
	private ThemeWatcher? _themeWatcher;
#if MEWUI_X11
	private DisplayRefreshTracker? _displayRefresh;
#endif

	private readonly UsageStatsCache _usageStatsCache = new();
	private string? _pendingNotice;
	private CancellationTokenSource? _themeApplyCancellation;
	private readonly Dictionary<string, CliEnvironment> _environments = new(StringComparer.Ordinal);
	private CliEnvironment? _environment;
	private IReadOnlyList<SessionListItem> _sessions = [];
	private bool _restoringSelection;
	private Border _sidebar = null!;
	private SplitPanel _workspace = null!;
	private bool _sidebarPreferred;
	private TreeView _chatsTree = null!;
	private Button _sessionsTabButton = null!;
	private Button _projectsTabButton = null!;
	private Button _newSessionButton = null!;
	private Button _addProjectButton = null!;
	private bool _projectsTab;
	private string? _renamingPath;
	// 正在后台解析的会话文件：同一份文件只允许一次打开，连点也不会排队重复读几十 MB。
	private readonly HashSet<string> _openingSessions = new(StringComparer.Ordinal);
	// 启动时提前并行解析的首个会话：侧栏摘要扫描和它读的是同一份文件，别让打开流程再读一遍。
	private (string Path, SessionManager Manager)? _prefetchedOpen;
	// 侧栏摘要扫描按需触发：收起状态下根本不扫（省掉全部读盘），展开或搜索时才加载。
	private Task? _sessionsLoad;
	private bool _sessionsLoaded;
	// 侧栏里展开过的项目（工作目录）。默认折叠，只有这里记录过的才自动展开。
	private readonly HashSet<string> _expandedProjects = new(SessionGroups.PathComparer);
	// 展开过的会话行（会话文件路径）：子代理会话挂在父行下，默认折叠，
	// 而每轮刷新都重建整棵树，不记下来就一折到底。只在内存里，重启后恢复默认。
	private readonly HashSet<string> _expandedSessionRows = new(StringComparer.Ordinal);
	// 窗口级子代理状态：侧栏与命令面板读这一份，不再逐个标签扫 hub。
	private readonly SubagentStatusIndex _subagentStatus = new();

	// 会话级隔离副本没有状态：git 命令与清理登记都在静态类里。
	private readonly SessionWorktreeHost _worktreeHost = new();
	// 窗口级会话活动：父会话自己在跑、自己改过多少文件。
	private readonly SessionActivityIndex _sessionActivity = new();
	// 侧栏每行要的父会话汇总，重建树时算一次，不必每行扫一遍全部子代理。
	// 具体字典类型：每次侧栏刷新这里要被查几百次，接口字段的 TryGetValue 走虚调用。
	private Dictionary<string, (int Active, int Awaiting, int Changed)> _subagentSummaries =
		new(StringComparer.Ordinal);
	// 关联会话关系表：侧栏把 <c>start_session</c> 挖出的子会话也挂到父行下。
	// 每次侧栏扫描时在后台重读，不在 UI 线程读盘。
	private IReadOnlyList<LinkedSessionLink> _linkedLinks = [];
	private Task? _linkedLinksRefresh;
	private bool _linkedLinksDirty;
	// 子代理 Changed 的合并标记：同一帧多次状态变化只汇总一次。
	private int _subagentStatusQueued;
	// 准备阶段会话面板里的加载段落（打开会话 / 写回会话名称），以及窗口关闭时中断后台读取的令牌源。
	private readonly SessionLoadingPanel _sessionLoading = new();
	private WelcomeSurface _welcomeSurface = null!;
	private readonly StartTargetMenu _startTargetMenu = new();
	// 起始页输入卡的新会话落点：对话目录或任一项目。
	private string _startTargetCwd = string.Empty;
	private readonly CancellationTokenSource _sessionAbort = new();
	// 窗口已关闭：后台打开可能在取消落地前就跑完了，不能再往死窗口里塞标签页。
	private bool _sessionHostClosed;
	private bool _tabsWindowVisible = true;
	// 系统注销/关机请求：这时不能弹「放弃修改」拖动会话结束。
	private bool _systemShutdownRequested;
	// 在途的后台打开数量；自检与无人值守演练用它等标签页就位，不猜固定延时。
	private int _pendingSessionOpens;
	private List<SessionListItem> _allSessions = [];
	// 在飞的那次侧栏扫描：后来的刷新排它后面，保证落地顺序与请求顺序一致。
	private Task<bool>? _refreshInFlight;
	// 搜索弹窗的全量列表：侧栏只留最新 200 条，搜索要能翻到更旧的会话。
	// 侧栏刷新（RefreshSessions）把它作废；同时只有一个装载在飞，避免连按 Ctrl+K 重扫。
	private Task<IReadOnlyList<SessionListItem>>? _searchSessionsTask;
	private IReadOnlyList<Model> _models = [];

	private readonly string _chatWorkspace;

	private IReadOnlyList<TreeViewNode> _chatNodes = [];

	private SidebarEmptyHint _chatsEmpty = null!;
	private SidebarEmptyHint _projectsEmpty = null!;

	private SessionSearchPalette _sessionSearch = null!;
	private string? _pendingRevealPath;
	private string? _pendingRevealQuery;
	private SessionImportDialog _importDialog = null!;
	private Button _searchButton = null!;
	private TextBox _nameBox = null!;
	private TreeView _sessionTree = null!;

	private ShortcutMap _shortcuts = new();

	private IReadOnlyList<TreeViewNode> _sessionNodes = [];
	private TabControl _tabControl = null!;
	private Border _welcome = null!;
	private TextBlock _status = null!;
	private SidebarNotice _banner = null!;

	public bool ThemeSmoke { get; init; }

	public string? SmokeTab { get; init; }

	public string? UiSmoke { get; init; }

	public MainWindow(string cwd)
	{
		_cwd = cwd;
		var preference = DesktopPreference.Load();
		// 诊断要覆盖启动本身：环境构建、首个会话解析与标签页布局都在开启之后才发生。
		Diagnostics.SetEnabled(preference.Diagnostics);
		// 帧档：只接 FrameRendered；帧起点由应用侧重绘请求（SessionTab/滚动/打字机/输入）标记。
		FrameRendered += ObserveDiagnosticsFrame;
		// 输入→绘制：键盘用预览钩子，指针/滚轮用冒泡点；会话与阅读守卫另有自己的取样点。
		PreviewKeyDown += _ => Diagnostics.NoteInput();
		MouseDown += _ => Diagnostics.NoteInput();
		MouseWheel += _ => Diagnostics.NoteInput();
		foreach (var expandedProject in preference.ExpandedProjects) _expandedProjects.Add(expandedProject);
		_chatWorkspace = preference.ResolveChatWorkspace();
		// 880 宽是「右侧面板最小 360 + 主区最小 480」的下限；再窄，工具条会叠到发送键上。
		// 旧偏好里的窗口可能更小，启动时一并抬到下限，别只在尺寸提示里拦住用户拖动。
		this.Resizable(
			Math.Max(preference.WindowWidth ?? 1280, MinWindowWidth),
			Math.Max(preference.WindowHeight ?? 820, MinWindowHeight),
			minWidth: MinWindowWidth,
			minHeight: MinWindowHeight);
		this.Padding(Thickness.Zero);
		this.AllowDrop();
		// 窗口本身显式使用内嵌 Regular：默认样式、继承文本与框架对话框都从这里拿到同一张脸。
		this.FontFamily = AppFonts.DefaultUi;
		this.FontWeight = FontWeight.Normal;
		// 任务栏、alt-tab 和 Dock 用同一份 .ico；资源名写错就让启动直接失败，不静默丢图标。
		this.Icon = IconSource.FromResource<MainWindow>("PiWeft.Desktop.Resources.appicon.piweft.ico");
		// 自定义标题栏要在显示原生窗口前定型：Win32/macOS 走客户区延伸，X11 走无边框。
		ConfigureWindowFrame();

		// 模型与会话都由界面决定，因此这里只用最少的默认开关。
		_arguments = CliArguments.Parse(["--mode", "text"]).Arguments!;

		RegisterWindowLifecycle();
		InitializeTray();
	}

	private void ObserveDiagnosticsFrame() => Diagnostics.ObserveFrame(LastFrameStats);

	protected override void OnBuild()
	{
		base.OnBuild();

		// 命名样式挂在窗口上：颜色由主题解析，因此换肤时 MewUI 自动重绘，不需要重建界面。
		this.StyleSheet(AppStyles.Create());

		RegisterShortcuts();
		BuildUi();
		WireSoundAlerts();
		this.OnLoaded(Startup);
	}

	/// 注册窗口级快捷键。绑定来自 <see cref="ShortcutMap"/>（内置默认值 + <c>desktop.json</c> 里的覆盖），
	/// 因此用户可以改键；Ctrl+1…9 是范围型动作，固定不参与改键。
	private void RegisterShortcuts()
	{
		_shortcuts = new ShortcutMap(DesktopPreference.Load().Shortcuts);
		// 旁注类展示（等待提示轮播里的键位）拿不到层层传入的地图，从这份生效表读。
		ShortcutMap.Shared = _shortcuts;

		this.OnKeyDown(key =>
		{
			// 设置面板正在等待用户按下新组合键：优先把这次按键交给它。
			// 走窗口级处理，不走输入框，是刻意的：输入法会吞掉合成的可打印字符。
			if (_settingsDialog?.IsOpen == true && _settingsView?.CapturingId is not null)
			{
				if (key.Key == Key.Escape)
				{
					key.Handled = true;
					_settingsView.CancelCapture();
					return;
				}

				if (_settingsView.CaptureBinding(key.Key, key.Modifiers))
				{
					key.Handled = true;
					return;
				}
			}

			// macOS 的全局退出：MewUI 没有独立菜单栏，Cmd+Q 只能靠窗口层拦截；
			// 设置弹窗开着时同样生效，否则用户会以为快捷键失效。
			if (key.MetaKey && key.Key == Key.Q && !key.ControlKey && !key.AltKey && !key.ShiftKey)
			{
				key.Handled = true;
				ExitFromTray();
				return;
			}

			// 设置弹窗是窗口级模态：不允许窗口快捷键再开别的 TransientOverlay，
			// 否则 Open 会直接把设置弹窗替换掉，绕过未保存草稿的确认。
			if (_settingsDialog?.IsOpen == true) return;

			// Ctrl+1…9 直接切到第 N 个标签。
			if (key.ControlKey && !key.ShiftKey && !key.AltKey && key.Key is >= Key.D1 and <= Key.D9)
			{
				var index = key.Key - Key.D1;
				if (index < _tabEntries.Count)
				{
					key.Handled = true;
					_tabControl.SelectedIndex = index;
					UpdateStatus();
				}

				return;
			}

			foreach (var definition in ShortcutMap.Definitions)
			{
				if (_shortcuts.Get(definition.Id) is not { } binding || !binding.Matches(key))
				{
					continue;
				}

				key.Handled = true;
				InvokeShortcut(definition.Id);
				return;
			}
		});
	}

	private void InvokeShortcut(string id)
	{
		switch (id)
		{
			case ShortcutActions.Palette:
				_palette?.Toggle(this);
				break;

			case ShortcutActions.NewSession:
				NewSessionFromCurrentView();
				break;

			case ShortcutActions.Models:
				CurrentTab()?.ShowModelPicker();
				break;

			case ShortcutActions.OpenProject:
				_ = ChooseProjectAsync();
				break;

			case ShortcutActions.SearchSessions:
				_sidebar.IsVisible(true);
				_sessionSearch.Toggle(this);
				break;

			case ShortcutActions.CloseTab:
				CloseCurrentTab();

				break;

			case ShortcutActions.Settings:
				OpenSettingsDialog();
				break;

			case ShortcutActions.Git:
				ShowGitPanel();
				break;

			case ShortcutActions.Files:
				ShowFilesPanel();
				break;

			case ShortcutActions.Checkpoints:
				ShowCheckpointsPanel();
				break;

			case ShortcutActions.Terminal:
				ToggleTerminalPanel();
				break;

			case ShortcutActions.RightPanel:
				ToggleRightPanel();
				break;

			case ShortcutActions.ToggleTheme:
				ToggleTheme();
				break;

			case ShortcutActions.Refresh:
				RefreshSessions();
				break;

			case ShortcutActions.Send:
				if (_tabControl.SelectedIndex >= 0 && _tabControl.SelectedIndex < _tabEntries.Count &&
					_tabEntries[_tabControl.SelectedIndex] is SessionTab sendTo)
				{
					sendTo.SendFromShortcut();
				}

				break;

			case ShortcutActions.Branches:
				CurrentTab()?.ShowBranches();
				break;

			case ShortcutActions.QuickMessages:
				if (CurrentTab() is { } quickMessagesTab)
				{
					quickMessagesTab.ShowQuickMessages();
				}
				else if (_welcomeSurface.View.IsVisible)
				{
					_welcomeSurface.ShowQuickMessagesForShortcut();
				}

				break;

			case ShortcutActions.FoldContext:
				CurrentTab()?.FoldContext();
				break;
		}
	}

	/// 构建静态外壳一次；主题切换只重解析样式与更新动态内容，不替换会话与输入控件。
	private void BuildUi()
	{
		_banner = new SidebarNotice();
		_status = new TextBlock().FontSize(AppTheme.FontSizeMicro).SubtleText();

		// 窗口标题栏（品牌 + 当前语境 + 窗口按钮）由 BuildChromeShell 组装；
		// 主区仍直接是内容，不新增全局工具栏。

		// 新建会话 + 搜索会话（两条与侧栏同色的导航行）+ 会话列表；全局动作（面板/Git/设置/主题）收进底部一行。
		// 「搜索会话」不是常驻输入框，点击打开搜索弹窗（Ctrl+K），结果按名称、路径与正文过滤。
		_sessionSearch = new SessionSearchPalette(
			() => _allSessions, OpenSessionFromSearch, () => !_sessionsLoaded, SearchSessionsAsync,
			OpenContentHitFromSearch);
		_sessionSearch.Closed += FocusActiveEntry;

		// 导入外部会话：导入后立刻刷新侧栏，新会话马上能打开。
		_importDialog = new SessionImportDialog(() => RefreshSessions(force: true));
		_importDialog.Closed += FocusActiveEntry;
		_searchButton = AppIcons.TextButton("search", Strings.SessionSearch, () => _sessionSearch.Toggle(this), strong: true)
			.MinHeight(AppTheme.ControlHeightLg)
			.CornerRadius(AppTheme.RadiusMd);

		_nameBox = new TextBox().FontSize(AppTheme.FontSizeCaption)
			.StyleName(AppStyles.TextInputLine)
			.CornerRadius(AppTheme.RadiusMd)
			.Height(AppTheme.ControlHeightMd)
			.Placeholder(Strings.SessionNamePlaceholder)
			.IsVisible(false)
			.OnKeyDown(key =>
			{
				if (key.Key == Key.Enter)
				{
					key.Handled = true;
					RenameSelected();
				}
			});

		// 「项目」视图：工作区列表（文件夹 + 行级 ⋯ 菜单）。行内边距在 ConfigureSessionRows 里定。
		_sessionTree = new TreeView().FontSize(AppTheme.FontSizeControl)
			.BorderThickness(0).Background(AppTheme.Transparent);
		ConfigureSessionRows();
		_sessionTree.SelectedNodeChanged += OnSessionSelected;

		// 「对话」tab：聊天目录里的会话（不属于任何项目）；「项目」tab：按项目分组的任务树。
		_chatsTree = new TreeView().FontSize(AppTheme.FontSizeControl)
			.BorderThickness(0).Background(AppTheme.Transparent);
		// 项目的展开/折叠是用户显式动作：记下来，下次启动按记录恢复（没记录过的一律折叠）。
		// 程序化重建时的同值调用不会触发这两个事件，因此不会把默认状态写进偏好。
		_sessionTree.Expanding += args => RememberProjectExpanded(args.Item, expanded: true);
		_sessionTree.Collapsing += args => RememberProjectExpanded(args.Item, expanded: false);
		_sessionTree.Expanding += args => RememberSessionRowExpanded(args.Item, expanded: true);
		_sessionTree.Collapsing += args => RememberSessionRowExpanded(args.Item, expanded: false);
		ConfigureChatsRows();
		// 「对话」分段同样能挂子代理会话，展开状态也得记住，否则每次刷新都折回去。
		_chatsTree.Expanding += args => RememberSessionRowExpanded(args.Item, expanded: true);
		_chatsTree.Collapsing += args => RememberSessionRowExpanded(args.Item, expanded: false);
		_chatsTree.SelectedNodeChanged += OnSessionSelected;

		// 还没有会话时给一块引导，不留空白；列表铺满剩余高度，提示叠在列表上方。
		_chatsEmpty = new SidebarEmptyHint(Strings.ChatsEmptyTitle, Strings.ChatsEmptyHint, "message-square");
		_projectsEmpty = new SidebarEmptyHint(Strings.ProjectsEmptyTitle, Strings.ProjectsEmptyHint, "folder-open");

		// 顶部「对话 | 项目」切换：两列等分侧栏宽度，侧栏拖宽时按钮跟着变宽；
		// TextAlignment 保证文字始终落在各自按钮正中。
		_sessionsTabButton = new Button().Ghost()
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.Content(new TextBlock().Text(Strings.SidebarTabChats).FontSize(AppTheme.FontSizeCaption).PrimaryText()
				.TextAlignment(TextAlignment.Center))
			.OnClick(() => ShowSidebarView(projects: false));
		_projectsTabButton = new Button().Ghost()
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.Content(new TextBlock().Text(Strings.SidebarTabProjects).FontSize(AppTheme.FontSizeCaption).PrimaryText()
				.TextAlignment(TextAlignment.Center))
			.OnClick(() => ShowSidebarView(projects: true));

		// 「新建 / 添加项目」与侧栏同色、悬停才浮起（PiDeck 式导航行）：默认不铺底色，行宽撑满侧栏。
		// 「新建」属于「对话」分段，落点在聊天目录，不会混进当前项目。
		_newSessionButton = AppIcons.TextButton("plus", Strings.NewSession,
			NewChatSession, strong: true)
			.MinHeight(AppTheme.ControlHeightLg)
			.CornerRadius(AppTheme.RadiusMd);
		_addProjectButton = AppIcons.TextButton("folder-open", Strings.AddProject,
			() => _ = ChooseProjectAsync(), strong: true)
			.MinHeight(AppTheme.ControlHeightLg)
			.CornerRadius(AppTheme.RadiusMd);

		var sidebarTop = new StackPanel().Spacing(AppTheme.Space2);
		sidebarTop.Children(
			new Grid().Columns("*,*").Spacing(4)
				.Children(_sessionsTabButton.Column(0), _projectsTabButton.Column(1)),
			new DockPanel().LastChildFill().Children(_addProjectButton.DockRight(), _newSessionButton),
			_searchButton,
			_nameBox,
			_banner.View);

		// 底部工具行：图标 + 小字标签（命令面板/Git/设置/主题），参照 Codex 桌面端的安静页脚。
		// 整块是一个按钮：图标与标签都能点，悬停高亮也覆盖整格；以前只有 20 DIP 的图标可点，
		// 标签看得见却不响应，是页脚最容易踩空的地方。
		static Button FooterItem(string label, string icon, string tip, Action onClick)
		{
			var image = AppIcons.Icon(icon, AppStyles.RoleSubtle, AppIcons.ToolbarSize)
				.HorizontalAlignment(HorizontalAlignment.Center);
			return new Button().Quiet()
				.HorizontalAlignment(HorizontalAlignment.Stretch)
				.VerticalAlignment(VerticalAlignment.Center)
				.Padding(new Thickness(5, 3, 5, 3))
				.MinWidth(38)
				.Content(new StackPanel()
					.Spacing(2)
					.HorizontalAlignment(HorizontalAlignment.Center)
					.Children(image,
						new TextBlock().Text(label).FontSize(AppTheme.FontSizeMicro).SubtleText()
							.HorizontalAlignment(HorizontalAlignment.Center)))
				.HoverTip(tip)
				.OnClick(onClick);
		}

		// 页脚入口四等分：侧栏 200 DIP 时每格仍有 44 DIP，两字标签不裁；
		// 整格都能点，悬停底色也落在同一块上。侧栏折叠入口移到标题栏。
		var sidebarFooter = new Border()
			.BorderBrush(AppTheme.BorderSubtle).BorderThickness(new Thickness(0, 1, 0, 0))
			.Margin(new Thickness(0, AppTheme.Space2, 0, 0))
			.Padding(new Thickness(0, AppTheme.Space2, 0, 0))
			.Child(new UniformGrid { Columns = 4 }.Children(
				FooterItem(Strings.PaletteButton, "terminal", Strings.PaletteButton, () => _palette?.Toggle(this)),
				FooterItem(Strings.SidebarGit, "git-branch", Strings.Git, ShowGitPanel),
				FooterItem(Strings.ToggleTheme, "contrast", Strings.ToggleTheme, ToggleTheme),
				FooterItem(Strings.Settings, "settings", Strings.Settings, OpenSettingsDialog)));

		// 列表要吃掉剩余高度，所以这里用 DockPanel；StackPanel 会把 ListBox 压成内容高度。
		var sidebar = _sidebar = new Border()
			.StyleName(AppStyles.Sidebar)
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space3, AppTheme.Space3, AppTheme.Space2))
			.Child(new DockPanel()
				.LastChildFill()
				.Children(
				sidebarFooter.DockBottom(),
				new DockPanel().LastChildFill()
					.Children(sidebarTop.DockTop(),
						new Border()
							.Background(AppTheme.Transparent)
							.Margin(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2))
							.Child(new Grid().Children(_sessionTree, _projectsEmpty.View, _chatsTree.IsVisible(false), _chatsEmpty.View)))));

		_tabControl = new TabControl().BorderThickness(0).CornerRadius(0).Padding(Thickness.Zero)
			.WithTheme((theme, tabs) => tabs.Background = AppTheme.For(theme).WindowBackground);
		_tabControl.SelectionChanged += _ => UpdateStatus();

		// 准备阶段的会话面板：加载提示是面板自己的内容之一，不是叠在上面的卡片；
		// 加载中用进度段落替掉起始页，结束后换回。
		_welcomeSurface = BuildWelcomeSurface();
		_sessionLoading.Changed = SyncWelcomeLoading;
		_sessionLoading.View.IsVisible(false);
		// 起始页占据主区：品牌标、标语、输入卡与起步建议居中；加载段落与状态行叠在同一个格子里。
		_welcome = new Border()
			.StyleName(AppStyles.Window)
			.WithTheme((theme, border) => border.Background = AppTheme.For(theme).WindowBackground)
			.Padding(new Thickness(AppTheme.Space6))
			.Child(new DockPanel()
				.LastChildFill()
				.Children(
					_status.DockBottom().HorizontalAlignment(HorizontalAlignment.Center)
						.Margin(new Thickness(0, AppTheme.Space3, 0, 0)),
					new Grid().Children(
						_welcomeSurface.View,
						_sessionLoading.View.VerticalAlignment(VerticalAlignment.Center))));

		_palette = new CommandPalette(PaletteCommands);
		_palette.Closed += FocusActiveEntry;

		var main = new Grid();
		main.Children(_tabControl);

		// TabControl 自带的页签条仍隐藏（标题栏右段另绘）；它会给选中页画一个小底座，用主区同色遮罩盖住。
		main.Children(new Border()
			.Height(30)
			.VerticalAlignment(VerticalAlignment.Top)
			.WithTheme((theme, element) => element.Background = AppTheme.For(theme).WindowBackground)
			.IsHitTestVisible(false));
		main.Children(_welcome);

		// 面板属于会话：每个标签在 AttachTab 里挂一个 RightPanel 进这个宿主。
		// 主区与面板之间用默认分隔条（与左侧同一套 SplitPanel）：主区星号、面板定宽，
		// 窗口缩放后重新钉回用户宽度，拖拽时只在鼠标按下的帧里记录实际宽度。
		var preference = DesktopPreference.Load();
		_rightPanelWidth = preference.RightPanelWidth;
		_panelHost = new Grid { ClipToBounds = true }.IsVisible(false);


		// PiDeck 式连续窗框：左段与侧栏同色；主区与右侧面板共用顶部一行窗框，
		// 面板列从窗口顶部一直铺到底，页签条与主标题栏同高（40），不再是标题栏下方的一行。
		// 窗口按钮先建好：标题栏与面板页签条都要按它的宽度让位（浮层在窗框模板里）。
		_windowActionsOverlay = BuildWindowActionsOverlay();

		var sidebarColumn = _sidebarColumn = new DockPanel().LastChildFill()
			.Children(BuildSidebarTitleBar().DockTop(), sidebar);
		var mainColumn = new DockPanel().LastChildFill()
			.Children(BuildMainTitleBar().DockTop(), main);

		_panelSplit = new SplitPanel().Horizontal().SplitterThickness(SplitterWidth)
			.MinFirst(AppTheme.MinChatWidth)
			.MinSecond(AppTheme.RightPanelMinWidth)
			.MaxSecond(AppTheme.RightPanelMaxWidth)
			.FirstLength(GridLength.Stars(1))
			.SecondLength(GridLength.Pixels(_rightPanelWidth))
			.First(mainColumn).Second(_panelHost)
			.FlatSplitter();

		// 侧栏与主区之间可以拖拽调宽。
		_sidebarPreferred = !preference.SidebarCollapsed;
		_sidebarColumn.IsVisible(_sidebarPreferred);
		UpdateSidebarChrome();
		_workspace = new SplitPanel().Horizontal().SplitterThickness(SplitterWidth)
			.MinFirst(200).MinSecond(SidebarMinMainWidth)
			.FirstLength(GridLength.Pixels(preference.SidebarWidth))
			.SecondLength(GridLength.Stars(1)).First(sidebarColumn).Second(_panelSplit)
			.FlatSplitter();
		// 窗框由 Window.Template 拥有（MewUI 文档的 custom chrome 模式）：Content 只放工作区，
		// 模板通过 ContentPresenter 投影它；重建窗框不会替换会话与输入控件。
		Content = _workspace;
		Template = new DelegateControlTemplate<MainWindow>((window, _) => window.BuildChromeShell());

		// 侧栏停在哪个分段与 PiDeck 一样记忆：对话用于日常聊天，项目用于工作区任务。
		ShowSidebarView(preference.SidebarProjects, persist: false);

		// 起始页默认跟当前分段走：在「项目」里就在窗口目录开会话，在「对话」里就落聊天目录；
		// chip 随时可以换。
		SetStartTarget(preference.SidebarProjects ? _cwd : _chatWorkspace);
		RefreshWelcomeSecurity();
	}

	private void SetProjectCaption(string text, string? tip = null)
	{
		_tabCaption.Text(text);
		_tabCaption.HoverTip(tip);
	}


	private async void Startup()
	{
		try
		{
			// MewUI 的 X11 后端在 CreateWindow 里先调 AttachBackend/ApplyIcon，再初始化 _cardinalAtom，
			// 首次 SetIcon 因 _cardinalAtom == 0 被跳过，_NET_WM_ICON 一直为空。窗口此时已 attach，
			// 重设一次属性会再走 SetIcon，任务栏和 alt-tab 才有图标。
			// 这段也放在 try 里：X11 后端报错时 async void 的异常会直接结束进程。
			var windowIcon = Icon;
			Icon = null;
			Icon = windowIcon;

			// 系统注销/关机：MewUI 先发这个事件，再逐个关窗。
			// 信任询问期间已经挂上，设置页有未保存草稿时也按这个标志跳过确认。
			if (Application.Current is { } application)
			{
				application.ShutdownRequested += OnShutdownRequested;
			}

			// 默认策略为 ask 且存在受保护项目资源时，先弹卡片问是否信任（选择会记住）。
			if (ProjectTrust.HasPendingDecision(_cwd, trustOverride: _arguments.ProjectTrustOverride))
			{
				var host = new DesktopUiHost();
				host.Attach(this);
				var trusted = await ProjectTrust.PromptAsync(_cwd, host).ConfigureAwait(true);
				_arguments = _arguments with { ProjectTrustOverride = trusted };
			}

			StartupCore();
		}
		catch (Exception ex)
		{
			_banner.Text(Strings.StartupFailed(ex.ToString()));
			_status.Text(ex.Message);
			AppLog.Failure(AppLog.For<MainWindow>(), "Window startup", ex);
			Console.Error.WriteLine($"PiWeft: {Strings.StartupFailed(ex.ToString())}");
		}
	}

	private void StartupCore()
	{
		this.Title(Strings.WindowTitle(_cwd));

		// 主题目录热重载：受信项目才监视项目主题；回调切回 UI 线程后再换肤。
		StartThemeWatcher();

		// 尺寸在创建原生窗口前配置；这里恢复已加载窗口的位置。
		var preference = DesktopPreference.Load();

		if (preference.WindowLeft is { } left && preference.WindowTop is { } top)
		{
			try
			{
				MoveTo(left, top);
			}
			catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
			{
				// 位置恢复失败不影响使用。
			}
		}

		// 启动最贵的三段（环境构建、模型清单、侧栏摘要扫描）都是纯 IO/解析：
		// 放后台跑完再回到 UI 线程建会话，窗口能立刻可交互，也不再阻塞首帧。
		_ = BootstrapAsync(preference);
	}

	// 系统注销/关机：只标一下，关窗时跳过设置页的未保存确认。
	private void OnShutdownRequested(ShutdownRequestedEventArgs args) => _systemShutdownRequested = true;

	/// 启动后半程：后台准备环境与侧栏数据，回 UI 线程挂首个会话与演练入口。
	private async Task BootstrapAsync(DesktopPreference preference)
	{
		CliEnvironment? environment = null;
		string? startupError = null;
		var watch = Diagnostics.Enabled ? Stopwatch.StartNew() : null;

		// 三条互不依赖的后台任务：环境、侧栏摘要扫描、首个会话的解析。
		// 关键是它们不能串成一条链。侧栏在会话多的机器上要扫上百 MB（实测 78 份 / 304 MB / 约 900 ms），
		// 而开会话只需要环境；以前把三者打包进一个 Task.Run，等于让首个会话陪着扫完整个目录。
		var prefetchPath = preference.Pinned.Count == 0 ? _catalog.MostRecentPath() : null;
		var prefetch = prefetchPath is null ? null : Task.Run(() => _catalog.Open(prefetchPath, _cwd));
		try
		{
			var (created, error) = await Task.Run(() => CliEnvironment.CreateForDesktop(_arguments, _cwd)).ConfigureAwait(true);
			environment = created;
			startupError = error;

			if (prefetch is not null && prefetchPath is not null)
			{
				try
				{
					_prefetchedOpen = (prefetchPath, await prefetch.ConfigureAwait(true));
				}
				catch (Exception ex)
				{
					// 预解析失败不影响启动：后面按正常路径再开一次。
					AppLog.Failure(AppLog.For<MainWindow>(), "Prefetch newest session", ex);
				}
			}
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Prepare desktop environment", ex);
			startupError = ex.Message;
		}

		if (watch is not null)
		{
			Diagnostics.Record("environment.create", watch, $"tools={environment?.Tools.Count ?? 0}");
		}

		if (environment is null)
		{
			_banner.Text(Strings.StartupFailed(startupError ?? Strings.NoSession));
			_status.Text(startupError ?? Strings.NoSession);
			return;
		}

		try
		{
			preference.RememberProject(_cwd).Save();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Save recent project", ex);
		}

		_environment = environment;
		_environments[Path.GetFullPath(_cwd)] = environment;
		_models = environment.ListAvailableModels(_arguments.ApiKey);
		RefreshWelcomeModel();
		AppLog.For<MainWindow>().ZLogInformation($"Desktop ready: models={_models.Count}, tools={environment.Tools.Count}");

		// 在线模型目录：默认每天检查一次，发现新版本就拉取并热替换。
		// 无人值守演练与离线模式跳过，避免测试写真实 agent 目录或发网络请求。
		if (SmokeTab is null && UiSmoke is null && !ThemeSmoke)
		{
			_ = AutoUpdateModelCatalogAsync();
		}

		// 侧栏收起时完全不扫摘要：首个会话用 stat 出来的路径直接开，列表等展开或搜索时再加载。
		// 侧栏展开（或存在置顶会话，需要按置顶顺序选首个）时才加载。
		if (preference.Pinned.Count > 0)
		{
			await EnsureSessionsLoadedAsync().ConfigureAwait(true);
		}

		var opening = _prefetchedOpen is not null;
		if (opening)
		{
			OpenSessionPath(_prefetchedOpen!.Value.Path);
		}

		if (!preference.SidebarCollapsed)
		{
			await EnsureSessionsLoadedAsync().ConfigureAwait(true);
		}

		if (opening && _sessionsLoaded)
		{
			// 侧栏行在会话之后才到：用它把选中项补上高亮。
			RestoreSelection(CurrentTab()?.Session.Session.SessionId ?? string.Empty);
		}

		// MCP 服务器在后台连接：连上后把工具注入所有已打开的会话，设置面板同步显示状态。
		_ = ConnectMcpAsync();

		if (!opening && _sessions.Count > 0)
		{
			OpenSessionPath(_sessions[0].Path);
		}
		else if (!opening && preference.SidebarProjects)
		{
			NewSessionIn(_cwd);
		}
		else if (!opening)
		{
			// 首次启动停在「对话」：在聊天目录里开一个，不往当前项目塞空会话。
			NewChatSession();
		}

		if (SmokeTab is { Length: > 0 } smokeTab)
		{
			_ = RunSmokeTabAsync(smokeTab);
		}

		if (ThemeSmoke)
		{
			_ = RunThemeSmokeAsync();
		}

		if (UiSmoke is { Length: > 0 } view)
		{
			_ = RunUiSmokeAsync(view);
		}
	}


	/// 外部工具（xdotool 等）往这个后端注入键盘/指针事件并不可靠，
	/// 因此把「打开某个面板」做成启动参数，便于无人值守截图检查。
	private async Task RunSmokeTabAsync(string smokeTab)
	{
		// 面板要挂在自动打开的会话上，先等它在后台建好。
		await WaitForSidebarAsync().ConfigureAwait(false);
		await WaitForSessionOpensAsync().ConfigureAwait(false);
		Dispatch(() =>
		{
			if (string.Equals(smokeTab, "git", StringComparison.OrdinalIgnoreCase))
			{
				ShowGitPanel();
			}
			else
			{
				OpenSettingsDialog();
			}
		});
	}

	/// <param name="force">
	/// 明确要求刷新（改名、删除、归档、手动刷新）时即使侧栏还没加载过也要加载；
	/// 流式结束这类后台刷新则不主动付这笔扫描成本。
	/// </param>
	private void RefreshSessions(bool force = false)
	{
		if (!_sessionsLoaded)
		{
			if (force) _ = EnsureSessionsLoadedAsync();
			return;
		}

		_ = RefreshSessionsAsync();
	}

	/// 侧栏刷新：扫描扔给后台线程（改名、编辑重发都会让一份会话整扫，十几 MB 那份实测 30 ms），
	/// 树的重建仍在 UI 线程。
	/// 同一时刻只跑一次扫描：后来的请求排在前一次后面，落地顺序因此与请求顺序一致。
	/// 换成「允许并行、只认最后发起的那次」会让拿到旧结果的那次刷新被静默丢弃，
	/// 等它结果的调用方（加项目、打开关联会话）就什么也不做了。
	private async Task<bool> RefreshSessionsAsync()
	{
		// 恢复后要重新检查：多个调用方可能同时被旧扫描放行，不能各自再起一份。
		while (_refreshInFlight is { IsCompleted: false } running)
		{
			await running.ConfigureAwait(true);
		}

		var task = RefreshOnceAsync();
		_refreshInFlight = task;
		return await task.ConfigureAwait(true);
	}

	private async Task<bool> RefreshOnceAsync()
	{
		if (!_sessionsLoaded)
		{
			await EnsureSessionsLoadedAsync().ConfigureAwait(true);
			return _sessionsLoaded;
		}

		var watch = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
		IReadOnlyList<SessionListItem> listed;
		IReadOnlyList<LinkedSessionLink> links;
		try
		{
			// 关系表跟会话目录一起扫：侧栏要用它把关联会话挂到父行下。
			(listed, links) = await Task.Run(
				() => (_catalog.List(), LinkedSessionStore.Load().Links)).ConfigureAwait(true);
		}
		catch (Exception ex)
		{
			// 刷新失败就保持当前列表：与首次加载同一口径，不因一次读目录失败把侧栏清空。
			AppLog.Failure(AppLog.For<MainWindow>(), "List sessions", ex);
			return false;
		}

		return await DispatchAsync(() =>
		{
			if (_sessionHostClosed || !_sessionsLoaded)
			{
				return false;
			}

			ApplySessions(listed, links: links);
			if (watch is not null)
			{
				Diagnostics.Record("sidebar.refresh", watch, $"sessions={_allSessions.Count}");
			}

			return true;
		}, CancellationToken.None).ConfigureAwait(true);
	}

	/// 把扫到的清单落进侧栏：置顶排最前，剩下的按修改时间（列表本身已排好）。
	private void ApplySessions(
		IReadOnlyList<SessionListItem> listed,
		DesktopPreference? preference = null,
		IReadOnlyList<LinkedSessionLink>? links = null)
	{
		preference ??= DesktopPreference.Load();
		if (links is not null)
		{
			_linkedLinks = links;
		}
		// 清单长度已知：用 collection expression 的容量参数一次分配，
		// 不再让 List 反复扩容，也不必先物化成数组。
		_allSessions =
		[
			with(capacity: listed.Count),
			.. listed.Where(item => preference.IsPinned(item.Id)),
			.. listed.Where(item => !preference.IsPinned(item.Id)),
		];

		FilterSessions(preference);
		// 全量搜索列表跟着会话文件一起变，下次打开搜索弹窗重扫。
		_searchSessionsTask = null;
		// 归档、删除、移到别处的会话不再有行：展开记录跟着清，否则只增不减。
		if (_expandedSessionRows.Count > 0)
		{
			var aliveRows = _allSessions.Select(static item => item.Path).ToHashSet(StringComparer.Ordinal);
			_expandedSessionRows.RemoveWhere(path => !aliveRows.Contains(path));
		}
	}

	/// 只重排现有清单：置顶开关不动磁盘，也不该让全量搜索缓存失效。
	private void ReorderSessions(DesktopPreference preference)
	{
		_allSessions =
		[
			with(capacity: _allSessions.Count),
			.. _allSessions.Where(item => preference.IsPinned(item.Id)),
			.. _allSessions.Where(item => !preference.IsPinned(item.Id)),
		];
		FilterSessions(preference);
	}

	private void FilterSessions(DesktopPreference? preference = null)
	{
		_sessions = _allSessions;
		UpdateSessionList(preference ?? DesktopPreference.Load());
	}

	private void UpdateSessionList(DesktopPreference preference)
	{
		var selectedId = SelectedSession()?.Id ?? CurrentTab()?.Session.Session.SessionId;
		var rows = new List<SessionListItem>(_sessions);
		NormalizeSubagentRows(rows);
		_subagentSummaries = _subagentStatus.Summaries();

		// 「对话」= 聊天目录里的会话。与 PiDeck 的内置 Chat 项目一致：它不是全部会话的平铺，
		// 否则同一批会话会在两个分段里重复出现，项目视图失去区分度。
		var chats = SessionGroups.Chats(rows, _chatWorkspace);

		// 按工作目录分组：项目是父节点，会话是子节点，与 PiDeck 的项目视图一致。
		// 清单由「会话分组」与设置里「添加项目」的记录合并而成：空目录也能占一行，
		// 否则添加一个还没有会话的文件夹时侧栏毫无变化；移除过的目录不再由会话扫描加回来。
		// 聊天目录里的会话只属于「对话」，不再作为项目出现在这里。
		var nodes = SessionGroups.ProjectGroups(
				rows,
				_chatWorkspace,
				preference.Projects,
				preference.DismissedProjects,
				preference.PinnedProjects)
			.Select(group =>
			{
				var children = SessionGroups.Nest([.. group.Sessions
					.OrderByDescending(item => preference.IsPinned(item.Id))
					.ThenByDescending(static item => item.Modified)], _linkedLinks)
					.Select(entry => SessionNode(entry, preference))
					.ToArray();
				var row = BuildProjectRow(group.Cwd, children, preference);
				return new TreeViewNode(row.Title, children, row);
			})
			.ToList();

		_sessionNodes = nodes;
		_sessionTree.ItemsSource(nodes);

		// 默认折叠：只展开「上次展开过」的项目，以及当前选中会话所在的项目
		// （否则高亮项被折在看不见的地方，用户会以为没选中）。
		var expandedProjects = preference.ExpandedProjects;
		foreach (var node in nodes)
		{
			var expand = ShouldExpandProject(
				(node.Tag as SidebarProjectRow)?.Cwd,
				ContainsSession(node, CurrentTab()?.Session.Session.SessionFile),
				expandedProjects);
			if (expand)
			{
				_sessionTree.Expand(node);
			}
			else
			{
				_sessionTree.Collapse(node);
			}
		}

		// 会话行（子代理的父行）同样重建后要恢复展开状态。
		foreach (var node in nodes)
		{
			ExpandRememberedSessionRows(node, _sessionTree);
		}

		// 「对话」分段：聊天目录里的会话按置顶、最近修改平铺，不分组。
		var orderedChats = chats
			.DistinctBy(static item => item.Path)
			.OrderByDescending(item => preference.IsPinned(item.Id))
			.ThenByDescending(static item => item.Modified)
			.ToArray();
		_chatNodes =
		[
			.. SessionGroups.Nest(orderedChats, _linkedLinks).Select(entry => SessionNode(entry, preference)),
		];
		_chatsTree.ItemsSource(_chatNodes);
		foreach (var node in _chatNodes)
		{
			ExpandRememberedSessionRows(node, _chatsTree);
		}

		ExpandCurrentSessionPath();
		UpdateSidebarEmptyHints();
		UpdateWorkspaceNotices();

		if (selectedId is not null)
		{
			RestoreSelection(selectedId);
		}

		EnsureSidebarClock();
	}

	/// 子代理的 cwd 可能是隔离副本。侧栏仍按父会话的项目分组，否则它会被拆到另一个项目行。
	/// 只改展示用的副本，不动会话本身；打开与激活仍按 Path。
	private static void NormalizeSubagentRows(List<SessionListItem> rows)
	{
		Dictionary<string, SessionListItem>? byKey = null;
		for (var index = 0; index < rows.Count; index++)
		{
			var item = rows[index];
			if (!string.Equals(item.Origin, "subagent", StringComparison.Ordinal) ||
				item.ParentSession.Length == 0)
			{
				continue;
			}

			byKey ??= SessionKeyMap(rows);
			if (byKey.TryGetValue(item.ParentSession, out var parent) &&
				parent.Cwd.Length > 0 &&
				!string.Equals(parent.Cwd, item.Cwd, StringComparison.Ordinal))
			{
				rows[index] = item with { Cwd = parent.Cwd };
			}
		}
	}

	private static Dictionary<string, SessionListItem> SessionKeyMap(List<SessionListItem> rows)
	{
		var byKey = new Dictionary<string, SessionListItem>(rows.Count * 2, StringComparer.Ordinal);
		foreach (var item in rows)
		{
			byKey[item.Id] = item;
			if (item.Path.Length > 0)
			{
				byKey[item.Path] = item;
			}
		}

		return byKey;
	}

	private SidebarProjectRow BuildProjectRow(
		string cwd,
		IReadOnlyList<TreeViewNode> children,
		DesktopPreference preference)
	{
		// 计数走整棵子树：子会话改了文件也该让项目行显示「N 在写」。
		var count = 0;
		var writers = 0;
		CountProjectSessions(children, ref count, ref writers);
		return new(cwd, ShortCwd(cwd), count, writers, ProjectStatusRole(children),
			cwd.Length > 0 && preference.IsProjectPinned(cwd));
	}

	/// 项目行左侧活动点：整棵树里有没有在等回答、失败或在跑的会话。
	/// 项目折叠时，这是唯一能看出「里面有事」的入口；没有活动时整点不占位。
	private static string? ProjectStatusRole(IReadOnlyList<TreeViewNode> children)
	{
		var awaiting = false;
		var failed = false;
		var running = false;
		Scan(children);
		return awaiting ? AppStyles.RoleWarning : failed ? AppStyles.RoleError : running ? AppStyles.RoleInfo : null;

		void Scan(IReadOnlyList<TreeViewNode> nodes)
		{
			foreach (var node in nodes)
			{
				if (node.Tag is SidebarSessionRow row)
				{
					awaiting |= row.StatusRole == AppStyles.RoleWarning;
					failed |= row.StatusRole == AppStyles.RoleError;
					running |= row.StatusRole == AppStyles.RoleInfo;
				}

				if (node.Children.Count > 0)
				{
					Scan(node.Children);
				}
			}
		}
	}

	private SidebarSessionRow BuildSessionRow(SessionListItem item, string childCounts, DesktopPreference preference)
	{
		var status = RowStatus(item);
		return new SidebarSessionRow(
			item,
			item.Display,
			status.Label,
			status.Detail,
			status.Role,
			childCounts,
			preference.IsPinned(item.Id));
	}

	private readonly record struct SidebarStatus(string Label, string Detail, string? Role)
	{
		/// default 的 string 字段是 null：状态没命中时必须给一份空串，
		/// 否则行绑定里一次 Length 就把可见行建到一半。
		public static SidebarStatus None { get; } = new(string.Empty, string.Empty, null);
	}

	/// 状态优先级：等回答 → 失败 → 运行 → 待送达 / 未投递 → 改动。
	/// 右侧单列只放一条：有人在等用户，比「刚才改了几个文件」更急。
	private SidebarStatus RowStatus(SessionListItem item)
	{
		if (_subagentStatus.TryGet(item.Id, out var entry))
		{
			var suffix = entry.Suppressed
				? Strings.SidebarSubagentNotDelivered
				: entry.SteerPending ? Strings.SidebarSubagentSteerPending : string.Empty;
			if (entry.Awaiting)
			{
				return new(Strings.SidebarWaiting, Strings.SidebarSubagentAwaiting, AppStyles.RoleWarning);
			}

			if (entry.Question)
			{
				return new(Strings.SidebarWaiting, Strings.SidebarSubagentQuestion, AppStyles.RoleWarning);
			}

			if (entry.State == SubagentState.Failed)
			{
				// 失败原因首行跟着状态走：侧栏不用打开卡片就能判断要不要处理。
				var detail = entry.Failure is { Length: > 0 } reason
					? $"{Strings.SidebarSubagentFailed}：{reason}"
					: Strings.SidebarSubagentFailed;
				return new(Strings.SidebarSubagentFailed, suffix.Length > 0 ? $"{detail} · {suffix}" : detail, AppStyles.RoleError);
			}

			if (entry.IsActive)
			{
				var state = entry.State == SubagentState.Starting ? Strings.SidebarSubagentStarting : Strings.SidebarSubagentRunning;
				return new(Strings.SidebarSessionRunning, suffix.Length > 0 ? $"{state} · {suffix}" : state, AppStyles.RoleInfo);
			}

			if (entry.Suppressed || entry.SteerPending)
			{
				return new(suffix, suffix, AppStyles.RoleWarning);
			}

			if (entry.ChangedFiles > 0)
			{
				return new(Strings.SidebarSubagentFiles(entry.ChangedFiles), Strings.SidebarSubagentChanged(entry.ChangedFiles), null);
			}

			return entry.MayWrite ? new(string.Empty, Strings.SidebarSubagentMayWrite, null) : SidebarStatus.None;
		}

		var streaming = _sessionActivity.Get(item.Id) is { Streaming: true };
		if (_subagentSummaries.TryGetValue(item.Id, out var summary))
		{
			if (summary.Awaiting > 0)
			{
				return new(Strings.SidebarWaiting, Strings.SidebarSubagentChildrenAwaiting(summary.Awaiting), AppStyles.RoleWarning);
			}

			if (summary.Active > 0)
			{
				return new(Strings.SidebarSessionRunning, Strings.SidebarSubagentChildrenRunning(summary.Active), AppStyles.RoleInfo);
			}

			// 运行优先于改动：子代理改了文件、父会话还在写下一轮时，最急的是「它没停」。
			if (streaming)
			{
				return new(Strings.SidebarSessionRunning, Strings.SidebarSessionRunning, AppStyles.RoleInfo);
			}

			if (summary.Changed > 0)
			{
				return new(Strings.SidebarSubagentFiles(summary.Changed), Strings.SidebarSubagentChanged(summary.Changed), null);
			}
		}

		if (_sessionActivity.Get(item.Id) is { } activity)
		{
			if (activity.Streaming)
			{
				return new(Strings.SidebarSessionRunning, Strings.SidebarSessionRunning, AppStyles.RoleInfo);
			}

			if (activity.ChangedFiles > 0)
			{
				return new(Strings.SidebarSubagentFiles(activity.ChangedFiles), Strings.SidebarSubagentChanged(activity.ChangedFiles), null);
			}
		}

		return SidebarStatus.None;
	}

	/// 父行的子项计数：子代理与关联会话分开，用户在侧栏就知道这一行下面有什么。
	private static string ChildCounts(SessionTreeEntry entry)
	{
		if (entry.Children.Count == 0)
		{
			return string.Empty;
		}

		var subagents = 0;
		var linked = 0;
		foreach (var child in entry.Children)
		{
			if (child.Kind == SessionChildKind.Subagent)
			{
				subagents++;
			}
			else
			{
				linked++;
			}
		}

		return Strings.SidebarChildCounts(subagents, linked);
	}

	/// 递归建侧栏会话行：子代理/关联子会话挂在父会话下面。
	private TreeViewNode SessionNode(SessionTreeEntry entry, DesktopPreference preference)
	{
		var children = entry.Children.Select(child => SessionNode(child, preference)).ToArray();
		var row = BuildSessionRow(entry.Item, ChildCounts(entry), preference);
		return new TreeViewNode(row.Title, children, row);
	}

	private void OnSessionSelected(object? item)
	{
		if (_restoringSelection)
		{
			return;
		}

		// 事件带的是刚选中的节点；不能去读另一个（可能隐藏的）树的选中项，
		// 否则在「对话」里点一行会被忽略。
		if (item is not TreeViewNode { Tag: SidebarSessionRow { Item: var selected } })
		{
			return;
		}

		_nameBox.Text = selected.Name;

		// 子代理的会话可能正在 hub 里跑：先挂活的会话或激活已有标签，
		// 直接按文件打开会得到一份不会更新的快照。
		if (TryActivateTab(selected.Id))
		{
			return;
		}

		if (_detachedChildren.ContainsKey(selected.Id))
		{
			_ = ActivateSessionAsync(selected.Id);
			return;
		}

		// 打开失败由会话面板上的加载卡片就地显示，这里不抢话。
		OpenSessionPath(selected.Path);
	}

	private void OpenSessionFromSearch(SessionListItem item) => OpenSessionFromSearch(item, null);

	private void OpenContentHitFromSearch(SessionListItem item, string? query) =>
		OpenSessionFromSearch(item, query);

	private void OpenSessionFromSearch(SessionListItem item, string? query)
	{
		_nameBox.Text = item.Name;
		_pendingRevealPath = query is { Length: > 0 } ? item.Path : null;
		_pendingRevealQuery = query;

		if (TryActivateTab(item.Id))
		{
			RevealPendingSearchHit(CurrentTab());
			return;
		}

		if (_detachedChildren.ContainsKey(item.Id))
		{
			_ = ActivateSessionAsync(item.Id);
			return;
		}

		OpenSessionPath(item.Path);
	}

	private SessionListItem? SelectedSession()
	{
		var tree = _projectsTab ? _sessionTree : _chatsTree;
		if (tree.SelectedNode?.Tag is not SidebarSessionRow { Item: var selected })
		{
			return null;
		}

		// 列表重建或分段切换后，旧节点可能已不属于当前分段：只接受属于它的会话。
		return SessionGroups.IsChat(selected, _chatWorkspace) == !_projectsTab ? selected : null;
	}

	private void RenameSelected() => _ = RenameSelectedAsync();

	/// 改名要读完整份会话才能追加一条 <c>session_info</c>，大文件不能在 UI 线程读；
	/// 只有确实需要等一会儿（>2 MB）才弹加载提示，小会话直接后台跑完避免闪烁。
	private async Task RenameSelectedAsync()
	{
		var path = _renamingPath ?? SelectedSession()?.Path;
		if (path is null)
		{
			_banner.Text(Strings.SelectSessionFirst);
			return;
		}

		var name = _nameBox.Text?.Trim();
		// 小会话瞬间就完成，不必闪一下卡片；出错时才把错误显示到会话面板上。
		var card = File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024;
		var shown = false;
		try
		{
			if (card) _sessionLoading.Begin(Strings.RenamingSession);
			await Task.Run(() => _catalog.Rename(path, name)).ConfigureAwait(true);
			_renamingPath = null;
			RefreshSessions(force: true);

			foreach (var tab in _tabEntries.OfType<SessionTab>().Where(tab => tab.Session.Session.SessionFile == path))
			{
				tab.RefreshTitle();
			}

			foreach (var dormant in _tabEntries.OfType<DormantTab>().Where(tab => tab.Path == path))
			{
				// 清空名字后标题要从会话首条消息重算；休眠壳拿不到内容，等冷恢复时再校正。
				if (!string.IsNullOrWhiteSpace(name))
				{
					dormant.Title = name;
				}
			}

			_nameBox.IsVisible(false);
			UpdateTabHeaders();
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Rename session", ex);
			_sessionLoading.Fail(Strings.RenameSessionFailedTitle, ex.Message);
			shown = true;
		}
		finally
		{
			if (card && !shown) _sessionLoading.Complete();
		}
	}

	private async Task DeleteSelectedAsync()
	{
		var selected = SelectedSession();
		if (selected is null)
		{
			_banner.Text(Strings.SelectSessionFirst);
			return;
		}

		if (!await MessageBox.ConfirmAsync(Strings.DeleteConfirm(selected.Display)))
		{
			return;
		}

		try
		{
			// 先关掉对应标签，避免继续往已移走的文件追加。删除已确认过，不再为子代理弹第二次。
			var open = _tabEntries.OfType<SessionTab>().Where(tab => tab.Session.Session.SessionFile == selected.Path).ToList();
			foreach (var tab in open)
			{
				var id = SessionIdOf(tab);
				// 先关标签（这会停掉还在跑的子代理），再摘运行记录：
				// Forget 只接受终态，顺序反过来会漏掉正在跑的那条。
				await CloseTabAsync(tab, confirmRunningSubagents: false).ConfigureAwait(true);
				if (_subagentStatus.TryGet(id, out var entry))
				{
					StopAndForgetSubagent(entry.ParentSessionId, id);
				}

				_subagentStatus.RemoveSession(id);
			}

			foreach (var dormant in _tabEntries.OfType<DormantTab>().Where(tab => tab.Path == selected.Path).ToArray())
			{
				CloseDormantTab(dormant);
			}

			var moved = _catalog.Delete(selected.Path);
			RemoveComposerDraft(selected.Path);
			RefreshSessions(force: true);
			_banner.Text(Strings.Deleted(moved));
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Archive session", ex);
			_banner.Text(Strings.OpenSessionFailed(ex.Message));
		}
	}

	private void CloseTab(SessionTab tab) => _ = CloseTabAsync(tab);

	/// 从标签栏、侧栏与右侧面板里摘掉一个标签，不碰会话本身。
	private void RemoveTabFromStrip(SessionTab tab)
	{
		var index = _tabEntries.IndexOf(tab);
		if (index < 0)
		{
			return;
		}

		if (ReferenceEquals(_lastSessionTab, tab))
		{
			_lastSessionTab = _tabEntries.OfType<SessionTab>().FirstOrDefault(other => !ReferenceEquals(other, tab));
		}

		_tabEntries.RemoveAt(index);

		if (index < _tabControl.Tabs.Count)
		{
			_tabControl.RemoveTabAt(index);
		}

		// 关掉这个会话自己的面板：从宿主摘下并释放它可能启动的伪终端。
		if (_sessionPanels.Remove(tab, out var panel))
		{
			panel.View.IsVisible(false);
			_panelHost.Remove(panel.View);
			panel.Dispose();
		}
	}

	/// 关一个标签；返回 false 表示用户取消了（只在确认子代理时会发生）。
	private async Task<bool> CloseTabAsync(SessionTab tab, bool confirmRunningSubagents = true)
	{
		if (!_tabEntries.Contains(tab))
		{
			return false;
		}

		// 关父标签会停掉没有自己标签的子代理：先问一句，不让人以为任务还在后台跑。
		// 批量关闭与删除会话已经确认过一次，由调用方传 false 跳过。
		var running = confirmRunningSubagents && !tab.DetachedSession && tab.Session.Subagents is { } subagents
			? subagents.ActiveRunCount()
			: 0;
		if (running > 0 && !await MessageBox.ConfirmAsync(Strings.SubagentCloseConfirm(running)))
		{
			return false;
		}

		// 会话 id 与父会话文件在关标签前记下：CloseAsync 会收尾并释放会话，之后不宜再读它的状态。
		var sessionId = SessionIdOf(tab);
		var sessionFile = tab.Session.Session.SessionFile;
		RemoveTabFromStrip(tab);

		if (tab.DetachedSession)
		{
			// 详情标签只是视图：关掉不停子会话，提问回到父标签。
			tab.DisposeView();
			if (_detachedChildren.TryGetValue(sessionId, out var child))
			{
				child.Host.DetachTab();
				if (FindTabBySessionFile(child.ParentFile) is { } parent)
				{
					child.Host.AttachParent(parent, child.Name, sessionId);
				}
			}

			UpdateStatus();
			return true;
		}

		// 父标签关闭：没有标签的子代理无处投递，连会话一起收掉（与关子标签同义）。
		DisposeDetachedChildrenOf(sessionFile);
		// 索引也要清：否则关掉的父会话在侧栏还挂着「2 个子代理在跑」。
		_sessionActivity.Remove(sessionId);
		if (_subagentStatus.RemoveParent(sessionId) && _sessionsLoaded)
		{
			FilterSessions();
		}

		await tab.CloseAsync();
		SoundAlerts.Shared.Forget(sessionId);
		Diagnostics.ScheduleReclaim();
		UpdateStatus();
		return true;
	}

	/// 按父会话文件回收这一族无标签子会话：先摘掉可能开着的详情标签，再释放会话。
	private void DisposeDetachedChildrenOf(string? parentFile)
	{
		if (parentFile is not { Length: > 0 } || _detachedChildren.Count == 0)
		{
			return;
		}

		List<string> doomed = [];
		foreach (var (id, child) in _detachedChildren)
		{
			if (string.Equals(child.ParentFile, parentFile, StringComparison.Ordinal))
			{
				doomed.Add(id);
			}
		}

		foreach (var id in doomed)
		{
			DisposeDetachedChild(id);
		}
	}

	private void DisposeDetachedChild(string sessionId)
	{
		if (!_detachedChildren.Remove(sessionId, out var child))
		{
			return;
		}

		_sessionActivity.Remove(sessionId);

		// 窗口关闭时标签会被统一 Dispose，没必要也不宜再去动已关窗口的标签栏。
		if (!_sessionHostClosed)
		{
			foreach (var entry in _tabEntries.OfType<SessionTab>().ToArray())
			{
				if (entry.DetachedSession && string.Equals(SessionIdOf(entry), sessionId, StringComparison.Ordinal))
				{
					RemoveTabFromStrip(entry);
					entry.DisposeView();
				}
			}
		}

		child.Host.DetachParent();
		if (child.Session is not { } session)
		{
			return;
		}

		// 先中止：正在等回答的那一轮要拿到取消，别让工具结果写进一个已释放的会话。
		try
		{
			session.Abort();
		}
		catch (ObjectDisposedException)
		{
			// 已经收掉了。
		}

		session.Dispose();
	}

	/// 子代理的问题先留给父会话自己回答（它通常正阻塞在 <c>wait_subagents</c> 上）；
	/// 过一会儿还没人答，再摊到父标签的问询卡上让用户回答。谁先答谁算数。
	private async Task EscalateQuestionAsync(SessionTab owner, SubagentHub hub, SubagentRun run)
	{
		try
		{
			await Task.Delay(QuestionEscalationDelay).ConfigureAwait(false);
		}
		catch (Exception)
		{
			return;
		}

		Dispatch(() => _ = ShowQuestionToUserAsync(owner, hub, run));
	}

	private async Task ShowQuestionToUserAsync(SessionTab owner, SubagentHub hub, SubagentRun run)
	{
		if (_sessionHostClosed || !_tabEntries.Contains(owner))
		{
			return;
		}

		if (hub.PendingQuestion(run.SessionId) is not { } question)
		{
			// 父会话已经回答了，或者问题已经超时。
			return;
		}

		using var cancel = new CancellationTokenSource();
		void OnAnswered(SubagentRun answered)
		{
			if (!string.Equals(answered.SessionId, run.SessionId, StringComparison.Ordinal))
			{
				return;
			}

			try
			{
				cancel.Cancel();
			}
			catch (ObjectDisposedException)
			{
				// 卡片已经收尾：事件是迟到的，忽略。
			}
		}

		hub.QuestionAnswered += OnAnswered;
		try
		{
			// 这不是子代理直接问用户（ask_question），是 ask_parent 升级：先说明原委，
			// 用户才知道自己在替父会话回答，不会把它当成子代理越权提问。
			var body = question.Options.Count > 0
				? string.Concat(question.Text, "\n\n可选项：", string.Join(" / ", question.Options))
				: question.Text;
			var prompt = string.Concat(Strings.ParentQuestionEscalated(run.Name), "\n\n", body);
			AskQuestion ask = new("q1", "input", prompt, null, null, null);
			var raw = await owner.AskPanel
				.ShowAsync([ask], review: false, cancel.Token, source: run.Name, alertSessionId: run.SessionId)
				.ConfigureAwait(true);
			if (raw is null)
			{
				return;
			}

			var answers = AskQuestions.ParseResponse(raw, [ask]).Answers;
			if (answers.Count > 0 && answers[0].Value is JsonValue value && value.TryGetValue<string>(out var text) &&
				text.Trim() is { Length: > 0 } answer)
			{
				hub.AnswerQuestion(run.SessionId, answer);
			}
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Escalate subagent question", ex);
		}
		finally
		{
			hub.QuestionAnswered -= OnAnswered;
		}
	}

	private static readonly TimeSpan QuestionEscalationDelay = TimeSpan.FromSeconds(20);

	/// 空闲回收：子代理一回合做完就释放会话对象，条目、文件与卡片都留着。
	/// 子代理基本一次性，结果投递后活会话只剩内存开销；打开转录或再发消息按文件冷恢复。
	private void EnsureDetachedSweep()
	{
		if (_detachedSweep is { } timer)
		{
			timer.Start();
			return;
		}

		// 5 秒扫一拍：回收落在回合结束后 0–5 秒，又不用在回合收尾的同一拍里销毁会话。
		var created = new DispatcherTimer(TimeSpan.FromSeconds(5));
		created.Tick += SweepDetachedChildren;
		_detachedSweep = created;
		created.Start();
	}

	private void SweepDetachedChildren()
	{
		if (_sessionHostClosed || _detachedChildren.Count == 0)
		{
			_detachedSweep?.Stop();
			return;
		}

		foreach (var (id, child) in _detachedChildren.ToArray())
		{
			if (child.Session is null)
			{
				// 已回收：条目留着当冷恢复入口，不再持有会话对象。
				continue;
			}

			if (child.Session.IsDisposed)
			{
				// 回收已完成：把会话引用摘掉，不然整份转录会吊到父标签关闭。
				_detachedChildren[id] = child with { Session = null };
				continue;
			}

			// 详情标签开着时会话在用：不回收。
			if (FindTabBySessionId(id) is not null)
			{
				continue;
			}

			if (!child.Hub.IsIdle(id))
			{
				continue;
			}

			// Dispose 会 flush 会话文件并退订：放后台，别占一帧；上一拍卸下的条目已在前面跳过。
			var hub = child.Hub;
			_ = Task.Run(() =>
			{
				if (hub.UnloadSession(id))
				{
					// 提示音状态是 UI 线程的普通字典：后台线程直接 Forget 会把桶链写坏。
					Dispatch(() => SoundAlerts.Shared.Forget(id));
					AppLog.For<MainWindow>().ZLogInformation($"Subagent session unloaded after its turn: child={id}");
				}
			});
		}

		// 条目还留着当冷恢复入口，但都只有会话文件了：停表，下次挂载/冷恢复再起。
		if (_detachedChildren.Values.All(static child => child.Session is null))
		{
			_detachedSweep?.Stop();
		}
	}

	/// 把已登记、但没有标签的子代理挂成标签（卡片或侧栏点「打开」）。返回 false 表示没有活会话。
	/// 会话已被空闲回收时先让 hub 按文件冷恢复，保持同一时刻只有一份会话对象。
	private async Task<bool> TryAttachDetachedChildAsync(string sessionId)
	{
		if (_sessionHostClosed || !_detachedChildren.TryGetValue(sessionId, out var child))
		{
			return false;
		}

		// 冷恢复与后台扫描可能交错：扫到终态会立刻回收，所以恢复了再确认一次。
		for (var attempt = 0; attempt < 2 && child.Session is null or { IsDisposed: true }; attempt++)
		{
			var reopened = await child.Hub.ReopenForViewAsync(sessionId, CancellationToken.None).ConfigureAwait(true);
			if (reopened is null || reopened.IsDisposed)
			{
				// 文件没了或打不开：退回按文件打开，让会话面板就地报错。
				return false;
			}

			// 冷恢复走的是宿主，登记表可能已经被新的界面宿主与条目替换：以表里的为准。
			if (!_detachedChildren.TryGetValue(sessionId, out child))
			{
				return false;
			}

			if (!ReferenceEquals(child.Session, reopened))
			{
				child = child with { Session = reopened };
				_detachedChildren[sessionId] = child;
			}
		}

		if (child.Session is not { IsDisposed: false })
		{
			return false;
		}

		// 冷恢复的会话也要参与空闲回收：表停了就重新起一拍。
		EnsureDetachedSweep();

		if (TryActivateTab(sessionId))
		{
			return true;
		}

		var tab = AttachTab(child.Session);
		tab.DetachedSession = true;
		tab.UiHost = child.Host;
		child.Host.Attach(tab);
		UpdateTabHeaders();
		// 不刷新侧栏：这条子会话的文件早就在目录里，建标签不改任何列表内容。
		var index = _tabEntries.IndexOf(tab);
		if (index >= 0)
		{
			_tabControl.SelectedIndex = index;
		}

		return true;
	}

	private SessionTab? FindTabBySessionId(string sessionId)
	{
		foreach (var entry in _tabEntries)
		{
			if (entry is SessionTab candidate && string.Equals(SessionIdOf(candidate), sessionId, StringComparison.Ordinal))
			{
				return candidate;
			}
		}

		return null;
	}


	/// 提示音的窗口侧接线：焦点门控（仅失焦提醒）与「谁在报告状态」。
	/// 设置从 desktop.json 实时读取，所以设置页改完立即生效，不需要重开窗口。
	private void WireSoundAlerts()
	{
		var alerts = SoundAlerts.Shared;
		// 焦点是实时状态：每次判定时读 IsActive，比维护一个布尔副本少一处可能过期的地方。
		// 会话侧的基线由 AttachTab 后第一次 StateChanged 建立（Observe 首帧只记状态、不响）。
		alerts.IsWindowFocused = () => IsActive;
	}

	private static string SessionIdOf(SessionTab tab) =>
		tab.Session.Session.SessionId is { Length: > 0 } id ? id : tab.Title;


	private void OpenSessionPath(string path) => _ = OpenSessionPathAsync(path);

	/// 仅供 --ui-smoke scroll-sweep：打开 fixture 目录里最新的会话，然后让会话标签分步滚动，
	/// 供外部脚本逐帧截图排查「长消息部分情况下渲染消失」。
	private async Task RunScrollSweepSmokeAsync()
	{
		var dir = SessionPaths.GetDefaultSessionDir(_cwd);
		var file = Directory.Exists(dir)
			? new DirectoryInfo(dir).GetFiles("*.jsonl").OrderByDescending(static item => item.Name, StringComparer.Ordinal).FirstOrDefault()
			: null;
		if (file is null)
		{
			Console.WriteLine("sweep-missing-session");
			return;
		}
		await OpenSessionPathAsync(file.FullName);
		if (CurrentTab() is { } tab)
		{
			tab.PrepareScrollSweepSmoke();
		}
	}

	/// 打开会话。长会话（几十 MB、数万行）解析要近一秒，聊天记录投影再要 200+ 毫秒，
	/// 这些都放到后台线程，期间用 BusyIndicator 显示读取进度；UI 线程只建标签页。
	private async Task OpenSessionPathAsync(string path, DormantTab? resume = null)
	{
		var resolved = resume?.Path ?? Path.GetFullPath(path);
		if (resume is not null)
		{
			if (!_tabEntries.Contains(resume))
			{
				return;
			}

			resume.Restoring = true;
		}
		else
		{
			if (SelectOpenTab(resolved) is { } existing)
			{
				RevealPendingSearchHit(existing);
				return;
			}

			if (FindDormantTabByPath(resolved) is { } dormant)
			{
				SelectDormantTab(dormant);
				return;
			}
		}

		// 解析期间重复点击同一份文件：忽略，不排队再读一遍。
		if (!_openingSessions.Add(resolved))
		{
			return;
		}

		Interlocked.Increment(ref _pendingSessionOpens);

		var name = Path.GetFileNameWithoutExtension(resolved);
		// 加载提示就在会话面板中央，不带中止按钮；只有窗口关闭才中断后台读取。
		var token = _sessionAbort.Token;
		_sessionLoading.Begin(Strings.OpeningSession(name));
		// 中途取消或报错时，已经建好的会话要释放（它持有会话文件的写入句柄）。
		(CodingAgentSession Session, ChatViewModel Chat, SessionStatisticsDisplay Statistics)? prepared = null;
		var shown = false;
		try
		{
			var progress = new UiProgress<SessionReadProgress>(value =>
			{
				// 长度未知时用不定进度，但行数仍然汇报，别让卡片看起来卡死。
				_sessionLoading.Update(
					value.TotalBytes <= 0
						? Strings.OpeningSessionLines(value.Lines)
						: Strings.OpeningSessionProgress(name, (int)Math.Round(value.Fraction * 100), value.Lines),
					value.TotalBytes <= 0 ? null : value.Fraction);
			});

			// 外部会话的头部可能没有 cwd；桌面用当前项目兜底，不用守护进程的启动目录。
			var lines = 0;
			var counting = new UiProgress<SessionReadProgress>(value => Volatile.Write(ref lines, value.Lines));
			var read = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
			// 启动预解析命中同一个文件时直接接手，不再重读几十 MB。
			SessionManager? manager = null;
			if (resume is null && _prefetchedOpen is { } prefetched &&
				string.Equals(prefetched.Path, resolved, StringComparison.Ordinal))
			{
				_prefetchedOpen = null;
				manager = prefetched.Manager;
				if (read is not null)
				{
					Diagnostics.Record("session.open.read", 0, "prefetched=true");
				}
			}

			manager ??= await Task.Run(
				() =>
				{
					var opened = _catalog.Open(resolved, _cwd, Composite(progress, counting), token);
					if (read is not null)
					{
						Diagnostics.Record("session.open.read", read,
							$"bytes={new FileInfo(resolved).Length}, lines={Volatile.Read(ref lines)}, entries={opened.Entries.Count}");
					}

					return opened;
				}, token).ConfigureAwait(true);

			// 环境解析会写横幅，留在 UI 线程；建会话与投影聊天记录放后台。
			var environment = EnvironmentFor(manager.Cwd);
			var extraTools = McpToolsFor(manager.Cwd);
			// 问询卡片需要标签的视图来定位窗口，因此先建宿主、构造会话，再把视图挂回去。
			var uiHost = new DesktopUiHost();
			_sessionLoading.Update(Strings.PreparingSession, null);
			var prepare = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
			prepared = await Task.Run(
				() =>
				{
					var session = environment.CreateSession(
						_arguments, manager.Cwd, session: manager, extraTools: extraTools,
						recordInitialThinkingLevel: false, uiHost: uiHost, preferredModel: RememberedModel(environment),
						linkedSessionHost: LinkedSessionsHost, subagentHost: SubagentSessionsHost,
						worktreeHost: _worktreeHost);
					ApplyPendingNamespaces(session);
					// 聊天记录投影是纯模型工作（无 UI 依赖），提前在后台做完，标签页直接接手。
					var chat = new ChatViewModel();
					chat.Attach(session);
					var rows = chat.Entries().Count;
					// 状态条那一段（真实用量、上下文估算、轮数）以前在 UI 线程首帧算，长会话要 150+ 毫秒；
					// 现在连着投影一起在后台算好，标签页接手就是现成的。
					var statistics = SessionStatisticsDisplay.Create(session);
					if (prepare is not null)
					{
						Diagnostics.Record("session.open.prepare", prepare,
							$"entries={rows}, messages={session.Messages.Count}");
					}

					return (session, chat, statistics);
				},
				token).ConfigureAwait(true);

			OpenPreparedSession(prepared.Value.Session, uiHost, prepared.Value.Chat, prepared.Value.Statistics, resume);
			prepared = null;
		}
		catch (OperationCanceledException)
		{
			// 关窗导致的中断：没有界面可读，只记日志。
			AppLog.For<MainWindow>().ZLogInformation($"Session open cancelled: {resolved}");
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Open session", ex);
			if (resume is not null && !_tabEntries.Contains(resume))
			{
				// 恢复途中标签已被用户关掉：错误不再挂到别的标签上。
			}
			else
			{
				if (resume is not null)
				{
					RemoveDormantEntry(resume);
				}

				// 错误就地显示在准备阶段的会话面板上，不再挤到横幅里。
				_sessionLoading.Fail(Strings.OpenSessionFailedTitle, ex.Message);
				shown = true;
			}
		}
		finally
		{
			if (prepared is { } leftover)
			{
				leftover.Chat.Dispose();
				leftover.Session.Dispose();
			}

			// shown 时 Fail 已经落账，这里不再减一次。
			if (!shown) _sessionLoading.Complete();
			_openingSessions.Remove(resolved);
			Interlocked.Decrement(ref _pendingSessionOpens);
		}
	}

	/// 需要侧栏数据时才加载（展开侧栏、打开搜索、或需要按置顶顺序选首个会话）。
	/// 重复调用共用同一个在途任务，展开-收起-再展开不会重复扫描。
	private Task EnsureSessionsLoadedAsync()
	{
		if (_sessionsLoaded) return Task.CompletedTask;
		if (_sessionsLoad is { } running) return running;
		var task = LoadSessionsAsync(DesktopPreference.Load());
		_sessionsLoad = task;
		return task;
	}

	private async Task LoadSessionsAsync(DesktopPreference preference)
	{
		// 扫描期间先说明在干什么，避免展开侧栏看到空列表以为没有会话。
		ShowSidebarScanning();
		IReadOnlyList<SessionListItem> listed;
		IReadOnlyList<LinkedSessionLink> links;
		try
		{
			(listed, links) = await Task.Run(
				() => (_catalog.List(), LinkedSessionStore.Load().Links)).ConfigureAwait(true);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "List sessions", ex);
			_sessionsLoad = null;
			UpdateSidebarEmptyHints();
			return;
		}

		_sessionsLoaded = true;
		_sessionsLoad = null;
		UpdateSidebarEmptyHints();

		ApplySessions(listed, preference, links);

		// 搜索可能先于列表打开：拿到数据后按当前关键字重跑一次。
		_sessionSearch.Reload();
	}

	/// 搜索弹窗的会话来源：后台扫一次全量列表（摘要缓存命中时只是 stat 一遍目录），
	/// 结果缓到下次侧栏刷新。
	private Task<IReadOnlyList<SessionListItem>> SearchSessionsAsync()
	{
		if (_searchSessionsTask is { } running)
		{
			return running;
		}

		var task = Task.Run(() => _catalog.List(limit: int.MaxValue));
		_searchSessionsTask = task;
		return task;
	}

	private async Task WaitForSidebarAsync(int timeoutMs = 30_000)
	{
		await Task.WhenAny(EnsureSessionsLoadedAsync(), Task.Delay(timeoutMs)).ConfigureAwait(false);
	}

	/// 等待在途的后台打开结束。会话打开改成异步后，启动时「立刻就有标签页」不再成立；
	/// 自检与演练流程要显式等待，否则满载机器上会读到空标签页。
	private async Task WaitForSessionOpensAsync(int timeoutMs = 30_000)
	{
		var waited = 0;
		while (Volatile.Read(ref _pendingSessionOpens) > 0 && waited < timeoutMs)
		{
			await Task.Delay(25).ConfigureAwait(false);
			waited += 25;
		}
	}

	/// 把多个进度消费者合成一个：<c>Diagnostics</c> 需要行数，界面需要百分比，
	/// 但 <see cref="SessionManager"/> 只接受一个 <see cref="IProgress{T}"/>。
	private static IProgress<SessionReadProgress> Composite(
		IProgress<SessionReadProgress> first, IProgress<SessionReadProgress> second) =>
		new Combiner(first, second);

	private sealed class Combiner(
		IProgress<SessionReadProgress> first, IProgress<SessionReadProgress> second) : IProgress<SessionReadProgress>
	{
		public void Report(SessionReadProgress value)
		{
			first.Report(value);
			second.Report(value);
		}
	}

	private SessionTab? SelectOpenTab(string path)
	{
		var existing = _tabEntries.OfType<SessionTab>().FirstOrDefault(tab => tab.Session.Session.SessionFile == path);
		if (existing is null)
		{
			return null;
		}

		_tabControl.SelectedIndex = _tabEntries.IndexOf(existing);
		existing.FocusComposer();
		return existing;
	}

	private void OpenSession(SessionManager manager)
	{
		if (_environment is null)
		{
			return;
		}

		// 同一个会话文件只开一个标签（休眠标签也算已打开，切过去冷恢复即可）。
		var path = manager.SessionFile;
		if (path is not null)
		{
			if (SelectOpenTab(path) is not null)
			{
				return;
			}

			if (FindDormantTabByPath(path) is { } dormant)
			{
				SelectDormantTab(dormant);
				return;
			}
		}

		// 会话可能属于别的项目：为该工作目录准备（并缓存）一套环境，工具与会话一样以它的 cwd 为基准。
		var environment = EnvironmentFor(manager.Cwd);
		// 问询卡片需要标签的视图来定位窗口，因此先建宿主、构造会话，再把视图挂回去。
		var uiHost = new DesktopUiHost();
		var session = environment.CreateSession(_arguments, manager.Cwd, session: manager, extraTools: McpToolsFor(manager.Cwd),
			recordInitialThinkingLevel: false, uiHost: uiHost, preferredModel: RememberedModel(environment),
			linkedSessionHost: LinkedSessionsHost, subagentHost: SubagentSessionsHost, worktreeHost: _worktreeHost);
		ApplyPendingNamespaces(session);
		OpenPreparedSession(session, uiHost);
	}

	private void OpenPreparedSession(
		CodingAgentSession session, DesktopUiHost uiHost, ChatViewModel? chat = null,
		SessionStatisticsDisplay? statistics = null, DormantTab? resume = null)
	{
		var tabWatch = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
		// 取消令牌可能在投影跑完后才落地：窗口已经关了，直接释放，不建标签页。
		if (_sessionHostClosed)
		{
			chat?.Dispose();
			session.Dispose();
			return;
		}

		var resumeIndex = resume is null ? -1 : _tabEntries.IndexOf(resume);
		if (resume is not null && resumeIndex < 0)
		{
			// 恢复途中标签被关掉：已建好的会话与会话视图不再挂回任何位置。
			chat?.Dispose();
			session.Dispose();
			return;
		}

		var tab = AttachTab(
			session, chat, statistics, addToStrip: resume is null,
			panelSection: resume?.PanelSection ?? RightPanelSection.Files);
		uiHost.Attach(tab);
		tab.UiHost = uiHost;
		if (tabWatch is not null)
		{
			Diagnostics.Record("session.open.tab", tabWatch, $"messages={session.Messages.Count}");
		}

		AppLog.For<MainWindow>().ZLogInformation($"Session opened: session={session.Session.SessionId}");
		// 模型回退是启动期问题：不拦会话，但得让用户知道实际用的是哪个模型。
		foreach (var warning in session.Warnings)
		{
			Toasts.Show(this, warning);
		}

		if (ExtensionDiagnostics.Absorb(session) is > 0)
		{
			Toasts.Show(this, Strings.ExtensionDiagnosticsReported(ExtensionDiagnostics.Count));
		}

		if (resume is not null)
		{
			// 原位替换休眠壳：位置、页签顺序与其余标签不动，标题栏条目引用变了要整条重建。
			var wasSelected = resumeIndex < _tabControl.Tabs.Count && _tabControl.SelectedIndex == resumeIndex;
			_tabEntries[resumeIndex] = tab;
			if (resumeIndex < _tabControl.Tabs.Count)
			{
				_tabControl.Tabs[resumeIndex].Content = tab.View;
			}

			UiLifetime.Release(resume.Placeholder);
			QueueSubagentStatusRefresh();
			if (wasSelected)
			{
				_tabControl.SelectedIndex = resumeIndex;
			}

			UpdateTabHeaders();
			if (wasSelected)
			{
				UpdateStatus();
			}
			else
			{
				tab.SetActive(false);
			}

			tab.RestoreHibernationState(resume.State);
			if (resume.PanelOpen && _sessionPanels.TryGetValue(tab, out var restoredPanel))
			{
				restoredPanel.Show(resume.PanelSection);
			}

			if (wasSelected)
			{
				tab.FocusComposer();
				RevealPendingSearchHit(tab);
			}

			return;
		}

		_tabControl.SelectedIndex = _tabEntries.Count - 1;
		UpdateTabHeaders();
		UpdateStatus();
		tab.FocusComposer();
		RevealPendingSearchHit(tab);
	}

	/// 正文搜索命中后打开会话：只对同一个会话文件应用待定位的关键字，避免失败打开把词带到下一个标签。
	private void RevealPendingSearchHit(SessionTab? tab)
	{
		if (tab is null || _pendingRevealQuery is not { Length: > 0 } query)
		{
			return;
		}

		if (!string.Equals(tab.Session.Session.SessionFile, _pendingRevealPath, StringComparison.Ordinal))
		{
			return;
		}

		_pendingRevealPath = null;
		_pendingRevealQuery = null;
		tab.RevealText(query);
	}

	private SessionTab AttachTab(
		CodingAgentSession session, ChatViewModel? chat = null, SessionStatisticsDisplay? statistics = null,
		bool addToStrip = true, RightPanelSection panelSection = RightPanelSection.Files)
	{
		// 选择器与会话沿用同一启动环境，避免热重载后列出当前会话尚不能调用的新端点。
		// 源按 cwd 现查 EnvironmentFor：保存 models.json / auth.json 会清空 _environments，
		// 捕获环境实例会让已打开的标签停在旧目录，输入框的选择器看不到新模型。
		var environment = EnvironmentFor(session.Cwd);
		var tab = new SessionTab(session, environment.ListAvailableModels(_arguments.ApiKey), SessionTab.TitleFor(session),
			() => EnvironmentFor(session.Cwd).ListAvailableModels(_arguments.ApiKey), chat, statistics);
		// 选择器的刷新按钮重读 models.json：重建这个会话 cwd 的环境缓存。
		tab.SetModelSourceReload(() => ReloadModelsFor(session.Cwd));
		// 休眠恢复时把旧快照里的模型换到当前 registry 实例，拿到最新 thinkingLevelMap。
		tab.ModelResolver = model => EnvironmentFor(session.Cwd).Registry.Get(model.Provider, model.Id) ?? model;
		tab.TitleChanged += _ => UpdateTabHeaders();
		// 首轮发送前等 MCP direct 工具连上（pi 的 10 秒上限）；服务器在后台连接。
		tab.AwaitDirectMcpTools = async token =>
		{
			if (_mcp is { } connection)
			{
				await connection.WaitForDirectToolsAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
			}
		};
		// 子会话条点「打开」：按会话 id 激活标签；没有标签的子代理由 ActivateSessionAsync 现挂。
		tab.LinkedSessionOpenRequested += sessionId => _ = ActivateSessionAsync(sessionId);

		// 隔离副本的应用 / 丢弃要确认与 git，统一交给窗口。
		tab.WorktreeActionRequested += (owner, run, action) => _ = RunWorktreeActionAsync(owner, run, action);
		// 问询卡开关只影响页签标题上那个小圆点；不能搭 StateChanged 的顺风车，
		// 那条链路会顺带把会话列表重 stat 一遍。
		tab.AskChanged += _ => UpdateTabHeaders();
		// 子代理开始/结束等回答：父标签也显示圆点，并弹一次 toast。
		// toast 由 hub 的事件驱动，与子代理有没有标签无关。
		tab.SubagentAwaitChanged += _ => UpdateTabHeaders();
		tab.SubagentStatusChanged += UpdateTabHeaders;
		// 计划执行/目标运行的标记同时出现在页签与侧栏；模式变化不一定是 busy 边沿。
		tab.ModeChanged += _ =>
		{
			UpdateTabHeaders();
			RefreshSessions();
		};
		// 轮次推进不改变模式，但页签上的「目标 1/32」要跟着走。
		tab.GoalProgressChanged += _ => UpdateTabHeaders();
		if (session.Subagents is { } subagents)
		{
			// 事件来自子会话的事件派发线程：toast 与问询卡都要回 UI 线程，否则跨线程碰窗口。
			Action<SubagentRun> awaiting = run => Dispatch(() => Toasts.Show(this, Strings.SubagentAwaitingInput(run.Name)));
			var owner = tab;
			Action<SubagentRun> question = run => Dispatch(() => _ = EscalateQuestionAsync(owner, subagents, run));
			subagents.AwaitingChanged += awaiting;
			subagents.QuestionRaised += question;
			// 离开父标签后仍要能看出谁在跑、谁在等：状态边沿进窗口级索引，
			// 工具活动与 token 变化留在卡片里原地刷新。
			subagents.Changed += QueueSubagentStatusRefresh;
			tab.ViewDisposed += () =>
			{
				subagents.AwaitingChanged -= awaiting;
				subagents.QuestionRaised -= question;
				subagents.Changed -= QueueSubagentStatusRefresh;
			};
		}
		// 发过一条消息才记「上次用过的模型」（PiDeck 的 lastUsedModel），选而未发不算。
		tab.MessageSent += sent => RememberUsedModel(sent.Session.Model);
		// 草稿按会话落盘：关标签、退进程后重开还能接着写。
		AttachComposerDraft(tab);
		// 快捷消息浮层的「管理」：设置分区属于宿主，标签与起始页只发意图。
		tab.QuickMessagesSettingsRequested += _ => OpenQuickMessagesSettings();
		// 回合边沿：只在「跑完 → 空闲」那一次刷右侧面板。
		var wasStreaming = tab.IsStreaming;
		tab.StateChanged += _ =>
		{
			UpdateTabHeaders();
			// 提示音只关心「运行态 → 空闲」「无错误 → 有错误」这两条边沿，会话自己报即可。
			SoundAlerts.Shared.Observe(SessionIdOf(tab), tab.IsStreaming, tab.Chat.Error);
			var activityChanged = UpdateSessionActivity(tab);
			// 回合结束是 Git 面板最该更新的时刻：agent 刚改完一批文件，面板还停在上一轮。
			// 只在那一条边沿刷一次；流式中频繁的状态变化不碰面板。
			var streaming = tab.IsStreaming;
			if (wasStreaming && !streaming && _sessionPanels.TryGetValue(tab, out var endedPanel))
			{
				endedPanel.Refresh(auto: true);
			}

			wasStreaming = streaming;
			if (!tab.IsStreaming)
			{
				RefreshSessions();
			}
			else if (activityChanged && _sessionsLoaded)
			{
				// 开始流式：侧栏的「运行中」要立刻出现；结束时 RefreshSessions 会重建。
				FilterSessions();
			}
		};
		tab.Forked += _ => RefreshSessions(force: true);
		// 编辑重发会原地重写会话文件（墓碑截断）：不换文件，但长度/内容都变了，
		// 侧栏摘要缓存要先失效，否则会沿用截断前的预览与条目数。
		tab.Rewritten += rewritten =>
		{
			_catalog.Invalidate(rewritten.Session.Session.SessionFile);
			RefreshSessions(force: true);
		};

		if (!_tabsWindowVisible || WindowState == WindowState.Minimized) tab.SetWindowVisible(false);
		if (addToStrip)
		{
			_tabEntries.Add(tab);
			AddTab(header: null!, content: tab.View, entry: tab);
			// 不切选中的新标签（关联会话、子代理标签）先熄火：否则后台也跑状态心跳与整帧渲染。
			if (_tabControl.SelectedIndex != _tabEntries.Count - 1)
			{
				tab.SetActive(false);
			}

			// 重启后已结束的子代理也要进索引：侧栏后缀与命令面板不等到下一次工具事件。
			QueueSubagentStatusRefresh();
		}

		// 这个会话自己的右侧面板：文件 / Git / 轨迹 / 检查点都以它的工作目录为基准，默认收起。
		// 面板视图挂在共享宿主里，切换会话只切可见性，终端等状态不会丢。
		var panel = new RightPanel(
			() => session.WorkingDirectory,
			CreateGitAssistant(session, environment),
			OpenGitAssistantSettings,
			panelSection,
			openSessionIn: NewSessionIn,
			quoteToComposer: tab.AppendToComposer,
			worktreeInUse: IsWorktreeInUse,
			attachTitleBarDrag: AttachTitleBarDrag);
		panel.BindTrajectory(() => tab.TrajectorySnapshot());
		panel.SetHeaderRightInset(_panelHeaderRightInset);
		_sessionPanels[tab] = panel;
		_panelHost.Children(panel.View);
		panel.View.IsVisible(false);

		// 进入/退出副本会换当前目录：面板与标签上的副本标记一起跟上。
		// 会话可能比标签活得久（无标签子会话被 hub 保留）：关标签时要能摘掉这个订阅。
		Action<string> workingDirectoryChanged = _ => Dispatch(() =>
		{
			if (_sessionPanels.TryGetValue(tab, out var current))
			{
				current.WorkingDirectoryChanged();
			}

			tab.RefreshWorktreeState();
		});
		session.WorkingDirectoryChanged += workingDirectoryChanged;
		tab.ViewDisposed += () => session.WorkingDirectoryChanged -= workingDirectoryChanged;

		// 副本标记点开 Git 面板：切到该标签再展开，避免打开的是上一个会话的面板。
		tab.RightPanelRequested += (owner, section) =>
		{
			if (CurrentTab() == owner)
			{
				SetRightPanel(open: true, section);
			}
		};
		EnsureHibernateSweep();

		return tab;
	}

	/// 命令面板里停止一个子代理：按父会话找到 hub，子会话可能没有标签。
	private void StopSubagentFromPalette(string parentSessionId, string sessionId)
	{
		foreach (var tab in _tabEntries.OfType<SessionTab>())
		{
			if (!string.Equals(SessionIdOf(tab), parentSessionId, StringComparison.Ordinal) ||
				tab.Session.Subagents is not { } hub)
			{
				continue;
			}

			var outcome = hub.Stop(sessionId);
			if (!outcome.Ok)
			{
				Toasts.Show(this, outcome.Text);
			}

			return;
		}
	}

	/// 切到某个会话的标签（关联会话的「打开」）。找不到时返回 false；
	/// 侧栏快照里没有时先后台重扫一次目录再找（重扫不能占 UI 线程）。
	internal async Task<bool> ActivateSessionAsync(string sessionId)
	{
		if (TryActivateTab(sessionId) || await TryAttachDetachedChildAsync(sessionId).ConfigureAwait(true))
		{
			return true;
		}

		if (_detachedChildren.ContainsKey(sessionId))
		{
			// 是 hub 管的子代理，但活会话打不开：按文件再开一份就成了同一文件的两个写者。
			// 让用户重试（再点一次会重新冷恢复），不落到下面的文件打开。
			AppLog.For<MainWindow>().ZLogWarning($"Detached subagent session could not be reopened: child={sessionId}");
			if (!_sessionHostClosed)
			{
				Toasts.Show(this, Strings.SessionOpenFailed);
			}

			return false;
		}

		// 标签没开（重启后子代理条里的历史项）：从侧栏目录里找到会话文件再打开。
		// 目录可能是启动时那次扫描的快照，先按当前快照找，找不到就重扫一次。
		var item = FindSessionItem(sessionId);
		if (item is null)
		{
			await RefreshSessionsAsync().ConfigureAwait(true);
			item = _sessionHostClosed ? null : FindSessionItem(sessionId);
		}

		if (item is null)
		{
			// 子代理的会话文件被删了（或目录快照过期）：点「打开」不能毫无反应。
			if (!_sessionHostClosed)
			{
				Toasts.Show(this, Strings.SessionOpenFailed);
			}

			return false;
		}

		OpenSessionPath(item.Path);
		return true;
	}

	private SessionTab? FindTabBySessionFile(string? sessionFile)
	{
		if (sessionFile is not { Length: > 0 })
		{
			return null;
		}

		foreach (var entry in _tabEntries)
		{
			if (entry is SessionTab candidate &&
				string.Equals(candidate.Session.Session.SessionFile, sessionFile, StringComparison.Ordinal))
			{
				return candidate;
			}
		}

		return null;
	}

	private bool TryActivateTab(string sessionId)
	{
		var tab = _tabEntries.OfType<SessionTab>()
			.FirstOrDefault(candidate => string.Equals(SessionIdOf(candidate), sessionId, StringComparison.Ordinal));
		var dormant = tab is null
			? _tabEntries.OfType<DormantTab>().FirstOrDefault(candidate =>
				string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal))
			: null;
		var entry = (object?)tab ?? dormant;
		if (entry is null)
		{
			return false;
		}

		var index = _tabEntries.IndexOf(entry);
		if (index < 0 || index >= _tabControl.Tabs.Count)
		{
			return false;
		}

		if (_tabControl.SelectedIndex != index)
		{
			_tabControl.SelectedIndex = index;
		}
		else if (dormant is not null && !dormant.Restoring)
		{
			UpdateStatus();
		}

		return true;
	}

	private SessionListItem? FindSessionItem(string sessionId) =>
		_sessions.FirstOrDefault(candidate => string.Equals(candidate.Id, sessionId, StringComparison.Ordinal));

	/// 登记标签页。TabControl 自带的页签头不渲染：标题栏右段另绘 PiDeck 式页签，
	/// 切换/关闭都在那里完成；命令面板里也保留同一组「关闭当前/其他/全部标签」动作。
	private void AddTab(UIElement header, UIElement content, object entry)
	{
		// TabItem 强制要求 Header；给一个 0×0 空元素，隐藏 TabControl 自带的页签条。
		_tabControl.AddTab(new TabItem().Header(new Border().Width(0).Height(0)).Content(content));
	}

	private void UpdateTabHeaders()
	{
		SyncTitleBarTabs();
	}

	private async Task ConfirmSettingsCloseAsync(SettingsView settings, ClosingEventArgs args, ClosingDeferral deferral)
	{
		using (deferral)
		{
			try
			{
				args.Cancel = !await settings.CanCloseAsync();
			}
			catch (Exception ex)
			{
				// 确认框都弹不出来时按取消处理：宁可留在窗口里，也不能带着未保存草稿关掉。
				args.Cancel = true;
				AppLog.Failure(AppLog.For<MainWindow>(), "Confirm settings close", ex);
			}

			// 用户留在窗口里：取消这次退出，下次关窗回到正常策略（驻留或确认）。
			if (args.Cancel)
			{
				_exitRequested = false;
			}
		}
	}

	private void SyncWelcomeLoading()
	{
		var showing = _sessionLoading.Showing;
		if (showing)
		{
			_startTargetMenu.CloseInstantly();
		}

		_welcomeSurface.View.IsVisible(!showing);
		_sessionLoading.View.IsVisible(showing);
		UpdateStatus();
	}

	private void UpdateStatus()
	{
		var index = _tabControl.SelectedIndex;
		var entry = index >= 0 && index < _tabEntries.Count ? _tabEntries[index] : null;
		// 起始页的目录菜单属于起始页：有会话顶上来时不能留在会话画面上。
		if (entry is not null)
		{
			_startTargetMenu.CloseInstantly();
		}
		if (_lastSessionTab is { } previous && !ReferenceEquals(entry, previous))
		{
			previous.HideTransientPanels();
			previous.SetActive(false);
			if (_sessionPanels.TryGetValue(previous, out var previousPanel))
			{
				previousPanel.ReleaseInactiveViews(includeCurrent: true);
			}
		}

		// 加载中（或停在错误态）时准备阶段面板要可见，加载段落才有地方显示；
		// 同时旧会话视图整体让位：这段时间屏幕上只该有加载提示，不透出上一个会话。
		var loading = _sessionLoading.Showing;
		_welcome.IsVisible(entry is null || loading);
		_tabControl.IsVisible(entry is not null && !loading);
		// 加载提示是这个阶段主区里唯一的内容，欢迎页的状态行也一起让位。
		_status.IsVisible(!loading);
		ApplySidebarLayout();
		SyncPanelLayout();
		SyncTitleBarTabs();

		switch (entry)
		{
			case null:
				// 起始页自带落点、模型与说明；状态行只在启动失败这类情况才写东西。
				_status.Text(string.Empty);
				// 空状态行不留底部占位，起始页在视觉上仍然居中。
				_status.IsVisible(false);
				RefreshWelcomeModel();
				RefreshWelcomeSecurity();
				UpdateProjectCaption();
				return;

			case SessionTab active:
				_lastSessionTab = active;
				active.SetActive(true);
				// 停用时释放了右侧面板视图；面板仍记着开合与分段，切回来重建。
				if (_sessionPanels.TryGetValue(active, out var activePanel))
				{
					activePanel.RestoreOpenView();
				}

				// 会话在侧栏列表到位之前就打开了：这时补一次展开，活动会话不会折在看不见的项目里。
				ExpandCurrentSessionPath();
				RestoreSelection(active.Session.Session.SessionId);
				UpdateProjectCaption();
				return;

			case DormantTab dormant:
				// 冷恢复期间没有活会话：先按会话 id 保住侧栏选中与项目标题，加载面板占住主区。
				_lastSessionTab = null;
				ExpandSessionPath(dormant.Path);
				RestoreSelection(dormant.SessionId);
				UpdateProjectCaption();
				if (!dormant.Restoring)
				{
					dormant.Restoring = true;
					_ = ResumeDormantAsync(dormant);
				}

				return;
		}
	}

	/// 无人值守的界面演练：启动后打开指定视图并停留若干秒（外部脚本趁机截图），随后退出。
	/// 键盘/鼠标注入在 Wayland 会话里不可靠，这种方式能稳定覆盖各个视图。
	/// 仅供 <c>--ui-smoke sidebar-refresh</c>：新建一份会话后走一次侧栏刷新，
	/// 报告刷新是否落地与前后行数。侧栏刷新改成后台扫描后，只有这条演练能证明
	/// 「扫描完真的回到了界面」，而不只是把任务发出去就完了。
	private async Task RunSidebarRefreshSmokeAsync()
	{
		// 只是要一份新会话文件出现在目录里；管理器不参与后续操作。
		_catalog.Create(_cwd);
		var before = _sessions.Count;
		var applied = await RefreshSessionsAsync().ConfigureAwait(true);
		var after = _sessions.Count;
		Console.WriteLine($"PiWeft: sidebar-refresh applied={applied} before={before} after={after}");
		if (!applied || after != before + 1)
		{
			Console.Error.WriteLine("PiWeft: sidebar-refresh 没有把新会话刷进侧栏");
			Environment.ExitCode = 1;
		}
	}

	private async Task RunUiSmokeAsync(string view)
	{
		// 首个会话在后台解析：先等它建好标签页再演练。
		// 侧栏摘要按需加载，演练不主动等它（需要它的演练目标自己展开侧栏）。
		await WaitForSessionOpensAsync().ConfigureAwait(false);
		if (view is "loading" or "sidebar-refresh" or "hibernate")
		{
			// 这几项演练都看侧栏数据：挑选目标会话或数行数。
			await EnsureSessionsLoadedAsync().ConfigureAwait(false);
		}

		await Task.Delay(1500).ConfigureAwait(false);

		if (view is "tray" or "tray-idle")
		{
			_ = RunTraySmokeAsync(idle: view == "tray-idle");
			return;
		}

		if (view == "hibernate")
		{
			await RunHibernateSmokeAsync().ConfigureAwait(false);
			return;
		}

		var loadingTarget = _sessions.FirstOrDefault(item => item.Path != CurrentTab()?.Session.Session.SessionFile);
		Dispatch(() =>
		{
			switch (view)
			{
				case "hints":
					PrepareHoverSmoke();
					break;
				case "composer-add":
					// 视觉验收：把合并后的「+」菜单摆出来，截图核对分组、图标与勾选态。
					CurrentTab()?.PrepareComposerAddSmoke();
					break;
				case "composer-picker":
					// 视觉验收：技能/提示词选择器的空态、搜索行与脚注。
					CurrentTab()?.PrepareSkillPickerSmoke();
					break;
				case "quick-messages":
					// 视觉验收：快捷消息浮层的搜索行、页脚与行尾直发按钮。
					CurrentTab()?.PrepareQuickMessagesSmoke();
					break;
				case "quick-messages-settings":
					OpenSettingsDialog();
					if (_settingsView is { } quickMessagesView) _ = quickMessagesView.SelectSectionAsync("quickMessages");
					break;
				case "logs-settings":
					// 视觉验收：日志分区的级别下拉、筛选行、记录列表与翻页。
					OpenSettingsDialog();
					if (_settingsView is { } logsView) _ = logsView.SelectSectionAsync("logs");
					break;
				case "usage-stats":
					// 视觉验收：使用统计的汇总条、热力图、区间切换与空态。
					OpenSettingsDialog();
					if (_settingsView is { } usageView) _ = usageView.SelectSectionAsync("usage");
					break;
				case "composer-security":
					// 视觉验收：会话底栏的安全档位菜单。
					CurrentTab()?.PrepareSecurityMenuSmoke();
					break;
				case "loading":
					// 在已有标签页之上再打开一个会话：后台解析期间主区只留加载提示，
					// 不能把上一个会话透出来（历史缺陷：加载段落直接浮在旧会话正文上）。
					if (loadingTarget is { } other)
					{
						_ = OpenSessionPathAsync(other.Path);
						Console.WriteLine(
							$"PiWeft: loading in-flight tabVisible={_tabControl.IsVisible} " +
							$"welcomeVisible={_welcome.IsVisible} prompt={_sessionLoading.Showing} " +
							$"panels={_panelHost.IsVisible}");
					}
					else
					{
						Console.Error.WriteLine("PiWeft: loading smoke 没有第二个会话");
						Environment.ExitCode = 1;
					}

					break;
				case "welcome":
					// 视觉验收：关掉所有标签，主区回到起始页（品牌标、输入卡、项目 chip、起步建议）。
					CloseAllTabs();
					break;
				case "sidebar-refresh":
					// 视觉验收不需要，但异步刷新的回归需要在真窗口里跑一次：
					// 新建一份会话后刷新侧栏，报告刷新前后行数，确认新行确实落地。
					_ = RunSidebarRefreshSmokeAsync();
					break;
				case "references":
					// 视觉验收入口：同时展示草稿引用条、历史文件 chip 和技能 chip。
					CurrentTab()?.SetExtensionText("请检查 @\"src/App.cs\" 和 @docs/。");
					Console.WriteLine("reference-ready");
					break;
				case "process":
					CurrentTab()?.PrepareProcessSmoke();
					break;
				case "linked-sessions":
					// 视觉验收：子会话条里的提议卡片（按钮换行、状态色）。
					CurrentTab()?.PrepareLinkedSessionsSmoke();
					break;
				case "subagents":
					// 视觉验收：子代理卡的三态行（运行中 / 失败可继续 / 等待回答）。
					CurrentTab()?.PrepareSubagentsSmoke();
					break;

				case "todo":
					// 视觉验收：工作台的待办节，检查选中态与列表展开。
					CurrentTab()?.PrepareTodoSmoke();
					break;

				case "workspace":
					// 视觉验收：其他会话占用节的卡头预览与多条列表。
					CurrentTab()?.PrepareWorkspaceSmoke();
					break;

				case "goal":
					// 视觉验收：工作台的目标节、单行目标与轮次进度条。
					CurrentTab()?.PrepareGoalSmoke();
					break;

				case "goal-edit":
					// 视觉验收：目标编辑态的多行输入、保存/取消与引用 chip。
					CurrentTab()?.PrepareGoalEditSmoke();
					break;
				case "wheel":
					// 滚动性能采样演练：展开执行过程后持续滚轮压测，供外部剖析对照。
					CurrentTab()?.PrepareWheelSmoke();
					break;
				case "collapse":
					CurrentTab()?.PrepareCollapseSmoke();
					break;
				case "theme-churn":
					// 连续快速切换主题：复现代码块丢文本渲染。
					var churnThemeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(150));
					var churnThemeTick = 0;
					churnThemeTimer.Tick += () =>
					{
						churnThemeTick++;
						var light = churnThemeTick % 2 == 0;
						(DesktopPreference.Load() with
						{
							Theme = light ? DesktopPreference.LightTheme : DesktopPreference.DarkTheme,
						}).Save();
						Application.Current.SetTheme(light ? ThemeVariant.Light : ThemeVariant.Dark);
						if (churnThemeTick >= 8)
						{
							churnThemeTimer.Stop();
							Console.WriteLine("theme-churn-done");
						}
					};
					churnThemeTimer.Start();
					break;
				case "toast-demo":
					var demoTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(1600));
					demoTimer.Tick += () =>
					{
						demoTimer.Stop();
						// 与应用内提示走同一条路径：手动演示也能看到真实的位置与外观。
						Toasts.Show(_workspace, "演示 toast 通知。");
						Console.WriteLine("toast-shown");
					};
					demoTimer.Start();
					break;
				case "theme-notice":
					// 延后一点再切：外部脚本要在 toast 停留期内截图。
					var noticeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(1600));
					noticeTimer.Tick += () =>
					{
						noticeTimer.Stop();
						ToggleTheme();
						Console.WriteLine($"theme-toggled: toasts={Toasts.Recent.Count}");
					};
					noticeTimer.Start();
					break;
				case "latest-theme":
					CurrentTab()?.PrepareLatestThemeSmoke();
					break;
				case "latest":
					CurrentTab()?.PrepareLatestSmoke();
					break;
				case "scroll-sweep":
					_ = RunScrollSweepSmokeAsync();
					break;
				case "latest-churn":
					CurrentTab()?.PrepareLatestChurnSmoke();
					break;
				case "stream":
					// 流式内存/渲染压测：没有模型也能持续跑逐字打字机 + 增量 Markdown。
					CurrentTab()?.PrepareStreamSmoke();
					break;
				case "interactions":
					CurrentTab()?.PrepareInteractionSmoke();
					break;
				case "outline":
					CurrentTab()?.PrepareOutlineSmoke();
					break;
				case "primary":
					CurrentTab()?.PreparePrimarySmoke();
					break;
				case "palette":
					_palette?.Show(this);
					break;
				case "model":
					CurrentTab()?.ShowModelPicker();
					break;
				case "thinking":
					CurrentTab()?.ShowThinkingPickerForSmoke();
					break;
				case "import":
					// 导入弹窗的视觉验收：列表与空态都要能截图。
					_importDialog.Show(this);
					break;
				case "ask":
					// ask 卡片的视觉验收：批量题 + 审阅页在会话底部，不动用真实代理。
					CurrentTab()?.PrepareAskSmoke();
					break;
				case "waiting":
					// 首轮等待的视觉验收：状态条 + 呼吸点 + 已等待时长 + 功能提示 + 时间线占位行。
					CurrentTab()?.PrepareWaitingSmoke();
					break;
				case "git-panel":
					// 视觉验收：只展开面板，不打开 diff 浮层（行内动作与「更多」区才看得见）。
					ShowGitPanel();
					break;
				case "git-compare":
					// 视觉验收：比较节选「工作区」，看未提交/未跟踪与分叉点的全貌。
					ShowGitPanel();
					if (CurrentTab() is { } compareTab && _sessionPanels.TryGetValue(compareTab, out var comparePanel))
					{
						comparePanel.OpenGitWorktreeCompareForSmoke("side");
					}

					break;
				case "git-compare-lens":
					// 视觉验收：.gitattributes 把 src/Staged.cs 标成测试层，切到「测试」只留它。
					ShowGitPanel();
					var lensTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(900));
					lensTimer.Tick += () =>
					{
						lensTimer.Stop();
						if (CurrentTab() is { } lensTab && _sessionPanels.TryGetValue(lensTab, out var lensPanel))
						{
							lensPanel.OpenGitWorktreeCompareForSmoke("side");
							lensPanel.SetGitCompareLensForSmoke(GitReviewLayer.Tests);
						}
					};
					lensTimer.Start();
					break;
				case "git-commit":
					// 视觉验收：展开一条提交，核对复制哈希与提交操作菜单的入口。
					ShowGitPanel();
					var commitTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(900));
					commitTimer.Tick += () =>
					{
						commitTimer.Stop();
						if (CurrentTab() is { } commitTab && _sessionPanels.TryGetValue(commitTab, out var commitPanel))
						{
							commitPanel.ExpandGitCommitForSmoke();
						}
					};
					commitTimer.Start();
					break;
				case "git-worktree":
					// 视觉验收：新建隔离副本的内嵌编辑器（名称、基线、提示与按钮）。
					ShowGitPanel();
					if (CurrentTab() is { } worktreeTab && _sessionPanels.TryGetValue(worktreeTab, out var worktreePanel))
					{
						worktreePanel.OpenGitWorktreeEditorForSmoke();
					}

					break;
				case "git":
					ShowGitPanel();
					// 视觉验收也要看到 diff 区：选中第一个改动。
					if (CurrentTab() is { } gitTab && _sessionPanels.TryGetValue(gitTab, out var gitPanel))
					{
						gitPanel.SelectFirstGitChangeForSmoke();
					}

					break;
				case "git-settings":
					OpenGitAssistantSettings();
					break;
				case "git-summary":
					// 提交摘要的视觉验收：开着 Git 面板直接跑一次生成，截图能看到进度条与内联失败行。
					ShowGitPanel();
					if (CurrentTab() is { } summaryTab && _sessionPanels.TryGetValue(summaryTab, out var summaryPanel))
					{
						summaryPanel.GenerateGitSummaryForSmoke();
					}

					break;
				case "terminal":
					ToggleTerminalPanel();
					break;
				case "files":
					ShowFilesPanel();
					break;
				case "trajectory-initial":
					// 轨迹页的初始态：不选记录，检查轮头、默认折叠与「加载更早记录」入口。
					ShowTrajectoryPanel();
					var initialTrajectoryTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(900));
					initialTrajectoryTimer.Tick += () =>
					{
						initialTrajectoryTimer.Stop();
						if (CurrentTab() is { } initialTab &&
							_sessionPanels.TryGetValue(initialTab, out var initialPanel))
						{
							initialPanel.ReportTrajectoryForSmoke();
						}
					};
					initialTrajectoryTimer.Start();
					break;
				case "trajectory":
					// 轨迹页的视觉验收：展开右栏、选中一条工具记录并停一拍，脚本截图后读轮数/记录数。
					ShowTrajectoryPanel();
					if (CurrentTab() is { } trajectoryTab && _sessionPanels.TryGetValue(trajectoryTab, out var trajectoryPanel))
					{
						trajectoryPanel.SelectTrajectoryRecordForSmoke();
					}

					var trajectoryTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(900));
					trajectoryTimer.Tick += () =>
					{
						trajectoryTimer.Stop();
						if (CurrentTab() is { } trajectoryTab &&
							_sessionPanels.TryGetValue(trajectoryTab, out var trajectoryPanel))
						{
							trajectoryPanel.ReportTrajectoryForSmoke();
						}
					};
					trajectoryTimer.Start();
					break;
				case "checkpoints-diff":
					ShowCheckpointsPanel();
					if (CurrentTab() is { } diffTab && _sessionPanels.TryGetValue(diffTab, out var diffPanel))
					{
						// 先让列表建好，再展开第一条；800ms 后报告 stat 行数。
						diffPanel.ExpandFirstCheckpointDiffForSmoke();
					}

					var diffTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(1200));
					diffTimer.Tick += () =>
					{
						diffTimer.Stop();
						if (CurrentTab() is { } checkpointDiffTab &&
							_sessionPanels.TryGetValue(checkpointDiffTab, out var checkpointDiffPanel))
						{
							checkpointDiffPanel.ReportCheckpointsForSmoke();
						}
					};
					diffTimer.Start();
					break;
				case "checkpoints":
					ShowCheckpointsPanel();
					// 变更摘要是后台补的：等一拍再报告，脚本才能断言行数与摘要真的渲染了。
					var checkpointTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(800));
					checkpointTimer.Tick += () =>
					{
						checkpointTimer.Stop();
						if (CurrentTab() is { } checkpointTab &&
							_sessionPanels.TryGetValue(checkpointTab, out var checkpointPanel))
						{
							checkpointPanel.ReportCheckpointsForSmoke();
						}
					};
					checkpointTimer.Start();
					break;
				case "panel":
					ToggleRightPanel();
					break;
				case "config":
					OpenSettingsDialog();
					_settingsView?.ShowConfiguration();
					break;
				case "security":
					OpenSettingsDialog();
					if (_settingsView is { } security) _ = security.SelectSectionAsync("security");
					break;
				case "security-edit":
					// 视觉验收：选中安全门分区并展开一档编辑器，让动作矩阵与目录表一起入镜。
					OpenSettingsDialog();
					if (_settingsView is { } editing) _ = editing.SelectSectionForSecurityEditAsync();
					break;
				case "appearance":
					OpenSettingsDialog();
					if (_settingsView is { } appearance) _ = appearance.SelectSectionAsync("appearance");
					break;
				case "agent":
				case "mcp":
					OpenSettingsDialog();
					_settingsView?.ShowConfiguration();
					if (_settingsView is { } configuration) _ = configuration.SelectSectionAsync(view);
					break;
				case "config-tools":
					// 视觉验收：Agent 页与「添加工具」下拉（分组、复选态、扩展停用行）。
					OpenSettingsDialog();
					if (_settingsView is { } toolsView) _ = toolsView.OpenToolMenuSmokeAsync();
					break;
				case "sidebar":
					// 侧栏默认展开：这里只负责确保可见，不再切走它。
					if (!_sidebarPreferred) ToggleSidebar();
					break;
				case "settings":
					OpenSettingsDialog();
					break;
				case "settings-search":
					// 视觉验收：搜索框、结果行、面包屑与命中加粗。
					OpenSettingsDialog();
					if (_settingsView is { } searchView) searchView.SearchForSmoke("模型");
					break;
				case "config-dirty":
					// 视觉验收：导航未保存点与标题栏「模型 · 未保存」。
					OpenSettingsDialog();
					_settingsView?.ShowConfiguration();
					_settingsView?.MarkConfigDirtyForSmoke();
					break;
				case "config-fetch":
					// 视觉验收：拉取面板与「端点只报文本、目录说能读图」的图片输入建议区。
					OpenSettingsDialog();
					if (_settingsView is { } fetchView) _ = fetchView.OpenRemoteFetchSmokeAsync();
					break;
				case "resources":
					OpenSettingsDialog();
					if (_settingsView is { } resourceView) _ = resourceView.SelectSectionAsync("resources");
					break;
				case "diagnostics":
					// 性能诊断分区：截图验收要看的是真实采样出来的耗时，不是空壳。
					OpenSettingsDialog();
					if (_settingsView is { } diagnosticsView) _ = diagnosticsView.SelectSectionAsync("diagnostics");
					break;
				case "catalog":
					// 模型目录分区：状态行与按钮可用性都取决于本地覆盖层，截图前不联网。
					OpenSettingsDialog();
					if (_settingsView is { } catalogView) _ = catalogView.SelectSectionAsync("catalog");
					break;
				case "branch":
					CurrentTab()?.ShowBranches();
					break;
				case "balance":
					CurrentTab()?.ShowProviderUsage();
					break;
				case "auth":
					OpenSettingsDialog();
					if (_settingsView is { } authView)
					{
						authView.ShowConfiguration();
						_ = authView.SelectSectionAsync("auth");
					}
					break;
				case "auth-login":
					OpenSettingsDialog();
					if (_settingsView is { } loginView) _ = loginView.OpenAuthLoginSmokeAsync("openai-codex");
					break;
				case "statistics-details":
					CurrentTab()?.ShowStatisticsDetails();
					break;
				case "statistics":
					CurrentTab()?.ShowStatistics();
					break;
				case "chat":
					CurrentTab()?.ShowChat();
					break;
				case "search":
					CurrentTab()?.ToggleSearchFromSmoke();
					break;
				case "session-search":
					_sessionSearch.Show(this);
					break;
				default:
					// settings:<id> 打开弹窗并切到该分区，免去每个分区各写一条演练分支。
					if (view.StartsWith("settings:", StringComparison.Ordinal)
						&& view["settings:".Length..] is { Length: > 0 } section)
					{
						if (SettingsSections.Find(section) is null)
						{
							Console.Error.WriteLine($"PiWeft: 未知的设置分区：{section}");
							Environment.ExitCode = 1;
							break;
						}

						OpenSettingsDialog();
						if (_settingsView is { } sectionView) _ = sectionView.SelectSectionAsync(section);
						break;
					}

					// config-form:<kind> 打开配置页的新增/编辑表单（provider / model / model-edit / mcp）。
					if (view.StartsWith("config-form:", StringComparison.Ordinal)
						&& view["config-form:".Length..] is { Length: > 0 } form)
					{
						if (form is not ("provider" or "model" or "model-edit" or "mcp"))
						{
							Console.Error.WriteLine($"PiWeft: 未知的配置表单：{form}");
							Environment.ExitCode = 1;
							break;
						}

						OpenSettingsDialog();
						if (_settingsView is { } formView) _ = formView.OpenConfigFormSmokeAsync(form);
						break;
					}

					Console.Error.WriteLine($"PiWeft: 未知的界面演练目标：{view}");
					break;
			}

			Console.WriteLine($"PiWeft: ui smoke 已打开 {view}，标签数={_tabEntries.Count}");
		});

		// latest 供外部脚本连续滚动/截图，需要比单张截图更长的驻留窗口。
		// scroll-sweep 从会话底部按 0.9 s 一步扫完整条会话，需要更长的驻留。
		// git-summary 要等一次真实的模型往返（开思考时轻松过 10 秒）。
		// subagents 要拍默认、悬停、展开三张。
		await Task.Delay(view is "scroll-sweep" ? 50000
			: view is "stream" ? 120000
			: view is "interactions" or "latest" or "latest-churn" or "latest-theme" or "outline" or "wheel" or "subagents" ? 30000
			: view is "usage-stats" ? 16000
			: view is "git-summary" ? 75000
			: 7000).ConfigureAwait(false);
		// 加载提示会阻止关窗；退出前先确认没有在途的打开。
		await WaitForSessionOpensAsync().ConfigureAwait(false);
		Dispatch(() =>
		{
			// 泳道是自绘元素：把它的窗口坐标留在演练日志里，像素检查脚本才能对齐到具体格子。
			if (view == "git" && CurrentTab() is { } graphTab && _sessionPanels.TryGetValue(graphTab, out var graphPanel))
			{
				graphPanel.ReportGitGraphGeometryForSmoke();
			}

			if (view == "primary") CurrentTab()?.ReportPrimarySmoke();
			if (view == "chat") CurrentTab()?.ReportConversationSmoke();
			if (view == "git-summary" && CurrentTab() is { } summaryTab && _sessionPanels.TryGetValue(summaryTab, out var summaryPanel))
			{
				// 把生成结果留在演练日志里：无人值守跑一次就能看出是草稿填上了还是卡在哪个失败原因。
				summaryPanel.ReportGitSummaryForSmoke();
			}
			if (view == "resources" && _settingsView?.LastSectionError is { Length: > 0 } error)
			{
				// 资源页构建失败（例如引用不存在的内嵌图标）要在无人值守演练里暴露出来。
				Console.Error.WriteLine($"PiWeft: resources smoke failed: {error}");
				Environment.ExitCode = 1;
			}

			if (view == "loading")
			{
				Console.WriteLine(
					$"PiWeft: loading settled tabs={_tabEntries.Count} " +
					$"welcomeVisible={_welcome.IsVisible} prompt={_sessionLoading.Showing} " +
					$"tabVisible={_tabControl.IsVisible}");
			}

			Console.WriteLine("PiWeft: ui smoke ok");
			Application.Shutdown();
		});
	}

	/// 标签冷休眠演练：两个会话标签，休眠第一个后再切回，核对草稿与右侧面板都恢复。
	private async Task RunHibernateSmokeAsync()
	{
		try
		{
			var firstPath = CurrentTab()?.Session.Session.SessionFile;
			var target = _sessions.FirstOrDefault(item => item.Path != firstPath);
			if (firstPath is null || target is null)
			{
				Console.Error.WriteLine("PiWeft: hibernate smoke 缺少第二个会话");
				Environment.ExitCode = 1;
				Application.Shutdown();
				return;
			}

			var prepared = await DispatchAsync(
				() =>
				{
					var first = CurrentTab();
					if (first is null)
					{
						return false;
					}

					first.SetComposerTextForTests("休眠草稿");
					if (_sessionPanels.TryGetValue(first, out var panel))
					{
						panel.Show(RightPanelSection.Trajectory);
						panel.Close();
					}

					_ = OpenSessionPathAsync(target.Path);
					return true;
				}, CancellationToken.None).ConfigureAwait(false);
			if (!prepared)
			{
				Console.Error.WriteLine("PiWeft: hibernate smoke 没有首个会话");
				Environment.ExitCode = 1;
				Application.Shutdown();
				return;
			}

			await WaitForSessionOpensAsync().ConfigureAwait(false);
			var evicted = await DispatchAsync(
				() =>
				{
					var count = HibernateIdleTabs(Environment.TickCount64, TimeSpan.Zero, TimeSpan.Zero);
					Console.WriteLine(
						$"PiWeft: hibernate dormant={_tabEntries.OfType<DormantTab>().Count()} " +
						$"live={_tabEntries.OfType<SessionTab>().Count()} evicted={count}");
					_tabControl.SelectedIndex = 0;
					UpdateStatus();
					return count;
				}, CancellationToken.None).ConfigureAwait(false);
			await WaitForSessionOpensAsync().ConfigureAwait(false);
			await Task.Delay(250).ConfigureAwait(false);
			await DispatchAsync(
				() =>
				{
					var tab = CurrentTab();
					var draftKept = string.Equals(tab?.ComposerText, "休眠草稿", StringComparison.Ordinal);
					RightPanel? panel = null;
					var panelExists = tab is not null && _sessionPanels.TryGetValue(tab, out panel);
					var closedSectionKept = panel is { IsOpen: false, Section: RightPanelSection.Trajectory };
					if (panelExists)
					{
						panel!.Show(panel.Section);
					}

					var panelKept = closedSectionKept && panel is { IsOpen: true, Section: RightPanelSection.Trajectory };
					Console.WriteLine(
						$"PiWeft: hibernate restored live={_tabEntries.OfType<SessionTab>().Count()} " +
						$"dormant={_tabEntries.OfType<DormantTab>().Count()} evicted={evicted} " +
						$"draft={draftKept} panel={panelKept}");
					if (evicted != 1 || !draftKept || !panelKept)
					{
						Environment.ExitCode = 1;
					}

					Console.WriteLine("PiWeft: ui smoke ok");
					Application.Shutdown();
					return true;
				}, CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"PiWeft: hibernate smoke failed: {ex}");
			Environment.ExitCode = 1;
			Application.Shutdown();
		}
	}

	/// 无人值守的主题演练：等界面稳定后换肤，验证选择颜色与草稿状态，再退出。
	private async Task RunThemeSmokeAsync()
	{
		Color oldSelection = default;
		Color oldPickerColor = default;
		SessionTab? originalTab = null;
		try
		{
			// 启动时自动打开的会话与侧栏都在后台准备，先等它们落地再演练换肤。
			await WaitForSidebarAsync().ConfigureAwait(false);
			await WaitForSessionOpensAsync().ConfigureAwait(false);
			// 固定从深色开始，这样「切换后是浅色」才有意义（否则起点可能是跟随系统）。
			await Task.Delay(800).ConfigureAwait(false);
			Dispatch(() =>
			{
				(DesktopPreference.Load() with { Theme = DesktopPreference.DarkTheme }).Save();
				Application.Current.SetTheme(ThemeVariant.Dark);
			});

			await Task.Delay(800).ConfigureAwait(false);
			Dispatch(() =>
			{
				var started = Stopwatch.StartNew();
				Console.WriteLine($"PiWeft: 切换前 主题={(AppTheme.IsLightTheme ? "浅色" : "深色")}，标签数={_tabEntries.Count}");
				oldSelection = Application.Current.Theme.Palette.SelectionBackground;
				originalTab = CurrentTab();
				originalTab?.PrepareThemeSmoke();
				oldPickerColor = originalTab?.ThemeSmokePickerColor ?? default;
				ToggleTheme();
				started.Stop();
				Console.WriteLine($"PiWeft: 换肤耗时 {started.Elapsed.TotalMilliseconds:0.0} ms");
			});

			await Task.Delay(1500).ConfigureAwait(false);
			Dispatch(() =>
			{
				Console.WriteLine($"PiWeft: 切换后 主题={(AppTheme.IsLightTheme ? "浅色" : "深色")}，标签数={_tabEntries.Count}");
				var valid = oldSelection != Application.Current.Theme.Palette.SelectionBackground &&
					ReferenceEquals(originalTab, CurrentTab()) && originalTab?.VerifyThemeSmoke(oldPickerColor) == true;
				Console.WriteLine(valid ? "theme controls ok: selection, picker, border, draft, caret" : "theme controls FAILED");
				Console.WriteLine(valid ? "PiWeft: theme smoke ok" : "PiWeft: theme smoke failed");
				if (!valid) Environment.ExitCode = 1;
			});

			// 加载提示会阻止关窗：等在途的打开结束再退出。
			await WaitForSessionOpensAsync().ConfigureAwait(false);
			Dispatch(() => Application.Shutdown());
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"PiWeft: theme smoke failed: {ex}");
			Dispatch(() => Application.Shutdown());
		}
	}

	private void StartThemeWatcher()
	{
		try
		{
			var projectTrusted = ProjectTrust.Resolve(
				_cwd,
				_arguments.ProjectTrustOverride,
				CodingAgentSettings.GlobalDefaultProjectTrust());
			_themeWatcher = ThemeWatcher.Create(_cwd, includeProject: projectTrusted);
			_themeWatcher.Changed += () => Dispatch(ReapplyThemeFromDisk);
		}
		catch (Exception ex)
		{
			// 监视失败只损失热重载能力，不影响主题本身的加载。
			AppLog.Failure(AppLog.For<MainWindow>(), "Theme watcher", ex);
			Console.Error.WriteLine($"PiWeft: 主题监视不可用：{ex.Message}");
		}
	}

	private void ReapplyThemeFromDisk()
	{
		try
		{
			var preference = DesktopPreference.Load();
			var resolved = DesktopTheme.Resolve(preference.Theme, _cwd, SessionPaths.GetAgentDir());
			var isBuiltin = preference.Theme is DesktopPreference.LightTheme or DesktopPreference.DarkTheme or DesktopPreference.SystemTheme;
			if (!isBuiltin && resolved.Light is null && resolved.Dark is null)
			{
				// 自定义主题文件此刻解析失败（保存到一半或语法错误）：保留旧外观。
				Console.Error.WriteLine($"PiWeft: 主题 {preference.Theme} 解析失败，保留当前外观");
				return;
			}

			DesktopTheme.Apply(resolved);
			if (!Application.IsRunning)
			{
				return;
			}

			// SetTheme 对相同变体可能不触发 OnThemeChanged；无论事件是否到达都轻量刷新一遍。
			AppStyles.ApplyTextColors(this);
			AppIcons.RefreshAll();
			_nativeBorderColor = null;
			UpdateChrome();
			foreach (var tab in _tabEntries.OfType<SessionTab>())
			{
				tab.ApplyTheme();
			}

			_settingsView?.ApplyTheme();
			_settingsDialog?.ApplyTheme();
			foreach (var panel in _sessionPanels.Values) panel.ApplyTheme();
			AppStyles.ApplyTextColors(_sessionSearch.View);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Theme hot reload", ex);
			Console.Error.WriteLine($"PiWeft: 主题热重载失败：{ex.Message}");
		}
	}

	protected override void OnThemeChanged(Theme oldTheme, Theme newTheme)
	{
		base.OnThemeChanged(oldTheme, newTheme);

		if (ReferenceEquals(oldTheme, newTheme))
		{
			return;
		}

		try
		{
			AppStyles.ApplyTextColors(this);
			if (_palette is { IsOpen: true }) AppStyles.ApplyTextColors(_palette.View);
			AppIcons.RefreshAll();
			_nativeBorderColor = null;
			UpdateChrome();

			foreach (var tab in _tabEntries.OfType<SessionTab>())
			{
				tab.ApplyTheme();
			}

			_settingsView?.ApplyTheme();
			_settingsDialog?.ApplyTheme();
			foreach (var panel in _sessionPanels.Values) panel.ApplyTheme();
			AppStyles.ApplyTextColors(_sessionSearch.View);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Theme refresh", ex);
			Console.Error.WriteLine($"PiWeft: 换肤刷新失败：{ex}");
		}
	}

	private void SaveWindowState()
	{
		try
		{
			var position = Position;
			var preference = DesktopPreference.Load().WithWindow(Width, Height, position.X, position.Y) with
			{
				SidebarCollapsed = !_sidebarPreferred,
				SidebarWidth = _workspace.FirstLength.IsAbsolute ? _workspace.FirstLength.Value : AppTheme.SidebarWidth,
				RightPanelWidth = _rightPanelWidth,
			};
			preference.Save();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Save window state", ex);
			Console.Error.WriteLine($"PiWeft: 无法保存窗口状态：{ex.Message}");
		}
	}

	private void ToggleSidebar()
	{
		_sidebarPreferred = !_sidebarPreferred;
		ApplySidebarLayout();
		SaveWindowState();
		// 展开即加载：收着的时候一直不扫摘要。
		if (_sidebarPreferred) _ = EnsureSessionsLoadedAsync();
	}


	private void ToggleRightPanel() => SetRightPanel(_panelHost?.IsVisible != true);

	/// 右侧面板打开时至少给主区留 <see cref="AppTheme.MinChatWidth"/>：
	/// 三列并排塞不下时，面板会被压成窄条、输入区只剩几个图标。窗口宽度不够就先不开，
	/// 让用户收起侧栏或加宽窗口，比开出一块挤坏的界面好。
	internal static bool FitsRightPanel(double clientWidth, double sidebarWidth) =>
		clientWidth > 0 && clientWidth - sidebarWidth - SplitterWidth >= AppTheme.MinChatWidth + AppTheme.RightPanelMinWidth;

	private bool RightPanelFits()
	{
		var sidebar = _sidebarColumn.IsVisible
			? (_workspace.FirstLength.IsAbsolute ? _workspace.FirstLength.Value : AppTheme.SidebarWidth)
			: 0;
		return FitsRightPanel(ClientSize.Width, sidebar);
	}

	private void EnsureRightPanelFits()
	{
		// 最小化/隐藏时客户区会变成 0：那不是「窗口变窄」，别顺手把面板关掉。
		if (WindowState == WindowState.Minimized || ClientSize.Width <= 0 ||
			_panelHost?.IsVisible != true || RightPanelFits())
		{
			return;
		}

		SetRightPanel(open: false);
		Toasts.Show(this, Strings.RightPanelAutoClosed);
	}

	private void SetRightPanel(bool open, RightPanelSection? section = null)
	{
		if (CurrentTab() is not { } tab || !_sessionPanels.TryGetValue(tab, out var panel))
		{
			return;
		}

		if (open)
		{
			if (!RightPanelFits())
			{
				Toasts.Show(this, Strings.RightPanelTooNarrow);
				return;
			}

			// 首次展开时才创建视图：默认收起，文件与 Git 都只在需要时读盘。
			panel.Show(section ?? panel.Section);
		}
		else
		{
			// 收起前把当前宽度记下来，下次展开沿用；之后交给 SplitPanel 默认行为。
			CapturePanelWidth();
			panel.Close();
			// 收起键会随面板一起消失，焦点交还主区的输入框。
			FocusActiveEntry();
		}

		SyncPanelLayout();
		SaveWindowState();
	}

	private void ShowGitPanel() => SetRightPanel(open: true, RightPanelSection.Git);

	private void ShowFilesPanel() => SetRightPanel(open: true, RightPanelSection.Files);

	private void ShowTrajectoryPanel() => SetRightPanel(open: true, RightPanelSection.Trajectory);

	private void ShowCheckpointsPanel() => SetRightPanel(open: true, RightPanelSection.Checkpoints);

	private void ToggleTerminalPanel() => CurrentTab()?.ToggleTerminal();

	/// 当前会话的面板决定宿主是否出现：切换会话只切可见性，各会话的分段与内容都保留。
	private void SyncPanelLayout()
	{
		if (_panelHost is null || _panelSplit is null)
		{
			return;
		}

		var active = CurrentTab();
		var activePanel = active is not null && _sessionPanels.TryGetValue(active, out var found) ? found : null;
		// 加载中整个工作区只留加载提示，右侧面板也一起收起。
		var open = activePanel?.IsOpen == true && !_sessionLoading.Showing;

		foreach (var (tab, panel) in _sessionPanels)
		{
			var visible = open && ReferenceEquals(tab, active);
			panel.View.IsVisible(visible);
			// 面板里的 diff 是窗口级浮层，不随面板隐藏：切会话或收起面板时一并收掉。
			if (!visible) panel.HideOverlays();
		}

		// 面板开着时抬高侧栏列的最小剩余宽度：把侧栏往右拖到放不下之前就停住，
		// 不靠窗口尺寸事件补救一次已经挤坏的布局。
		_workspace.MinSecond(open
			? AppTheme.MinChatWidth + AppTheme.RightPanelMinWidth + SplitterWidth
			: SidebarMinMainWidth);

		if (_panelHost.IsVisible != open)
		{
			_panelHost.IsVisible(open);
			if (open)
			{
				ReapplyPanelWidth();
			}

			// 面板开合会改变主标题栏/面板页签条给窗口按钮让位的宽度。
			UpdateChrome();
		}
		else
		{
			UpdateRightPanelButton();
		}
	}

	private void ReapplyPanelWidth()
	{
		if (!_panelHost.IsVisible)
		{
			return;
		}

		_panelSplit.FirstLength = GridLength.Stars(1);
		_panelSplit.SecondLength = GridLength.Pixels(_rightPanelWidth);
	}

	private void CapturePanelWidth()
	{
		if (!_panelHost.IsVisible)
		{
			return;
		}

		var width = _panelHost.Bounds.Width;
		if (width >= AppTheme.RightPanelMinWidth - 0.5)
		{
			_rightPanelWidth = Math.Clamp(width, AppTheme.RightPanelMinWidth, AppTheme.RightPanelMaxWidth);
		}
	}

	private void ApplySidebarLayout()
	{
		var entry = _tabControl.SelectedIndex >= 0 && _tabControl.SelectedIndex < _tabEntries.Count
			? _tabEntries[_tabControl.SelectedIndex] : null;
		var sidebarAllowed = entry is null or SessionTab or DormantTab;
		_sidebarColumn.IsVisible(_sidebarPreferred && sidebarAllowed);
		UpdateSidebarChrome();
		EnsureRightPanelFits();
	}

	private void UpdateSidebarChrome()
	{
		var collapsed = !_sidebarColumn.IsVisible;
		// 展开/收起入口：展开时在左段品牌旁，收起后回到主标题栏最左侧。
		_hideSidebarButton.IsVisible(!collapsed);
		_showSidebarButton.IsVisible(collapsed);
		UpdateChrome();
	}

	/// 切换深色/浅色配色：原位更新主题，并把偏好写盘供下次启动使用。
	private void ToggleTheme()
	{
		var preference = DesktopPreference.Load().Cycle();

		try
		{
			preference.Save();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Save theme preference", ex);
			_pendingNotice = Strings.ThemeChangeFailed(ex.Message);
		}

		// 连续点击只应用最后一次：每次 SetTheme 都会触发整树重排重绘，
		// 高频连发可能让虚拟化行里的文本视图重建到一半又被下一次打断（代码块丢文本）。
		// 这里用可取消的 Task.Delay，不用 DispatcherTimer：MewUI 源码版里
		// DispatcherTimer.Start() 从 UI 回调内重入时可能不排程，主题会一直停在旧值。
		_themeApplyCancellation?.Cancel();
		var cancellation = new CancellationTokenSource();
		_themeApplyCancellation = cancellation;
		_ = ApplyThemeAfterDelayAsync(preference, cancellation);
	}

	private async Task ApplyThemeAfterDelayAsync(DesktopPreference preference, CancellationTokenSource cancellation)
	{
		try
		{
			await Task.Delay(120, cancellation.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			cancellation.Dispose();
			return;
		}

		Dispatch(() =>
		{
			if (cancellation.IsCancellationRequested || _sessionHostClosed)
			{
				cancellation.Dispose();
				return;
			}
			if (ReferenceEquals(_themeApplyCancellation, cancellation)) _themeApplyCancellation = null;
			ApplyThemePreference(preference);
			cancellation.Dispose();
		});
	}

	private void ApplyThemePreference(DesktopPreference preference)
	{
		var name = preference.Theme switch
		{
			DesktopPreference.LightTheme => Strings.ThemeLight,
			DesktopPreference.SystemTheme => Strings.ThemeSystem,
			_ => Strings.ThemeDark,
		};

		if (Application.IsRunning)
		{
			DesktopTheme.Apply(DesktopTheme.Resolve(preference.Theme, _cwd, SessionPaths.GetAgentDir()));
		}

		// 主题切换的反馈走窗口级 toast；欢迎页横幅只留给启动/打开会话这类持续错误。
		if (_pendingNotice is { } failure) Toasts.Error(this, failure);
		else Toasts.Success(this, Strings.ThemeChanged(name));
		_pendingNotice = null;
	}

	private void CopySessionInfo(bool path)
	{
		if (CurrentTab() is not { } tab)
		{
			_banner.Text(Strings.SelectSessionFirst);
			return;
		}

		var text = path
			? tab.Session.Session.SessionFile ?? tab.Session.Session.SessionId
			: tab.Session.Session.SessionId;

		var clipboard = Application.IsRunning ? Application.Current.PlatformServices.Clipboard : null;
		_banner.Text(clipboard?.TrySetText(text) == true ? Strings.Copied : Strings.ClipboardUnavailable);
	}

	/// 把当前会话导出成自包含的 HTML（与 CLI 的 <c>export_html</c> 同一套渲染），
	/// 可选立刻用系统默认程序打开。渲染与写盘放后台，避免长会话卡住界面。
	private async Task ExportCurrentSessionAsync(bool open)
	{
		if (CurrentTab() is not { } tab)
		{
			_banner.Text(Strings.SelectSessionFirst);
			return;
		}

		var session = tab.Session;
		var directory = session.Session.SessionDir;
		if (directory.Length == 0)
		{
			directory = Path.Combine(SessionPaths.GetAgentDir(), "exports");
		}

		var path = Path.Combine(directory, $"{session.Session.SessionId}.html");
		try
		{
			await Task.Run(() =>
			{
				Directory.CreateDirectory(directory);
				var html = PiWeft.Cli.SessionHtml.Render(session);
				File.WriteAllText(path, html);
			});

			_banner.Text(Strings.Exported(path));

			if (open)
			{
				Shell.Open(path);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Export session", ex);
			_banner.Text(Strings.ExportFailed(ex.Message));
		}
	}

	private void OpenUsageStatsSettings()
	{
		OpenSettingsDialog();
		if (_settingsView is { } settings)
		{
			_ = settings.SelectSectionAsync("usage");
		}
	}

	private void FocusActiveEntry()
	{
		if (CurrentTab() is { } tab)
		{
			tab.FocusComposer();
			return;
		}

		_searchButton.Focus();
	}

	private void OpenSettingsDialog()
	{
		if (_settingsDialog is null)
		{
			if (_settingsView is null)
			{
				_settingsView = new SettingsView(Snapshot, ReloadConfiguration, ReconnectMcpAsync, ReloadResourcesAsync, ReloadModelsAfterCatalogChange, _usageStatsCache);
				// 安全门改动要立刻推给所有已打开的会话，否则界面档位与实际执行用的档位会不一致。
				_settingsView.SecurityChanged += ApplySecurityToSessions;
				// OAuth 登录/退出改写了 auth.json：重建可用模型并把新模型源推给已打开的标签页。
				_settingsView.AuthChanged += RefreshAuthModels;
			}
			_settingsDialog = new SettingsDialog(_settingsView);
			_settingsDialog.Closed += () =>
			{
				FocusActiveEntry();
				// 模型/思考默认在配置页里可能刚改过：重置起始页草稿，已开标签与面板都重读一次。
				if (_environment is not null)
				{
					_startThinking = null;
					_startModel = null;
					RefreshWelcomeModel();
					RefreshSessionDefaults(followDefault: true);
				}
				foreach (var panel in _sessionPanels.Values)
				{
					panel.Refresh();
				}

			};
		}

		_settingsDialog.Show(this);
	}

	private void ApplySecurityToSessions()
	{
		var config = PiWeft.CodingAgent.Security.SecurityConfig.Load();
		foreach (var tab in _tabEntries.OfType<SessionTab>().ToArray())
		{
			tab.ApplySecurityConfig(config);
		}
	}

	/// 认证变化后重建模型环境：OAuth 凭据会改变可用模型集合（Copilot/Radius 还会改端点），
	/// 已打开的标签页要换到新的模型源，否则登录成功却看不到新模型。
	private void RefreshAuthModels() => ReloadModels(Strings.AuthModelsRefreshed);

	/// 在线目录覆盖层写入或还原后重建环境：内置目录的模板与可用模型都来自注册表。
	private void ReloadModelsAfterCatalogChange() => ReloadModels(null);

	private void ReloadModels(string? banner)
	{
		try
		{
			var (environment, error) = CliEnvironment.CreateForDesktop(_arguments, _cwd);
			if (environment is null) { _banner.Text(error ?? Strings.ConfigFailed); return; }
			_environment = environment;
			_environments.Clear();
			_environments[Path.GetFullPath(_cwd)] = environment;
			_models = environment.ListAvailableModels(_arguments.ApiKey);
			UpdateSessionModelSources();
			// 目录刷新只换模型引用与按新档位表夹紧，不把认证或目录变化当成用户改了默认思考档。
			RefreshSessionDefaults(followDefault: false);
			RefreshWelcomeModel();
			AppLog.For<MainWindow>().ZLogInformation($"Model environment reloaded: models={_models.Count}");
			if (banner is not null) _banner.Text(banner);
		}
		catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
		{
			_banner.Text(Strings.ConfigFailed);
		}
	}

	/// 启动后的模型目录检查：默认 24 小时一次。失败只记日志，不打断启动；
	/// 检查时间先写盘，网络不通时也不会每次启动都重试。
	private async Task AutoUpdateModelCatalogAsync()
	{
		var preference = DesktopPreference.Load();
		var now = DateTimeOffset.UtcNow;
		if (!preference.ModelCatalogAutoUpdate || PiEnvironment.Offline)
		{
			return;
		}

		// 检查时间在未来（手改文件、时钟回拨）时按「该查」处理，避免节流变成永不检查。
		if (preference.ModelCatalogCheckedAt is { } checkedAt &&
			checkedAt <= now &&
			now - checkedAt < TimeSpan.FromHours(24))
		{
			return;
		}

		try
		{
			(preference with { ModelCatalogCheckedAt = now }).Save();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Save model catalog check time", ex);
		}

		ModelCatalogUpdateResult result;
		try
		{
			result = await Task.Run(() => OnlineModelCatalog.UpdateAsync()).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Auto update model catalog", ex);
			return;
		}

		if (!result.Ok)
		{
			var detail = AppLog.Redactor.Text($"{result.Error} {result.Message}");
			AppLog.For<MainWindow>().ZLogWarning($"Model catalog auto check failed: {detail}");
			return;
		}

		if (!result.Updated)
		{
			return;
		}

		var message = result.Info is { } info
			? Strings.ModelCatalogUpdated(info.Version, info.EntryCount)
			: Strings.ModelCatalogBannerUpdated;
		Dispatch(() =>
		{
			if (_sessionHostClosed) return;
			ReloadModelsAfterCatalogChange();
			_banner.Text(message);
			if (_settingsDialog?.IsOpen == true) _settingsView?.Refresh();
		});
	}

	/// 标签的选择器源本身按 cwd 现查环境，这里补的是「弹层正开着」的那一份快照：
	/// <see cref="ModelPicker.SetSource"/> 只对开着的弹层立刻重读目录。
	private void UpdateSessionModelSources()
	{
		foreach (var tab in _tabEntries.OfType<SessionTab>())
			tab.SetAvailableModels(() => EnvironmentFor(tab.Session.Cwd).ListAvailableModels(_arguments.ApiKey));
	}

	/// 读取配置或模型文件后刷新已开会话的模型引用与思考档，主输入框不再等下一会话才跟设置
	/// 变化。只有 settings.json 改了才按新默认重解析；认证或目录刷新只收敛到新模型的档位表。
	private void RefreshSessionDefaults(bool followDefault)
	{
		foreach (var tab in _tabEntries.OfType<SessionTab>().ToArray())
		{
			var environment = EnvironmentFor(tab.Session.Cwd);
			tab.SyncModelFromRegistry(environment.Registry, environment.Settings, followDefault);
		}
	}

	/// 选择器的刷新按钮走这里：丢掉该 cwd 的环境缓存后重建，重读盘上的 models.json。
	/// 启动目录同时换掉窗口级目录，新会话不再拿旧列表；读不出来时返回 null，弹层保留旧快照。
	private IReadOnlyList<Model>? ReloadModelsFor(string cwd)
	{
		try
		{
			var key = ResolveCwd(cwd);
			_environments.Remove(key);
			var environment = EnvironmentFor(cwd);
			var models = environment.ListAvailableModels(_arguments.ApiKey);
			if (string.Equals(key, ResolveCwd(_cwd), StringComparison.Ordinal))
			{
				_environment = environment;
				_models = models;
			}

			RefreshSessionDefaults(followDefault: false);
			RefreshWelcomeModel();
			return models;
		}
		catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
		{
			_banner.Text(Strings.ConfigFailed);
			return null;
		}
	}

	private void ReloadConfiguration(ConfigFile file)
	{
		if (file == ConfigFile.Mcp) { _banner.Text(Strings.ConfigMcpRestart); return; }
		string? proxyWarning = null;
		if (file == ConfigFile.Settings)
		{
			// 直接编辑 settings.json 或网络设置分区保存后都走这里：代理变化要立刻应用到后续请求。
			var proxy = PiWeft.CodingAgent.Settings.CodingAgentSettings.LoadHttpProxySettings();
			proxyWarning = PiWeft.CodingAgent.PiEnvironment.ApplyHttpProxy(proxy.Proxy, proxy.Bypass, proxy.Direct);
			if (proxyWarning is not null)
			{
				AppLog.For<MainWindow>().ZLogWarning($"network proxy: {proxyWarning}");
			}
		}

		try
		{
			var (environment, error) = CliEnvironment.CreateForDesktop(_arguments, _cwd);
			if (environment is null) { _banner.Text(error ?? Strings.ConfigFailed); return; }
			_environment = environment;
			_environments.Clear();
			_environments[Path.GetFullPath(_cwd)] = environment;
			_models = environment.ListAvailableModels(_arguments.ApiKey);
			// models.json、auth.json 与 settings.json 都可能改可用的模型或默认思考档：
			// 已打开的标签页和起始页在不重开会话的情况下也得看到新值。
			UpdateSessionModelSources();
			RefreshSessionDefaults(followDefault: file == ConfigFile.Settings);
			RefreshWelcomeModel();
			_banner.Text(proxyWarning ?? file switch
			{
				ConfigFile.Auth => Strings.AuthModelsRefreshed,
				ConfigFile.Models => Strings.ModelsRefreshed,
				_ => Strings.ConfigApplied,
			});
		}
		catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
		{
			_banner.Text(Strings.ConfigFailed);
		}
	}

	/// 重新解析技能、提示词模板与主题，对应 pi 的 <c>/reload</c>：已打开的会话不重建，
	/// 只刷新它们下一次请求使用的系统提示词章节。
	private Task ReloadResourcesAsync()
	{
		foreach (var tab in _tabEntries.OfType<SessionTab>())
		{
			try
			{
				tab.Session.ReloadResources();
			}
			catch (ObjectDisposedException)
			{
				// 标签正在关闭：跳过。
			}
		}

		_settingsView?.Refresh();
		_banner.Text(Strings.ResourcesReloaded);
		return Task.CompletedTask;
	}

	private IReadOnlyList<PaletteCommand> PaletteCommands()
	{
		var commands = new List<PaletteCommand>
		{
			new(Strings.NewSession, Strings.ShortcutNewSession, NewSessionFromCurrentView),
			new(Strings.NewSessionInWorktree, Strings.NewSessionInWorktreeDetail, () => _ = NewSessionInWorktreeAsync()),
			new(Strings.SessionSearch, Strings.ShortcutSearchSessions, () => _sessionSearch.Toggle(this)),
			new(Strings.AddProject, "Ctrl+Shift+O", () => _ = ChooseProjectAsync()),
			new(Strings.ImportTitle, string.Empty, () => _importDialog.Show(this)),
			new(Strings.SelectModel, "Ctrl+M", () => CurrentTab()?.ShowModelPicker()),
			new(Strings.Settings, Strings.ShortcutSettings, OpenSettingsDialog),
			new(Strings.Git, Strings.ShortcutGit, ShowGitPanel),
			new(Strings.FileBrowser, Strings.ShortcutFilesPanel, ShowFilesPanel),
			new(Strings.Trajectory, string.Empty, ShowTrajectoryPanel),
			new(Strings.Checkpoints, Strings.ShortcutCheckpoints, ShowCheckpointsPanel),
			new(Strings.Terminal, Strings.ShortcutTerminal, ToggleTerminalPanel),
			new(Strings.RightPanel, Strings.ShortcutRightPanel, ToggleRightPanel),
			new(Strings.SettingsUsageStats, string.Empty, OpenUsageStatsSettings),
			new(Strings.CopySessionPath, Strings.ShortcutCopyPath, () => CopySessionInfo(path: true)),
			new(Strings.CopySessionId, Strings.ShortcutCopyId, () => CopySessionInfo(path: false)),
			new(Strings.ExportSession, Strings.ShortcutExportSession, () => _ = ExportCurrentSessionAsync(open: false)),
			new(Strings.HandoffBrief, Strings.ShortcutHandoffBrief, () =>
			{
				if (CurrentTab() is { } handoffTab)
				{
					_ = handoffTab.CopyHandoffBriefAsync();
				}
			}),
			new(Strings.ReviewChanges, Strings.ShortcutReviewChanges, () => CurrentTab()?.InsertChangeReviewPrompt()),
			new(Strings.ExportSessionAndOpen, Strings.ShortcutExportAndOpen, () => _ = ExportCurrentSessionAsync(open: true)),
			new(Strings.ToggleTheme, Strings.ShortcutTheme, ToggleTheme),
			new(Strings.RefreshSessions, Strings.ShortcutRefresh, () => RefreshSessions(force: true)),
			new(Strings.CloseCurrentTab, Strings.ShortcutCloseTab, CloseCurrentTab),
			new(Strings.ViewBranches, Strings.ShortcutBranches, () =>
			{
				if (CurrentTab() is { } tab)
				{
					tab.ShowBranches();
				}
			}),
			new(Strings.MoveTabLeft, Strings.ShortcutMoveTabLeft, () => MoveCurrentTab(-1)),
			new(Strings.MoveTabRight, Strings.ShortcutMoveTabRight, () => MoveCurrentTab(1)),
			new(Strings.CloseOtherTabs, Strings.ShortcutCloseOtherTabs, CloseOtherTabs),
			new(Strings.CloseAllTabs, Strings.ShortcutCloseAllTabs, CloseAllTabs),
			new(Strings.ViewChat, Strings.ShortcutChat, () =>
			{
				if (CurrentTab() is { } tab)
				{
					tab.ShowChat();
				}
			}),
		};

		// 手动折叠只在扩展启用且当前回合空闲时出现：禁用时给一个点了没反应的命令更让人困惑。
		if (CurrentTab() is { CanFoldContext: true } foldTab)
		{
			commands.Add(new PaletteCommand(Strings.StatisticsFoldAction, Strings.ShortcutFoldContext, foldTab.FoldContext));
		}

		// 子代理：谁在跑、谁在等回答。排在内置命令之前，空查询也能看到等待项；
		// 同名子代理可存在于不同父会话，标题带上父会话名才分得清。
		List<PaletteCommand> subagentCommands = [];
		foreach (var entry in _subagentStatus.Entries())
		{
			var state = entry.Awaiting
				? Strings.SidebarSubagentAwaiting
				: entry.Question
					? Strings.SidebarSubagentQuestion
					: Strings.SubagentStateText(entry.State);
			var sessionId = entry.SessionId;
			var parent = entry.ParentTitle.Length > 0
				? $" · {(entry.ParentTitle.Length > 24 ? string.Concat(entry.ParentTitle.AsSpan(0, 24), "…") : entry.ParentTitle)}"
				: string.Empty;
			var changed = entry.ChangedFiles > 0
				? $" · {entry.ChangedFiles} 文件"
				: entry.MayWrite ? $" · {Strings.SidebarSubagentMayWrite}" : string.Empty;
			var failure = entry.State == SubagentState.Failed && entry.Failure is { Length: > 0 } reason
				? $" · {(reason.Length > 60 ? string.Concat(reason.AsSpan(0, 60), "…") : reason)}"
				: string.Empty;
			var steer = entry.SteerPending ? $" · {Strings.SidebarSubagentSteerPending}" : string.Empty;
			var suppressed = entry.Suppressed ? $" · {Strings.SidebarSubagentNotDelivered}" : string.Empty;
			subagentCommands.Add(new PaletteCommand(
				$"{Strings.SubagentCardTitle} · {entry.Name}{parent}",
				$"{state} · {entry.Agent}{changed}{failure}{steer}{suppressed}",
				() => _ = ActivateSessionAsync(sessionId)));

			if (entry.IsActive)
			{
				var parentSessionId = entry.ParentSessionId;
				subagentCommands.Add(new PaletteCommand(
					$"{Strings.SubagentStop} · {entry.Name}{parent}",
					$"{state} · {entry.Agent}",
					() => StopSubagentFromPalette(parentSessionId, sessionId)));
			}
		}

		commands.InsertRange(0, subagentCommands);

		if (WorktreeRegistry.Orphans() is { Count: > 0 } orphans)
		{
			commands.Insert(0, new PaletteCommand(
				Strings.WorktreeCleanup,
				Strings.WorktreeCleanupDetail(orphans.Count),
				() => _ = CleanupWorktreesAsync()));
		}

		foreach (var project in DesktopPreference.Load().RecentProjects.Where(Directory.Exists))
		{
			commands.Add(new PaletteCommand($"{Strings.RecentProjects} · {ShortCwd(project)}", project, () => _ = OpenProjectAsync(project)));
		}

		// 会话标签跳转。
		for (var index = 0; index < _tabEntries.Count; index++)
		{
			var title = _tabEntries[index] switch
			{
				SessionTab tab => tab.Title,
				DormantTab dormant => dormant.Title,
				_ => null,
			};
			if (title is null)
			{
				continue;
			}

			var target = index;
			commands.Add(new PaletteCommand(
				title,
				Strings.ShortcutSwitchTo(target + 1),
				() =>
				{
					_tabControl.SelectedIndex = target;
					UpdateStatus();
				}));
		}

		// 当前会话可以运行的斜杠命令。
		if (CurrentTab() is { } current)
		{
			foreach (var command in current.SlashCommands())
			{
				var name = command;
				commands.Add(new PaletteCommand(
					$"/{name}",
					Strings.ShortcutSlashCommand,
					() => current.Prefill($"/{name} ")));
			}
		}

		return commands;
	}

	private void CloseCurrentTab()
	{
		var index = _tabControl.SelectedIndex;
		if (index >= 0 && index < _tabEntries.Count)
		{
			CloseEntry(_tabEntries[index]);
		}
	}

	private void ShowRenameBox()
	{
		if (SelectedSession() is null)
		{
			_banner.Text(Strings.SelectSessionFirst);
			return;
		}

		_nameBox.Text = SelectedSession()?.Name ?? string.Empty;
		_nameBox.IsVisible(true);
		_nameBox.Focus();
	}

	private void TogglePin()
	{
		var selected = SelectedSession();
		if (selected is null)
		{
			_banner.Text(Strings.SelectSessionFirst);
			return;
		}

		try
		{
			var preference = DesktopPreference.Load().TogglePinned(selected.Id);
			preference.Save();
			RefreshSessions(force: true);
			RestoreSelection(selected.Id);
			_banner.Text(preference.IsPinned(selected.Id) ? Strings.Pinned(selected.Display) : Strings.Unpinned(selected.Display));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			_banner.Text(Strings.ThemeChangeFailed(ex.Message));
		}
	}

	private void UpdateProjectCaption()
	{
		var cwd = CurrentTab()?.Session.Cwd ?? CurrentDormantTab()?.Cwd ?? _cwd;
		SetProjectCaption(ShortCwd(cwd), cwd);
	}


	/// 侧栏项目是否默认展开：只认「用户上次展开过」与「包含当前选中会话」两种。
	/// 默认折叠：会话多的机器上全展开，等于每次启动都铺一遍整份清单。
	internal static bool ShouldExpandProject(string? projectCwd, bool containsSelected, IReadOnlyList<string> expandedProjects) =>
		projectCwd is { Length: > 0 } && (containsSelected || expandedProjects.Contains(projectCwd, SessionGroups.PathComparer));

	/// 该项目节点里是否有当前会话。按路径比对，不按会话 id：外部工具生成的会话
	/// 头部 id 可能与文件名里的 uuid 不一致，用 id 会漏判，把选中项折在看不见的地方。
	/// 当前标签是嵌套的子会话时，把父会话行一起展开，选中的行才看得见。
	private void ExpandCurrentSessionPath() => ExpandSessionPath(CurrentTab()?.Session.Session.SessionFile ?? CurrentDormantTab()?.Path);

	private void ExpandSessionPath(string? path)
	{
		if (path is not { Length: > 0 })
		{
			return;
		}

		foreach (var project in _sessionNodes)
		{
			if (ExpandToNode(project, path, _sessionTree.Expand))
			{
				return;
			}
		}

		foreach (var chat in _chatNodes)
		{
			if (ExpandToNode(chat, path, _chatsTree.Expand))
			{
				return;
			}
		}
	}

	private static bool ExpandToNode(TreeViewNode node, string path, Action<TreeViewNode> expand)
	{
		if (node.Tag is SidebarSessionRow { Item: var item } && string.Equals(item.Path, path, StringComparison.Ordinal))
		{
			return true;
		}

		foreach (var child in node.Children)
		{
			if (ExpandToNode(child, path, expand))
			{
				expand(node);
				return true;
			}
		}

		return false;
	}

	private static bool ContainsSession(TreeViewNode project, string? sessionPath)
	{
		if (sessionPath is null) return false;
		foreach (var child in project.Children)
		{
			if (FindSessionNode(child, sessionPath) is not null)
			{
				return true;
			}
		}

		return false;
	}

	private static TreeViewNode? FindSessionNode(TreeViewNode node, string sessionIdOrPath)
	{
		if (node.Tag is SidebarSessionRow { Item: var item } &&
			(string.Equals(item.Path, sessionIdOrPath, StringComparison.Ordinal) ||
			 string.Equals(item.Id, sessionIdOrPath, StringComparison.Ordinal)))
		{
			return node;
		}

		foreach (var child in node.Children)
		{
			if (FindSessionNode(child, sessionIdOrPath) is { } found)
			{
				return found;
			}
		}

		return null;
	}

	private void RememberProjectExpanded(object? item, bool expanded)
	{
		if (item is not TreeViewNode { Tag: SidebarProjectRow { Cwd: var cwd } } || cwd.Length == 0)
		{
			return;
		}

		if (expanded ? !_expandedProjects.Add(cwd) : !_expandedProjects.Remove(cwd))
		{
			return;
		}

		try
		{
			(DesktopPreference.Load() with { ExpandedProjects = [.. _expandedProjects] }).Save();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Save expanded projects", ex);
		}
	}

	/// 记下用户展开的会话行。刷新会重建整棵树，不记就一折到底；只存内存，不写偏好。
	private void RememberSessionRowExpanded(object? item, bool expanded)
	{
		if (item is not TreeViewNode { Tag: SidebarSessionRow { Item: var session } } || session.Path.Length == 0)
		{
			return;
		}

		if (expanded)
		{
			_expandedSessionRows.Add(session.Path);
		}
		else
		{
			_expandedSessionRows.Remove(session.Path);
		}
	}

	/// 重建后重新展开记过的会话行。项目行不算：它的展开状态另有偏好管。
	private void ExpandRememberedSessionRows(TreeViewNode node, TreeView tree)
	{
		foreach (var child in node.Children)
		{
			if (child.Tag is SidebarSessionRow { Item: { Path.Length: > 0 } session } && _expandedSessionRows.Contains(session.Path))
			{
				tree.Expand(child);
			}

			ExpandRememberedSessionRows(child, tree);
		}
	}

	private void RestoreSelection(string sessionId)
	{
		// 恢复高亮不应再次打开会话或把焦点从正在输入的控件抢走。
		_restoringSelection = true;
		try
		{
			foreach (var chat in _chatNodes)
			{
				if (FindSessionNode(chat, sessionId) is { } node)
				{
					_chatsTree.SelectedNode = node;
					return;
				}
			}

			foreach (var project in _sessionNodes)
			{
				foreach (var child in project.Children)
				{
					if (FindSessionNode(child, sessionId) is { } node)
					{
						_sessionTree.SelectedNode = node;
						return;
					}
				}
			}
		}
		finally
		{
			_restoringSelection = false;
		}
	}

	private void MoveCurrentTab(int delta)
	{
		var index = _tabControl.SelectedIndex;
		if (index >= 0 && index < _tabEntries.Count)
		{
			MoveTab(_tabEntries[index], delta);
		}
	}

	private void RebuildTabStrip()
	{
		_tabControl.ClearTabs();

		foreach (var entry in _tabEntries)
		{
			var content = entry switch
			{
				SessionTab tab => tab.View,
				DormantTab dormant => dormant.Placeholder,
				_ => null,
			};
			if (content is not null)
			{
				AddTab(header: null!, content, entry);
			}
		}
	}

	private void CloseOtherTabs()
	{
		var index = _tabControl.SelectedIndex;
		var keep = index >= 0 && index < _tabEntries.Count ? _tabEntries[index] : null;
		CloseTabs([.. _tabEntries.Where(entry => !ReferenceEquals(entry, keep))]);
	}

	private void CloseAllTabs() =>
		CloseTabs([.. _tabEntries]);

	/// 批量关闭：有子代理在跑时只问一次，不逐个标签弹窗。
	private void CloseTabs(IReadOnlyList<object> targets)
	{
		var running = 0;
		foreach (var target in targets)
		{
			if (target is SessionTab tab && !tab.DetachedSession && tab.Session.Subagents is { } hub)
			{
				running += hub.ActiveRunCount();
			}
		}

		if (running == 0)
		{
			foreach (var target in targets)
			{
				if (target is SessionTab tab)
				{
					_ = CloseTabAsync(tab, confirmRunningSubagents: false);
				}
				else if (target is DormantTab dormant)
				{
					CloseDormantTab(dormant);
				}
			}

			return;
		}

		_ = ConfirmCloseTabsAsync(targets, running);
	}

	private async Task ConfirmCloseTabsAsync(IReadOnlyList<object> targets, int running)
	{
		if (!await MessageBox.ConfirmAsync(Strings.SubagentCloseConfirm(running)).ConfigureAwait(true))
		{
			return;
		}

		foreach (var target in targets)
		{
			if (target is SessionTab tab)
			{
				await CloseTabAsync(tab, confirmRunningSubagents: false).ConfigureAwait(true);
			}
			else
			{
				CloseEntry(target);
			}
		}
	}

	private SessionTab? CurrentTab()
	{
		var index = _tabControl.SelectedIndex;
		return index >= 0 && index < _tabEntries.Count ? _tabEntries[index] as SessionTab : null;
	}

	private GitCommitAssistant CreateGitAssistant(CodingAgentSession session, CliEnvironment environment) => new(
		() => _models,
		() => session.Model,
		() => session.ThinkingLevel,
		(model, thinking, diff, cancellationToken) => GitCommitMessage.GenerateAsync(
			environment.Gateway,
			environment.Registry,
			model,
			thinking,
			diff,
			DesktopPreference.Load().GitCommitPrompt,
			provider => _arguments.ApiKey ?? environment.ProviderApiKeys.GetValueOrDefault(provider),
			cancellationToken),
		() => session.IsRunning,
		OpenGitAssistantSettings);

	private static string? _recordedUsedModel;

	/// 记住「用户最后一次真正发过消息的模型」。偏好落盘属于宿主：无窗口测试直接驱动
	/// <see cref="SessionTab"/> 时不该碰真目录里的 desktop.json。
	private static void RememberUsedModel(Model model)
	{
		var key = $"{model.Provider}/{model.Id}";
		if (string.Equals(_recordedUsedModel, key, StringComparison.Ordinal))
		{
			return;
		}

		_recordedUsedModel = key;
		try
		{
			var preference = DesktopPreference.Load();
			// 已经是这个值就不必再写盘：偏好文件只在真变了时落一次。
			if (string.Equals(preference.LastUsedModel, key, StringComparison.Ordinal))
			{
				return;
			}

			preference.RememberUsedModel(model.Provider, model.Id).Save();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// 写失败就把记账抹掉：下一条消息会重试，不能因为一次磁盘抽动从此不再记。
			_recordedUsedModel = null;
			AppLog.Failure(AppLog.For<MainWindow>(), "Save last used model", ex);
		}
	}

	/// 上次真正发过消息的模型（PiDeck 的 <c>lastUsedModel</c>）；目录里已经不存在时返回 <c>null</c>，
	/// 新会话回退到环境解析出的默认模型。显式 <c>defaultModel</c> 仍然优先（由环境解析保证）。
	private static Model? RememberedModel(CliEnvironment environment)
	{
		var key = DesktopPreference.Load().LastUsedModel;
		var separator = key.IndexOf('/');
		if (separator <= 0 || separator == key.Length - 1)
		{
			return null;
		}

		return environment.Registry.Get(key[..separator], key[(separator + 1)..]);
	}

	private void OpenGitAssistantSettings()
	{
		OpenSettingsDialog();
		if (_settingsView is not null)
		{
			_ = _settingsView.SelectSectionAsync("git");
		}
	}

	private SettingsSnapshot Snapshot() => new()
	{
		AgentDir = SessionPaths.GetAgentDir(),
		LoadArchived = () => _catalog.ListDeleted(),
		Cwd = CurrentSession()?.Cwd ?? _cwd,
		ProjectTrusted = CurrentSession()?.ProjectTrusted ?? _environment?.ProjectTrusted ?? true,
		ModelCount = _models.Count,
		Models = _models,
		CatalogModels = _environment?.Registry.List() ?? [],
		Tools = [.. CurrentSession()?.Tools.Select(static tool => tool.Name) ?? []],
		Skills = [.. CurrentSession()?.DiscoveredSkills.Select(static skill => skill.Name) ?? []],
		Resources = CurrentSession()?.Resources ?? ResourceResolver.Resolve(
			CurrentSession()?.Cwd ?? _cwd,
			SessionPaths.GetAgentDir(),
			_environment?.ProjectTrusted ?? true,
			settings: _environment?.Settings),
		McpServers = McpBuiltinEnabled
			? [.. _mcp?.Servers.Select(state => new McpServerStatus(state.Name, state.Connected, state.ToolCount, state.Error)) ?? []]
			: [],
		Session = CurrentSession(),
		SessionsRoot = _arguments.SessionDir is { Length: > 0 } dir ? dir : UsageStats.DefaultRoot(),
		// 扫描在后台线程查价格；这里只读环境引用，不回读其它 UI 状态。
		Rates = (provider, model) => _environment?.Registry.Get(provider, model)?.Cost,
	};

	private CodingAgentSession? CurrentSession() => CurrentTab()?.Session ?? _lastSessionTab?.Session;

	/// 内置 mcp 扩展被 settings.extensions 停用，或命令行显式关了 MCP/工具时不连服务器，
	/// 新会话也不再挂 MCP 工具。
	private bool McpBuiltinEnabled =>
		!_arguments.NoMcp
		&& !_arguments.NoTools
		&& (_environment?.Settings.IsBuiltinExtensionEnabled(ExtensionRules.McpBuiltin) ?? true);

	private IReadOnlyList<AgentTool> McpToolsFor(string cwd) =>
		McpBuiltinEnabled && _mcpTools.Count > 0 && IsWithinWorkspace(_cwd, cwd) ? _mcpTools : [];

	private IReadOnlyList<CodeModeNamespace> PendingNamespacesFor(string cwd) =>
		McpBuiltinEnabled && _mcp is not null && IsWithinWorkspace(_cwd, cwd)
			? [.. _mcp.PendingNamespaces.Select(static entry => new CodeModeNamespace
			{
				Name = entry.Name,
				Aliases = entry.Aliases,
				Description = entry.Description,
				Pending = true,
			})]
			: [];

	private void ApplyPendingNamespaces(CodingAgentSession session) =>
		session.SetPendingCodemodeNamespaces(PendingNamespacesFor(session.Cwd));

	/// 子目录沿用父工作区的 MCP 工具；别的项目仍不借用。
	private static bool IsWithinWorkspace(string root, string path)
	{
		var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
		return relative == "." ||
			(!Path.IsPathRooted(relative) && relative != ".." &&
			 !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
			 !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
	}

	private async Task ConnectMcpAsync()
	{
		var generation = Interlocked.Increment(ref _mcpGeneration);
		if (!McpBuiltinEnabled)
		{
			var disabled = _mcp;
			Dispatch(() =>
			{
				_mcp = null;
				_mcpTools = [];
				// 连接被停用后，已打开会话里的 MCP 工具也要撤掉，避免继续调用已释放的连接。
				foreach (var tab in _tabEntries.OfType<SessionTab>())
				{
					try
					{
						var tools = tab.Session.Tools;
						if (tools.Any(static tool => tool.Name.StartsWith("mcp__", StringComparison.Ordinal)
							|| McpResourceTools.IsResourceTool(tool.Name)))
						{
							tab.Session.SetTools(WithoutMcp(tools));
						}

						tab.Session.SetPendingCodemodeNamespaces([]);
					}
					catch (ObjectDisposedException)
					{
						// 标签正在关闭：跳过。
					}
				}

				_banner.Text(_arguments.NoMcp || _arguments.NoTools
					? Strings.McpDisabledByFlag
					: Strings.McpBuiltinDisabled);
			});
			if (disabled is not null)
			{
				_ = DisposeMcpAsync(disabled);
			}

			return;
		}

		try
		{
			var mcpWatch = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
			// 后台连接：立刻拿到连接对象，服务器连上后就地填充工具并通知会话。
			var connection = await McpServers.ConnectConfiguredInBackgroundAsync(
				_cwd,
				onError: message => ReportMcpError(generation, message),
				includeProject: _environment?.ProjectTrusted ?? true).ConfigureAwait(false);

			// 连接期间开关可能被关掉：不要在设置已经生效后把连接装回去。
			if (!McpBuiltinEnabled)
			{
				try
				{
					await connection.DisposeAsync().ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					AppLog.Failure(AppLog.For<MainWindow>(), "Dispose MCP connection after disable", ex);
				}

				return;
			}

			// 工具定义跨刷新复用，避免每次 tools/list_changed 都重新克隆参数 schema。
			var resourceTools = McpResourceTools.Create(() => connection.ResourceServers);

			Dispatch(() =>
			{
				// 连接期间又发起了重连：旧连接已经过时，不要再装回去。
				if (generation != Volatile.Read(ref _mcpGeneration))
				{
					_ = DisposeMcpAsync(connection);
					return;
				}

				_mcp = connection;

				// 服务器在运行中添加/移除工具时，同步到已打开的会话。
				connection.ToolsChanged += changed =>
				{
					var tools = ToolSetFor(changed, resourceTools);
					Dispatch(() =>
					{
						if (generation != Volatile.Read(ref _mcpGeneration) || !ReferenceEquals(_mcp, changed)) return;
						_mcpTools = tools;
						// 新连接可能一个工具也没有：也要进循环，把上一次连接留下的旧 MCP 工具摘掉。
						foreach (var tab in _tabEntries.OfType<SessionTab>().Where(tab => McpBuiltinEnabled && IsWithinWorkspace(_cwd, tab.Session.Cwd)))
						{
							tab.Session.SetTools([.. WithoutMcp(tab.Session.Tools), .. tools]);
							ApplyPendingNamespaces(tab.Session);
						}

						_settingsView?.Refresh();
					});
				};

				_mcpTools = ToolSetFor(connection, resourceTools);

				foreach (var tab in _tabEntries.OfType<SessionTab>().Where(tab => McpBuiltinEnabled && IsWithinWorkspace(_cwd, tab.Session.Cwd)))
				{
					tab.Session.SetTools([.. WithoutMcp(tab.Session.Tools), .. _mcpTools]);
					ApplyPendingNamespaces(tab.Session);
				}

				_settingsView?.Refresh();
			});

			// 后台填充完成前 Servers/Errors 都是空的；等它收尾后再写横幅，避免把旧错误留在侧栏。
			_ = ReportMcpResultAsync(connection, generation, mcpWatch);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Connect MCP servers", ex);
			Dispatch(() => _banner.Text($"MCP：{ex.Message}"));
		}
	}

	// 重连会 dispose 上一代连接；它迟到的 onError 不能覆盖新一代的状态。
	private void ReportMcpError(int generation, string message)
	{
		Dispatch(() =>
		{
			if (generation != Volatile.Read(ref _mcpGeneration)) return;
			_banner.Text($"MCP：{message}");
		});
	}

	private async Task ReportMcpResultAsync(McpConnection connection, int generation, Stopwatch? watch)
	{
		try
		{
			await connection.WaitForAllAsync(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Wait for MCP connections", ex);
		}

		Dispatch(() =>
		{
			if (generation != Volatile.Read(ref _mcpGeneration) || !ReferenceEquals(_mcp, connection)) return;
			var errors = connection.Errors;
			if (watch is not null)
			{
				Diagnostics.Record("mcp.connect", watch, $"servers={connection.Servers.Count}, errors={errors.Count}");
			}
			AppLog.For<MainWindow>().ZLogInformation($"MCP connections ready: servers={connection.Servers.Count}, errors={errors.Count}");
			// 没连到任何服务器时保持别处写入的提示（例如刚保存的配置提示），不要把它抹掉。
			if (McpBannerText(errors, connection.Servers.Count, _mcpTools.Count) is { } banner)
			{
				_banner.Text(banner);
			}
			_settingsView?.Refresh();
		});
	}

	// 横幅只有一行：有错误报第一条，全部连上报汇总；没有服务器时不动别的提示。
	internal static string? McpBannerText(IReadOnlyList<string> errors, int servers, int tools) =>
		errors.Count > 0 ? $"MCP：{errors[0]}"
			: servers > 0 ? Strings.McpConnected(servers, tools)
			: null;

	internal async Task ReconnectMcpAsync()
	{
		// 设置页的 mcp 开关与重连按钮可能连续触发；并发重建会释放刚建好的连接。
		if (!await _mcpReconnectGate.WaitAsync(0).ConfigureAwait(false))
		{
			return;
		}

		try
		{
			// 先作废旧连接的代次：清理期间迟到的错误也不能写回横幅。
			Interlocked.Increment(ref _mcpGeneration);
			Dispatch(_banner.Clear);
			var previous = _mcp;
			_mcp = null;
			_mcpTools = [];
			await DisposeMcpAsync(previous).ConfigureAwait(false);

			await ConnectMcpAsync().ConfigureAwait(false);
		}
		finally
		{
			_mcpReconnectGate.Release();
		}
	}

	private static async Task DisposeMcpAsync(McpConnection? connection)
	{
		if (connection is null)
		{
			return;
		}

		try
		{
			await connection.DisposeAsync().ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Dispose MCP connection", ex);
		}
	}

	private static IReadOnlyList<AgentTool> ToolSetFor(McpConnection connection, IReadOnlyList<AgentTool> resourceTools) =>
		connection.SnapshotTools(resourceTools);

	private static IReadOnlyList<AgentTool> WithoutMcp(IReadOnlyList<AgentTool> tools) =>
		[.. tools.Where(tool => !tool.Name.StartsWith("mcp__", StringComparison.Ordinal) && !McpResourceTools.IsResourceTool(tool.Name))];


	private static string ResolveCwd(string? cwd)
	{
		if (!string.IsNullOrWhiteSpace(cwd))
		{
			try
			{
				return Path.GetFullPath(cwd);
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
			{
				AppLog.Warning(AppLog.For<MainWindow>(), $"Invalid session cwd, falling back to the process directory: cwd={cwd}", ex);
			}
		}

		return Environment.CurrentDirectory;
	}

	private CliEnvironment EnvironmentFor(string cwd)
	{
		var key = ResolveCwd(cwd);
		if (_environments.TryGetValue(key, out var cached))
		{
			return cached;
		}

		var (environment, error) = CliEnvironment.CreateForDesktop(_arguments, key);
		if (environment is null)
		{
			if (_environment is null)
			{
				throw new InvalidOperationException(error ?? Strings.NoSession);
			}

			// 另一个项目可能缺配置（例如 models.json 不完整）；用启动环境继续，至少会话可读。
			_banner.Text(Strings.EnvironmentFallback(key, error ?? string.Empty));
			_environments[key] = _environment;
			return _environment;
		}

		_environments[key] = environment;
		return environment;
	}

	private static string ShortCwd(string cwd)
	{
		if (cwd.Length == 0)
		{
			return "?";
		}

		var trimmed = Path.TrimEndingDirectorySeparator(cwd);
		var name = Path.GetFileName(trimmed);
		return name.Length > 0 ? name : trimmed;
	}

	/// 把后台线程的进度汇报转到 UI 线程。<see cref="Progress{T}"/> 依赖同步上下文，
	/// 而 MewUI 不安装它，回调会落在线程池上直接碰 BusyIndicator，所以自己调度。
	private sealed class UiProgress<T>(Action<T> apply) : IProgress<T>
	{
		public void Report(T value) => Dispatch(() => apply(value));
	}

	private static void Dispatch(Action action)
	{
		var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
		if (dispatcher is null || dispatcher.IsOnUIThread)
		{
			action();
			return;
		}

		dispatcher.BeginInvoke(action);
	}

}
