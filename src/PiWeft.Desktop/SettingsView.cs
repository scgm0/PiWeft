using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Resources;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Stats;
using PiWeft.CodingAgent.Themes;
using PiWeft.Cli;

namespace PiWeft.Desktop;

public sealed record McpServerStatus(string Name, bool Connected, int ToolCount, string? Error);

public sealed record SettingsSnapshot
{
	public required string AgentDir { get; init; }

	public required string Cwd { get; init; }

	public bool ProjectTrusted { get; init; } = true;

	public required int ModelCount { get; init; }

	public IReadOnlyList<Model> Models { get; init; } = [];

	/// 未按凭据过滤的完整模型目录；解析配置里省略的 api/baseUrl 与补全能力时用它。
	public IReadOnlyList<Model> CatalogModels { get; init; } = [];

	public required IReadOnlyList<string> Tools { get; init; }

	public required IReadOnlyList<string> Skills { get; init; }

	public ResourceSnapshot Resources { get; init; } = ResourceSnapshot.Empty;

	public required IReadOnlyList<McpServerStatus> McpServers { get; init; }

	public CodingAgentSession? Session { get; init; }

	public IReadOnlyList<SessionListItem> Archived { get; init; } = [];
	public Func<IReadOnlyList<SessionListItem>>? LoadArchived { get; init; }

	/// <summary>使用统计扫描的会话根目录；缺省用 <see cref="UsageStats.DefaultRoot"/>。</summary>
	public string? SessionsRoot { get; init; }

	/// <summary>模型价格查询；会话里没有 cost 时用它估算。</summary>
	public Func<string, string, ModelCostRates?>? Rates { get; init; }
}

/// 设置弹窗的内容：分类展示系统状态，并通过独立的配置视图管理模型、认证、Agent 与 MCP 文件。
/// 外壳（压暗背景、卡片、标题栏、保存/关闭）由 <see cref="SettingsDialog"/> 提供。
public sealed class SettingsView
{
	private readonly Func<SettingsSnapshot> _snapshot;
	private readonly StackPanel _content = new();
	private readonly StackPanel _navigation = new();
	private readonly Lazy<ConfigurationView> _configuration;
	private SecuritySection? _security;
	private NetworkSection? _network;
	private SoundSection? _sounds;
	private readonly Grid _main;
	private readonly TextBlock _sectionTitle = new();
	private readonly Action<ConfigFile> _saved;

	private readonly Func<Task>? _reconnectMcp;

	private readonly Func<Task>? _reloadResources;
	private readonly Action? _modelsChanged;
	private readonly ScrollViewer _systemView;
	private readonly ScrollViewer _searchView;
	private readonly StackPanel _searchResults = new();
	private readonly TextBlock _searchHint = new();
	private readonly TextBox _searchBox;
	private readonly Button _searchClear;
	private readonly List<Button> _searchRows = [];
	private readonly Dictionary<string, FrameworkElement> _anchors = new(StringComparer.Ordinal);
	private IReadOnlyList<SettingsSearchHit> _searchHits = [];
	private int _searchIndex;
	private string _searchQuery = string.Empty;
	private Border? _dirtyDot;
	private bool _pickingSearch;
	private readonly UsageStatsCache? _usageStatsCache;
	private UsageStatsPanel? _usageStats;
	// 分区里的后台工作（目前只有使用统计扫描）：测试要等它落地再动可视化树，
	// MewUI 的遍历栈不是线程安全的。生产路径不读这个字段。
	private Task _sectionWork = Task.CompletedTask;
	private Button? _activeNavigationButton;
	private bool _configMode;
	private bool _extensionBusy;
	private string _section = "overview";

	private ShortcutMap _shortcuts = new(DesktopPreference.Load().Shortcuts);
	private IReadOnlyList<Model> _models = [];
	private IReadOnlyList<Model> _catalog = [];

	public event Action? StateChanged;
	public event Action? AuthChanged;

	public SettingsView(
		Func<SettingsSnapshot> snapshot,
		Action<ConfigFile>? saved = null,
		Func<Task>? reconnectMcp = null,
		Func<Task>? reloadResources = null,
		Action? modelsChanged = null)
		: this(snapshot, saved, reconnectMcp, reloadResources, modelsChanged, usageStatsCache: null)
	{
	}

	internal SettingsView(
		Func<SettingsSnapshot> snapshot,
		Action<ConfigFile>? saved,
		Func<Task>? reconnectMcp,
		Func<Task>? reloadResources,
		Action? modelsChanged,
		UsageStatsCache? usageStatsCache)
	{
		_snapshot = snapshot;
		_usageStatsCache = usageStatsCache;
		var initial = snapshot();
		_models = initial.Models;
		_catalog = initial.CatalogModels;
		_saved = saved is null
			? static _ => { }
			: file =>
			{
				saved(file);
				// 保存模型/认证后宿主会重建模型环境；配置页的模型快捷选择读这份缓存。
				var next = _snapshot();
				_models = next.Models;
				_catalog = next.CatalogModels;
			};
		_reconnectMcp = reconnectMcp;
		_reloadResources = reloadResources;
		_modelsChanged = modelsChanged is null ? null : () =>
		{
			modelsChanged();
			// 在线目录覆盖层写入或还原后，配置页的模型选择器也要读新目录。
			var next = _snapshot();
			_models = next.Models;
			_catalog = next.CatalogModels;
		};
		_configuration = new(() =>
		{
			var view = new ConfigurationView(
				initial.AgentDir, initial.Cwd, _saved, () => _models, initial.ProjectTrusted, () => _catalog);
			view.StateChanged += () =>
			{
				UpdateDirtyIndicator();
				StateChanged?.Invoke();
			};
			view.AuthChanged += () =>
			{
				// 先让宿主同步重建模型目录，再刷新配置页选择器读的缓存。
				AuthChanged?.Invoke();
				var next = _snapshot();
				_models = next.Models;
				_catalog = next.CatalogModels;
			};
			return view;
		});
		_content.Spacing(AppTheme.Space4).MaxWidth(SettingsUi.ContentWidth);
		// 滚动条是覆盖在内容上的细条，贴着 ScrollViewer 右缘画。内容让出 16 DIP，
		// 卡片右缘与滚动条之间就有固定空隙，滚动时不会被压住。
		_systemView = new ScrollViewer().SmoothScrolling().Content(_content)
			.Padding(new Thickness(0, 0, AppTheme.Space4, 0))
			.AutoVerticalScroll().NoHorizontalScroll();

		// 搜索框放在内容列顶部而不是导航轨：结果行需要整行宽度，窄轨里既放不下提示也放不下面包屑。
		// 查询期间结果列表替代分区内容，导航轨保持可点，草稿与滚动位置不受影响。
		_searchBox = new TextBox().PrimarySelection()
			.StyleName(AppStyles.TextInputLine)
			.Height(AppTheme.ControlHeightMd)
			.FontSize(AppTheme.FontSizeCaption)
			// 右侧给清除键留位置，长查询不会钻到键下面。
			.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space6 + 2, 0))
			.Placeholder(Strings.SettingsSearchPlaceholder)
			.OnTextChanged(_ => ApplySearch())
			.OnKeyDown(OnSearchKeyDown)
			.HoverTip(Strings.SettingsSearchHint);
		AutomationProperties.SetName(_searchBox, Strings.SettingsSearchPlaceholder);
		AutomationProperties.SetHelpText(_searchBox, Strings.SettingsSearchHint);
		_searchHint.FontSize(AppTheme.FontSizeMicro).FaintText()
			.VerticalAlignment(VerticalAlignment.Center)
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.Margin(new Thickness(AppTheme.Space3, 0, 0, 0))
			.Text(Strings.SettingsSearchKeyHint);
		var searchIcon = AppIcons.Icon("search", AppStyles.RoleSubtle, 14)
			.Margin(new Thickness(0, 0, AppTheme.Space2, 0));
		_searchClear = SettingsUi.IconAction("x", Strings.SettingsSearchClear, () => ClearSearch())
			.HorizontalAlignment(HorizontalAlignment.Right)
			.VerticalAlignment(VerticalAlignment.Center)
			.Margin(new Thickness(0, 0, AppTheme.Space1, 0));
		_searchClear.IsVisible(false);
		// 清除键叠在输入框右端内部；外层 Grid 限宽 420，窗口变窄时跟着缩。
		var searchInput = new Grid().MaxWidth(420).HorizontalAlignment(HorizontalAlignment.Stretch)
			.Children(_searchBox, _searchClear);
		var searchRow = new DockPanel().LastChildFill()
			.Children(searchIcon.DockLeft(), _searchHint.DockRight(), searchInput);
		// 窄窗口先保输入框：提示行暂时让位，键盘说明仍在输入框的悬停提示里。
		searchRow.SizeChanged += args => _searchHint.IsVisible(args.NewSize.Width >= SearchHintMinWidth);

		_searchResults.Spacing(SearchRowSpacing);
		_searchView = new ScrollViewer().SmoothScrolling().Content(_searchResults)
			.Padding(new Thickness(0, 0, AppTheme.Space4, 0))
			.AutoVerticalScroll().NoHorizontalScroll().IsVisible(false);
		var main = _main = new Grid().Children(_systemView, _searchView);

		// 弹窗左侧导航轨：顶部是「系统设置 / 配置管理」分段，下面是分区列表。
		_navigation.Spacing(2);
		// 右内边距放在内容侧，滚动条才能贴到导航轨的分隔线旁边；分段按钮与分区名
		// 因此停在滚动条左侧，悬停和点击都不会误触滚动条。
		var navigationColumn = new Border().StyleName(AppStyles.DialogNav).Width(196)
			.Padding(new Thickness(10, AppTheme.Space3, 0, AppTheme.Space3))
			.Child(new DockPanel().LastChildFill().Children(
				new TextBlock().Text($"PiWeft {AppInfo.Version}").FontSize(AppTheme.FontSizeMicro)
					.FontFamily(AppTheme.MonoFont).FaintText()
					.Margin(new Thickness(AppTheme.Space2, AppTheme.Space2, 0, 0))
					.DockBottom(),
				new ScrollViewer().SmoothScrolling().Content(_navigation)
					.Padding(new Thickness(0, 0, 10, 0))
					.AutoVerticalScroll().NoHorizontalScroll()));

		// 右侧内容区：分区标题与搜索框固定在顶部，只有卡片列表滚动。
		var sectionHeader = new DockPanel().LastChildFill()
			.Children(_sectionTitle.FontSize(AppTheme.FontSizeTitle)
				.FontWeight(FontWeight.SemiBold).PrimaryText().VerticalAlignment(VerticalAlignment.Center));
		var header = new Border().BorderThickness(new Thickness(0, 0, 0, 1))
			.Padding(new Thickness(0, 0, 0, AppTheme.Space3))
			.WithTheme(static (theme, border) => border.BorderBrush = AppTheme.For(theme).BorderSubtle)
			.Margin(new Thickness(0, 0, AppTheme.Space4, AppTheme.Space3))
			.Child(new StackPanel().Spacing(AppTheme.Space2).Children(sectionHeader, searchRow));
		// 右内边距不再包住整列：滚动条要贴弹窗右缘。内容侧的留白交给 _systemView 的 Padding。
		var contentColumn = new Border().StyleName(AppStyles.DialogContent)
			.Padding(new Thickness(AppTheme.Space4 + 4, AppTheme.Space3, 0, AppTheme.Space4))
			.Child(new DockPanel().LastChildFill().Children(header.DockTop(), main));
		View = new Grid().Columns("auto,*")
			.Children(navigationColumn.Column(0), contentColumn.Column(1));
		BuildNavigation();
		Refresh();
	}

	public UIElement View { get; }

	public bool IsConfigMode => _configMode;

	public bool CanSave => _configuration.IsValueCreated && _configuration.Value.CanSave;

	public void SaveDraft()
	{
		if (_configuration.IsValueCreated) _configuration.Value.SaveDraft();
	}

	/// <summary>仅用于 <c>--ui-smoke config-dirty</c>：把配置草稿标脏，截图导航点与标题栏状态。</summary>
	internal void MarkConfigDirtyForSmoke()
	{
		if (_configuration.IsValueCreated) _configuration.Value.MarkDirtyForSmoke();
	}

	public void FocusNavigation()
	{
		if (_activeNavigationButton is { } active)
		{
			active.Focus();
			return;
		}

		foreach (var child in _navigation.Children)
		{
			if (child is Button button)
			{
				button.Focus();
				return;
			}

			if (child is Grid grid && grid.Children.OfType<Button>().FirstOrDefault() is { } nested)
			{
				nested.Focus();
				return;
			}
		}
	}

	public void ApplyTheme()
	{
		if (_configuration.IsValueCreated) _configuration.Value.ApplyTheme();
		_usageStats?.ApplyTheme();
		AppStyles.ApplyTextColors((Element)View);
	}

	/// <summary>关闭前确认：有未保存草稿时询问，确认放弃后真正回滚到磁盘内容。</summary>
	public async Task<bool> CanCloseAsync()
	{
		if (!_configuration.IsValueCreated) return true;
		if (!await _configuration.Value.CanDiscardAsync()) return false;
		// 用户确认「放弃」后必须真的丢掉草稿；只隐藏弹窗会让下次打开又看到旧修改。
		if (_configuration.Value.IsDirty) _configuration.Value.Discard();
		return true;
	}
	public bool IsDirty => _configuration.IsValueCreated && _configuration.Value.IsDirty;

	/// <summary>有未保存修改时返回当前配置分区名，供标题栏显示「模型 · 未保存」。</summary>
	public string? DirtySectionTitle => _configMode && IsDirty
		? SettingsSections.Title(_section)
		: null;

	/// <summary>搜索框是否有查询；弹窗在结果/清除键获得焦点时据此处理 Esc。</summary>
	internal bool HasActiveSearch => IsSearching;

	/// <summary>清除当前搜索；供弹窗级 Esc 使用。</summary>
	internal void ClearActiveSearch() => ClearSearch();

	/// <summary>把键盘焦点交给搜索框（Ctrl/Cmd+F）；已有查询时全选，输入直接替换。</summary>
	public void FocusSearch()
	{
		_searchBox.Focus();
		_searchBox.SelectAll();
	}

	/// <summary>仅用于 <c>--ui-smoke settings-search</c>：填入查询词供截图。</summary>
	internal void SearchForSmoke(string query) => _searchBox.Text = query;

	/// <summary>测试用：当前分区标识。</summary>
	internal string CurrentSection => _section;

	/// <summary>测试用：当前分区是否注册了指定锚点。</summary>
	internal bool HasAnchorForTest(string key) => _anchors.ContainsKey(key);

	/// <summary>测试用：当前搜索结果数。</summary>
	internal int SearchResultCount => _searchHits.Count;

	/// <summary>测试用：选中一条搜索结果并完成跳转。</summary>
	internal Task SelectSearchResultForTest(int index) => PickSearchHitAsync(index);

	/// <summary>关闭后重开时回到分区内容，不带着上一次的搜索结果。</summary>
	internal void ResetSearch() => ClearSearch(focusSearch: false);

	/// <summary>关闭设置弹窗时收起配置页的临时浮层（模型选择器）。</summary>
	internal void CloseTransientPanels()
	{
		if (_configuration.IsValueCreated) _configuration.Value.CloseTransientPanels();
	}

	public void ShowConfiguration() => _ = SwitchModeAsync(true);

	/// <summary>重开弹窗时重读当前配置文件；外部改过 settings.json 后不会拿旧页面撞保存冲突。</summary>
	internal void ReloadConfiguration()
	{
		if (_configMode && _configuration.IsValueCreated) _configuration.Value.ReloadFromDisk();
	}

	/// <summary>测试用：等待配置模式真正切换完成。</summary>
	internal Task ShowConfigurationForTestAsync() => SwitchModeAsync(true);

	private bool IsSearching => _searchQuery.Length > 0;

	private async Task<bool> SwitchModeAsync(bool config)
	{
		ClearCapture();
		if (_configMode == config)
		{
			if (IsSearching) ClearSearch();
			return true;
		}

		if (!config && !await _configuration.Value.CanDiscardAsync()) return false;
		if (!config) _configuration.Value.Discard();
		else
		{
			if (!await _configuration.Value.OpenAsync(ConfigFile.Models)) return false;
			if (!_main.Children.Contains(_configuration.Value.View)) _main.Children(_configuration.Value.View);
		}

		// 切换已成功才收起结果页；放弃修改时保留用户正在看的搜索。
		if (IsSearching) ClearSearch(focusSearch: false);
		_configMode = config;
		_section = config ? "models" : "overview";
		_configuration.Value.View.IsVisible(config);
		_systemView.IsVisible(!config);
		BuildNavigation();
		Refresh();
		StateChanged?.Invoke();
		FocusNavigation();
		return true;
	}

	private void BuildNavigation()
	{
		_navigation.Clear();
		_activeNavigationButton = null;
		_dirtyDot = null;

		// 分段切换：与 PiDeck 一样放在导航顶部，两个分区在同一块轨道里。
		_navigation.Children(new Border().StyleName(AppStyles.SegmentTrack)
			.Padding(new Thickness(3)).Margin(new Thickness(0, 0, 0, AppTheme.Space3))
			.Child(new Grid().Columns("*,*").Spacing(AppTheme.Space1).Children(
				ModeButton("settings", Strings.SystemSettings, !_configMode, () => _ = SwitchModeAsync(false)).Column(0),
				ModeButton("square-pen", Strings.ConfigTitle, _configMode, () => _ = SwitchModeAsync(true)).Column(1))));

		var dirtySection = _configMode ? _section : null;
		if (_configMode)
		{
			AddNavigationGroup(Strings.ConfigurationGroup, first: true);
			foreach (var section in SettingsSections.Config)
			{
				AddNavigationButton(section.Id, section.Icon, section.Title,
					dirtyIndicator: string.Equals(section.Id, dirtySection, StringComparison.Ordinal));
			}
		}
		else
		{
			var first = true;
			foreach (var (label, sections) in SettingsSections.Groups)
			{
				AddNavigationGroup(label, first);
				first = false;
				foreach (var section in sections)
				{
					AddNavigationButton(section.Id, section.Icon, section.Title);
				}
			}
		}

		_sectionTitle.Text(IsSearching ? Strings.SettingsSearchResults : SectionTitle(_section));
	}

	private static string SectionTitle(string id) => SettingsSections.Title(id);

	private void AddNavigationGroup(string title, bool first)
	{
		_navigation.Children(new TextBlock().Text(title)
			.FontSize(11).FontWeight(FontWeight.SemiBold).FaintText()
			.Margin(new Thickness(AppTheme.Space2, first ? 0 : AppTheme.Space3, 0, AppTheme.Space1)));
	}

	private void AddNavigationButton(string id, string icon, string title, bool dirtyIndicator = false)
	{
		var active = id == _section;
		var label = new TextBlock().Text(title).FontSize(AppTheme.FontSizeControl);
		if (active) label.PrimaryText(); else label.MutedText();
		var button = new Button()
			.Content(new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(AppIcons.Icon(icon, active ? AppStyles.RolePrimary : AppStyles.RoleSubtle, 15), label))
			.OnClick(() => _ = SelectSectionAsync(id))
			.StyleName(active ? AppStyles.SelectedButton : AppStyles.GhostButton)
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.MinHeight(AppTheme.ControlHeightMd + 2)
			.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space2, 0));
		if (active) _activeNavigationButton = button;

		// 未保存时只有当前配置分区有点；点不参与命中测试，点击落回按钮。
		if (!dirtyIndicator)
		{
			_navigation.Children(button);
			return;
		}

		_dirtyDot = new Border().Width(6).Height(6).CornerRadius(3)
			.HorizontalAlignment(HorizontalAlignment.Right)
			.VerticalAlignment(VerticalAlignment.Center)
			.Margin(new Thickness(0, 0, AppTheme.Space2, 0))
			.IsHitTestVisible(false)
			.WithTheme(static (theme, dot) => dot.Background = AppTheme.For(theme).Warning);
		_dirtyDot.IsVisible(IsDirty);
		_navigation.Children(new Grid().Children(button, _dirtyDot));
	}

	private void UpdateDirtyIndicator()
	{
		_dirtyDot?.IsVisible(_configMode && IsDirty);
	}

	private static Button ModeButton(string icon, string text, bool active, Action onClick)
	{
		var label = new TextBlock().Text(text).FontSize(AppTheme.FontSizeCaption)
			.HorizontalAlignment(HorizontalAlignment.Center);
		if (active)
		{
			// 选中段加半粗，暗色下即使只看到明度差也能靠字重认出当前分区。
			label.PrimaryText().FontWeight(FontWeight.SemiBold);
		}
		else label.MutedText();
		return new Button()
			.Content(new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
				.HorizontalAlignment(HorizontalAlignment.Center).VerticalAlignment(VerticalAlignment.Center)
				.Children(AppIcons.Icon(icon, active ? AppStyles.RolePrimary : AppStyles.RoleSubtle, 14), label))
			.OnClick(onClick)
			.StyleName(active ? AppStyles.SegmentButtonActive : AppStyles.SegmentButton)
			.Height(AppTheme.ControlHeightSm + 2)
			.HorizontalAlignment(HorizontalAlignment.Stretch);
	}

	internal async Task OpenAuthLoginSmokeAsync(string providerId)
	{
		await SwitchModeAsync(true);
		await SelectSectionAsync("auth");
		if (_configuration.IsValueCreated) _configuration.Value.StartAuthLoginForSmoke(providerId);
	}

	/// <summary>仅用于 <c>--ui-smoke config-form:&lt;kind&gt;</c>：切到配置分区并打开表单。</summary>
	internal async Task OpenConfigFormSmokeAsync(string kind)
	{
		await SwitchModeAsync(true);
		await SelectSectionAsync(kind == "mcp" ? "mcp" : "models");
		if (_configuration.IsValueCreated) _configuration.Value.OpenFormForSmoke(kind);
	}

	internal async Task OpenToolMenuSmokeAsync()
	{
		await SwitchModeAsync(true);
		await SelectSectionAsync("agent");
		if (_configuration.IsValueCreated) _configuration.Value.OpenToolMenuForSmoke();
	}

	/// <summary>仅供 <c>--ui-smoke config-fetch</c>：摆出拉取面板和图片输入建议区。</summary>
	internal async Task OpenRemoteFetchSmokeAsync()
	{
		await SwitchModeAsync(true);
		await SelectSectionAsync("models");
		if (_configuration.IsValueCreated && !_configuration.Value.ShowRemoteFetchForSmoke())
		{
			Console.Error.WriteLine("PiWeft: config-fetch smoke 没有可用的供应商模型");
			Environment.ExitCode = 1;
		}
	}

	internal async Task SelectSectionAsync(string section)
	{
		// 改键捕获属于快捷键分区；切走分区后不能再吃窗口按键。
		ClearCapture();

		// 入口可能从任意模式跳进来（使用统计、Git 摘要都直接在系统设置里）。
		// 先切到分区所属的模式；脏草稿的放弃确认由 SwitchModeAsync 负责。
		var targetConfig = SettingsSections.Find(section)?.Config ?? false;
		if (_configMode != targetConfig && !await SwitchModeAsync(targetConfig)) return;

		if (_section == section)
		{
			// 点导航离开搜索时回到分区内容；同一分区也把结果页收起来。
			if (IsSearching) ClearSearch(focusSearch: false);
			return;
		}

		if (_configMode)
		{
			var file = SettingsSections.FileOf(section);
			// 放弃修改被取消时保留搜索，不要把用户正在看的结果清掉。
			if (!await _configuration.Value.OpenAsync(file, section == "source")) return;
		}

		if (IsSearching) ClearSearch(focusSearch: false);
		if (_section == "usage" && section != "usage")
		{
			_usageStats?.Cancel();
		}

		_section = section;
		BuildNavigation();
		Refresh();
		StateChanged?.Invoke();
		FocusNavigation();
	}

	/// 当前分区里在途的后台工作（仅测试用）。
	internal Task WaitForSectionWorkAsync() => _sectionWork;

	private void Toast(string message, ToastKind kind = ToastKind.Info) => Toasts.Show(_sectionTitle, message, kind);

	/// 最近一次分区构建失败的原因；正常时为 <c>null</c>。
	/// 图标缺失一类错误记在这里并给出可见提示，不留空白面板。
	internal string? LastSectionError { get; private set; }

	public void Refresh()
	{
		if (_configMode)
		{
			// 配置模式隐藏系统设置页；使用统计的扫描没有可见目标，停掉即可。面板留着复用。
			_usageStats?.Cancel();
			return;
		}

		// 诊断分区的每秒脉冲跟随分区生命周期：重建前先停掉，避免旧面板的定时器继续跑。
		_diagnosticsPulse?.Stop();
		_diagnosticsPulse = null;
		_diagnosticsLive = null;
		var snapshot = _snapshot();
		_models = snapshot.Models;
		_catalog = snapshot.CatalogModels;
		if (_section != "usage")
		{
			_usageStats?.Cancel();
		}
		_content.Clear();
		_anchors.Clear();
		SmoothScroll.For(_systemView).Stop();
		_systemView.SetScrollOffsets(0, 0);
		LastSectionError = null;

		try
		{
			switch (_section)
			{
				case "appearance": _content.Children(AppearanceSection()); break;
				case "git": _content.Children(GitSection()); break;
				case "quickMessages": _content.Children(QuickMessagesSection()); break;
				case "extensions": _content.Children(ExtensionsSection(snapshot)); break;
				case "contextFold":
					_content.Children(new ContextFoldSection(
						() => snapshot.AgentDir,
						() => _saved(ConfigFile.Settings),
						Toast,
						() => snapshot.Session?.Model).View);
					break;
				case "resources": _content.Children(ResourcesSection()); break;
				case "session": _content.Children(SessionSection(snapshot.Session)); break;
				case "security": _content.Children(SecuritySection(snapshot.AgentDir)); break;
				case "network":
					_network ??= new NetworkSection(
						() => _snapshot().AgentDir,
						() => _saved(ConfigFile.Settings),
						Toast);
					_network.Reload();
					_content.Children(_network.View);
					Anchor("network.mode", _network.ModeAnchor);
					Anchor("network.proxy", _network.ProxyAnchor);
					Anchor("network.bypass", _network.BypassAnchor);
					break;
				case "sounds": _content.Children(SoundSection()); break;
				case "usage":
					// 面板跨分区保留：切区间、滚动位置与最近一次扫描都不丢；重进由共享缓存核对文件变化。
					if (_usageStats is null)
					{
						// 根目录与价格委托在 UI 线程取好；扫描在后台线程，不能再回读快照。
						var usageRoot = snapshot.SessionsRoot is { Length: > 0 } root ? root : UsageStats.DefaultRoot();
						_usageStats = new UsageStatsPanel(() => usageRoot, snapshot.Rates, cache: _usageStatsCache);
					}

					_content.Children(_usageStats.View);
					_sectionWork = _usageStats.RefreshIfStaleAsync();
					break;
				case "archive": _content.Children(ArchiveSection(snapshot.LoadArchived?.Invoke() ?? snapshot.Archived)); break;
				case "catalog": _content.Children(new ModelCatalogSection(snapshot.AgentDir, _modelsChanged ?? (() => { })).View); break;
				case "shortcuts": _content.Children(ShortcutSection()); break;
				case "logs": _content.Children(LogSection()); break;
				case "diagnostics": _content.Children(DiagnosticsSection()); break;
				case "about": _content.Children(AboutSection()); break;
				default:
				{
					var toolChips = new WrapPanel().Spacing(AppTheme.Space1 + 2);
					foreach (var tool in snapshot.Tools)
					{
						toolChips.Children(SettingsUi.Badge(tool));
					}

					_content.Children(
						Group("layout-grid", Strings.SettingsEnvironment, SettingsUi.Rows([
							SettingsUi.ValueRow(Strings.SettingsAgentDir, snapshot.AgentDir,
								copy: snapshot.AgentDir, openPath: snapshot.AgentDir, copyAction: CopyValue, openAction: OpenLocation),
							SettingsUi.ValueRow(Strings.SettingsCwd, snapshot.Cwd,
								copy: snapshot.Cwd, openPath: snapshot.Cwd, copyAction: CopyValue, openAction: OpenLocation),
							SettingsUi.ValueRow(Strings.SettingsModels, snapshot.ModelCount.ToString(), mono: false),
							SettingsUi.Row(Strings.SettingsTools,
								snapshot.Tools.Count == 0 ? Strings.SettingsNone : Strings.SettingsToolsHint,
								toolChips, stacked: true),
						]), description: Strings.SettingsEnvironmentHint),
						SkillsGroup(snapshot),
						McpSection(snapshot, snapshot.McpServers));
					break;
				}
			}
		}
		catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
		{
			// 分区构建失败时保留一个可见的提示，避免整页空白。
			LastSectionError = ex.Message;
			AppLog.Failure(AppLog.For<SettingsView>(), $"Build settings section {_section}", ex);
			_content.Children(new TextBlock().Text(Strings.ConfigFailed)
				.FontSize(AppTheme.FontSizeControl).MutedText().TextWrapping(TextWrapping.Wrap));
		}

		_systemView.IsVisible(!IsSearching);
		_searchView.IsVisible(IsSearching);
		if (IsSearching) ApplySearch();
	}

	/// <summary>注册一个搜索锚点：命中后聚焦这个控件，滚动容器会把它带进视口。</summary>
	private void Anchor(string key, FrameworkElement element) => _anchors[key] = element;

	private void OnSearchKeyDown(KeyEventArgs key)
	{
		if (!IsSearching) return;
		switch (key.Key)
		{
			case Key.Escape:
				key.Handled = true;
				ClearSearch();
				break;
			case Key.Down:
				key.Handled = true;
				SelectSearchIndex(_searchIndex + 1);
				break;
			case Key.Up:
				key.Handled = true;
				SelectSearchIndex(_searchIndex - 1);
				break;
			case Key.Enter:
				key.Handled = true;
				if (_searchHits.Count > 0) _ = PickSearchHitAsync(_searchIndex);
				break;
		}
	}

	private void ClearSearch(bool focusSearch = true)
	{
		if ((_searchBox.Text ?? string.Empty).Length > 0)
		{
			// 置空会触发 OnTextChanged → ApplySearch，由它恢复分区内容。
			_searchBox.Text = string.Empty;
		}
		else
		{
			ApplySearch();
		}

		if (focusSearch) _searchBox.Focus();
	}

	private void ApplySearch()
	{
		var query = _searchBox.Text?.Trim() ?? string.Empty;
		var searching = query.Length > 0;
		// 只多敲了空格、或已经回到分区内容：不重建结果列表。
		if (string.Equals(query, _searchQuery, StringComparison.Ordinal) &&
			_searchView.IsVisible == searching)
		{
			return;
		}

		_searchQuery = query;
		_searchClear.IsVisible(searching);
		if (!searching)
		{
			_searchHits = [];
			_searchIndex = 0;
			_searchRows.Clear();
			_searchResults.Clear();
			_searchView.IsVisible(false);
			SmoothScroll.For(_searchView).Stop();
			_searchView.SetScrollOffsets(0, 0);
			_systemView.IsVisible(!_configMode);
			if (_configuration.IsValueCreated) _configuration.Value.View.IsVisible(_configMode);
			_searchHint.Text(Strings.SettingsSearchKeyHint);
			_sectionTitle.Text(SectionTitle(_section));
			return;
		}

		_searchHits = SettingsSearch.Match(_searchQuery);
		// -1 让 RenderSearchResults 末尾的 SelectSearchIndex(0) 把首行设为选中态。
		_searchIndex = -1;
		_searchView.IsVisible(true);
		SmoothScroll.For(_searchView).Stop();
		_searchView.SetScrollOffsets(0, 0);
		_systemView.IsVisible(false);
		if (_configuration.IsValueCreated) _configuration.Value.View.IsVisible(false);
		_sectionTitle.Text(Strings.SettingsSearchResults);
		_searchHint.Text(Strings.SettingsSearchCount(_searchHits.Count) + " · " + Strings.SettingsSearchHelp);
		RenderSearchResults();
	}

	private void RenderSearchResults()
	{
		_searchResults.Clear();
		_searchRows.Clear();
		if (_searchHits.Count == 0)
		{
			_searchResults.Children(new TextBlock().Text(Strings.SettingsSearchNoResults)
				.FontSize(AppTheme.FontSizeCaption).MutedText().TextWrapping(TextWrapping.Wrap));
			return;
		}

		for (var index = 0; index < _searchHits.Count; index++)
		{
			var position = index;
			var hit = _searchHits[index];
			var title = new TextBlock().FontSize(AppTheme.FontSizeControl).PrimaryText()
				.TextTrimming(TextTrimming.CharacterEllipsis)
				.VerticalAlignment(VerticalAlignment.Center);
			if (hit.TitleIndices.Count == 0)
			{
				// 分区名/别名命中时标题没有高亮段，直接给文本，省掉一层 Run。
				title.Text(hit.Entry.Title);
			}
			else
			{
				foreach (var (text, isHit) in SettingsSearch.Segments(hit.Entry.Title, hit.TitleIndices))
				{
					title.Inlines.Add(new Run(text)
					{
						// 命中段只加粗：主文字色已经是最高对比，再换色会像链接。
						FontWeight = isHit ? FontWeight.SemiBold : null,
					});
				}
			}

			var breadcrumb = new TextBlock().Text(hit.Entry.SectionTitle)
				.FontSize(AppTheme.FontSizeCaption).MutedText()
				.VerticalAlignment(VerticalAlignment.Center)
				.Margin(new Thickness(AppTheme.Space3, 0, 0, 0));
			var content = new DockPanel().LastChildFill();
			// 分区入口的标题就是面包屑，再标一次只会重复；具体设置项一律标注归属，
			// 即使它的名字刚好与分区同名（例如「性能诊断开关」）也能分清。
			if (!hit.Entry.Id.StartsWith("section:", StringComparison.Ordinal))
			{
				content.Children(breadcrumb.DockRight());
			}

			content.Children(title);
			var row = new Button().Height(SearchRowHeight)
				.Padding(new Thickness(AppTheme.Space3, 0, AppTheme.Space3, 0))
				.StyleName(AppStyles.GhostButton)
				.Content(content)
				.OnClick(() => _ = PickSearchHitAsync(position))
				.HoverTip(hit.Entry.SectionTitle);
			row.MouseEnter += _ => SelectSearchIndex(position);
			_searchRows.Add(row);
			_searchResults.Children(row);
		}

		SelectSearchIndex(0);
	}

	private void SelectSearchIndex(int index)
	{
		if (_searchRows.Count == 0) return;
		var count = _searchRows.Count;
		var next = ((index % count) + count) % count;
		var previous = _searchIndex;
		_searchIndex = next;
		// 只重设两行：方向键连按时不再对整张结果表重解样式。
		if (previous >= 0 && previous < count && previous != next)
		{
			_searchRows[previous].StyleName(AppStyles.GhostButton);
		}

		if (previous != next) _searchRows[next].StyleName(AppStyles.SelectedButton);

		var top = _searchIndex * SearchRowPitch;
		var viewport = _searchView.Bounds.Height;
		if (viewport <= 0) return;
		var offset = _searchView.VerticalOffset;
		// 键盘选择要立即到位；先停掉滚轮留下的平滑动画，否则两者会抢同一个偏移。
		SmoothScroll.For(_searchView).Stop();
		if (top < offset)
		{
			_searchView.SetScrollOffsets(0, top);
		}
		else if (top + SearchRowHeight > offset + viewport)
		{
			_searchView.SetScrollOffsets(0, top + SearchRowHeight - viewport);
		}
	}

	private async Task PickSearchHitAsync(int index)
	{
		// 回车连按/双击结果行会重入：进行中的一次没结束前忽略后续点击，避免弹两次放弃确认。
		if (_pickingSearch || index < 0 || index >= _searchHits.Count) return;
		_pickingSearch = true;
		try
		{
			var entry = _searchHits[index].Entry;
			if (_configMode != entry.Config && !await SwitchModeAsync(entry.Config)) return;
			await SelectSectionAsync(entry.Section);
			if (entry.Anchor is not { } anchorKey || !_anchors.TryGetValue(anchorKey, out var anchor)) return;

			// 新分区还没排版，立刻 Focus 时控件尺寸为 0，ScrollViewer 不会滚动。
			// 排到 Render 优先级：Layout 优先级更高，先完成布局再定位。
			var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
			if (dispatcher is null)
			{
				if (anchor.IsVisible) anchor.Focus();
				return;
			}

			dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
			{
				if (anchor.IsVisible) anchor.Focus();
			});
		}
		catch (Exception ex)
		{
			// 事件处理器的 async 任务没人 await：异常必须就地记录，不然会静默丢掉。
			AppLog.Failure(AppLog.For<SettingsView>(), "Open settings search result", ex);
			Toast(Strings.ConfigFailed, ToastKind.Error);
		}
		finally
		{
			_pickingSearch = false;
		}
	}

	private const double SearchRowHeight = 44;
	private const double SearchRowSpacing = 2;
	private const double SearchRowPitch = SearchRowHeight + SearchRowSpacing;

	// 低于这个宽度时结果提示行让位给输入框。
	private const double SearchHintMinWidth = 480;

	private Element AppearanceSection()
	{
		var snapshot = _snapshot();
		var entries = new List<(string Label, string Value, AppPalette Palette)>
		{
			(Strings.ThemeDark, DesktopPreference.DarkTheme, AppPalette.Dark),
			(Strings.ThemeLight, DesktopPreference.LightTheme, AppPalette.Light),
			(Strings.ThemeSystem, DesktopPreference.SystemTheme, AppPalette.Dark),
		};

		// 自定义主题：用户与项目 themes 目录下能解析的 pi 主题文件。
		foreach (var (name, error) in DesktopTheme.ListCustomThemes(snapshot.Cwd, snapshot.AgentDir))
		{
			if (error is not null)
			{
				// 无效主题只在资源侧提示，不进入主题选择器。
				continue;
			}

			var resolved = DesktopTheme.Resolve(name, snapshot.Cwd, snapshot.AgentDir);
			entries.Add((name, name, resolved.Light ?? resolved.Dark ?? AppPalette.Dark));
		}

		var current = DesktopPreference.Load().Theme;
		var selectedIndex = Math.Max(0, entries.FindIndex(entry => string.Equals(entry.Value, current, StringComparison.Ordinal)));

		// 换肤会触发浮层重解析，重建过程中按钮可能再次抛 Click；
		// 用重入保护避免同一轮里反复保存/应用主题。
		var applying = false;
		var buttons = new List<Button>();
		var marks = new List<Image>();
		var names = new List<TextBlock>();
		void ApplyThemeValue(string value)
		{
			if (applying) return;
			applying = true;
			try
			{
				try
				{
					(DesktopPreference.Load() with { Theme = value }).Save();
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					return;
				}

				var resolved = DesktopTheme.Resolve(value, snapshot.Cwd, snapshot.AgentDir);
				DesktopTheme.Apply(resolved);
			}
			finally
			{
				applying = false;
			}
		}

		void Select(int index)
		{
			if (index < 0 || index >= buttons.Count) return;
			for (var at = 0; at < buttons.Count; at++)
			{
				var active = at == index;
				buttons[at].StyleName(active ? AppStyles.SelectedButton : AppStyles.CardButton);
				marks[at].IsVisible(active);
				if (active) names[at].AccentText(); else names[at].PrimaryText();
			}

			ApplyThemeValue(entries[index].Value);
		}

		var previews = new WrapPanel().Spacing(AppTheme.Space2);
		for (var index = 0; index < entries.Count; index++)
		{
			var selected = index;
			var entry = entries[index];
			var isSystem = string.Equals(entry.Value, DesktopPreference.SystemTheme, StringComparison.Ordinal);
			var check = AppIcons.Icon("check", AppStyles.RolePrimary, 13)
				.IsVisible(selected == selectedIndex);
			marks.Add(check);
			var name = new TextBlock().Text(entry.Label).FontSize(AppTheme.FontSizeCaption)
				.VerticalAlignment(VerticalAlignment.Center);
			if (index == selectedIndex) name.AccentText(); else name.PrimaryText();
			names.Add(name);
			var caption = new DockPanel().LastChildFill().Children(check.DockRight(), name);
			var button = new Button().Width(214).Padding(new Thickness(AppTheme.Space2))
				.Content(new StackPanel().Spacing(AppTheme.Space2).Children(
					ThemeMiniature(entry.Palette, split: isSystem),
					caption))
				.OnClick(() => Select(selected))
				.StyleName(index == selectedIndex ? AppStyles.SelectedButton : AppStyles.CardButton);
			buttons.Add(button);
			previews.Children(button);
		}

		// 主题卡片本身就是选择器；搜索锚点落在当前主题上，跳到这一行时焦点看得见。
		Anchor("appearance.theme", buttons[Math.Min(selectedIndex, buttons.Count - 1)]);

		var sizes = new double[] { 14, 16, 18, 20, 22 };
		var widths = new double[] { 760, 880, 1060, 1360 };
		var widthLabels = new[] { Strings.ReadingCompact, Strings.ReadingWidthStandard, Strings.ReadingComfortable, Strings.ReadingWide };
		var widthPreviews = new double[] { 240, 270, 300, 360 };
		var lineHeights = new double[] { 1.6, 1.75, 1.9 };
		var preference = DesktopPreference.Load();
		var font = new ComboBox().Width(180).ItemsSource(ItemsView.Create(sizes.Select(size => $"{size:0} px").ToArray()))
			.SelectedIndex(Math.Max(0, Array.IndexOf(sizes, preference.ChatFontSize)));
		var widthIndex = NearestWidthIndex(widths, preference.ReadingWidth);
		var width = new ComboBox().Width(180).ItemsSource(ItemsView.Create(widthLabels))
			.SelectedIndex(widthIndex);
		var lineHeight = new ComboBox().Width(180)
			.ItemsSource(ItemsView.Create(new[] { Strings.ReadingLineDefault, Strings.ReadingLineRelaxed, Strings.ReadingLineLoose }))
			.SelectedIndex(Math.Max(0, Array.IndexOf(lineHeights, preference.ChatLineHeight)));
		Anchor("appearance.font", font);
		Anchor("appearance.width", width);
		Anchor("appearance.line-height", lineHeight);
		var sample = new TextBlock().Text(Strings.ReadingSample).FontSize(preference.ChatFontSize)
			.PrimaryText().TextWrapping(TextWrapping.Wrap).MaxWidth(widthPreviews[widthIndex]);
		var sampleColumn = new Border().StyleName(AppStyles.CardMuted).CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space3))
			.MaxWidth(widthPreviews[widthIndex] + AppTheme.Space3 * 2)
			.HorizontalAlignment(HorizontalAlignment.Left)
			.Child(sample);
		void SaveReading(DesktopPreference next)
		{
			try { next.Save(); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Toast(Strings.ConfigFailed, ToastKind.Error); return; }
			ReadingPreferences.Apply(next);
			sample.FontSize(next.ChatFontSize);
			if (width.SelectedIndex >= 0)
			{
				sample.MaxWidth(widthPreviews[width.SelectedIndex]);
				sampleColumn.MaxWidth(widthPreviews[width.SelectedIndex] + AppTheme.Space3 * 2);
			}
		}
		font.SelectionChanged += _ =>
		{
			if (font.SelectedIndex >= 0) SaveReading(DesktopPreference.Load() with { ChatFontSize = sizes[font.SelectedIndex] });
		};
		width.SelectionChanged += _ =>
		{
			if (width.SelectedIndex >= 0) SaveReading(DesktopPreference.Load() with { ReadingWidth = widths[width.SelectedIndex] });
		};
		lineHeight.SelectionChanged += _ =>
		{
			if (lineHeight.SelectedIndex >= 0) SaveReading(DesktopPreference.Load() with { ChatLineHeight = lineHeights[lineHeight.SelectedIndex] });
		};

		// 关闭驻留：托盘不可用时置灰并走直接退出，避免隐藏后没有唤回入口。
		var traySupported = TrayIcon.IsSupported;
		var trayHint = traySupported
			? Strings.CloseToTrayHint
			: OperatingSystem.IsLinux() && IsGnomeDesktop()
				? $"{Strings.CloseToTrayUnavailable}{Strings.CloseToTrayGnomeHint}"
				: Strings.CloseToTrayUnavailable;
		var closeToTray = SettingsUi.SwitchRow(
			Strings.CloseToTraySetting, trayHint, preference.CloseToTray && traySupported,
			checkedValue =>
			{
				try
				{
					(DesktopPreference.Load() with { CloseToTray = checkedValue }).Save();
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Toast(Strings.ConfigFailed, ToastKind.Error);
				}
			},
			out var closeToTrayToggle,
			enabled: traySupported);
		Anchor("appearance.close-to-tray", closeToTrayToggle);

		// 等待期的功能提示轮播：与诊断、侧栏一样是「模块开关」，只停提示本身。
		var tips = SettingsUi.SwitchRow(
			Strings.RespondingTipsSetting, Strings.RespondingTipsSettingDesc,
			preference.RespondingTips,
			checkedValue =>
			{
				try
				{
					(DesktopPreference.Load() with { RespondingTips = checkedValue }).Save();
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Toast(Strings.ConfigFailed, ToastKind.Error);
					return;
				}

				// 状态条下次读偏好就反映新选择：这一行只是旁注，不必等重启。
				RespondingTips.Invalidate();
			},
			out var tipsToggle);
		Anchor("appearance.tips", tipsToggle);

		return new StackPanel().Spacing(AppTheme.Space4).Children(
			Group("palette", Strings.ConfigTheme, new StackPanel().Spacing(AppTheme.Space3).Children(
				previews,
				SettingsUi.Hint(Strings.ThemeFollowHint))),
			Group("file-text", Strings.ReadingSettings, SettingsUi.Rows([
				SettingsUi.Row(Strings.ChatFontSize, null, font),
				SettingsUi.Row(Strings.ReadingWidth, null, width),
				SettingsUi.Row(Strings.ChatLineHeight, null, lineHeight),
				SettingsUi.Row(Strings.ReadingSampleTitle, null, sampleColumn, stacked: true),
			])),
			Group("loader-circle", Strings.WaitingTipsGroup, SettingsUi.Rows([tips])),
			Group("layout-grid", Strings.WindowSettings, SettingsUi.Rows([closeToTray])));
	}

	/// 主题预览：一块缩小的窗口。跟随系统时左右各画一份深/浅色，避免用深色冒充系统。
	private static Border ThemeMiniature(AppPalette palette, bool split)
	{
		var content = split
			? new Grid().Columns("*,*").Children(
				Miniature(AppPalette.Dark).Column(0),
				Miniature(AppPalette.Light).Column(1))
			: Miniature(palette);
		return new Border().Height(72).CornerRadius(AppTheme.RadiusSm)
			.BorderThickness(1).BorderBrush(palette.Border)
			.Background(palette.WindowBackground)
			.ClipToBounds(true)
			.Child(content);
	}

	private static UIElement Miniature(AppPalette palette)
	{
		var sidebar = new StackPanel().Spacing(6).Padding(new Thickness(8, 7, 8, 8)).Children(
			new Border().Background(palette.TextMuted).Height(4).Width(20),
			new Border().Background(palette.TextFaint).Height(3).Width(26),
			new Border().Background(palette.TextFaint).Height(3).Width(16));
		var title = new Border().Background(palette.CardBackground).Height(9)
			.Child(new Border().Background(palette.TextFaint).Height(3).Width(32)
				.Margin(new Thickness(8, 3, 0, 0)).HorizontalAlignment(HorizontalAlignment.Left));
		var body = new StackPanel().Spacing(5).Padding(new Thickness(10, 8, 10, 8)).Children(
			new Border().Background(palette.TextMuted).Height(4).Width(56),
			new Border().Background(palette.TextFaint).Height(3).Width(78),
			new Border().Background(palette.Accent).Height(7).Width(40));
		var main = new DockPanel().LastChildFill().Children(title.DockTop(), body);
		return new Border().Background(palette.WindowBackground).Child(
			new Grid().Columns("34,*").Children(
				new Border().Background(palette.SidebarBackground).Child(sidebar).Column(0),
				main.Column(1)));
	}

	/// 把任意历史宽度映射到最近的预设档：880 这类不在旧下拉里的值也能正确显示。
	private static int NearestWidthIndex(IReadOnlyList<double> widths, double value)
	{
		var nearest = 0;
		var distance = double.MaxValue;
		for (var index = 0; index < widths.Count; index++)
		{
			var current = Math.Abs(widths[index] - value);
			if (current >= distance) continue;
			distance = current;
			nearest = index;
		}

		return nearest;
	}

	private static bool IsGnomeDesktop()
	{
		var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ??
			Environment.GetEnvironmentVariable("XDG_SESSION_DESKTOP") ?? string.Empty;
		return desktop.Split([':', ';'], StringSplitOptions.RemoveEmptyEntries)
			.Any(static name => name.Equals("gnome", StringComparison.OrdinalIgnoreCase));
	}


	private Element GitSection()
	{
		var snapshot = _snapshot();
		var preference = DesktopPreference.Load(snapshot.AgentDir);
		var models = snapshot.Models
			.Where(static model => model.Type == ModelType.Chat)
			.OrderBy(static model => model.Provider, StringComparer.OrdinalIgnoreCase)
			.ThenBy(static model => model.Id, StringComparer.OrdinalIgnoreCase)
			.ToList();

		var modelLabels = new List<string> { Strings.GitFollowSession };
		modelLabels.AddRange(models.Select(static model => $"{model.Provider}/{model.Id}"));
		var fixedModelKey = preference.GitCommitModel.Trim();
		var selectedModel = fixedModelKey.Length == 0
			? null
			: models.FirstOrDefault(model => string.Equals($"{model.Provider}/{model.Id}", fixedModelKey, StringComparison.Ordinal));

		var modelPicker = new ComboBox().ItemsSource(ItemsView.Create(modelLabels.ToArray())).Width(360);
		Anchor("git.model", modelPicker);
		modelPicker.SelectedIndex = selectedModel is null
			? 0
			: Math.Max(0, models.IndexOf(selectedModel) + 1);

		var thinkingModel = selectedModel ?? snapshot.Session?.Model;
		var levels = thinkingModel is null
			? ThinkingLevels.Model
			: ThinkingLevelResolver.GetSupported(thinkingModel);
		var thinkingLabels = new List<string> { Strings.GitFollowSession };
		thinkingLabels.AddRange(levels.Select(Strings.ThinkingLevelName));
		var fixedThinking = preference.GitCommitThinking.Trim();
		var thinkingPicker = new ComboBox().ItemsSource(ItemsView.Create(thinkingLabels.ToArray())).Width(220);
		Anchor("git.thinking", thinkingPicker);
		thinkingPicker.SelectedIndex = fixedThinking.Length == 0
			? 0
			: Math.Max(0, levels.ToList().FindIndex(level => string.Equals(level, fixedThinking, StringComparison.Ordinal)) + 1);

		var applying = false;
		void SavePreference(DesktopPreference next)
		{
			try
			{
				next.Save(snapshot.AgentDir);
				Toast(Strings.GitSummarySettingsSaved, ToastKind.Success);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Toast(Strings.ConfigFailed, ToastKind.Error);
			}
		}

		modelPicker.SelectionChanged += _ =>
		{
			if (applying || modelPicker.SelectedIndex < 0)
			{
				return;
			}

			applying = true;
			try
			{
				var value = modelPicker.SelectedIndex == 0
					? string.Empty
					: $"{models[modelPicker.SelectedIndex - 1].Provider}/{models[modelPicker.SelectedIndex - 1].Id}";
				SavePreference(DesktopPreference.Load(snapshot.AgentDir).WithGitCommitModel(value));
				// 固定模型后思考级别选项按该模型重算；重建分区比手工维护两个 ComboBox 的联动可靠。
				Refresh();
			}
			finally
			{
				applying = false;
			}
		};

		thinkingPicker.SelectionChanged += _ =>
		{
			if (applying || thinkingPicker.SelectedIndex < 0)
			{
				return;
			}

			applying = true;
			try
			{
				var value = thinkingPicker.SelectedIndex == 0
					? string.Empty
					: levels[thinkingPicker.SelectedIndex - 1];
				SavePreference(DesktopPreference.Load(snapshot.AgentDir).WithGitCommitThinking(value));
			}
			finally
			{
				applying = false;
			}
		};

		var current = snapshot.Session;

		// 提示词模板（对齐 PiDeck 的 gitCommitMessagePrompt）：{diff} 是暂存区 diff 的占位符。
		// 偏好里存空串 = 跟随内置默认模板，所以框里直接展示默认模板，用户能直接在上面改。
		// 嵌在平滑滚动的内容区里：文本框不再装控制器，否则嵌套里算不出余量、滚轮被吞。
		var promptBox = new MultiLineTextBox().PrimarySelection(smoothScroll: false)
			.Height(170)
			.FontSize(AppTheme.FontSizeCaption)
			.Padding(new Thickness(AppTheme.Space2, AppTheme.Space1, AppTheme.Space2, AppTheme.Space1))
			.StyleName(AppStyles.TextInput)
			.Text(preference.GitCommitPrompt is { Length: > 0 } customPrompt ? customPrompt : GitCommitMessage.DefaultPromptTemplate);
		Anchor("git.prompt", promptBox);
		void SavePromptTemplate(string? text)
		{
			var next = GitCommitMessage.IsDefaultTemplate(text) || string.IsNullOrWhiteSpace(text) ? string.Empty : text;
			if (string.Equals(next, DesktopPreference.Load(snapshot.AgentDir).GitCommitPrompt, StringComparison.Ordinal))
			{
				return;
			}

			SavePreference(DesktopPreference.Load(snapshot.AgentDir).WithGitCommitPrompt(text ?? string.Empty));
		}

		// 只靠失焦保存不可靠：用户改完直接点设置页其它控件、关弹窗，可能根本不会触发 LostFocus。
		// 停手 600 ms 后自动落盘（与声音分区的「改动即时生效」一致），失焦再存一次。
		var promptGate = new DispatcherTimer(TimeSpan.FromMilliseconds(600));
		promptGate.Tick += () =>
		{
			promptGate.Stop();
			SavePromptTemplate(promptBox.Text);
		};
		promptBox.OnTextChanged(_ =>
		{
			promptGate.Stop();
			promptGate.Start();
		});
		promptBox.OnLostFocus(() =>
		{
			promptGate.Stop();
			SavePromptTemplate(promptBox.Text);
		});

		var promptReset = new Button().Ghost()
			.Content(new TextBlock().Text(Strings.GitSummaryPromptReset).FontSize(AppTheme.FontSizeMicro).MutedText())
			.OnClick(() =>
			{
				promptGate.Stop();
				promptBox.Text = GitCommitMessage.DefaultPromptTemplate;
				SavePromptTemplate(GitCommitMessage.DefaultPromptTemplate);
			});

		var promptHint = SettingsUi.Hint(Strings.GitSummaryPromptHint(GitCommitMessage.DiffPlaceholder));
		var promptFooter = new DockPanel().LastChildFill()
			.Children(promptReset.DockRight(), promptHint);
		var promptRow = new StackPanel().Spacing(4).Children(
			new TextBlock().Text(Strings.GitSummaryPrompt).FontSize(AppTheme.FontSizeCaption).PrimaryText(),
			promptBox,
			promptFooter);

		var rows = new List<UIElement>
		{
			SettingsUi.Row(Strings.GitSummaryModel, null, modelPicker),
			SettingsUi.Row(Strings.GitSummaryThinking, null, thinkingPicker),
			new Border().Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space3)).Child(promptRow),
		};

		if (current is not null)
		{
			rows.Add(new TextBlock()
				.Text($"{Strings.GitFollowSession}：{current.Model.Provider}/{current.Model.Id} · {Strings.ThinkingLevelName(current.ThinkingLevel)}")
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap));
		}
		else
		{
			rows.Add(new TextBlock().Text(Strings.NoOpenSession)
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap));
		}

		return Group("git-branch", Strings.GitSummaryGeneration, SettingsUi.Rows(rows),
			description: Strings.GitSummarySettingsHint,
			meta: null);
	}

	/// 快捷消息分区：一行一条的纯文本编辑器。
	/// 落盘到 desktop.json 的 <c>quickMessages</c> 键；停手 600ms 自动保存，
	/// 不另做保存按钮：这份偏好就在当前窗口生效，不存在草稿概念。
	private Element QuickMessagesSection()
	{
		var snapshot = _snapshot();
		var agentDir = snapshot.AgentDir;
		var path = DesktopPreference.Path(agentDir);
		var items = DesktopPreference.Load(agentDir).QuickMessageList;

		// 同样嵌在平滑滚动的内容区里，文本框的内建滚轮直接写偏移。
		var box = new MultiLineTextBox().PrimarySelection(smoothScroll: false)
			.Height(240)
			.FontSize(AppTheme.FontSizeCaption)
			.Padding(new Thickness(AppTheme.Space2, AppTheme.Space1, AppTheme.Space2, AppTheme.Space1))
			.StyleName(AppStyles.TextInput)
			.Text(QuickMessages.ToLines(items));
		Anchor("quickMessages.editor", box);
		var count = new TextBlock().Text(Strings.SettingsQuickMessagesCount(items.Count, QuickMessages.MaxItems))
			.FontSize(AppTheme.FontSizeMicro).FaintText();

		void Save(string? text)
		{
			var next = QuickMessages.ParseLines(text);
			count.Text(Strings.SettingsQuickMessagesCount(next.Count, QuickMessages.MaxItems));
			// 已经与当前值一致就不写盘：切分区时失焦也会走到这里，不该为此重写整份偏好。
			var current = DesktopPreference.Load(agentDir);
			if (next.SequenceEqual(current.QuickMessageList, StringComparer.Ordinal))
			{
				return;
			}

			try
			{
				current.WithQuickMessages(next).Save(agentDir);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Toast(Strings.ConfigFailed, ToastKind.Error);
			}
		}

		// 与 Git 提示词模板同一个节奏：停手 600ms 落盘，失焦再补一次。
		// 只靠失焦不可靠：改完直接关设置或切分区时，可能不再有失焦事件。
		var gate = new DispatcherTimer(TimeSpan.FromMilliseconds(600));
		gate.Tick += () =>
		{
			gate.Stop();
			Save(box.Text);
		};
		box.OnTextChanged(_ =>
		{
			gate.Stop();
			gate.Start();
		});
		box.OnLostFocus(() =>
		{
			gate.Stop();
			Save(box.Text);
		});

		var reset = new Button().Ghost()
			.Content(new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					AppIcons.Icon("rotate-ccw", AppStyles.RoleSubtle, 12),
					new TextBlock().Text(Strings.SettingsQuickMessagesReset).FontSize(AppTheme.FontSizeMicro)
						.MutedText().VerticalAlignment(VerticalAlignment.Center)))
			.OnClick(() =>
			{
				gate.Stop();
				box.Text = QuickMessages.ToLines(QuickMessages.Defaults);
				Save(box.Text);
				Toast(Strings.SettingsQuickMessagesSaved, ToastKind.Success);
			});
		var openFile = new Button().Ghost()
			.Content(new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					AppIcons.Icon("square-pen", AppStyles.RoleSubtle, 12),
					new TextBlock().Text(Strings.SettingsQuickMessagesOpenFile).FontSize(AppTheme.FontSizeMicro)
						.MutedText().VerticalAlignment(VerticalAlignment.Center)))
			.OnClick(() =>
			{
				gate.Stop();
				Save(box.Text);
				// 偏好文件可能还没生成：先落一份再交给外部编辑器，否则找不到路径。
				if (!File.Exists(path))
				{
					DesktopPreference.Load(agentDir).Save(agentDir);
				}

				if (!Shell.OpenInEditor(path))
				{
					Toast(Strings.OpenFailed(path), ToastKind.Error);
				}
			});

		var footer = new DockPanel().LastChildFill().Children(
			new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space1)
				.VerticalAlignment(VerticalAlignment.Center).Children(openFile, reset).DockRight(),
			new StackPanel().Spacing(2).Children(
				count,
				new TextBlock().Text(Strings.SettingsQuickMessagesFileHint(path))
					.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap)));

		var content = new StackPanel().Spacing(AppTheme.Space2).Children(
			new TextBlock().Text(Strings.SettingsQuickMessagesEditor).FontSize(AppTheme.FontSizeCaption).PrimaryText(),
			box,
			new TextBlock().Text(Strings.SettingsQuickMessagesFormat(QuickMessages.MaxItems, QuickMessages.MaxLength))
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap),
			footer);

		return Group("message-square", Strings.QuickMessagesGroup, content,
			description: Strings.SettingsQuickMessagesDesc,
			meta: null);
	}

	/// 安全门分区。分区自己写 <c>settings.json</c>；保存成功后通过 <see cref="SecurityChanged"/>
	/// 通知宿主把新配置推给所有已打开的会话，只刷新设置页等于改了个看不见的开关。
	private Element SoundSection()
	{
		_sounds ??= new SoundSection();
		return _sounds.View;
	}

	private Element SecuritySection(string agentDir)
	{
		_security ??= new SecuritySection(() => agentDir, () => SecurityChanged?.Invoke());
		_security.Reload();
		return _security.View;
	}

	internal Task SelectSectionForSecurityEditAsync()
	{
		_security ??= new SecuritySection(() => _snapshot().AgentDir, () => SecurityChanged?.Invoke());
		return SelectSectionAsync("security");
	}

	public event Action? SecurityChanged;

	/// 扩展分区：内置扩展开关写 <c>builtin:name</c>，文件扩展开关写绝对路径。
	/// 两者都只改 <c>settings.json</c> 的 <c>extensions</c> 数组；其它键与显式路径原样保留。
	private Element ExtensionsSection(SettingsSnapshot snapshot)
	{
		var settings = CodingAgentSettings.Load(snapshot.Cwd, snapshot.AgentDir, snapshot.ProjectTrusted);
		// 只做扩展发现，不走 ResourceResolver：这里不需要扫技能、提示词、主题与包目录。
		var descriptors = ExtensionDescriptor.Discover(
			snapshot.Cwd,
			snapshot.ProjectTrusted,
			snapshot.AgentDir,
			settings.Extensions,
			rules: settings.ExtensionRules);

		var builtinRows = new List<UIElement>();
		foreach (var name in ExtensionRules.BuiltinNames)
		{
			var enabled = settings.IsBuiltinExtensionEnabled(name);
			builtinRows.Add(ExtensionToggleRow(
				"builtin:" + name,
				BuiltinExtensionHint(name),
				enabled,
				toggleable: true,
				detail: null,
				onChanged: value => SetBuiltinExtension(snapshot, name, value)));
		}

		// 浏览器可执行文件紧跟在它的开关下面：没有浏览器时这条最可能是用户下一步要改的。

		// builtin: 条目在上面的内置分组里单独画，不在「已安装扩展」里重列一遍。
		var discovered = descriptors
			.Where(static descriptor => !descriptor.Builtin)
			.ToArray();
		var desktopRows = new List<UIElement>();
		foreach (var extension in DesktopExtensions.All)
		{
			desktopRows.Add(ExtensionToggleRow(
				extension.Name,
				extension.Description,
				enabled: true,
				toggleable: false,
				detail: Strings.SettingsDesktopExtensionNative,
				onChanged: static _ => { },
				stateText: Strings.SettingsDesktopExtensionBadge));
		}

		var extensionRows = new List<UIElement>();
		foreach (var extension in discovered)
		{
			var supported = extension.Supported;
			var detail = supported
				? extension.FilePath
				: extension.UnsupportedReason + " · " + extension.FilePath;
			extensionRows.Add(ExtensionToggleRow(
				Path.GetFileNameWithoutExtension(extension.FilePath),
				extension.Origin,
				enabled: extension.Enabled && supported,
				toggleable: supported,
				detail,
				value => SetExtension(snapshot, extension.FilePath, value),
				stateText: supported ? null : Strings.SettingsExtensionsUnavailable));
		}

		var panel = new StackPanel().Spacing(AppTheme.Space4).Children(
			Group("sparkles", Strings.SettingsBuiltinExtensions,
				builtinRows.Count == 0
					? SettingsUi.Empty("sparkles", Strings.SettingsExtensionsEmpty)
					: SettingsUi.Rows(builtinRows),
				description: Strings.SettingsBuiltinExtensionsHint,
				meta: builtinRows.Count.ToString()),
			Group("layout-grid", Strings.SettingsDesktopExtensions,
				SettingsUi.Rows(desktopRows),
				description: Strings.SettingsDesktopExtensionsHint,
				meta: desktopRows.Count.ToString()),
			Group("package", Strings.SettingsInstalledExtensions,
				extensionRows.Count == 0
					? SettingsUi.Empty("package", Strings.SettingsExtensionsEmptyTitle, Strings.SettingsExtensionsEmptyHint)
					: SettingsUi.Rows(extensionRows),
				description: Strings.SettingsInstalledExtensionsHint + " " + Strings.SettingsExtensionsRestart,
				action: AppIcons.TextButton("refresh-cw", Strings.SettingsExtensionsRefresh, Refresh),
				meta: extensionRows.Count.ToString()));

		// 扩展诊断来自运行中的会话（设置页只做发现，不加载扩展），进程内累积一份。
		var diagnostics = ExtensionDiagnostics.Snapshot();
		var diagnosticRows = new List<UIElement>();
		foreach (var entry in diagnostics)
		{
			var handler = entry.Event is { Length: > 0 } name ? $" [{name}]" : string.Empty;
			diagnosticRows.Add(new TextBlock()
				.Text($"{entry.Timestamp:HH:mm} · {Path.GetFileName(entry.ExtensionPath)}{handler} · {entry.Message}")
				.FontSize(AppTheme.FontSizeCaption).MutedText().TextWrapping(TextWrapping.Wrap));
		}

		var diagnosticContent = new StackPanel().Spacing(AppTheme.Space2);
		if (diagnosticRows.Count == 0)
		{
			diagnosticContent.Children(SettingsUi.Hint(Strings.SettingsExtensionDiagnosticsEmpty));
		}
		else
		{
			diagnosticContent.Children(SettingsUi.Rows(diagnosticRows));
			diagnosticContent.Children(AppIcons.TextButton("trash", Strings.SettingsExtensionDiagnosticsClear, () =>
			{
				ExtensionDiagnostics.Clear();
				Refresh();
			}).HorizontalAlignment(HorizontalAlignment.Left));
		}

		panel.Children(Group("triangle-alert", Strings.SettingsExtensionDiagnostics, diagnosticContent,
			description: Strings.SettingsExtensionDiagnosticsHint,
			meta: diagnostics.Count > 0 ? diagnostics.Count.ToString() : null));

		panel.Children(new DockPanel().LastChildFill().Children(
			SettingsUi.IconAction("square-pen", Strings.ConfigOpenFile,
				() => OpenLocation(CodingAgentSettings.GlobalPath(snapshot.AgentDir))).DockRight(),
			new TextBlock().Text(Strings.SettingsExtensionsFile(CodingAgentSettings.GlobalPath(snapshot.AgentDir)))
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap)));
		return panel;
	}

	private static string BuiltinExtensionHint(string name) => name switch
	{
		ExtensionRules.McpBuiltin => Strings.SettingsBuiltinMcpHint,
		ExtensionRules.LlamaCppBuiltin => Strings.SettingsBuiltinLlamaHint,
		ExtensionRules.CodemodeBuiltin => Strings.SettingsBuiltinCodemodeHint,
		ExtensionRules.ToolSearchBuiltin => Strings.SettingsBuiltinToolSearchHint,
		ExtensionRules.SubagentBuiltin => Strings.SettingsBuiltinSubagentHint,
		ExtensionRules.ContextFoldBuiltin => Strings.SettingsBuiltinContextFoldHint,
		ExtensionRules.BrowserBuiltin => Strings.SettingsBuiltinBrowserHint,
		ExtensionRules.ComputerBuiltin => Strings.SettingsBuiltinComputerHint,
		_ => string.Empty,
	};

	/// 一行扩展：左边名字、状态与说明，右边开关。不可加载的条目也画出开关位置，
	/// 但禁用点击，避免用户以为写一条规则就能让 TypeScript 扩展跑起来。
	private UIElement ExtensionToggleRow(
		string title,
		string description,
		bool enabled,
		bool toggleable,
		string? detail,
		Action<bool> onChanged,
		string? stateText = null)
	{
		var heading = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center).Children(
				new TextBlock().Text(title).FontSize(AppTheme.FontSizeCaption)
					.PrimaryText().VerticalAlignment(VerticalAlignment.Center));
		var statusRole = enabled && stateText is null
			? AppStyles.RoleSuccess
			: stateText == Strings.SettingsExtensionsUnavailable ? AppStyles.RoleWarning : null;
		heading.Children(SettingsUi.Status(
			stateText ?? (enabled ? Strings.SettingsExtensionsEnabled : Strings.SettingsExtensionsDisabled),
			statusRole));

		var text = new StackPanel().Spacing(2).Children(
			heading,
			new TextBlock().Text(description).FontSize(AppTheme.FontSizeMicro)
				.MutedText().TextWrapping(TextWrapping.Wrap));
		if (detail is { Length: > 0 })
		{
			text.Children(new TextBlock().Text(detail).FontFamily(AppTheme.MonoFont)
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap));
		}

		var toggle = new ToggleSwitch().IsChecked(enabled)
			.IsEnabled(toggleable && !_extensionBusy)
			.HorizontalAlignment(HorizontalAlignment.Right)
			.VerticalAlignment(VerticalAlignment.Center);
		toggle.OnCheckedChanged(value =>
		{
			if (!_extensionBusy)
			{
				onChanged(value);
			}
		});

		return new Border().Padding(new Thickness(0, AppTheme.Space2 + 2, 0, AppTheme.Space2 + 2))
			.Child(new Grid().Columns("*,auto").Spacing(AppTheme.Space3)
				.Children(text.Column(0), toggle.Column(1)));
	}

	private void SetExtension(SettingsSnapshot snapshot, string path, bool enabled)
	{
		if (_extensionBusy)
		{
			return;
		}

		_extensionBusy = true;
		try
		{
			if (!ExtensionSettings.TrySetEnabled(snapshot.AgentDir, path, enabled, out var error))
			{
				Toast(Strings.SettingsExtensionsFailed(error), ToastKind.Error);
				return;
			}

			_saved(ConfigFile.Settings);
			Toast(Strings.SettingsExtensionsSaved, ToastKind.Success);
		}
		finally
		{
			_extensionBusy = false;
			// 无论成功还是冲突，都按磁盘上的实际状态重建：开关不能停在用户点过的位置。
			Refresh();
		}
	}

	private void SetBuiltinExtension(SettingsSnapshot snapshot, string name, bool enabled)
	{
		if (_extensionBusy)
		{
			return;
		}

		_extensionBusy = true;
		try
		{
			if (!ExtensionSettings.TrySetBuiltinEnabled(snapshot.AgentDir, name, enabled, out var error))
			{
				Toast(Strings.SettingsExtensionsFailed(error), ToastKind.Error);
				return;
			}

			_saved(ConfigFile.Settings);
			// mcp 是连接型内置能力：开关后立刻重建连接，别让已打开的会话继续拿旧工具。
			if (string.Equals(name, ExtensionRules.McpBuiltin, StringComparison.Ordinal)
				&& _reconnectMcp is { } reconnect)
			{
				_ = reconnect();
			}

			Toast(Strings.SettingsExtensionsSaved, ToastKind.Success);
		}
		finally
		{
			_extensionBusy = false;
			Refresh();
		}
	}

	private Element ResourcesSection()
	{
		var snapshot = _snapshot();
		var resources = snapshot.Resources;
		var panel = new StackPanel().Spacing(AppTheme.Space4);

		panel.Children(ResourceGroup(
			"book-open", Strings.SettingsSkills, Strings.ResourcesSkillHint,
			resources.Skills.Select(skill => new ResourceRow(
				skill.Name, skill.Description, skill.Origin.Display, skill.FilePath)),
			Strings.SettingsSkillsEmptyTitle, Strings.SettingsSkillsEmpty(snapshot.AgentDir)));

		panel.Children(ResourceGroup(
			"file-text", Strings.ResourcesPrompts, Strings.ResourcesPromptHint,
			resources.Templates.Select(template => new ResourceRow(
				template.Name, string.Empty, template.Origin.Display, template.FilePath)),
			Strings.ResourcesPromptsEmpty, Strings.ResourcesPromptsEmptyHint));

		panel.Children(ResourceGroup(
			"palette", Strings.ResourcesThemes, Strings.ResourcesThemeHint,
			resources.Themes.Select(theme => new ResourceRow(
				theme.Name, ThemeDetail(theme), theme.Origin.Display, theme.FilePath)),
			Strings.ResourcesThemesEmpty, Strings.ResourcesThemesEmptyHint));

		panel.Children(ResourceGroup(
			"package", Strings.ResourcesPackages, Strings.ResourcesPackageHint,
			resources.Packages.Select(package => new ResourceRow(
				package.Name,
				package.Source,
				package.Scope == ResourceScope.Project ? Strings.ConfigProject : Strings.ConfigGlobal,
				package.Root)),
			Strings.ResourcesPackagesEmpty, Strings.ResourcesPackagesEmptyHint));

		if (resources.Diagnostics.Count > 0)
		{
			var diagnostics = new StackPanel().Spacing(2);
			foreach (var message in resources.Diagnostics)
			{
				diagnostics.Children(new TextBlock().Text(message)
					.FontSize(AppTheme.FontSizeCaption).MutedText().TextWrapping(TextWrapping.Wrap));
			}

			panel.Children(Group("triangle-alert", Strings.ResourcesDiagnostics, diagnostics));
		}

		if (_reloadResources is not null)
		{
			panel.Children(new Grid().Columns("*,auto")
				.Children(AppIcons.TextButton("refresh-cw", Strings.ResourcesReload, () => _ = ReloadAsync())
					.Column(1)));
		}

		return panel;

		async Task ReloadAsync()
		{
			try
			{
				await _reloadResources();
				Toast(Strings.ResourcesReloaded, ToastKind.Success);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
			{
				Toast(Strings.ConfigFailed, ToastKind.Error);
			}
		}
	}

	private sealed record ResourceRow(string Name, string Detail, string Source, string Path);

	private Element ResourceGroup(
		string icon,
		string title,
		string hint,
		IEnumerable<ResourceRow> rows,
		string emptyTitle,
		string emptyHint)
	{
		var items = new List<UIElement>();
		foreach (var row in rows)
		{
			items.Add(ResourceEntry(row.Name, row.Detail, row.Source, row.Path));
		}

		UIElement content = items.Count == 0
			? SettingsUi.Empty(icon, emptyTitle, emptyHint)
			: SettingsUi.Rows(items);
		return Group(icon, title, content, description: hint,
			meta: items.Count == 0 ? null : Strings.ResourcesCount(items.Count));
	}

	private void OpenPath(string path)
	{
		try
		{
			if (!Shell.OpenInEditor(path))
			{
				Toast(Strings.ConfigFailed, ToastKind.Error);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			Toast(Strings.ConfigFailed, ToastKind.Error);
		}
	}

	private static string ThemeDetail(ThemeEntry theme) => theme.Theme is { } parsed
		? (parsed.Appearance == ThemeAppearance.Light ? Strings.ResourcesLight : Strings.ResourcesDark)
		: (theme.Error ?? Strings.ResourcesInvalid);

	private Element LogSection()
	{
		var snapshot = _snapshot();
		// 目录自己拼：AppLog 只在真实进程里 Start 过，测试与自检路径下 DirectoryPath 是空的。
		var directory = Path.Combine(snapshot.AgentDir, "logs");
		var levels = new (string Label, Microsoft.Extensions.Logging.LogLevel Level)[]
		{
			(Strings.LogLevelTrace, Microsoft.Extensions.Logging.LogLevel.Trace),
			(Strings.LogLevelDebug, Microsoft.Extensions.Logging.LogLevel.Debug),
			(Strings.LogLevelInfo, Microsoft.Extensions.Logging.LogLevel.Information),
			(Strings.LogLevelWarning, Microsoft.Extensions.Logging.LogLevel.Warning),
			(Strings.LogLevelError, Microsoft.Extensions.Logging.LogLevel.Error),
		};

		// 写入级别：只影响之后产生的记录，改完立即生效（过滤规则每次记录时读一遍）。
		var picker = new ComboBox()
			.ItemsSource(ItemsView.Create(levels.Select(static entry => entry.Label).ToArray()))
			.Width(140);
		Anchor("logs.level", picker);
		var viewer = new LogViewer(snapshot.AgentDir, snapshot.Cwd);
		picker.SelectedIndex = Math.Max(0, Array.FindIndex(levels, entry => entry.Level == AppLog.MinimumLevel));
		picker.SelectionChanged += _ =>
		{
			var index = Math.Clamp(picker.SelectedIndex, 0, levels.Length - 1);
			try
			{
				// 重新读一遍再写：手里这份是分区构建时取的，别的分区可能已经改过其它字段。
				(DesktopPreference.Load(snapshot.AgentDir) with { MinimumLogLevel = levels[index].Level.ToString() })
					.Save(snapshot.AgentDir);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				AppLog.Failure(AppLog.For<SettingsView>(), "Save log level", ex);
				Toast(Strings.ThemeChangeFailed(ex.Message), ToastKind.Error);
				return;
			}

			AppLog.SetMinimumLevel(levels[index].Level);
			// 查看器同步只看新级别：不同步的话列表里全是切换前的记录，看着像没生效。
			viewer.FollowMinimumLevel(levels[index].Level);
			Toast(Strings.LogLevelUpdated(levels[index].Label), ToastKind.Success);
		};

		var header = new DockPanel().LastChildFill().Children(
			new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
				.Children(new TextBlock().Text(Strings.LogLevel)
						.FontSize(AppTheme.FontSizeMicro).SubtleText()
						.VerticalAlignment(VerticalAlignment.Center),
					picker,
					AppIcons.Button("copy", Strings.CopyLogDirectory, () => CopyValue(directory)),
					AppIcons.Button("folder-open", Strings.OpenLogDirectory, () => OpenLogDirectory(directory)))
				.DockRight(),
			new TextBlock().Text(directory).FontSize(AppTheme.FontSizeCaption)
				.MutedText().TextWrapping(TextWrapping.Wrap).HoverTip(directory));

		return Group("folder-open", Strings.LogGroup, new StackPanel().Spacing(AppTheme.Space3).Children(
			header,
			new TextBlock().Text(Strings.LogLevelHint)
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap),
			viewer));
	}

	/// 性能诊断：开关 + 即时快照 + 按名称聚合的耗时。面板本身不轮询，
	/// 采样在 <see cref="Diagnostics"/> 的定时器里做，这里只在打开开关或点「刷新采样」时取一次快照。
	private string _compactResult = string.Empty;
	private string _diagnosticsTraceResult = string.Empty;
	// 诊断分区的每秒脉冲：实时区只更新文本与帧条，静态部分和控件树都不重建。
	private DispatcherTimer? _diagnosticsPulse;
	private DiagnosticsLiveView? _diagnosticsLive;
	private bool _diagnosticsPaused;

	private Element DiagnosticsSection()
	{
		var snapshot = _snapshot();
		// 读的是这份快照的 agent 目录：设置页永远显示它自己那份偏好，不跟着环境变量飘。
		var preference = DesktopPreference.Load(snapshot.AgentDir);
		var body = new StackPanel().Spacing(AppTheme.Space3);

		var toggle = SettingsUi.SwitchRow(
			Strings.SettingsDiagnosticsToggle, Strings.DiagnosticsDesc, preference.Diagnostics,
			enabled =>
			{
				try
				{
					(preference with { Diagnostics = enabled }).Save(snapshot.AgentDir);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					AppLog.Failure(AppLog.For<SettingsView>(), "Save diagnostics preference", ex);
					Toast(Strings.ThemeChangeFailed(ex.Message), ToastKind.Error);
					return;
				}

				Diagnostics.SetEnabled(enabled, snapshot.AgentDir);
				_diagnosticsPaused = false;
				if (enabled && !Diagnostics.Enabled)
				{
					Toast(Strings.DiagnosticsStartFailed(Diagnostics.LastError), ToastKind.Error);
				}
				else
				{
					Toast(enabled ? Strings.DiagnosticsStarted : Strings.DiagnosticsStopped,
						enabled ? ToastKind.Success : ToastKind.Info);
				}
				// 重建分区：开关关掉时不该继续显示一份过期的采样数据。
				Refresh();
			},
			out var toggleSwitch);
		Anchor("diagnostics.toggle", toggleSwitch);
		body.Children(SettingsUi.Rows([toggle]));

		if (!preference.Diagnostics)
		{
			body.Children(SettingsUi.Empty("activity", Strings.DiagnosticsOffTitle, Strings.DiagnosticsOff));
			return Group("list-checks", Strings.DiagnosticsSamplingGroup, body);
		}

		var fresh = Diagnostics.TakeSnapshot();
		if (!string.IsNullOrEmpty(fresh.LastError))
		{
			body.Children(SettingsUi.Alert(Strings.DiagnosticsStartFailed(fresh.LastError), AppStyles.RoleError));
		}
		if (fresh.Counters.Count == 0 && fresh.Stats.Count == 0 && fresh.Frame.Frames == 0)
		{
			body.Children(new TextBlock().Text(Strings.DiagnosticsNoData)
				.FontSize(AppTheme.FontSizeMicro).SubtleText().TextWrapping(TextWrapping.Wrap));
			body.Children(DiagnosticsButtons(fresh));
			return Group("list-checks", Strings.DiagnosticsSamplingGroup, body);
		}

		body.Children(DiagnosticsButtons(fresh));

		// 实时区：控件只建一次，每秒只改文本；面板自身不再制造一堆布局与垃圾。
		var live = _diagnosticsLive = new DiagnosticsLiveView();
		live.Update(fresh);
		body.Children(live);
		var pulse = _diagnosticsPulse = new DispatcherTimer(TimeSpan.FromSeconds(1));
		pulse.Tick += PulseDiagnostics;
		pulse.Start();

		body.Children(new TextBlock()
			.Text($"{Strings.DiagnosticsPath}：{fresh.TimingsPath ?? "—"}")
			.FontSize(AppTheme.FontSizeMicro).FontFamily(AppTheme.MonoFont).SubtleText()
			.TextWrapping(TextWrapping.Wrap).HoverTip(fresh.TimingsPath ?? string.Empty));

		return Group("list-checks", Strings.DiagnosticsSamplingGroup, body);
	}

	/// 诊断分区的每秒脉冲：只更新实时区的文本/帧条，不重建控件树。
	/// 分区已被替换（重建/切走）或从视觉树摘下（面板关闭）时，脉冲自行退场。
	internal void PulseDiagnostics()
	{
		var live = _diagnosticsLive;
		var pulse = _diagnosticsPulse;
		if (live is null || pulse is null)
		{
			pulse?.Stop();
			return;
		}
		if (live.FindVisualRoot() is null)
		{
			pulse.Stop();
			_diagnosticsPulse = null;
			_diagnosticsLive = null;
			return;
		}
		if (_diagnosticsPaused)
		{
			pulse.Stop();
			return;
		}
		RefreshDiagnosticsLive();
	}

	/// 只刷新实时区的文本/帧条。脉冲负责生命周期，测试与非窗口宿主直接调它。
	internal void RefreshDiagnosticsLive()
	{
		if (_diagnosticsPaused) return;
		_diagnosticsLive?.Update(Diagnostics.TakeSnapshot());
	}

	private void ToggleDiagnosticsPause()
	{
		_diagnosticsPaused = !_diagnosticsPaused;
		if (!_diagnosticsPaused) _diagnosticsLive?.Update(Diagnostics.TakeSnapshot());
		Refresh();
	}

	private async Task CompactDiagnosticsAsync()
	{
		Toast(Strings.DiagnosticsCompacting, ToastKind.Info);
		var (before, after, pauseMs) = await Task.Run(() => Diagnostics.Compact()).ConfigureAwait(true);
		_compactResult = Strings.DiagnosticsCompactResult(before, after, pauseMs);
		Toast(_compactResult, ToastKind.Info);
		Refresh();
	}

	private Task ExportDiagnosticsTraceAsync() =>
		ExportDiagnosticsAsync(() => Diagnostics.ExportChromeTrace());

	private Task ExportDiagnosticsFirefoxAsync() =>
		ExportDiagnosticsAsync(() => Diagnostics.ExportFirefoxProfile());

	private async Task ExportDiagnosticsAsync(Func<string?> export)
	{
		Toast(Strings.DiagnosticsExporting, ToastKind.Info);
		var path = await Task.Run(export).ConfigureAwait(true);
		if (path is null)
		{
			Toast(Strings.DiagnosticsExportEmpty, ToastKind.Info);
			return;
		}

		_diagnosticsTraceResult = path;
		Toast(Strings.DiagnosticsExported(path), ToastKind.Success);
		Refresh();
	}

	private Element DiagnosticsButtons(Diagnostics.Snapshot fresh)
	{
		var compacted = new TextBlock()
			.FontSize(AppTheme.FontSizeMicro).FontFamily(AppTheme.MonoFont).MutedText()
			.TextWrapping(TextWrapping.Wrap)
			.Text(string.IsNullOrEmpty(_compactResult) ? Strings.DiagnosticsMemoryHint : _compactResult);
		var status = SettingsUi.Status(
			_diagnosticsPaused ? Strings.DiagnosticsPaused : Strings.DiagnosticsSampling,
			_diagnosticsPaused ? null : AppStyles.RoleSuccess);
		var liveButtons = new WrapPanel().Spacing(AppTheme.Space2).Children(
			AppIcons.TextButton(_diagnosticsPaused ? "play" : "pause",
				_diagnosticsPaused ? Strings.DiagnosticsResume : Strings.DiagnosticsPause,
				ToggleDiagnosticsPause, strong: false),
			AppIcons.TextButton("refresh-cw", Strings.DiagnosticsRefresh, () => Refresh()),
			AppIcons.TextButton("arrow-down", Strings.DiagnosticsCompact,
				() => _ = CompactDiagnosticsAsync(), strong: false),
			AppIcons.TextButton("folder-open", Strings.DiagnosticsOpenFolder, OpenDiagnosticsFolder));
		var exportButtons = new WrapPanel().Spacing(AppTheme.Space2).Children(
			AppIcons.TextButton("download", Strings.DiagnosticsExportTrace,
				() => _ = ExportDiagnosticsTraceAsync(), strong: false)
				.HoverTip(Strings.DiagnosticsExportHint),
			AppIcons.TextButton("activity", Strings.DiagnosticsExportFirefox,
				() => _ = ExportDiagnosticsFirefoxAsync(), strong: false)
				.HoverTip(Strings.DiagnosticsExportFirefoxHint),
			AppIcons.TextButton("rotate-ccw", Strings.DiagnosticsReset, () =>
			{
				Diagnostics.Reset();
				_compactResult = string.Empty;
				Refresh();
			}));
		var body = new StackPanel().Spacing(AppTheme.Space2).Children(
			status, liveButtons,
			new Border().Height(1).Margin(new Thickness(0, 2, 0, 2))
				.WithTheme(static (theme, line) => line.Background = AppTheme.For(theme).BorderSubtle),
			exportButtons, compacted);
		if (!string.IsNullOrEmpty(_diagnosticsTraceResult))
		{
			body.Children(new TextBlock().Text(Strings.DiagnosticsExportInline(_diagnosticsTraceResult))
				.FontSize(AppTheme.FontSizeMicro).FontFamily(AppTheme.MonoFont).SubtleText()
				.TextWrapping(TextWrapping.Wrap).HoverTip(_diagnosticsTraceResult));
		}
		return body;
	}

	/// 诊断卡内的小节：小标题 + 发丝线 + 对齐行。不再嵌一层卡片，避免「盒中盒」把版面切碎。
	private static Element DiagnosticsRows(string title, IReadOnlyList<(string Label, string Value)> rows)
	{
		var body = new StackPanel().Spacing(2);
		body.Children(new TextBlock().Text(title).FontSize(AppTheme.FontSizeMicro).SubtleText());
		body.Children(new Border().Height(1).Margin(new Thickness(0, 2, 0, 4))
			.WithTheme(static (theme, line) => line.Background = theme.Palette.ControlBorder));
		foreach (var (label, value) in rows)
		{
			body.Children(MetricLine(label, value, null));
		}

		return body;
	}

	private static Element MetricTile(string label, string value, string? hint, int column, int row)
	{
		var tile = new Border()
		.Margin(new Thickness(column == 0 ? 0 : 3, 0, column == 0 ? 3 : 0, row == 0 ? 0 : 3))
		.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
		.CornerRadius(AppTheme.RadiusSm)
		.BorderThickness(1)
		.WithTheme(static (theme, border) =>
		{
			border.Background = theme.Palette.ContainerBackground;
			border.BorderBrush = theme.Palette.ControlBorder;
		})
		.Child(new StackPanel().Spacing(2).Children(
			new TextBlock().Text(label).FontSize(AppTheme.FontSizeMicro).SubtleText(),
			new TextBlock().Text(value).FontSize(AppTheme.FontSizeCaption).FontWeight(FontWeight.Medium)
				.FontFamily(AppTheme.MonoFont).PrimaryText().TextTrimming(TextTrimming.CharacterEllipsis),
			new TextBlock().Text(hint ?? string.Empty).FontSize(AppTheme.FontSizeMicro)
				.FontFamily(AppTheme.MonoFont).FaintText()
				.TextWrapping(TextWrapping.Wrap).TextTrimming(TextTrimming.CharacterEllipsis)));
		Grid.SetColumn(tile, column);
		Grid.SetRow(tile, row);
		return tile;
	}

	/// 一行「名称 …… 数值」：名称靠左，数值靠右对齐成表，备注只进悬浮提示；
	/// 三列同屏会把名称挤成省略号，反而看不清是谁的耗时。
	private static Element MetricLine(string name, string value, string? note)
	{
		var row = new DockPanel().LastChildFill().Children(
			new TextBlock().Text(value).FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeMicro)
				.PrimaryText().DockRight().Margin(new Thickness(AppTheme.Space3, 0, 0, 0)),
			new TextBlock().Text(name).FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeMicro)
				.SubtleText().TextTrimming(TextTrimming.CharacterEllipsis));
		if (!string.IsNullOrEmpty(note))
		{
			row.HoverTip(note);
		}

		return row;
	}

	private void OpenDiagnosticsFolder()
	{
		var directory = Diagnostics.DirectoryPath(_snapshot().AgentDir);
		try
		{
			Directory.CreateDirectory(directory);
			if (!Shell.Open(directory))
			{
				Toast(Strings.OpenFailed(directory), ToastKind.Error);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<SettingsView>(), "Open diagnostics folder", ex);
			Toast(Strings.OpenFailed(directory), ToastKind.Error);
		}
	}

	private void OpenLogDirectory(string directory)
	{
		try
		{
			Directory.CreateDirectory(directory);
			if (!Shell.Open(directory))
			{
				Toast(Strings.OpenFailed(directory), ToastKind.Error);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<SettingsView>(), "Open log directory", ex);
			Toast(Strings.OpenFailed(directory), ToastKind.Error);
		}
	}

	private static Element Group(string icon, string title, UIElement content,
		string? description = null, UIElement? action = null, string? meta = null,
		Thickness? bodyPadding = null) =>
		SettingsUi.Group(icon, title, content, description, action, meta, bodyPadding);

	private void CopyValue(string text)
	{
		var clipboard = Application.IsRunning ? Application.Current.PlatformServices.Clipboard : null;
		if (clipboard?.TrySetText(text) == true) Toast(Strings.Copied, ToastKind.Success);
		else Toast(Strings.ClipboardUnavailable, ToastKind.Error);
	}

	private void OpenLocation(string path)
	{
		try
		{
			var opened = Directory.Exists(path) ? Shell.Open(path) : Shell.OpenInEditor(path);
			if (!opened) Toast(Strings.OpenFailed(path), ToastKind.Error);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			Toast(Strings.OpenFailed(path), ToastKind.Error);
		}
	}

	private Element SkillsGroup(SettingsSnapshot snapshot)
	{
		var skills = snapshot.Resources.Skills;
		var rows = new List<UIElement>();
		if (skills.Count > 0)
		{
			foreach (var skill in skills)
			{
				rows.Add(ResourceEntry(skill.Name, skill.Description, skill.Origin.Display, skill.FilePath));
			}
		}
		else
		{
			foreach (var name in snapshot.Skills)
			{
				rows.Add(ResourceEntry(name, string.Empty, string.Empty, string.Empty));
			}
		}

		var content = rows.Count == 0
			? SettingsUi.Empty("sparkles", Strings.SettingsSkillsEmptyTitle, Strings.SettingsSkillsEmpty(snapshot.AgentDir))
			: SettingsUi.Rows(rows);
		return Group("sparkles", Strings.SettingsSkills, content,
			description: Strings.SettingsSkillsHint,
			meta: Strings.SettingsSkillsCount(skills.Count > 0 ? skills.Count : snapshot.Skills.Count));
	}

	/// 资源分区的单行：名称 + 来源、描述、路径与打开动作；描述截断成一行，完整内容进悬停提示。
	private UIElement ResourceEntry(string name, string detail, string source, string path)
	{
		var heading = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(new TextBlock().Text(name).FontSize(AppTheme.FontSizeCaption)
				.PrimaryText().TextWrapping(TextWrapping.Wrap));
		if (source.Length > 0) heading.Children(SettingsUi.Badge(source));

		var body = new StackPanel().Spacing(2).Children(heading);
		if (detail.Length > 0)
		{
			body.Children(new TextBlock().Text(detail).FontSize(AppTheme.FontSizeMicro)
				.MutedText().TextWrapping(TextWrapping.NoWrap)
				.TextTrimming(TextTrimming.CharacterEllipsis).HoverTip(detail));
		}

		if (path.Length > 0)
		{
			var pathRow = new DockPanel().LastChildFill().Children(
				SettingsUi.IconAction("square-pen", Strings.ResourcesOpen, () => OpenPath(path)).DockRight(),
				new TextBlock().Text(path).FontFamily(AppTheme.MonoFont)
					.FontSize(AppTheme.FontSizeMicro).FaintText()
					.TextTrimming(TextTrimming.CharacterEllipsis).HoverTip(path));
			body.Children(pathRow);
		}

		return new Border().Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2)).Child(body);
	}

	private Element McpSection(SettingsSnapshot snapshot, IReadOnlyList<McpServerStatus> servers)
	{
		var agentMcp = Path.Combine(snapshot.AgentDir, "mcp.json");
		var projectMcp = Path.Combine(snapshot.Cwd, ".pi", "mcp.json");
		var rows = new List<UIElement>();

		if (servers.Count == 0)
		{
			rows.Add(SettingsUi.Empty("terminal", Strings.SettingsMcpEmptyTitle, Strings.SettingsMcpEmptyHint));
		}
		else
		{
			foreach (var server in servers)
			{
				var state = server.Connected
					? Strings.SettingsMcpTools(server.ToolCount)
					: Strings.SettingsMcpFailed(server.Error ?? string.Empty);
				var line = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
					.VerticalAlignment(VerticalAlignment.Center);
				line.Children(new TextBlock().Text(server.Name).FontSize(AppTheme.FontSizeCaption)
					.PrimaryText().TextTrimming(TextTrimming.CharacterEllipsis));
				line.Children(SettingsUi.Status(state,
					server.Connected ? AppStyles.RoleSuccess : AppStyles.RoleError));
				rows.Add(new Border().Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2)).Child(line));
			}
		}

		rows.Add(SettingsUi.ValueRow(Strings.SettingsMcpGlobalConfig, agentMcp,
			copy: agentMcp, copyAction: CopyValue));
		rows.Add(SettingsUi.ValueRow(Strings.SettingsMcpProjectConfig, projectMcp,
			copy: projectMcp, copyAction: CopyValue));

		var actions = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space1);
		actions.Children(AppIcons.TextButton("square-pen", Strings.SettingsMcpConfig,
			() => _ = SelectSectionAsync("mcp"), strong: false));
		if (_reconnectMcp is { } reconnect)
		{
			actions.Children(AppIcons.TextButton("refresh-cw", Strings.SettingsMcpReconnect,
				() => _ = ReconnectAsync(reconnect), strong: false));
		}

		return Group("terminal", Strings.SettingsMcp, SettingsUi.Rows(rows),
			description: Strings.SettingsMcpHint, action: actions,
			meta: servers.Count > 0 ? servers.Count.ToString() : null);
	}

	private async Task ReconnectAsync(Func<Task> reconnect)
	{
		Toast(Strings.SettingsMcpReconnecting);
		try
		{
			await reconnect().ConfigureAwait(true);
			Toast(Strings.SettingsMcpReconnected, ToastKind.Success);
			Refresh();
		}
		catch (Exception ex)
		{
			Toast($"{Strings.SettingsMcpReconnect}：{ex.Message}", ToastKind.Error);
		}
	}

	/// 快捷键表：列出全部可绑定动作、当前绑定，并允许改键。改动写回 <c>desktop.json</c>，重启后生效
	/// （MewUI 的窗口级快捷键在启动时注册）。
	private Element ShortcutSection()
	{
		var body = new StackPanel();
		var firstGroup = true;
		foreach (var group in ShortcutMap.Definitions.GroupBy(static definition => definition.Category))
		{
			var header = new TextBlock().Text(group.Key)
				.FontSize(AppTheme.FontSizeMicro).SubtleText()
				.Margin(new Thickness(0, firstGroup ? 0 : AppTheme.Space2, 0, AppTheme.Space1));
			body.Children(firstGroup ? header : SettingsUi.DividerRow(header, topLine: true));
			var firstInGroup = true;
			foreach (var definition in group)
			{
				body.Children(SettingsUi.DividerRow(
					ShortcutRow(definition.Id, definition.Description), !firstInGroup));
				firstInGroup = false;
			}

			firstGroup = false;
		}

		// 固定键位（不参与改键）单独说明。
		var fixedKeys = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(SettingsUi.KeyCap("Ctrl+1…9"), SettingsUi.KeyCap("Esc"));
		body.Children(SettingsUi.DividerRow(new Grid().Columns("*,auto").Spacing(AppTheme.Space3).Children(
			SettingsUi.Hint(Strings.ShortcutsFixedKeys),
			fixedKeys.Column(1)), topLine: true));

		var conflicts = _shortcuts.Conflicts();
		if (conflicts.Count > 0)
		{
			var lines = string.Join(
				"；",
				conflicts.Select(conflict => Strings.ShortcutsConflictLine(
					DescribeAction(conflict.OtherId),
					DescribeAction(conflict.Id),
					conflict.Binding)));
			body.Children(SettingsUi.Alert(Strings.ShortcutsConflict + lines));
		}

		if (_shortcuts.Ignored.Count > 0)
		{
			body.Children(SettingsUi.Alert(Strings.ShortcutsIgnored(string.Join("、", _shortcuts.Ignored))));
		}

		return Group("terminal", Strings.ShortcutsGroup, body,
			description: Strings.ShortcutsEditHint,
			meta: ShortcutMap.Definitions.Count.ToString());
	}

	/// 一行快捷键。键帽本身就是「改键」入口；只有覆盖过默认值才出现恢复按钮，
	/// 默认状态的行尾不摆两个一摸一样的图标。
	private UIElement ShortcutRow(string id, string description)
	{
		var label = new TextBlock().Text(description).FontSize(AppTheme.FontSizeCaption)
			.PrimaryText().VerticalAlignment(VerticalAlignment.Center);

		if (CapturingId == id)
		{
			var cancel = SettingsUi.IconAction("x", Strings.Cancel, CancelCapture);
			return new Grid().Columns("*,auto").Spacing(AppTheme.Space3)
				.Padding(new Thickness(0, AppTheme.Space1 + 1, 0, AppTheme.Space1 + 1))
				.Children(
					label.Column(0).VerticalAlignment(VerticalAlignment.Center),
					new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
						.VerticalAlignment(VerticalAlignment.Center)
						.Children(
							new TextBlock().Text(Strings.ShortcutsPress).FontSize(AppTheme.FontSizeMicro)
								.AccentText().VerticalAlignment(VerticalAlignment.Center),
							cancel).Column(1));
		}

		var binding = new TextBlock().Text(_shortcuts.Describe(id)).FontFamily(AppTheme.MonoFont)
			.FontSize(AppTheme.FontSizeMicro).PrimaryText();
		var key = new Button().Content(SettingsUi.KeyCap(binding.Text ?? string.Empty))
			.OnClick(() => BeginCapture(id))
			.HoverTip(Strings.ShortcutsEdit)
			.Padding(Thickness.Zero)
			.StyleName(AppStyles.GhostButton);
		AutomationProperties.SetName(key, $"{description}：{binding.Text}");

		var actions = new StackPanel().Orientation(Orientation.Horizontal).Spacing(2)
			.VerticalAlignment(VerticalAlignment.Center).Children(key);
		if (_shortcuts.Overrides.ContainsKey(id))
		{
			actions.Children(SettingsUi.IconAction("rotate-ccw", Strings.ShortcutsReset,
				() => SaveShortcut(id, text: null)));
		}

		return new Grid().Columns("*,auto").Spacing(AppTheme.Space3)
			.Padding(new Thickness(0, AppTheme.Space1 + 1, 0, AppTheme.Space1 + 1))
			.Children(
				label.Column(0).VerticalAlignment(VerticalAlignment.Center),
				actions.Column(1));
	}



	public string? CapturingId { get; private set; }

	public void BeginCapture(string id)
	{
		CapturingId = id;
		Refresh();
	}

	public void CancelCapture()
	{
		CapturingId = null;
		Refresh();
	}

	/// <summary>丢弃捕获状态但不重建分区；切分区、切模式或关闭弹窗时用。</summary>
	internal void ClearCapture() => CapturingId = null;

	public bool CaptureBinding(Key key, ModifierKeys modifiers)
	{
		if (CapturingId is not { } id)
		{
			return false;
		}

		// 只按下 Ctrl/Shift/Alt 本身（Key.None）不算绑定，继续等主键；
		// 否则用户一按 Ctrl 就被记录成 "Ctrl" 这种无效组合。
		if (key == Key.None)
		{
			return false;
		}

		// 至少要带一个修饰键，或者是功能键，否则会和普通打字冲突。
		var usable = key is >= Key.F1 and <= Key.F24 || (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0;
		if (!usable)
		{
			Toast(Strings.ShortcutsNeedsModifier, ToastKind.Error);
			return false;
		}

		var text = new ShortcutBinding(key, modifiers).ToString();
		CapturingId = null;
		SaveShortcut(id, text);
		return true;
	}

	private void SaveShortcut(string id, string? text)
	{
		var map = new ShortcutMap(DesktopPreference.Load().Shortcuts);

		if (text is null || text.Trim().Length == 0)
		{
			map.Reset(id);
		}
		else if (!map.Rebind(id, text))
		{
			Toast(Strings.ShortcutsInvalid, ToastKind.Error);
			return;
		}

		DesktopPreference.Load().WithShortcuts(map.Overrides).Save();
		_shortcuts = map;
		Toast(Strings.ShortcutsRestart, ToastKind.Success);
		Refresh();
	}

	private static string DescribeAction(string id) =>
		ShortcutMap.Definitions.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal))?.Description ?? id;

	private Element ArchiveSection(IReadOnlyList<SessionListItem> archived)
	{
		var rows = new List<UIElement>();
		foreach (var item in archived)
		{
			var captured = item;
			var title = new TextBlock().Text(item.Display).FontSize(AppTheme.FontSizeCaption)
				.PrimaryText().TextWrapping(TextWrapping.NoWrap)
				.TextTrimming(TextTrimming.CharacterEllipsis).HoverTip(item.Display);
			var meta = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					SettingsUi.Badge(RelativeTime(item.Modified)),
					item.MessageCount > 0
						? new TextBlock().Text(Strings.ArchiveMessages(item.MessageCount))
							.FontSize(AppTheme.FontSizeMicro).FaintText()
							.VerticalAlignment(VerticalAlignment.Center)
						: new TextBlock().IsVisible(false));
			var heading = new DockPanel().LastChildFill().Children(meta.DockRight(), title);
			var path = new TextBlock().Text(item.Cwd).FontFamily(AppTheme.MonoFont)
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.NoWrap)
				.TextTrimming(TextTrimming.CharacterEllipsis).HoverTip(item.Cwd);
			var label = new StackPanel().Spacing(2).Children(heading, path);
			var restore = AppIcons.TextButton("rotate-ccw", Strings.ArchiveRestore, () => Restore(captured));
			rows.Add(new Grid().Columns("*,auto").Spacing(AppTheme.Space3)
				.Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2))
				.Children(label.Column(0), restore.Column(1).VerticalAlignment(VerticalAlignment.Center)));
		}

		UIElement content = rows.Count == 0
			? SettingsUi.Empty("trash", Strings.ArchiveEmpty)
			: SettingsUi.Rows(rows);
		var purge = archived.Count == 0
			? null
			: AppIcons.TextButton("trash", Strings.ArchivePurge, () => _ = PurgeAsync());
		return Group("trash", Strings.ArchiveGroup, content, action: purge,
			meta: archived.Count > 0 ? archived.Count.ToString() : null);
	}

	private static string RelativeTime(DateTimeOffset time)
	{
		var delta = DateTimeOffset.Now - time;
		if (delta < TimeSpan.FromMinutes(1)) return Strings.TimeJustNow;
		if (delta < TimeSpan.FromHours(1)) return Strings.TimeMinutes(Math.Max(1, (int)delta.TotalMinutes));
		if (delta < TimeSpan.FromDays(1)) return Strings.TimeHours(Math.Max(1, (int)delta.TotalHours));
		return Strings.TimeDays(Math.Max(1, (int)delta.TotalDays));
	}

	private void Restore(SessionListItem item)
	{
		try
		{
			new SessionCatalog().Restore(item.Path);
			Refresh();
		}
		catch (Exception ex) when (ex is IOException or InvalidOperationException)
		{
			AppLog.Failure(AppLog.For<SettingsView>(), "Restore archived session", ex);
		}
	}

	private async Task PurgeAsync()
	{
		if (!await MessageBox.ConfirmAsync(Strings.ArchivePurgeConfirm))
		{
			return;
		}

		new SessionCatalog().PurgeDeleted();
		Refresh();
	}

	private Element SessionSection(CodingAgentSession? session)
	{
		if (session is null)
		{
			return Group("message-square", Strings.SessionInfoGroup,
				SettingsUi.Empty("message-square", Strings.NoOpenSession),
				description: Strings.SettingsSessionHint);
		}

		var display = SessionStatisticsDisplay.Create(session);
		var sessionFile = session.Session.SessionFile ?? string.Empty;
		var model = $"{session.Model.Provider}/{session.Model.Id}";

		var infoRows = new List<UIElement>
		{
			SettingsUi.ValueRow(Strings.SettingsSessionFile,
				sessionFile.Length == 0 ? "—" : sessionFile,
				copy: sessionFile.Length == 0 ? null : sessionFile,
				openPath: sessionFile.Length == 0 ? null : sessionFile,
				copyAction: CopyValue, openAction: OpenLocation),
			SettingsUi.ValueRow(Strings.SettingsSessionId, session.Session.SessionId,
				copy: session.Session.SessionId, copyAction: CopyValue),
			SettingsUi.ValueRow(Strings.SettingsModel, model, copy: model, copyAction: CopyValue),
			SettingsUi.ValueRow(Strings.Thinking, Strings.ThinkingLevelName(session.ThinkingLevel), mono: false),
			SettingsUi.ValueRow(Strings.SettingsEntries, session.Session.EntryCount.ToString(), mono: false),
		};

		var content = new StackPanel();
		foreach (var group in display.Rows().GroupBy(static row => row.Group))
		{
			var rows = new List<UIElement>();
			foreach (var row in group)
			{
				var label = new TextBlock().Text(row.Label).FontSize(AppTheme.FontSizeCaption)
					.MutedText().TextTrimming(TextTrimming.CharacterEllipsis);
				if (row.Hint is { Length: > 0 }) label.HoverTip(row.Hint);
				var value = new TextBlock().Text(row.Value).FontFamily(AppTheme.MonoFont)
					.FontSize(AppTheme.FontSizeMicro).PrimaryText()
					.HorizontalAlignment(HorizontalAlignment.Right)
					.TextWrapping(TextWrapping.NoWrap);
				if (row.Hint is { Length: > 0 }) value.HoverTip(row.Hint);
				rows.Add(new Grid().Columns("*,auto").Spacing(AppTheme.Space3)
					.Padding(new Thickness(0, 5, 0, 5))
					.Children(label.Column(0).VerticalAlignment(VerticalAlignment.Center),
						value.Column(1).VerticalAlignment(VerticalAlignment.Center)));
			}

			content.Children(new TextBlock().Text(group.Key).FontSize(AppTheme.FontSizeMicro)
				.SubtleText().Margin(new Thickness(0, AppTheme.Space3, 0, AppTheme.Space1)));
			content.Children(SettingsUi.Rows(rows));
		}

		var defaultButton = AppIcons.TextButton("star", Strings.MakeDefaultModel, () =>
		{
			try
			{
				var snapshot = _snapshot();
				var store = new ConfigurationStore(snapshot.AgentDir, snapshot.Cwd);
				var document = store.Read(ConfigFile.Settings);
				var root = document.Parse();
				root["defaultProvider"] = session.Model.Provider;
				root["defaultModel"] = session.Model.Id;
				store.Save(document, root);
				_saved(ConfigFile.Settings);
				Toast(Strings.DefaultModelSaved(session.Model.Provider, session.Model.Id), ToastKind.Success);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
			{
				Toast(ex is ConfigurationConflictException ? Strings.ConfigConflict : Strings.ConfigFailed, ToastKind.Error);
			}
		}, strong: false);
		Anchor("session.defaultModel", defaultButton);

		return new StackPanel().Spacing(AppTheme.Space4).Children(
			Group("message-square", Strings.SessionInfoGroup, SettingsUi.Rows(infoRows),
				description: Strings.SettingsSessionHint, action: defaultButton),
			Group("chart-column", Strings.SessionUsageGroup, content,
				description: Strings.SessionUsageHint));
	}

	private Element AboutSection()
	{
		var runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
		var uiFont = AppFonts.HasUiFont ? AppFonts.UiDisplayName : $"{AppFonts.UiDisplayName}（系统字体）";
		var monoFont = AppFonts.HasMonoFont ? AppFonts.Mono : $"{AppFonts.Mono}（系统字体）";
		var brand = new Image().Source(AppIcons.Brand()).Width(40).Height(40)
			.VerticalAlignment(VerticalAlignment.Center);
		var heading = new StackPanel().Spacing(2)
			.Children(
				new TextBlock().Text("PiWeft").FontSize(AppTheme.FontSizeTitle)
					.FontWeight(FontWeight.SemiBold).PrimaryText(),
				new TextBlock().Text(Strings.AboutTagline)
					.FontSize(AppTheme.FontSizeMicro).MutedText().TextWrapping(TextWrapping.Wrap));
		var hero = new Border().StyleName(AppStyles.CardMuted).CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space3))
			.Child(new Grid().Columns("auto,*").Spacing(AppTheme.Space3)
				.Children(brand.Column(0), heading.Column(1)));

		var rows = new List<UIElement>
		{
			SettingsUi.ValueRow(Strings.AboutVersion, AppInfo.Version,
				copy: AppInfo.Version, copyAction: CopyValue, mono: false),
			SettingsUi.ValueRow(Strings.AboutUiFont, uiFont, mono: false),
			SettingsUi.ValueRow(Strings.AboutMonoFont, monoFont, mono: false),
			SettingsUi.ValueRow(Strings.AboutFramework, AppInfo.Framework, mono: false),
			SettingsUi.ValueRow(Strings.AboutIcons, AppInfo.Icons, mono: false),
			SettingsUi.ValueRow(Strings.AboutRuntime, runtime, copy: runtime, copyAction: CopyValue, mono: false),
		};
		var content = new StackPanel().Spacing(AppTheme.Space3)
			.Children(hero, SettingsUi.Rows(rows));

		// 链接单独成组：值行是「可复制的事实」（含字体、运行时这类没有站点的项），
		// 把值改成链接就选不中文本了；一行一个项目也让「界面框架」里拼在一起的两个项目各指各的。
		var linkRows = new List<UIElement>
		{
			SettingsUi.LinkRow(Strings.AboutLinkPiDocs, AppInfo.PiDocsUrl, () => OpenLink(AppInfo.PiDocsUrl)),
			SettingsUi.LinkRow(Strings.AboutLinkPiWeft, AppInfo.RepositoryUrl, () => OpenLink(AppInfo.RepositoryUrl)),
			SettingsUi.LinkRow(Strings.AboutLinkMarkdown, AppInfo.MarkdownUrl, () => OpenLink(AppInfo.MarkdownUrl)),
			SettingsUi.LinkRow(Strings.AboutLinkMewUi, AppInfo.MewUiUrl, () => OpenLink(AppInfo.MewUiUrl)),
			SettingsUi.LinkRow(Strings.AboutLinkPiDeck, AppInfo.PiDeckUrl, () => OpenLink(AppInfo.PiDeckUrl)),
			SettingsUi.LinkRow(Strings.AboutLinkLucide, AppInfo.LucideUrl, () => OpenLink(AppInfo.LucideUrl)),
			SettingsUi.LinkRow(Strings.AboutLinkDotNet, AppInfo.DotNetUrl, () => OpenLink(AppInfo.DotNetUrl)),
		};
		if (linkRows[0] is FrameworkElement firstLink) Anchor("about.links", firstLink);

		return new StackPanel().Spacing(AppTheme.Space4).Children(
			Group("settings", Strings.AboutVersionInfo, content),
			// 组内容左右只留 8：链接行自己再留 8，两段合起来仍是 16，文字与值行的标签列对齐，
			// 悬停底则从卡片内边缩进 8，不贴着内容边缘。
			Group("package", Strings.AboutLinksGroup, SettingsUi.Rows(linkRows),
				description: Strings.AboutLinksHint,
				bodyPadding: new Thickness(AppTheme.Space2, AppTheme.Space2, AppTheme.Space2, AppTheme.Space3)));
	}

	private void OpenLink(string url)
	{
		if (!Shell.Open(url)) Toast(Strings.OpenLinkFailed(url), ToastKind.Error);
	}

}
