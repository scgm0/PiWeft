using PiWeft.CodingAgent.Subagents;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using Aprillz.MewUI.Platform;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Prompts;
using PiWeft.CodingAgent.Security;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Tools;
using PiWeft.Cli;
using PiWeft.Markdown;

namespace PiWeft.Desktop;

/// 一个会话标签页：消息区 + 输入区 + 该会话的模型/思考级别与用量。
/// 每个标签持有自己的 <see cref="CodingAgentSession"/>，因此多个会话可以并行运行。
public sealed partial class SessionTab : IDisposable
{
	// 会话模型可以是后台预建的（长会话的投影要上百毫秒），默认自己新建一个。
	private readonly ChatViewModel _chat;
	private readonly ConversationTimeline _timeline;
	private readonly DispatcherTimer _renderTimer = new(TimeSpan.FromMilliseconds(40));
	/// 进行态心跳：等待期（没字可长、没事件可收）每 500ms 推一格呼吸点与轮播，
	/// 顺便带退避期的重试倒计时（每秒变化一次，一帧就够了）。不跑回合时停着，不占调度。
	private readonly DispatcherTimer _busyTimer = new(TimeSpan.FromMilliseconds(RespondingStatusPolicy.PulseStepMs));
	private readonly SendOptionsMenu _sendMenu = new();
	private int _renderPending;
	private int _stateNotifyQueued;
	// 是否是当前选中的标签页。后台页签不投影、不刷行：事件只留一个 pending 标记，
	// 多会话并行时投影与行表刷新会相乘。
	private volatile bool _active = true;
	// 窗口隐藏到托盘后不可见：连当前页签也停像素与心跳，任务继续推进，恢复时补一帧。
	private volatile bool _windowVisible = true;
	private volatile bool _disposed;
	private bool _sending;

	private bool _directMcpToolsWaited;
	private Task _pendingSend = Task.CompletedTask;
	private Task _pendingPaste = Task.CompletedTask;
	private CancellationTokenSource? _compactionAbort;
	private readonly Lock _sendAbortGate = new();
	private CancellationTokenSource? _sendAbort;
	private readonly ScrollViewer _messages;
	private readonly ScrollViewer _scroll;
	private readonly ConversationScroll _conversationScroll;
	private readonly TextFocusScrollGuard _textFocus;
	private readonly MultiLineTextBox _composer;
	/// 占位提示。实例一律经 <see cref="BuildComposerHint"/> 创建（换新见 <see cref="ShowComposerHint"/>）：
	/// 每一枚都不能命中，否则提示盖在输入框上会吞掉那一行的点击。
	private TextBlock _composerHint = BuildComposerHint(Strings.ComposerPlaceholder);
	/// 最近一次组合事件。只在框架没有实现 <c>ITextCompositionClient</c> 时兜底：
	/// 事件可能迟到或丢（Update 在 End 之后到达、组合取消不发 End），拿它当权威状态会让占位永久消失。
	private bool _composing;
	private DispatcherTimer? _composerHintTimer;
	private Grid? _composerHintHost;
	// 行内命令 chip 的白名单缓存：模板列表引用变了才重建（/reload 后自动失效）。
	private IReadOnlySet<string>? _referenceCommands;
	private IReadOnlyList<PromptTemplate>? _referenceCommandTemplates;
	private readonly Button _sendButton;
	private readonly Button _sendMenuButton;
	private readonly Button _stopButton;
	private readonly Border _sendDivider;
	private bool? _sendSplitVisible;
	private readonly TextBlock _sendLabel = new();
	private readonly Image _sendIcon = new();
	private readonly TextBlock _noMatches = new();
	private readonly TextBlock _status = new();
	private readonly ProgressBar _contextBar = new();
	private readonly TextBlock _statisticsLine = new();
	private readonly Border _composerPane;
	private readonly TextBlock _contextLabel = new();
	private Button _statisticsTrigger = null!;
	private readonly SessionStatisticsPanel _statisticsPanel;
	private readonly ProviderUsagePanel _usagePanel;
	private readonly ProviderUsageSummary _usageSummary;
	private bool _returnToStatistics;
	private SessionStatisticsDisplay? _renderedStatistics;
	private string _renderedStatisticsSummary = string.Empty;
	private string _renderedContextLabel = string.Empty;
	private double _renderedContextValue = double.NaN;
	// 发送/复制按钮可用性的缓存：随投影结果更新，不必每帧整表扫描。
	private int _chromeRowCount = -1;
	private string _chromeFilter = string.Empty;
	// 末行正文长度：思考型模型的首个回复长在行数不变，只看行数会让复制按钮一直灰着。
	private int _chromeTailLength = -1;
	private bool _rowsHaveUser;
	private bool _rowsHaveReply;
	private (string Id, string Provider, string Thinking, string? Error) _statusKey;
	private SessionStatisticsDisplay? _statisticsDisplay;
	private PiWeft.CodingAgent.Session.SessionManager? _statisticsManager;
	private long _statisticsRevision = -1;
	private int _statisticsWindow;
	private bool _lastBusy;
	// 主按钮三态：运行中中断，草稿空且上一轮可继续时继续生成，其余发送。
	private enum PrimaryAction
	{
		Send,

		Continue,

		Abort,
	}

	private PrimaryAction _primaryAction = PrimaryAction.Send;
	private readonly WrapPanel _attachmentBar = new();
	private readonly Button _scrollToLatest;
	private readonly ShadowDecorator _scrollToLatestFloat;
	private readonly FloatingAnchor _scrollToLatestFloatHost;
	private readonly FloatingTracker _scrollToLatestWatcher;

	private bool _floatingHosted;
	private Window? _floatingWindow;
	private readonly TextBox _searchBox = new TextBox();
	private readonly Grid _searchHost = new();
	// 框架的 Placeholder 聚焦即隐藏，而搜索框一展开就拿到焦点：提示自己画，空查询时一直可见。
	private readonly TextBlock _searchHint = new();
	private readonly TextBlock _filterStatus = new();
	private readonly Button _matchPrev;
	private readonly Button _matchNext;
	private readonly StackPanel _matchNav;
	private int _matchIndex;
	private bool _searchNavVisible;
	private readonly TextBlock _extensionLine = new();
	private readonly Dictionary<string, string> _extensionStatuses = new(StringComparer.Ordinal);
	private readonly Dictionary<string, IReadOnlyList<string>> _extensionWidgets = new(StringComparer.Ordinal);
	private string _filter = string.Empty;
	// 开始搜索前读者所在的行：清空过滤后回到原位置，不被重新投影的列表甩到末尾。
	private ConversationTimeline.ReadingPoint _filterAnchor;
	private bool _filterWasFollowing;
	private IReadOnlyList<ChatEntry>? _projectedSource;
	private IReadOnlyList<ChatEntry> _projectedRows = [];
	private readonly ExecutionProcessProjector _projector = new();
	private string _projectedFilter = string.Empty;
	private bool _projectedBusy;
	private int _projectedMatchedCount;
	private readonly ConditionalWeakTable<ChatEntry, FilterMatchCache> _filterMatches = new();

	private sealed class FilterMatchCache
	{
		public string Filter = string.Empty;
		public bool Match;
	}

	private readonly BranchPanel _branchPanel;
	private readonly Grid _mainArea = new();
	private readonly ConversationOutline _outline = new();

	private readonly List<(string Path, ImageContent Content)> _attachments = [];

	private string? _pendingBranchEntryId;

	/// 正在编辑的助手回复条目 id。与 <see cref="_pendingBranchEntryId"/> 互斥：
	/// 一个改提问并重跑，一个只改模型看到的正文。
	private string? _pendingAssistantEditEntryId;
	private readonly TextBlock _emptyContext = new();
	private readonly Border _emptyCard;

	private readonly StackPanel _composerColumn;
	/// 输入区（widget 卡 / 空会话提示 / 进行态行 / 输入卡）。问询卡打开时整块收起，
	/// 与 PiDeck 一致：代理在等回答，输入框不该继续抢键盘焦点。
	private readonly StackPanel _inputStack;
	private readonly ReadingColumn _composerHost = new()
	{
		// 与 _widgetColumn 同一列宽：左右各 16 的外边距放在列上，卡片本身不再缩。
		Margin = new Thickness(AppTheme.Space4, 0, AppTheme.Space4, 0),
	};
	private readonly AskQuestionPanel _askPanel;
	private Border? _askCard;
	private Border _headerRow = null!;
	private readonly Border _editNotice;
	private readonly TextBlock _editNoticeText = new();

	internal const double ComposerWidgetListMaxHeight = 180;
	private readonly ComposerWidgetCard _todoCard;
	private readonly StackPanel _todoRows = new();
	private TodoState? _renderedTodo;
	private TodoPlan? _renderedPlan;

	/// 计划步骤卡：与「待办」并列，不再混进扩展卡。首行是 PiDeck 协议的摘要，
	/// 其余是步骤行；widget 被撤下时整卡不占位。
	private readonly ComposerWidgetCard _planCard;
	private readonly StackPanel _planRows = new();
	/// 动作行放在滚动区外：长计划的「开始执行 / 结束执行」不该被步骤挤出视野。
	private readonly StackPanel _planActions = new();

	/// 输入区上方的「排队中」卡：运行中再发的消息在这里逐条列出，可撤回输入框或丢弃。
	/// 队列为空时整卡不占位（与待办卡一致）。
	private readonly ComposerWidgetCard _queueCard;
	private readonly StackPanel _queueRows = new();
	private IReadOnlyList<ChatQueuedMessage>? _renderedQueue;
	/// 目标条只在会话换了一份目标状态或活跃目标跨秒时重绘：Render 每 40ms 一次，别每帧比较整段目标文本。
	private GoalState? _renderedGoalState;
	private long _renderedGoalElapsedSecond = -1;
	/// 上一次通知页签的目标进度：整份目标状态每次续轮都会变，页签只认这三项。
	private (bool Running, int Rounds, int MaxRounds)? _tabGoalProgress;

	private readonly ComposerWidgetCard _extensionCard;
	private readonly StackPanel _extensionBody = new();
	private readonly LinkedSessionsCard _linkedSessionsCard;

	private readonly SubagentCard _subagentCard;
	/// 上一次算出的「有子代理在等回答」：避免每次工具活动都去刷页签标题。
	private bool _awaitingSubagents;
	private int _runningSubagents = -1;
	private readonly GoalStripCard _goalStrip;
	private readonly ReadingColumn _widgetColumn = new();
	private readonly ComposerWorkbench _workbench;
	private readonly WorkspaceNoticeView _workspaceNotice = new();
	private readonly TeamTasksCard _teamTasksCard = new();
	// 当前订阅了 Changed 的那块任务板：/team 开关会换掉整块，旧订阅必须解掉。
	private TeamBoard? _subscribedTeam;
	private readonly Button _retry;
	private readonly Button _copyReply;
	private readonly Button _chatViewButton;
	private readonly Button _branchViewButton;
	private readonly Button _searchToggle;
	private readonly Button _modelButton;
	private readonly TextBlock _modelLabel = new();
	private Border _sendGroup = null!;
	private bool _sendEnabled = true;
	private readonly Button _addButton;
	private readonly Button _quickMessagesButton;
	private readonly Button _modeChip;
	private readonly Button _worktreeChip;
	private readonly TextBlock _worktreeChipLabel = new();
	private (string Path, string Branch)? _renderedWorktree;
	private readonly Image _goalModeIcon;
	private readonly Image _planModeIcon;
	private readonly TextBlock _modeChipLabel = new();
	private readonly ComposerAddMenu _composerAddMenu = new();
	private readonly ComposerPicker _composerPicker = new();
	private readonly ComposerQuickMessages _quickMessages = new();
	/// 目标模式是输入区自己的开关：会话侧的目标要在第一条带标记的消息里才创建，
	/// 计划模式则直接落在 <see cref="Session"/> 上，两者互斥。
	private bool _goalMode;
	/// 流式期间点下的模式：本轮收尾后由 Render 应用。null 表示没有待切换。
	private ComposerMode? _pendingMode;
	private ComposerMode _renderedMode = ComposerMode.Normal;
	private readonly Button _testButton;
	private bool _testing;
	/// 正文列窄于 <see cref="CompactComposerWidth"/> 时模型铭牌只写模型名。
	private bool _compactComposer;
	private readonly ModelPicker _modelPicker;
	private readonly ImagePreview _imagePreview = new();
	private readonly FileDiffPreview _fileDiffPreview;
	private readonly Button _thinkingButton;
	private readonly TextBlock _thinkingLabel = new();
	private readonly ThinkingPicker _thinkingPicker = new();

	/// 输入区上方的会话进行态指示行（PiDeck responding 条）。
	/// 只要这一轮还在跑就一直占位：[图标] [呼吸点] [状态短语 · 事实后缀] | [功能提示]。
	private readonly Border _busyLine;
	private readonly ReadingColumn _busyColumn;
	private readonly Image _busyIcon;
	private readonly TextBlock _busyPulse = new();
	private readonly TextBlock _busyText = new();
	private readonly Border _busyDivider;
	private readonly TextBlock _busyTip = new();
	private (string Icon, string Role)? _busyVisualKey;
	private RespondingStatus? _busyStatus;
	// 状态条文案按「种类 + 短语 + 秒」去重：Compose 每帧都跑，不缓存的话
	// 长工具执行期间每帧都会生成一份「本轮已 N 秒」并拼出完整句子。
	private (RespondingKind Kind, string Phrase, long Second) _busyTextKey = (default, string.Empty, -1);
	private long _turnStarted;

	private const string PendingReplyEntryId = "live-pending-reply";

	private ChatEntry? _pendingRow;

	private readonly Button _terminalButton;

	private readonly Button _securityButton;
	private readonly Image _securityOffIcon;
	private readonly Image _securityAlertIcon;
	private readonly Image _securityCheckIcon;
	private readonly Image _securityCustomIcon;
	private readonly SecurityMenu _securityMenu = new();
	private readonly Border _terminalPane;
	private readonly SplitPanel _terminalSplit;
	private TerminalDock? _terminal;
	private bool _terminalOpen;

	private double _terminalDockHeight = AppTheme.TerminalDockHeight;

	public event Action<SessionTab>? TitleChanged;

	/// 会话想打开某个右侧面板分段（副本标记点开 Git）。
	public event Action<SessionTab, RightPanelSection>? RightPanelRequested;

	public event Action<SessionTab>? Forked;

	/// 会话文件被原地重写（「编辑重发」的墓碑截断）后触发：会话 id 与文件不变，
	/// 宿主需要丢弃该文件的侧栏摘要缓存，否则会继续用截断前的预览与条数。
	public event Action<SessionTab>? Rewritten;

	public event Action<SessionTab>? StateChanged;

	/// 问询卡开关时触发。不能走 <see cref="StateChanged"/>：那条链路会顺带刷一遍会话列表
	/// （对全部会话文件做 stat），而开关一张卡片只是页签标题上那个小圆点变了。
	public event Action<SessionTab>? AskChanged;

	public event Action<SessionTab>? MessageSent;

	/// 快捷消息浮层的「管理」入口：设置弹窗属于宿主，标签只发意图。
	public event Action<SessionTab>? QuickMessagesSettingsRequested;

	/// 子会话条点击某一行：宿主按会话 id 切到对应标签。
	public event Action<string>? LinkedSessionOpenRequested;

	/// 子代理从「没在等」变成「在等回答」（或反向）时触发；页签圆点靠它刷新。
	public event Action<SessionTab>? SubagentAwaitChanged;

	/// 隔离副本的「应用 / 丢弃」交给窗口：git 操作与确认框不进标签。
	internal event Action<SessionTab, SubagentRun, WorktreeAction>? WorktreeActionRequested;

	/// 正在跑的子代理数量变化；页签状态点靠它刷新。
	public event Action? SubagentStatusChanged;

	/// 目标进度（是否在跑、轮次、上限）变化时触发；页签上的「目标 1/32」靠它刷新。
	/// 不能搭 <see cref="ModeChanged"/>：那条只在「有没有在跑」翻转时才发，轮次推进时不动，
	/// 而且它还要顺带重刷会话列表，每轮都来一次不划算。
	public event Action<SessionTab>? GoalProgressChanged;

	/// 视图被关掉时发一次（关标签、关闭悬空子会话）：宿主用它摧掉注册在会话上的订阅。
	/// 会话比视图活得久时，这些订阅会通过闭包钉住整棵视图树。
	internal event Action? ViewDisposed;

	public SessionTab(CodingAgentSession session, IReadOnlyList<Model> models, string title,
		Func<IReadOnlyList<Model>>? availableModels = null, ChatViewModel? chat = null,
		SessionStatisticsDisplay? statistics = null)
	{
		// 后台已经 Attach 过就直接接手，否则 UI 线程要再投影一遍整个会话。
		_chat = chat ?? new ChatViewModel();
		if (statistics is not null)
		{
			// 状态条快照也是后台算好的：首帧不再在 UI 线程重扫整段历史。
			_statisticsDisplay = statistics;
			_statisticsManager = session.Session;
			_statisticsRevision = session.Session.Revision;
			_statisticsWindow = session.Model.ContextWindow;
		}
		_scrollToLatest = new Button()
			.Content(new Grid().Children(AppIcons.Icon("arrow-down", AppStyles.RolePrimary, 16)
				.HorizontalAlignment(HorizontalAlignment.Center)
				.VerticalAlignment(VerticalAlignment.Center)))
			.OnClick(ScrollToLatest)
			.Ghost().Width(36).Height(36).MinWidth(36).MinHeight(36)
			.Padding(0).CornerRadius(18)
			.HoverTip(Strings.ScrollToLatest)
			.Focusable(false).IsHitTestVisible(false)
			.WithTheme((theme, button) =>
			{
				var palette = AppTheme.For(theme);
				button.Background = palette.CardBackground;
				// BorderSubtle 在深浅主题里都贴底色，轮廓用更亮的 TextFaint。
				button.BorderBrush = palette.TextFaint;
				button.BorderThickness = 1;
			});
		// 圆钮与投影合成一个元素：ShadowDecorator 在自己的画布内画阴影，圆钮是它唯一的子级。
		// 拆成「阴影画布 + 居中子级」是两块独立录制，局部重绘会出现只剩图标或只剩阴影的残缺。
		_scrollToLatestFloat = new ShadowDecorator
		{
			Child = _scrollToLatest,
			CornerRadius = 18,
			BlurRadius = 7,
			OffsetY = 2,
		};
		// 浮层宿主是唯一的位置计算处：每轮 arrange 按锚点的实时 Bounds 摆位，
		// 不再有把边界换算成 margin 存起来的第二处代码，也没有「挂载早于首次布局就拿不到边界」的特例。
		_scrollToLatestFloatHost = new FloatingAnchor
		{
			Anchor = _mainArea,
			// 圆钮下缘越过正文区下边的距离，保持与旧实现一致。
			Overlap = 3,
		}.Children(_scrollToLatestFloat);
		// 正文区几何变化的驱动器：铺满 _mainArea（无背景、不吃命中、DesiredSize 为 0 不影响布局）。
		// 浮层挂在窗口 OverlayLayer 上，Bounds 始终是整个客户区，正文区变化时框架会跳过它的 arrange。
		// 没有这个驱动器，圆钮会停在旧位置，不跟随待办卡展开、搜索条出现或分栏拖动。
		_scrollToLatestWatcher = new FloatingTracker
		{
			Changed = HandleFloatingRootChanged,
			Arranged = () => _scrollToLatestFloatHost.InvalidateArrange(),
			IsHitTestVisible = false,
		};
		ApplyFloatingShadow();
		// 浮层一直参与布局，只用 opacity 隐藏：待办卡展开/收起会改变消息区高度，若用 IsVisible
		// 跳过 arrange，重新出现时图标缓存可能停在旧位置、和按钮底分离。
		// 隐藏只切这一个节点的 opacity，取 0 或 1；按钮没有过渡，浮层不会落进 0<opacity<1 的合成分支。
		_scrollToLatestFloat.Opacity = 0;

		Session = session;
		Title = title;
		_statisticsPanel = new SessionStatisticsPanel(() => _ = CompactAsync(), FoldContext, DecompressBlock, RollbackBlock, RetireBlock, RestoreBlock);
		_statisticsPanel.Closed += FocusComposer;
		_usageSummary = new ProviderUsageSummary(() => Session.Model, () => Session.Cwd, ConfigureProviderUsage);
		_statisticsPanel.SetUsage(_usageSummary);
		_usagePanel = new ProviderUsagePanel(() => Session.Model, () => Session.Cwd);
		_usagePanel.Saved += _usageSummary.Invalidate;
		_usagePanel.ResultReady += result =>
		{
			if (_usagePanel.Model is { } model) _usageSummary.ApplyResult(result, model);
		};
		_usagePanel.Closed += () =>
		{
			if (_returnToStatistics && !_disposed)
			{
				_returnToStatistics = false;
				ShowStatistics();
			}
			else FocusComposer();
		};


		// 空会话提示：与输入区同属一列，居中时正好落在输入框上方。
		// 三枚起步建议把「面对空白输入框」变成一次点击：只填进输入框、不直接发送，用户还能改措辞。
		// 空态不显示工作目录：页脚已有路径，重复展示只会挤掉建议。
		_emptyCard = new Border()
			.Background(AppTheme.Transparent)
			.MaxWidth(620)
			.HorizontalAlignment(HorizontalAlignment.Center)
			.Margin(new Thickness(AppTheme.Space6, 0, AppTheme.Space6, AppTheme.Space4))
			.Child(new StackPanel()
				.Spacing(AppTheme.Space3)
				.Children(
					new TextBlock().Text(Strings.WelcomeTitle).FontSize(20).FontWeight(FontWeight.Medium).PrimaryText()
						.HorizontalAlignment(HorizontalAlignment.Center),
					new TextBlock().Text(Strings.EmptySessionHint).FontSize(AppTheme.FontSizeCaption).MutedText()
						.TextWrapping(TextWrapping.Wrap).TextAlignment(TextAlignment.Center)
						.HorizontalAlignment(HorizontalAlignment.Center),
					BuildStarterPrompts()));

		_timeline = new ConversationTimeline(Row);
		_messages = _timeline.View;
		_scroll = _timeline.Scroll;

		// Restore focus offsets before follow-state observes the scroll notification.
		_textFocus = new TextFocusScrollGuard(_scroll, anchor => _conversationScroll!.PreserveAnchor(anchor));
		_fileDiffPreview = new FileDiffPreview();
		// 折叠开关改变行高：会话视图自己收敛一次，不能等用户滚动才发现内容没了。
		_textFocus.LayoutInvalidated = fold => _timeline.RefreshLayout(fold);
		// 展开正在流式的思考时，外层会话重新贴住内容末尾（嵌套的组体则由它自己的视口跟随）。
		_textFocus.FollowConversation = () => _conversationScroll!.ScrollToLatest();
		// 展开之后的流式续跟只保持跟底：读者上滚就放手，不每帧拉回末尾。
		_textFocus.ContinueConversationFollowing = () => _conversationScroll!.ContinueFollowing();
		_textFocus.PauseFollowing = () => _conversationScroll!.Browse();
		_conversationScroll = new ConversationScroll(_scroll, visible => SetScrollToLatestVisible(visible && _messages.IsVisible), _timeline);

		// 右缘定位轴：点击刻度跳到那条用户消息，滚动时高亮当前阅读位置。
		_outline.Jump += JumpToOutline;
		_outline.View.MouseWheel += args => SmoothScroll.For(_scroll).RouteWheel(args);
		_scroll.ScrollChanged += OutlineScrolled;
		_mainArea.SizeChanged += _ => UpdateOutlineVisibility();

		_composer = new MultiLineTextBox().SmoothScrolling()
			// 文本控件会处理点击（移光标），冒泡不到窗口根：输入区自己记一次。
			.OnMouseDown(_ => Diagnostics.NoteInput())
			.FontSize(AppTheme.FontSizeChat)
			.Placeholder(string.Empty)
			.MinHeight(AppTheme.ComposerHeight)
			.MaxHeight(AppTheme.ComposerMaxHeight)
			.SizeToDocument(true)
			.CornerRadius(AppTheme.RadiusMd)
			.StyleName(AppStyles.TextInput)
			.BorderThickness(0)
			.Background(AppTheme.Transparent)
			.Padding(new Thickness(AppTheme.Space2))
			.OnTextChanged(value =>
			{
				if (!_applyingHistory) ResetComposerHistory();
				ShowComposerHint(value.Length == 0);
				RefreshCommandBar();
				RefreshPrimaryAction();
				if (!_suppressDraftChanged) DraftChanged?.Invoke();
			})
			// 中文/日文输入法组合期间正文还没落到 Text。只看 Text 长度，占位会一直留在原地，
			// 而组合串也画在同一行（「速度|消息，@ 引用文件…」），两者会叠在一起。
			// 组合期间先让位，结束后再按最终的 Text 决定是否恢复。
			.OnTextCompositionStart(_ => ComposerCompositionStarted())
			.OnTextCompositionUpdate(_ => ComposerCompositionStarted())
			.OnTextCompositionEnd(_ => ComposerCompositionEnded())
			.OnKeyDown(key =>
			{
				// 组合输入期间所有按键归输入法：回车是选字，方向键是翻候选，
				// 交给输入法处理后框架才会把提交文本送进文档。
				if (IsComposingNow()) return;
				if (_composerSuggestions.HandleKey(key)) return;

				if (key.Key == Key.Escape && _historyIndex >= 0)
				{
					key.Handled = true;
					RestoreHistoryDraft();
					return;
				}
				// 文件引用是行内原子：方向键跳过、Backspace/Delete 整枚删除。
				if (UserReferenceRichText.TryHandleKey(_composer!, key)) return;
				if (HandleComposerHistoryKey(key)) return;

				// 发送键尊重快捷键绑定的修饰键组合；Shift+Enter 等未配置组合交给文本框换行。
				if (TryHandleBusySendKey(key)) return;
				if (ShortcutMap.MatchesSend(key))
				{
					key.Handled = true;
					Send();
					return;
				}

				// 命令分发在按键冒泡之后，这里能先看到 Ctrl/Cmd+V；剪贴板里有文件路径或图片时
				// 走统一粘贴链路，否则交给框架做原有文本粘贴。
				if (key.Key == Key.V && key.PrimaryKey && !key.AltKey && StartClipboardPaste()) key.Handled = true;
			})
			.OnTextInput(input => UserReferenceRichText.TryHandleTextInput(_composer!, input));

		// 草稿里的文件引用和 /skill:名称 都用行内 chip 显示；原始 @"..." / /skill:... 仍留在文档里。
		UserReferenceRichText.Attach(_composer, editable: true, cwdProvider: () => Session.WorkingDirectory, skillLocation: SkillLocation,
			commandNames: ReferenceCommandNames);
		_composerSuggestions = new ComposerSuggestionsController(
			_composer, _commandBar, () => Session.WorkingDirectory, SuggestionCommandCatalog);
		AutomationProperties.SetName(_composer, Strings.ComposerInputName);
		AutomationProperties.SetHelpText(_composer, Strings.ComposerInputHelp);

		// 默认右键菜单的「粘贴」只看剪贴板有无文本，纯图片时菜单项是灰的。
		// 替换同一个语义命令：菜单、快捷键与工具栏仍走 StandardCommands.Paste，
		// 执行时先试图片，再回退到文本框自己的文本粘贴。
		_composer.Commands.Unregister(StandardCommands.Paste);
		_composer.Commands.Register(StandardCommands.Paste, this,
			static (tab, context) => tab.PasteFromClipboardAsync(context.CancellationToken),
			static (tab, _) => tab.CanPasteFromClipboard());

		// 剪切选区时先把部分覆盖的引用扩成整枚 chip，菜单与快捷键共用这一条命令。
		_composer.Commands.Unregister(StandardCommands.Cut);
		_composer.Commands.Register(StandardCommands.Cut, this,
			static tab => tab.CutFromComposer(),
			static tab => !tab._composer.IsReadOnly && tab._composer.SelectionLength > 0);


		_sendIcon.Width(14).Height(14).VerticalAlignment(VerticalAlignment.Center)
			.WithTheme((theme, image) => image.Source = AppIcons.Get(IconOf(_primaryAction), AppTheme.For(theme).TextOnAccent));
		_sendButton = new Button()
			.Content(new StackPanel().Orientation(Orientation.Horizontal).Spacing(6).Children(
				_sendIcon, _sendLabel.Text(Strings.Send).FontSize(AppTheme.FontSizeCaption).OnAccentText()))
			.OnClick(OnPrimaryAction)
			.OnMouseDown(_ => Diagnostics.NoteInput())
			.Send().Height(AppTheme.ControlHeightMd)
			.CornerRadius(0)
			// 图标 SVG 的 24 画布笔画端点离边还有 2–3 px，左缘少留 2 抵消，字形到左右缘才看起来一样宽。
			.Padding(new Thickness(AppTheme.Space3 - 2, 0, AppTheme.Space3, 0))
			.VerticalAlignment(VerticalAlignment.Center);
		AutomationProperties.SetName(_sendButton, Strings.Send);
		_sendDivider = new Border().Width(1).Height(16).VerticalAlignment(VerticalAlignment.Center)
			.WithTheme((theme, divider) => divider.Background = AppTheme.For(theme).TextOnAccent.WithAlpha(0x40))
			.IsVisible(false);
		_sendMenuButton = new Button()
			.Content(new Grid().Children(new GlyphElement().Kind(GlyphKind.ChevronDown).GlyphSize(3)
				.HorizontalAlignment(HorizontalAlignment.Center)
				.VerticalAlignment(VerticalAlignment.Center)))
			.OnClick(ShowSendMenu)
			.StyleName(AppStyles.SendSegmentButton)
			// 6 px 的箭头两侧各留 13 px，与左侧主键的光学留白对齐；窄了就会显得右缘贴边。
			.Height(AppTheme.ControlHeightMd).MinWidth(32)
			.CornerRadius(0).Padding(0)
			.VerticalAlignment(VerticalAlignment.Center).IsVisible(false)
			.HoverTip(Strings.SendOptions);
		_sendGroup = new Border().CornerRadius(AppTheme.RadiusMd).ClipToBounds(true)
			.HorizontalAlignment(HorizontalAlignment.Right).VerticalAlignment(VerticalAlignment.Center)
			.Child(new StackPanel().Orientation(Orientation.Horizontal)
				.VerticalAlignment(VerticalAlignment.Center).Children(_sendButton, _sendDivider, _sendMenuButton));
		ApplySendGroup();

		_stopButton = AppIcons.Button("x", Strings.Abort, AbortRun)
			.StyleName(AppStyles.GhostButton).IsVisible(false);
		_addButton = AppIcons.Button("layout-grid", Strings.ComposerAddTitle, ShowComposerAddMenu);
		_quickMessagesButton = AppIcons.Button("message-square",
			Strings.QuickMessagesTooltip(ShortcutMap.Shared.Describe(ShortcutActions.QuickMessages)), ShowQuickMessages);
		_goalModeIcon = AppIcons.Icon("target", AppStyles.RoleSubtle, 12).IsVisible(false);
		_planModeIcon = AppIcons.Icon("list-checks", AppStyles.RoleSubtle, 12).IsVisible(false);
		_modeChipLabel.FontSize(AppTheme.FontSizeCaption).PrimaryText();
		var modeChipClose = AppIcons.Icon("x", AppStyles.RoleSubtle, 11);
		_modeChip = new Button().Ghost()
			.Padding(new Thickness(6, 2, 5, 2))
			.MinHeight(AppTheme.ControlHeightMd)
			.CornerRadius(AppTheme.RadiusSm)
			.Content(new StackPanel()
				.Orientation(Orientation.Horizontal)
				.Spacing(4)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					new Grid().Width(14).Children(_goalModeIcon, _planModeIcon),
					_modeChipLabel,
					modeChipClose))
			.OnClick(() => SelectMode(ComposerMode.Normal))
			.IsVisible(false);
		_worktreeChipLabel.FontSize(AppTheme.FontSizeCaption).PrimaryText()
			.TextTrimming(TextTrimming.CharacterEllipsis);
		_worktreeChip = new Button().Ghost()
			.Padding(new Thickness(6, 2, 6, 2))
			.MinHeight(AppTheme.ControlHeightMd)
			.CornerRadius(AppTheme.RadiusSm)
			.Content(new StackPanel()
				.Orientation(Orientation.Horizontal)
				.Spacing(4)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					AppIcons.Icon("git-branch", AppStyles.RoleSubtle, 12),
					_worktreeChipLabel))
			.MaxWidth(180)
			.OnClick(() =>
			{
				RightPanelRequested?.Invoke(this, RightPanelSection.Git);
				FocusComposer();
			})
			.IsVisible(false);
		_terminalButton = AppIcons.Button("terminal", Strings.Terminal, ToggleTerminal);
		_securityOffIcon = AppIcons.Icon("shield-off", AppStyles.RoleSubtle, 16).IsVisible(false);
		_securityAlertIcon = AppIcons.Icon("shield-alert", AppStyles.RoleSubtle, 16).IsVisible(false);
		_securityCheckIcon = AppIcons.Icon("shield-check", AppStyles.RoleSubtle, 16).IsVisible(false);
		_securityCustomIcon = AppIcons.Icon("shield", AppStyles.RoleSubtle, 16).IsVisible(false);
		_securityButton = new Button().Ghost()
			.Content(new Grid().Width(16).Children(
				_securityOffIcon, _securityAlertIcon, _securityCheckIcon, _securityCustomIcon))
			.OnClick(ShowSecurityMenu);
		_testButton = AppIcons.Button("refresh-cw", Strings.TestConnection, () =>
		{
			_ = TestConnectionAsync();
			FocusComposer();
		});

		_modelPicker = new ModelPicker(availableModels ?? (() => models), () => Session.Model, SelectModel);
		_modelPicker.Closed += FocusComposer;
		_composerPicker.Closed += FocusComposer;
		// 工具条上的按钮点击与弹层关闭都把焦点交给输入框，调用方继续打字不用再点一下。
		_sendMenu.Closed += FocusComposer;
		_composerAddMenu.Closed += FocusComposer;
		_securityMenu.Closed += FocusComposer;
		_thinkingPicker.Closed += FocusComposer;
		_modelButton = new Button().Ghost().MaxWidth(248).MinHeight(AppTheme.ControlHeightMd)
			.Padding(new Thickness(6, 0, 6, 0))
			.Content(_modelLabel.FontSize(AppTheme.FontSizeCaption).PrimaryText())
			.OnClick(ShowModelPicker);

		// 思考强度与模型名同级：都是安静的 ghost 文本，不带边框/底色；点开才出现强度弹层。
		_thinkingLabel.FontSize(AppTheme.FontSizeCaption).PrimaryText();
		var thinkingChevron = new GlyphElement()
			.Kind(GlyphKind.ChevronDown)
			.GlyphSize(3)
			.VerticalAlignment(VerticalAlignment.Center);
		_thinkingButton = new Button().Ghost().MinHeight(AppTheme.ControlHeightMd)
			.Content(new StackPanel()
				.Orientation(Orientation.Horizontal)
				.Spacing(2)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(_thinkingLabel, thinkingChevron))
			.OnClick(ShowThinkingPicker);

		// 左群是改变下一条消息的动作与模式（加号菜单、当前模式 chip、终端、安全），窄窗口自动换行；
		// 中群是模型与思考强度铭牌（PiDeck 同款：provider/model · max ▾，居中）；
		// 右群是连接测试与发送/中断，发送固定在最右。
		var leftActions = new WrapPanel().Spacing(4).VerticalAlignment(VerticalAlignment.Center)
			.Children(_addButton, _quickMessagesButton, _modeChip, _worktreeChip, _terminalButton, _securityButton);
		var centerActions = new StackPanel()
			.Orientation(Orientation.Horizontal)
			.Spacing(2)
			.VerticalAlignment(VerticalAlignment.Center)
			.HorizontalAlignment(HorizontalAlignment.Center)
			.Children(_modelButton, _thinkingButton);
		var rightActions = new StackPanel()
			.Orientation(Orientation.Horizontal)
			.Spacing(2)
			.VerticalAlignment(VerticalAlignment.Center)
			.HorizontalAlignment(HorizontalAlignment.Right)
			.Children(_testButton, _stopButton, _sendGroup);
		// 左右两群按内容取宽、中间吃剩余：三列都按 1*/Auto/1* 分时，左群只拿到
		// (总宽 − 中群)/2，400 DIP 的对话列里比它自己的自然宽还窄，最后一个图标会被挤到第二行。
		var toolbar = new Grid().Columns("Auto,1*,Auto")
			.Children(leftActions.Column(0), centerActions.Column(1), rightActions.Column(2));
		// 模型铭牌的上限按工具条实际宽度算：左群与右群是固定宽度，思考强度也在中群，
		// 铭牌只能拿剩下的。按聊天列宽估算会多算两侧留白，窄列里仍会把测试键挤掉一半。
		toolbar.SizeChanged += args =>
			_modelButton.MaxWidth(Math.Clamp(args.NewSize.Width - ToolbarModelReserve, 64, 248));

		// 上下文占用条：接近窗口上限时一眼可见。
		_contextBar.Maximum(100).Height(3).Margin(new Thickness(0, 2, 0, 2));

		_editNotice = new Border().StyleName(AppStyles.Panel).IsVisible(false);
		_editNotice.Padding(new Thickness(AppTheme.Space2))
			.Child(new DockPanel().LastChildFill().Children(
				AppIcons.Button("x", Strings.CancelEdit, CancelComposerEdit).DockRight(),
				_editNoticeText.FontSize(AppTheme.FontSizeCaption)
					.MutedText().TextWrapping(TextWrapping.Wrap)));

		_todoRows.Spacing(6);
		_todoCard = new ComposerWidgetCard("list-checks", Strings.TodoPlanTitle);
		_todoCard.Body.Children(_todoRows);

		// 计划步骤紧跟在待办后面：两者常同时出现，读者按「计划做什么 / 做到哪」的顺序读。
		_planRows.Spacing(4);
		_planActions.Orientation(Orientation.Horizontal).Spacing(AppTheme.Space1);
		_planCard = new ComposerWidgetCard("file-text", Strings.PlanCardTitle);
		_planCard.Body.Children(_planRows, _planActions);

		// 排队条只列尚未投递给模型的消息；高度上限与待办卡同口径，多条时在卡内滚动。
		_queueCard = new ComposerWidgetCard("list-ordered", Strings.QueuedMessagesTitle);
		_queueCard.Body.Children(_queueRows);

		_extensionBody.Spacing(AppTheme.Space2);
		_extensionCard = new ComposerWidgetCard("package", Strings.ExtensionWidgetsTitle);
		_extensionCard.Body.Children(_extensionBody);

		// 子会话条：提议卡片 + 已开出的关联会话；有内容才占位。
		_linkedSessionsCard = new LinkedSessionsCard();

		// 子代理条：只列本会话开出的子代理，运行中可以停。
		_subagentCard = new SubagentCard(
			OpenLinkedSession,
			StopSubagent,
			SubagentFailed,
			RequestWorktreeAction,
			ShowWorktreeDiff);

		// 目标条贴着输入卡（PiDeck 同位置）：目标属于下一轮的输入，不属于本轮结论。
		_goalStrip = new GoalStripCard(PauseGoal, ResumeGoal, ConfirmClearGoal, EditGoal, () => Session.WorkingDirectory);

		// 工作台接管所有扩展卡：卡头不再各占一行，摘要行给标题与计数，内容区一次只展开一节。
		_todoCard.ShowHeader(false);
		_planCard.ShowHeader(false);
		_queueCard.ShowHeader(false);
		_extensionCard.ShowHeader(false);
		_subagentCard.ShowHeader(false);
		_linkedSessionsCard.ShowHeader(false);
		_teamTasksCard.ShowHeader(false);
		_workspaceNotice.ShowHeader(false);
		_workbench = new ComposerWorkbench(
		[
			new WorkbenchSection("workspace", Strings.WorkspaceNoticeTitle, _workspaceNotice.View,
				() => _workspaceNotice.IsShown, () => _workspaceNotice.Meta, _workspaceNotice.Expand, Icon: "activity"),
			new WorkbenchSection("goal", Strings.WorkbenchGoal, _goalStrip.View,
				() => _goalStrip.IsShown, () => _goalStrip.Summary, Icon: "target"),
			new WorkbenchSection("plan", Strings.PlanCardTitle, _planCard.View,
				() => _planCard.View.IsVisible, () => _planCard.Meta, () => _planCard.IsExpanded = true, Icon: "file-text"),
			new WorkbenchSection("queue", Strings.QueuedMessagesTitle, _queueCard.View,
				() => _queueCard.View.IsVisible, () => _queueCard.Meta, () => _queueCard.IsExpanded = true, Icon: "list-ordered"),
			new WorkbenchSection("todo", Strings.TodoPlanTitle, _todoCard.View,
				() => _todoCard.View.IsVisible, () => _todoCard.Meta, () => _todoCard.IsExpanded = true, Icon: "list-checks"),
			new WorkbenchSection("subagent", Strings.SubagentCardTitle, _subagentCard.View,
				() => _subagentCard.IsShown, () => _subagentCard.Meta, _subagentCard.Expand, Icon: "sparkles"),
			new WorkbenchSection("team", Strings.TeamTasksTitle, _teamTasksCard.View,
				() => _teamTasksCard.IsShown, () => _teamTasksCard.Meta, _teamTasksCard.Expand, Icon: "list-checks"),
			new WorkbenchSection("linked", Strings.LinkedSessionsTitle, _linkedSessionsCard.View,
				() => _linkedSessionsCard.IsShown, () => _linkedSessionsCard.Meta, _linkedSessionsCard.Expand, Icon: "message-square"),
			new WorkbenchSection("extensions", Strings.ExtensionWidgetsTitle, _extensionCard.View,
				() => _extensionCard.View.IsVisible, () => _extensionCard.Meta, () => _extensionCard.IsExpanded = true, Icon: "package"),
		]);

		// 扩展卡与输入卡同宽同列：ReadingColumn 按阅读宽度封顶并撑满可用宽度，
		// 卡片在自己的列里拉伸，窗口缩放与阅读宽度设置都自动跟随。
		_widgetColumn.Spacing(AppTheme.Space2)
			.Margin(new Thickness(AppTheme.Space4, 0, AppTheme.Space4, 0))
			.IsVisible(false);

		// 会话进行态指示行：与 composer 卡同宽居中，贴在输入卡上方（PiDeck 同款）。
		// 三段各留固定宽度：呼吸点伸缩、状态短语轮换、提示每七秒换一条；
		// 同时推挤行宽的话，整条线会左右晃。
		_busyIcon = AppIcons.Icon("loader-circle", AppStyles.RoleInfo, 13);
		_busyPulse
			.FontSize(AppTheme.FontSizeMicro)
			.FontFamily(AppTheme.MonoFont)
			// 固定宽度按最宽的一帧（「···」）留：等宽 12px 的三枚点约 22 DIP，
			// 给 20 会裁掉最后一点，再宽只会把状态短语推远。
			.Width(24)
			.VerticalAlignment(VerticalAlignment.Center);
		_busyText
			.FontSize(AppTheme.FontSizeCaption)
			.MinWidth(190)
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.VerticalAlignment(VerticalAlignment.Center);
		_busyDivider = new Border()
			.Width(1)
			.Height(12)
			.VerticalAlignment(VerticalAlignment.Center)
			.WithTheme((theme, line) => line.Background = AppTheme.For(theme).BorderSubtle)
			.IsVisible(false);
		_busyTip
			.FontSize(AppTheme.FontSizeMicro)
			// 旁注用「次要」，不用「最弱」：深色主题下 FaintText 在卡外底色上几乎看不见，
			// 而这一行就是要让人看见（提示的是没有可见入口的能力）。
			.SubtleText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.VerticalAlignment(VerticalAlignment.Center)
			.IsVisible(false);
		// 宽度跟输入卡一致，与内容长度无关：提示每七秒换一条，状态短语也在换。
		// 宽度跟内容走的话，整行连行首图标都会左右跳。外层 ReadingColumn 按可用宽度报尺寸，
		// 变长的只有行尾那句，行首钉在输入卡左缘。
		_busyLine = new Border()
			.Child(new DockPanel().LastChildFill().Spacing(6)
				.Children(_busyIcon, _busyPulse, _busyText, _busyDivider, _busyTip));
		_busyColumn = new ReadingColumn
		{
			Spacing = 0,
			Margin = new Thickness(AppTheme.Space4, 0, AppTheme.Space4, 0),
			IsVisible = false,
		};
		_busyColumn.Children(_busyLine);
		// 执行状态在输入框上方的顺序是「提示 → 正在执行 → 工作台」：先让用户看到当前在做什么，再看摘要。
		_widgetColumn.Children(_busyColumn, _workbench.View);

		var composerPane = _composerPane = new Border()
			.StyleName(AppStyles.Composer)
			.CornerRadius(AppTheme.RadiusLg)
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space3, AppTheme.Space3, AppTheme.Space2))
			// 外边距落在 ReadingColumn 上：卡片自己的外边距会被它撑满的阅读列再让出 32，
			// 比正文列窄一截。这里只留上下间距。
			.Margin(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space3))
			// 卡片空白处点击也回到输入框；按钮自己吃掉的事件不会冒泡到这里。
			.OnMouseDown(e =>
			{
				if (e.Button == MouseButton.Left && !e.Handled) _composer.Focus();
			})
			.Child(new StackPanel()
				.Spacing(AppTheme.Space2)
				.Children(_editNotice, _commandBar.View, _attachmentBar,
					(_composerHintHost = new Grid()).Children(_composer, _composerHint), toolbar));

		// The window registers with the OS; the session surface owns the target draft.

		_branchPanel = new BranchPanel(() => Session);

		// 主区在「对话」与「分支」两个视图之间切换，两者叠放，只显示其中一个。
		_mainArea.Children(_messages);
		_mainArea.Children(_noMatches.Text(Strings.NoMatches).MutedText()
			.HorizontalAlignment(HorizontalAlignment.Center).VerticalAlignment(VerticalAlignment.Center).IsVisible(false));
		_mainArea.Children(_branchPanel.View.IsVisible(false));
		_mainArea.Children(_outline.View);
		// 宿主升入窗口 OverlayLayer 后不再跟随本标签页的视觉根，也不跟随正文区的重新摆位；
		// 所以留一个铺满正文区的驱动器：标签页被切走时摘掉旧浮层（避免多个会话的圆钮叠在一起），
		// 正文区几何变化时要求浮层重排。放在宿主之前，圆钮始终盖在正文之上。
		_mainArea.Children(_scrollToLatestWatcher);
		_mainArea.Children(_scrollToLatestFloatHost);

		// 对话/分支是两个视图，不是两个动作：当前视图要看得见，不能两个图标长得一模一样。
		// 搜索框展开时也标上选中态，否则用户只能从上方是否出现输入框判断它开着。
		_chatViewButton = AppIcons.Button("message-square", Strings.ViewChat, () => ShowView(showChat: true))
			.StyleName(AppStyles.SelectedButton);
		_branchViewButton = AppIcons.Button("git-branch", Strings.ViewBranches, () => ShowView(showChat: false));
		_searchToggle = AppIcons.Button("search", Strings.SearchInSession, ToggleSearch);
		_copyReply = CopyFeedback.Button(Strings.CopyLastReply, CopyLastReply);
		_retry = AppIcons.Button("rotate-ccw", Strings.Retry, () => _ = RetryAsync());
		_matchPrev = AppIcons.Button("arrow-up", Strings.SearchPreviousMatch, () => StepMatch(-1), size: 14);
		_matchNext = AppIcons.Button("arrow-down", Strings.SearchNextMatch, () => StepMatch(1), size: 14);
		_matchNav = new StackPanel().Orientation(Orientation.Horizontal).Spacing(2)
			.VerticalAlignment(VerticalAlignment.Center).IsVisible(false)
			.Children(_matchPrev, _matchNext);

		// 会话内搜索：默认收起，只留一个图标；展开后在消息区上方过滤。
		_searchBox
			.StyleName(AppStyles.TextInputLine)
			.CornerRadius(AppTheme.RadiusMd)
			.Height(AppTheme.ControlHeightMd)
			.FontSize(AppTheme.FontSizeCaption)
			.Width(240)
			.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space2, 0))
			.OnTextChanged(value =>
			{
				_searchHint.IsVisible(value.Length == 0);
				ApplyFilter(value.Trim());
			})
			// 输入法组合串也画在输入框里：提示在上面会盖住组合文字，组合期间先让位。
			.OnTextCompositionStart(_ => _searchHint.IsVisible(false))
			.OnTextCompositionUpdate(_ => _searchHint.IsVisible(false))
			.OnTextCompositionEnd(_ => _searchHint.IsVisible(_searchBox.Text is not { Length: > 0 }))
			.OnKeyDown(key =>
			{
				if (key.Key == Key.Escape)
				{
					key.Handled = true;
					ToggleSearch();
				}
				else if (key.Key == Key.Enter)
				{
					key.Handled = true;
					StepMatch((key.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
				}
			});
		_searchHint.Text(Strings.SearchInSession).FontSize(AppTheme.FontSizeCaption).SubtleText()
			.VerticalAlignment(VerticalAlignment.Center).IsHitTestVisible(false)
			.Margin(new Thickness(AppTheme.Space2 + 2, 0, 0, 0));
		_searchHost.Columns("Auto,Auto");
		_searchHost.Children(_searchBox.Column(0), _searchHint.Column(0),
			_matchNav.Margin(new Thickness(AppTheme.Space1, 0, 0, 0)).Column(1)).IsVisible(false);

		_filterStatus.FontSize(AppTheme.FontSizeMicro).SubtleText().IsVisible(false);

		var viewSwitch = new StackPanel()
			.Orientation(Orientation.Horizontal)
			.Spacing(2)
			.Children(_chatViewButton, _branchViewButton);

		_status.FontSize(AppTheme.FontSizeMicro).SubtleText().FontFamily(AppTheme.MonoFont)
			.TextWrapping(TextWrapping.NoWrap).TextTrimming(TextTrimming.CharacterEllipsis);

		// 标题行：左状态铭牌（等宽小字），右动作簇，不再是一块独立底色的条。
		// 会话头行（状态铭牌 + 视图切换/搜索/重试）：空会话时整行隐藏，出现第一条消息后再显示。
		_headerRow = new Border()
			.Background(AppTheme.Transparent)
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.Child(new DockPanel()
				.LastChildFill()
				.Children(viewSwitch.DockRight(), _searchToggle.DockRight(),
					_retry.DockRight(), _copyReply.DockRight(), _filterStatus.DockRight(), _status));

		var contextButton = new Button().Content(_contextLabel.FontSize(AppTheme.FontSizeCaption).PrimaryText())
			.HoverTip(Strings.SessionStatistics).OnClick(ShowStatistics).Ghost();
		_statisticsTrigger = contextButton;
		var statisticsBar = new ReadingColumn().Spacing(4).MaxWidth(AppTheme.MessageMaxWidth + AppTheme.Space6)
			.HorizontalAlignment(HorizontalAlignment.Center).Children(
				_contextBar,
				new DockPanel().LastChildFill().Children(contextButton.DockRight(),
					_statisticsLine.FontSize(AppTheme.FontSizeMicro).SubtleText().FontFamily(AppTheme.MonoFont)
						.TextTrimming(TextTrimming.CharacterEllipsis)));

		// 输入区整列（提示文本 + 输入框 + 状态栏）：空会话时落在填充行并居中，有消息后回到贴底的自适应行。
		_extensionLine.FontSize(AppTheme.FontSizeMicro).SubtleText().FontFamily(AppTheme.MonoFont)
			.HorizontalAlignment(HorizontalAlignment.Center).TextTrimming(TextTrimming.CharacterEllipsis)
			.Margin(new Thickness(AppTheme.Space4, 0, AppTheme.Space4, 0)).IsVisible(false);

		// 输入卡放进 ReadingColumn：_composer 开了 SizeToDocument，测量宽度跟文档走，
		// 外层若只有 MaxWidth 会被内容（工具栏）压窄，撑不到阅读宽度。
		_composerHost.Children(composerPane);
		_inputStack = new StackPanel()
			.Spacing(2)
			.Children(_widgetColumn, _emptyCard.IsVisible(false), _composerHost);

		// 问询卡片与会话同宽同列：真实窗口里该宽由 ReadingPreferences 随阅读宽度再算一次。
		_askPanel = new AskQuestionPanel(OnAskVisibilityChanged, () => Session.WorkingDirectory);
		_askCard = _askPanel.View
			.MaxWidth(AppTheme.MessageMaxWidth + AppTheme.Space6)
			.HorizontalAlignment(HorizontalAlignment.Center)
			.Margin(new Thickness(AppTheme.Space4, AppTheme.Space2, AppTheme.Space4, 0));

		_composerColumn = new StackPanel()
			.Spacing(2)
			.VerticalAlignment(VerticalAlignment.Stretch)
			.Children(_extensionLine, _askCard, _inputStack,
				statisticsBar.Margin(new Thickness(AppTheme.Space3, 0, AppTheme.Space3, AppTheme.Space2)));
		// 右侧面板展开后正文列变窄：模型铭牌先让位，否则左群图标会被挤到第二行，
		// 只落下一枚图标。宽度回来自动恢复 provider/model。
		_composerColumn.SizeChanged += args => UpdateComposerDensity(args.NewSize.Width);

		var layout = new Grid()
			.Rows("Auto,Auto,*,Auto")
			.Children(
				_headerRow.Row(0),
				_searchHost.HorizontalAlignment(HorizontalAlignment.Left)
					.Margin(new Thickness(AppTheme.Space3, 0, AppTheme.Space3, AppTheme.Space2)).Row(1),
				_mainArea.Row(2),
				_composerColumn.Row(3));

		// 底部终端：属于会话、默认收起，第一次展开才拉起伪终端；收起只隐藏，shell 的历史与工作目录都留着。
		// 与对话之间是一条分隔条，拖拽即可调整终端高度（高度按会话记着，下次展开沿用）。
		_terminalPane = new Border()
			.StyleName(AppStyles.TerminalDock)
			.IsVisible(false);
		_terminalSplit = new SplitPanel().Vertical().SplitterThickness(4)
			.MinFirst(240)
			.MinSecond(AppTheme.TerminalDockMinHeight)
			.MaxSecond(AppTheme.TerminalDockMaxHeight)
			.FirstLength(GridLength.Stars(1))
			.SecondLength(GridLength.Pixels(_terminalDockHeight))
			.First(layout).Second(_terminalPane)
			.FlatSplitter();

		View = _terminalSplit.AllowDrop().OnDragEnter(OnFilesDragOver).OnDragOver(OnFilesDragOver).OnDrop(OnFilesDropped)
			// 窄/矮窗口压缩的只是最小高度：多行内容仍按文档增高，最高夹在 ComposerMaxHeight。
			.OnLayoutSizeChanged(args => _composer.MinHeight = args.NewSize.Width < 640 || args.NewSize.Height < 560 ? 56 : AppTheme.ComposerHeight);

		_readingStatisticsBar = statisticsBar;
		ReadingPreferences.Changed += ApplyReadingPreferences;
		_chat.Changed += OnChatChanged;
		_renderTimer.Tick += () =>
		{
			_renderTimer.Stop();
			Interlocked.Exchange(ref _renderPending, 0);
			// 隐藏路径可能还有一个已排队的启动回调先到；这里再挡一次，隐藏后一帧都不画。
			if (!_disposed && _windowVisible && _active)
			{
				Render();
			}
		};
		_busyTimer.Tick += () =>
		{
			// 等待期没有任何消息事件，这一拍就是唯一的推进：状态条的呼吸点、轮播、
			// 已等待时长与退避倒计时全部跟着它走。整帧 Render 在这一拍里几乎全是缓存命中。
			if (!_disposed && _windowVisible && _active) Render();
		};
		_imagePreview.Status = (message, ok) =>
		{
			if (_disposed) return;
			if (ok) Toasts.Success(View, message);
			else NotifyError(message);
		};
		if (!ReferenceEquals(_chat.Session, session)) _chat.Attach(session);
		Session.BillingChanged += OnBillingChanged;
		if (Session.Linked is { } linked)
		{
			linked.Changed += OnLinkedSessionsChanged;
			RefreshLinkedSessions();
		}

		if (Session.Subagents is { } subagents)
		{
			subagents.Changed += OnSubagentsChanged;
			// 板子可能还没开（/team 之后再建）：订阅在 RefreshTeamTasks 里跟着当前这块走。
			RefreshSubagents();
			RefreshTeamTasks();
		}

		var pickers = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
		RefreshPickers();
		if (pickers is not null)
		{
			Diagnostics.Record("tab.pickers", pickers);
		}

		var first = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
		Render();
		if (first is not null)
		{
			Diagnostics.Record("tab.first-render", first, $"rows={_projectedRows.Count}");
		}
	}

	public CodingAgentSession Session { get; }

	internal DesktopUiHost? UiHost { get; set; }

	/// 标签只借用别人的会话（默认不开标签的子代理）：关标签只释放视图，不停会话。
	internal bool DetachedSession { get; set; }

	internal bool TodoCardVisible => _todoCard.View.IsVisible;

	/// 计划执行或目标正在自动推进：页签/侧栏用它显示运行标记。
	internal bool HasRunningMode => Session.PlanExecutionEnabled || Session.Goal.Running;

	/// 正在跑的子代理数量；页签状态与侧栏用它。
	/// hub 直接数，不复制快照：这个值在每次标题刷新时都会读。
	internal int RunningSubagentCount => Session.Subagents?.ActiveRunCount() ?? 0;

	/// 模式运行态变化：页签与侧栏标记跟着刷新。
	public event Action<SessionTab>? ModeChanged;

	private bool _renderedModeRunning;

	internal bool PlanCardVisible => _planCard.View.IsVisible;

	internal string? PlanCardMetaForTests => _planCard.Meta;

	internal bool ExtensionWidgetCardVisible => _extensionCard.View.IsVisible;

	internal AskQuestionPanel AskPanel => _askPanel;

	internal bool AskPending => _askPanel.IsOpen;

	internal bool HasAwaitingSubagent => _awaitingSubagents;

	internal bool InputAreaVisible => _inputStack.IsVisible;

	/// 问询卡开关时收起/恢复输入区（PiDeck 同款：代理在等回答，输入框不该抢焦点），
	/// 并通知宿主刷新页签标题，后台会话的提问也能看到。
	private void OnAskVisibilityChanged(bool open)
	{
		if (_disposed)
		{
			return;
		}

		_inputStack.IsVisible(!open);
		// 问询卡打开时主输入区已折叠；外层继续接掉落点只会把路径写进看不见的草稿。
		// 只留卡片自己作为落点。
		View.AllowDrop = !open;
		AskChanged?.Invoke(this);
	}

	internal bool QueueCardVisible => _queueCard.View.IsVisible;

	internal int QueueCardRowCount => _queueRows.Children.Count;

	/// 测试用：直接把一份队列快照铺到排队卡上，不需要真跑一轮。
	internal void ShowSubagentCardForTests()
	{
		_workbench.SelectForTests("subagent");
		// 选中只给卡头预览；测试要看行，再展开卡体。
		_subagentCard.Expand();
		RefreshWidgetColumn();
	}

	internal void RefreshQueueForTests(IReadOnlyList<ChatQueuedMessage> queued)
	{
		RefreshQueueStrip(queued);
		// 默认收起是产品行为；测试要量排队卡的布局，选中后再展开卡体。
		// 重复调用时不能把已选中的 queue 再点一次（Select 语义是切换）。
		if (_workbench.SelectedKeyForTests == "queue")
		{
			_workbench.Refresh();
		}
		else
		{
			_workbench.SelectForTests("queue");
		}

		_queueCard.IsExpanded = true;
	}

	internal SendOptionsMenu SendMenuForTests => _sendMenu;

	internal void ShowSendMenuForTests() => ShowSendMenu();

	internal string ComposerText => _composer.Text;

	internal bool ExtensionCardVisible => _extensionCard.View.IsVisible;

	internal ChatViewModel Chat => _chat;

	internal RespondingStatus? BusyStatus => _busyStatus;

	internal bool ChatStreaming => _chat.IsStreaming;

	internal int ComposerReferenceCount => UserReferenceRichText.Count(_composer);

	public string Title { get; private set; }

	public UIElement View { get; }

	// 退避也是这一轮的一部分：后台轮次（关联会话回报、目标续轮）不走标签的 _sending，
	// 只认流的话退避期会把主按钮与状态条掉回空闲。
	public bool IsStreaming => _sending || _chat.IsStreaming || _chat.Retry is { Running: true };

	public static string TitleFor(CodingAgentSession session)
	{
		if (session.SessionName is { Length: > 0 } name && !PiWeft.CodingAgent.AutoTitle.IsPlaceholderName(name))
		{
			return name;
		}

		var first = session.Session.FirstUserMessageText();
		if (first is { Length: > 0 })
		{
			var flat = first.Replace('\n', ' ').Trim();
			return flat.Length <= 24 ? flat : string.Concat(flat.AsSpan(0, 24), "…");
		}

		// 没有名字也没有消息时用通用名，不把 id 摆给用户。
		return Strings.UntitledSession;
	}

	public void SetExtensionStatus(string key, string? text)
	{
		if (_disposed)
		{
			return;
		}

		if (text is null)
		{
			_extensionStatuses.Remove(key);
		}
		else
		{
			_extensionStatuses[key] = text;
		}

		RefreshExtensionLine();
	}

	public void SetExtensionWidget(string key, IReadOnlyList<string>? lines)
	{
		if (_disposed)
		{
			return;
		}

		// 目标自成一卡（见 GoalStripCard）：不以原始行进扩展卡，避免同一状态出现两次。
		if (key == GoalMode.WidgetKey)
		{
			RefreshGoalStrip();
			return;
		}

		// 计划自成一卡（见 RefreshPlanCard）：与待办同列，标题与进度可读。
		if (key == PlanSteps.WidgetKey)
		{
			RefreshPlanCard(lines);
			return;
		}

		if (lines is null || lines.Count == 0)
		{
			_extensionWidgets.Remove(key);
		}
		else
		{
			_extensionWidgets[key] = lines;
		}

		RefreshExtensionWidgets();
	}

	/// 扩展 / 会话的通知：桌面没有通知中心，落到窗口 toast；warning 用错误色提醒。
	internal void ShowHostNotice(string message, string notifyType)
	{
		if (_disposed || string.IsNullOrWhiteSpace(message)) return;
		if (notifyType is "warning" or "error") NotifyError(message);
		else Notify(message);
	}

	public void SetExtensionTitle(string title)
	{
		if (_disposed)
		{
			return;
		}

		if (string.IsNullOrWhiteSpace(title) || string.Equals(Title, title, StringComparison.Ordinal))
		{
			return;
		}

		Title = title;
		TitleChanged?.Invoke(this);
	}

	public void SetExtensionText(string text)
	{
		if (_disposed)
		{
			return;
		}

		_composer.Text = text;
		FocusComposer();
	}

	private void RefreshExtensionLine()
	{
		// widget 有自己的卡；这一行只保留 setStatus 的短状态，避免和卡片内容重复。
		var parts = _extensionStatuses.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
			.Select(static pair => pair.Value)
			.Where(static part => !string.IsNullOrWhiteSpace(part))
			.ToArray();
		_extensionLine.Text(string.Join("  ·  ", parts));
		_extensionLine.IsVisible(parts.Length > 0);
	}

	public void RefreshTitle()
	{
		var title = TitleFor(Session);
		if (title != Title)
		{
			Title = title;
			TitleChanged?.Invoke(this);
		}
	}

	public void FocusComposer()
	{
		if (!_disposed)
		{
			_composer.Focus();
		}
	}

	public void Dispose()
	{
		// 流式运行中直接释放会留下一轮孤儿运行：agent 继续消耗 token 执行工具，
		// 持久化监听已退订，结果不会落盘。这里先发中止信号兜底；CloseAsync 会等这轮收尾落盘。
		try
		{
			CancelPendingSend();
			Session.Abort();
		}
		catch (ObjectDisposedException)
		{
			// 会话已经释放。
		}

		DisposeView();
		Session.Dispose();
	}

	/// 关闭标签：先中止运行中的轮次并等它收尾（结果落盘），再释放界面与会话。
	/// 有界等待，收尾失败也继续关闭。
	public async Task CloseAsync()
	{
		try
		{
			if (IsStreaming)
			{
				CancelPendingSend();
				Session.Abort();
				await _pendingSend.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(true);
			}
		}
		catch (Exception exception) when (exception is OperationCanceledException or TimeoutException or ObjectDisposedException)
		{
			// 收尾失败也继续关闭。
		}

		Dispose();
	}

	public void DisposeView()
	{
		if (_disposed) return;
		_disposed = true;
		DetachFloatingButton();
		ReadingPreferences.Changed -= ApplyReadingPreferences;
		UiHost?.Hide();
		_askPanel.Close();
		_compactionAbort?.Cancel();
		HideTransientPanels();
		_renderTimer.Dispose();
		_busyTimer.Dispose();
		_composerHintTimer?.Stop();
		_composerHintTimer?.Dispose();
		_composerHintTimer = null;
		// 发送弹窗、思考强度弹层、加号菜单与选择器都是原生/窗口浮层，不随 View 释放；
		// 标签关掉时要关窗并释放 Popup 的原生资源。选择器直接收，不留正在跑的淡出。
		_composerSuggestions?.Dispose();
		_sendMenu.Dispose();
		_thinkingPicker.Dispose();
		_composerAddMenu.Dispose();
		_composerPicker.CloseInstantly();
		_quickMessages.Dispose();
		_modelPicker.CloseInstantly();
		_securityMenu.Dispose();
		_statisticsPanel.Dispose();
		_scroll.ScrollChanged -= OutlineScrolled;
		_outline.Dispose();
		_conversationScroll.Dispose();
		_textFocus.Dispose();
		_timeline.Dispose();
		_terminal?.Dispose();
		if (Session.Linked is { } linked)
		{
			linked.Changed -= OnLinkedSessionsChanged;
		}

		if (Session.Subagents is { } subagents)
		{
			subagents.Changed -= OnSubagentsChanged;
		}

		if (_subscribedTeam is not null)
		{
			_subscribedTeam.Changed -= OnTeamChanged;
			_subscribedTeam = null;
		}

		_chat.Changed -= OnChatChanged;
		Session.BillingChanged -= OnBillingChanged;
		_chat.Dispose();
		UiLifetime.Release(View);
		UiLifetime.Release(_usagePanel.View);
		ViewDisposed?.Invoke();
		ViewDisposed = null;
		GC.SuppressFinalize(this);
	}

	private void OnBillingChanged(string? _)
	{
		if (_disposed) return;
		Dispatch(() =>
		{
			if (!_disposed) RefreshPickers();
		});
	}

	private void OnChatChanged()
	{
		if (_disposed) return;
		// 先置 pending 再判后台：切回时 SetActive 看到 pending 就补这一帧。
		if (Interlocked.Exchange(ref _renderPending, 1) == 0 && _active && _windowVisible)
		{
			Dispatch(() =>
			{
				// 排队到这里时窗口可能已经隐藏或标签切走：不能再把帧泵点着。
				if (!_disposed && _windowVisible && _active)
				{
					_renderTimer.Start();
				}
			});
		}

		// 后台页签不投影，但标题页签的状态点要跟运行边沿：只读状态，不碰时间线。
		// 同一时刻最多排一个回调，事件风暴不会被 Dispatch 放大。
		if (!_active && Interlocked.Exchange(ref _stateNotifyQueued, 1) == 0)
		{
			Dispatch(() =>
			{
				Interlocked.Exchange(ref _stateNotifyQueued, 0);
				if (_disposed || _active) return;
				var busy = _chat.IsStreaming;
				if (_lastBusy == busy) return;
				_lastBusy = busy;
				StateChanged?.Invoke(this);
			});
		}
	}

	/// 更新标签页选中状态。隐藏时停掉渲染与心跳，只留 pending；切回时补一帧。
	internal void SetActive(bool active)
	{
		if (_active == active) return;
		LastActiveTick = Environment.TickCount64;
		_active = active;
		UpdateFrameGate();
		if (!active)
		{
			_renderTimer.Stop();
			_busyTimer.Stop();
			return;
		}

		// 先清 pending 再渲染：渲染期间的新事件会重新置位并排下一拍。
		Interlocked.Exchange(ref _renderPending, 0);
		if (!_disposed && _windowVisible) Render();
		if (_pendingHibernationScroll) SchedulePendingHibernationScroll();
	}

	/// <summary>窗口隐藏到托盘时停掉当前页签的渲染与心跳；恢复时补一帧。</summary>
	internal void SetWindowVisible(bool visible)
	{
		if (_windowVisible == visible) return;
		_windowVisible = visible;
		UpdateFrameGate();
		if (!visible)
		{
			_renderTimer.Stop();
			_busyTimer.Stop();
			return;
		}

		if (_active && !_disposed)
		{
			Interlocked.Exchange(ref _renderPending, 0);
			Render();
		}

		if (_pendingHibernationScroll) SchedulePendingHibernationScroll();
	}

	/// 帧泵（思考预览、扫光）每拍检查这个标记（StreamPump.NeedsFrames）。
	/// 后台标签与隐藏窗口都不该吃帧：一个时钟留在 AnimationManager 里就会把宿主拖进持续渲染。
	private void UpdateFrameGate()
		=> _terminalSplit.Tag = _windowVisible && _active ? null : StreamPump.HiddenByWindow;

	private bool HasComposerContent =>
		_attachments.Count > 0 || !string.IsNullOrWhiteSpace(_composer.Text);

	private void Send()
	{
		if (IsStreaming)
		{
			// 运行中空草稿才中断本轮；有内容走投递，误按发送键既不丢稿也不打断回答。
			if (_loadingAttachments > 0)
			{
				Notify(Strings.AttachmentLoading);
				FocusComposer();
				return;
			}
			if (HasComposerContent)
			{
				QueueDraft(steer: false);
				return;
			}
			AbortRun();
			return;
		}

		if (_loadingAttachments > 0)
		{
			Notify(Strings.AttachmentLoading);
			FocusComposer();
			return;
		}
		var text = _composer.Text;
		if (string.IsNullOrWhiteSpace(text) && _attachments.Count == 0)
		{
			return;
		}

		// 发送前留住快照：会话接受本轮之前丢失的输入要能放回输入框，
		// 发送期间继续打的字在恢复时合并到后面。
		var snapshot = CaptureComposerDraft();
		RememberSentPrompt(text);
		_composer.Text = string.Empty;
		_pendingSend = SendComposerAsync(text, snapshot);
		FocusComposer();
	}

	/// 停止当前回合（主按钮/Send 菜单/独立停止键共用）。不清草稿与队列。
	private void AbortRun()
	{
		if (_disposed) return;
		_compactionAbort?.Cancel();
		CancelPendingSend();
		_chat.Abort();
		FocusComposer();
	}

	/// 主按钮：运行中中断，可继续时继续生成，否则发送。回车仍走 <see cref="Send"/>：
	/// 空草稿回车不动作，与 pi 一致。
	private void OnPrimaryAction()
	{
		if (CanContinueGeneration())
		{
			_pendingSend = ContinueGenerationAsync();
			FocusComposer();
			return;
		}

		Send();
	}

	/// 继续生成只在草稿空、没有附件、没有待重发编辑时接管主按钮：有内容时主按钮仍然是发送。
	/// 排队的用户消息与上一轮的失败类型由会话判：注入的上下文不拦继续。
	private bool CanContinueGeneration() =>
		!IsStreaming && _pendingBranchEntryId is null &&
		_loadingAttachments == 0 && _attachments.Count == 0 &&
		string.IsNullOrWhiteSpace(_composer.Text) && _chat.CanContinue();

	private void RefreshPrimaryAction() => ApplyPrimaryAction(IsStreaming);

	private void ApplyPrimaryAction(bool busy)
	{
		// 运行中且有草稿：主按钮仍是发送（投递到下一轮），把停止单独拆成一枚键；
		// 草稿为空时主按钮才是中断，和 PiDeck / deepseek-harness 的双态一致。
		var draft = HasComposerContent;
		var action = busy
			? draft ? PrimaryAction.Send : PrimaryAction.Abort
			: CanContinueGeneration() ? PrimaryAction.Continue : PrimaryAction.Send;
		// 空草稿的「发送」按了也不发：把按钮置灰，别让人对着一个没反应的白色按钮点。
		// 继续生成与中断仍然可用；附件也算内容，图片还没写完时保持可用，点了会提示正在读取。
		var canSend = action != PrimaryAction.Send || _loadingAttachments > 0 ||
			_attachments.Count > 0 || !string.IsNullOrWhiteSpace(_composer.Text);
		if (_sendButton.IsEnabled != canSend)
		{
			_sendButton.IsEnabled = canSend;
		}

		if (_sendEnabled != canSend)
		{
			_sendEnabled = canSend;
			ApplySendGroup();
		}

		if (_sendSplitVisible != busy)
		{
			_sendSplitVisible = busy;
			_sendMenuButton.IsVisible(busy);
			_sendDivider.IsVisible(busy);
			// 空闲时没有右段菜单，主按钮自己就是整枚圆角；运行中才削平右缘，让分隔线与
			// 展开键接成一条。不切圆角的话，禁用态的深灰底会在强调色组底的圆角处漏一圈白边。
			_sendButton.CornerRadius(busy ? 0 : AppTheme.RadiusMd);
		}

		var showStop = busy && draft;
		if (_stopButton.IsVisible != showStop)
		{
			_stopButton.IsVisible(showStop);
		}

		if (action == _primaryAction) return;
		_primaryAction = action;
		_sendLabel.Text(action switch
		{
			PrimaryAction.Abort => Strings.Abort,
			PrimaryAction.Continue => Strings.Continue,
			_ => Strings.Send,
		});
		_sendIcon.Source(AppIcons.Get(IconOf(action), AppTheme.TextOnAccent));
		AutomationProperties.SetName(_sendButton, action switch
		{
			PrimaryAction.Abort => Strings.Abort,
			PrimaryAction.Continue => Strings.Continue,
			_ => Strings.Send,
		});
	}

	private static string IconOf(PrimaryAction action) => action switch
	{
		PrimaryAction.Abort => "x",
		PrimaryAction.Continue => "play",
		_ => "arrow-up",
	};

	private readonly StackPanel _readingStatisticsBar;

	private void ApplyReadingPreferences()
	{
		if (_disposed) return;
		_timeline.ApplyReadingWidth();
		_composerHost.MaxWidth(AppTheme.MessageMaxWidth + AppTheme.Space6);
		_widgetColumn.MaxWidth(AppTheme.MessageMaxWidth + AppTheme.Space6);
		// 进行态行也在这列里：跟着阅读宽度走，否则改完宽度后状态条会和输入卡错位。
		_busyColumn.MaxWidth(AppTheme.MessageMaxWidth + AppTheme.Space6);
		_readingStatisticsBar.MaxWidth(AppTheme.MessageMaxWidth + AppTheme.Space6);
		if (_askCard is not null)
		{
			_askCard.MaxWidth(AppTheme.MessageMaxWidth + AppTheme.Space6);
		}
		_composer.FontSize(AppTheme.FontSizeChat);
		_composerHint.FontSize(AppTheme.FontSizeChat);
		if (_windowVisible && _active)
		{
			Render(force: true);
		}
	}

	public void ApplyTheme()
	{
		AppStyles.ApplyTextColors((Element)View);
		// 浮层可能挂在窗口 OverlayLayer（不在 View 的视觉树里），换肤要单独刷新，
		// 否则浅色主题下会留下一个深色圆钮。
		_scrollToLatest.Background = AppTheme.CardBackground;
		_scrollToLatest.BorderBrush = AppTheme.TextFaint;
		AppStyles.ApplyTextColors((Element)_scrollToLatestFloatHost);
		ApplyFloatingShadow();
		_status.Foreground(AppStyles.ColorForRole(AppStyles.RoleSubtle));
		AppStyles.ApplyTextColors(_modelPicker.View);
		AppStyles.ApplyTextColors(_statisticsPanel.View);
		AppStyles.ApplyTextColors(_usagePanel.View);
		AppStyles.ApplyTextColors(_branchPanel.View);
		AppStyles.ApplyTextColors(_composerPicker.View);
		_quickMessages.ApplyTheme();
		AppStyles.ApplyTextColors(_imagePreview.View);
		_fileDiffPreview.ApplyTheme();
		// 进行态条的图标是直接取色的（没进 AppIcons 的角色跟踪表），换肤后要重新取一次；
		// 清掉视觉键就是让它下一帧按新主题重新上色，而文字那几段已经由角色重上色。
		_busyVisualKey = null;
		ApplySendGroup();
		_terminal?.ApplyTheme();
	}

	/// 发送组在空草稿时换成安静的中性底：强调色组底会在禁用键四角留一圈亮边，
	/// 看着仍像一个可点的强调按钮。禁用态不描边，只靠底色和灰字区分。
	/// 换肤时由 <see cref="ApplyTheme"/> 重新取色。
	private void ApplySendGroup() =>
		_sendGroup.Background = _sendEnabled ? AppTheme.Accent : AppTheme.CardBackgroundAlt;

	private void Notify(string message) => Toasts.Show(View, message);

	private void NotifyError(string message) => Toasts.Error(View, message);

	public void SendFromShortcut() => Send();

	internal Task PendingSend => _pendingSend;

	public void FocusComposerNow() => _composer.Focus();

	/// 编辑重发带回的图片没有文件路径；附件按路径去重，这里给一个稳定的合成前缀。
	private const string EditImagePrefix = "edit-resend:";

	/// 「编辑重发」：把原文放回输入框，并记下要回到的条目。发送时把该条目及其之后的分支
	/// 原地截断成墓碑（同一份会话文件），修改后的提问接在后面，原历史仍可回看，
	/// 侧栏也不会每次重发多出一条会话。原消息的图片一并带回附件区。
	private void PrepareEdit(string entryId, string text, IReadOnlyList<ChatImage> images)
	{
		if (IsStreaming)
		{
			return;
		}

		BackupComposerBeforeEdit();
		_pendingBranchEntryId = entryId;
		_pendingAssistantEditEntryId = null;
		SetComposerTextUndoable(text, text.Length);
		_attachments.Clear();
		foreach (var image in images)
		{
			AddImage(EditImagePrefix + _attachments.Count, image.Origin ?? image.ToContent());
		}
		RefreshAttachments();
		_composer.Focus();
		_editNoticeText.Text(Strings.EditPending);
		_editNotice.IsVisible(true);
	}

	/// 编辑助手回复：正文进输入框，发送时追加 context_edit，不重跑这一轮。
	private void BeginAssistantEdit(ChatEntry entry)
	{
		if (IsStreaming || entry.EntryId is not { Length: > 0 } entryId)
		{
			return;
		}

		BackupComposerBeforeEdit();
		_pendingBranchEntryId = null;
		_pendingAssistantEditEntryId = entryId;
		SetComposerTextUndoable(entry.Text, entry.Text.Length);
		_attachments.Clear();
		RefreshAttachments();
		_composer.Focus();
		_editNoticeText.Text(Strings.EditAssistantPending);
		_editNotice.IsVisible(true);
	}

	/// 发送前等待 MCP direct 工具连接（首轮，pi 的 10 秒上限）。宿主设置；null 表示不等。
	public Func<CancellationToken, Task>? AwaitDirectMcpTools { get; set; }

	private async Task AwaitDirectMcpToolsOnceAsync(CancellationToken cancellationToken)
	{
		if (AwaitDirectMcpTools is not { } wait || _directMcpToolsWaited)
		{
			return;
		}

		_directMcpToolsWaited = true;
		try
		{
			await wait(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception exception)
		{
			// 等待失败只是首轮少几个工具，不阻断发送。
			AppLog.Failure(AppLog.For<SessionTab>(), "MCP direct tool wait", exception);
		}
	}

	public async Task SendAsync(string text) =>
		await DispatchTurnAsync(text, continueGeneration: false).ConfigureAwait(false);

	/// 输入框发送：带上被清空的那份草稿快照，未进会话前失败就放回输入框。
	private async Task SendComposerAsync(string text, ComposerDraftSnapshot snapshot) =>
		await DispatchTurnAsync(text, continueGeneration: false, restoreDraft: snapshot).ConfigureAwait(false);

	/// 起始页首条消息：文本还在起始页，快照按传进来的正文和已挂附件拍，失败放回会话输入框。
	internal async Task SendWelcomeAsync(string text)
	{
		var snapshot = new ComposerDraftSnapshot(text, text.Length, [.. _attachments]);
		await DispatchTurnAsync(text, continueGeneration: false, restoreDraft: snapshot).ConfigureAwait(false);
	}

	/// 继续生成：不碰草稿与附件，与发送共用同一套收口（回合时钟、中断、错误提示）。
	private async Task ContinueGenerationAsync() =>
		await DispatchTurnAsync(string.Empty, continueGeneration: true).ConfigureAwait(false);

	/// <summary>已消费的斜杠命令离开编辑态：清掉待重发/待编辑标记与提示，避免下一条普通消息误走编辑分支。</summary>
	private void ClearPendingEditState()
	{
		_pendingBranchEntryId = null;
		_pendingAssistantEditEntryId = null;
		_editDraftBackup = null;
		Dispatch(() =>
		{
			if (!_disposed) _editNotice.IsVisible(false);
		});
	}

	private async Task DispatchTurnAsync(string text, bool continueGeneration, ComposerDraftSnapshot? restoreDraft = null)
	{
		if (IsStreaming || _disposed)
		{
			return;
		}
		if (!continueGeneration)
		{
			// 系统命令在发送前本地处理：/plan、/goal、/reload 不该作为正文发给模型。
			// RPC 面由 CliRunner 走同一条路径，桌面这里补齐。后台续轮不跟本轮令牌，
			// 否则本轮收尾释放 CTS 会把刚恢复的目标一起取消。
			// span 判断避免每次发送分配一份 TrimStart 后的字符串。
			if (text.AsSpan().TrimStart().StartsWith('/'))
			{
				try
				{
					// 扩展命令先异步跑：扩展卡死时不能把 UI 线程同步等满超时。
					if (await Session.TryExecuteExtensionCommandAsync(text).ConfigureAwait(true))
					{
						ClearPendingEditState();
						return;
					}

					if (Session.TryExecuteSystemCommand(text, CancellationToken.None, out var message, out var kickGoal))
					{
						ClearPendingEditState();
						if (message is { Length: > 0 })
						{
							Notify(message);
						}

						if (kickGoal)
						{
							Session.StartGoalContinuationInBackground(CancellationToken.None);
						}

						return;
					}
				}
				catch (Exception exception)
				{
					AppLog.Failure(AppLog.For<SessionTab>(), "System command", exception);
					NotifyError(exception.Message);
				}
			}

			if (_loadingAttachments > 0)
			{
				Notify(Strings.AttachmentLoading);
				if (restoreDraft is not null) RestoreFailedDraft(restoreDraft);
				return;
			}
			if (_attachments.Count > 0 && !Session.Model.SupportsImages)
			{
				NotifyError(Strings.ImageModelRequired);
				SetComposerTextUndoable(text, text.Length);
				return;
			}
		}

		// 编辑助手回复不是新回合：追加一条 context_edit 改模型看到的正文，不请求模型。
		if (!continueGeneration && _pendingAssistantEditEntryId is { Length: > 0 } assistantEntryId)
		{
			_pendingAssistantEditEntryId = null;
			try
			{
				Session.EditAssistantMessage(assistantEntryId, text);
			}
			catch (InvalidOperationException exception)
			{
				// 改写没落下去：保留待编辑状态，重试发送仍走同一条 context_edit。
				_pendingAssistantEditEntryId = assistantEntryId;
				NotifyError(exception.Message);
				SetComposerTextUndoable(text, text.Length);
				return;
			}

			_editDraftBackup = null;
			_attachments.Clear();
			Dispatch(() =>
			{
				_editNotice.IsVisible(false);
				RefreshAttachments();
				Render();
			});
			return;
		}

		// 附件在首个 await 前于 UI 线程拍快照并清空：后台转换/发送期间用户还能继续添加或移除图片，
		// 直接读共享列表会与 UI 线程并发修改。
		List<ImageContent>? attachedImages = null;
		if (!continueGeneration && _attachments.Count > 0)
		{
			attachedImages = new List<ImageContent>(_attachments.Count);
			foreach (var (_, content) in _attachments)
			{
				attachedImages.Add(content);
			}
			_attachments.Clear();
			Dispatch(RefreshAttachments);
		}

		_sending = true;
		// 用 AgentStart 次数判断这一轮是否真的进了会话：在这之前失败或中断，
		// 输入还没被接受，草稿要放回输入框。
		var startCount = _chat.AgentStartCount;
		// 状态条要回答「已经等了多久」，需要一个属于本回合的起点。AgentStart 比这里晚到，
		// 中间那段（检查点快照、分支切换、展开附件）也用同一个时钟。
		_turnStarted = Stopwatch.GetTimestamp();
		var sendAbort = new CancellationTokenSource();
		lock (_sendAbortGate)
		{
			_sendAbort = sendAbort;
		}

		var cancellationToken = sendAbort.Token;
		string? failure = null;
		var cancelled = false;
		var viaChat = false;
		Render();
		StateChanged?.Invoke(this);

		try
		{
			// 发送前自动打一个检查点（每仓库每分钟最多一次，且工作区有改动才打），
			// 让模型的改动可以回滚；快照走后台，避免阻塞界面。
			await AwaitDirectMcpToolsOnceAsync(cancellationToken).ConfigureAwait(false);
			await Task.Run(() => Checkpoints.AutoSnapshot(Session.WorkingDirectory, TimeSpan.FromMinutes(1)), cancellationToken).ConfigureAwait(false);
			// 检查点期间用户也可能按中断：agent 还没开始，要在这里停下，
			// 否则中断按钮看似生效，消息仍会在快照结束后发出。
			cancellationToken.ThrowIfCancellationRequested();

			if (continueGeneration)
			{
				await _chat.ContinueAsync(cancellationToken).ConfigureAwait(false);
				return;
			}

			// 编辑重发：在同一份会话文件里把原提问及之后的分支改成墓碑，再发送修改后的内容。
			// 不创建新会话文件，否则每改一次侧栏就多出一条同名会话。
			if (_pendingBranchEntryId is { Length: > 0 } branchId)
			{
				_pendingBranchEntryId = null;
				// 分支已经被截断：进入编辑前的草稿备份不能再拿来取消这次编辑。
				_editDraftBackup = null;
				Session.RewindForResend(branchId);
				// 旧回答已从投影里移除：先撤掉时间线上的旧行再发新消息。
				// 检查点快照之后的续延可能在线程池上，UI 更新统一走 Dispatch。
				Dispatch(() =>
				{
					_editNotice.IsVisible(false);
					RefreshPickers();
					Render();
					RefreshTitle();
					Rewritten?.Invoke(this);
				});
			}

			// 目标模式的隐藏标记只在这里合一次：带图片与纯文字两条发送路径共用同一份正文。
			var outgoing = text.Trim().Length > 0 || attachedImages is not null
				? ComposerPrompt.Compose(text, Mode)
				: text;

			if (attachedImages is not null)
			{
				// 展开技能命令/提示词模板，并把图片作为内容块随消息发出。
				var message = Session.PrepareInput(outgoing, attachedImages);

				await Session.PromptAsync(message, cancellationToken).ConfigureAwait(false);
			}
			else
			{
				viaChat = true;
				await _chat.SendAsync(outgoing, cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException)
		{
			cancelled = true;
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Send with attachments or fork", ex);
			failure = ex.Message;
		}
		finally
		{
			lock (_sendAbortGate)
			{
				if (ReferenceEquals(_sendAbort, sendAbort))
				{
					_sendAbort = null;
				}
			}

			sendAbort.Dispose();
			// 走聊天视图的发送以它自己这次 run 是否进过 AgentStart 为准；带图片直发路径
			// 不进 RunAsync，只能看全局次数从发起到现在有没有变。
			var accepted = viaChat ? _chat.LastRunAccepted : _chat.AgentStartCount != startCount;
			var restoreLostDraft = restoreDraft is not null && !accepted;
			// ChatViewModel.RunAsync 把 prompt 异常收进 Error 并正常返回；
			// 只有没进过 AgentStart 的失败才需要弹一条并回填草稿。
			var swallowed = restoreLostDraft && viaChat && failure is null && !cancelled ? _chat.Error : null;
			Dispatch(() =>
			{
				_sending = false;
				if (_disposed)
				{
					return;
				}

				if (restoreLostDraft)
				{
					RestoreFailedDraft(restoreDraft!);
				}

				Render();
				if (failure is not null)
				{
					NotifyError(continueGeneration ? Strings.ContinueFailed(failure) : Strings.SendFailed(failure));
				}
				else if (swallowed is { Length: > 0 } error)
				{
					NotifyError(Strings.SendFailed(error));
				}

				RefreshTitle();
				// 这一轮真的发过了：通知宿主记账「上次使用的模型」（PiDeck 也是发送被接受后才记）。
				// 偏好落盘属于宿主，不属于标签：无窗口测试直接驱动标签时不该碰真目录里的 desktop.json。
				MessageSent?.Invoke(this);
				StateChanged?.Invoke(this);
			});
		}
	}

	private void CancelPendingSend()
	{
		CancellationTokenSource? cancellation;
		lock (_sendAbortGate)
		{
			cancellation = _sendAbort;
		}

		if (cancellation is null)
		{
			return;
		}

		try
		{
			cancellation.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// 发送刚好结束并释放了 CTS。
		}
	}

	public void ToggleSearchFromSmoke() => ToggleSearch();

	/// <summary>打开会话内搜索并过滤到包含指定文字的第一条记录。</summary>
	public void RevealText(string query)
	{
		var trimmed = query.Trim();
		if (trimmed.Length == 0) return;
		if (!_searchHost.IsVisible) ToggleSearch();
		_searchBox.Text = trimmed;
		_searchBox.Focus();
	}

	internal void SetFilterFromTests(string value) => _searchBox.Text = value;
	internal int SearchMatchIndexForTests => _matchIndex;
	internal bool SearchNavigationEnabledForTests => _matchNext.IsEnabled;
	internal ConversationTimeline TimelineFromTests => _timeline;
	internal bool FollowingFromTests => _conversationScroll.Following;

	private void SetScrollToLatestVisible(bool visible)
	{
		var wasHidden = _scrollToLatestFloat.Opacity == 0;
		_scrollToLatestFloat.Opacity = visible ? 1 : 0;
		_scrollToLatest.IsHitTestVisible = visible;
		_scrollToLatest.Focusable = visible;
		// 浮层一直参与 arrange；重新出现时再强制一次测量，清掉极端时序下内容层的旧位置。
		if (visible && wasHidden) _scrollToLatestFloatHost.InvalidateMeasure();
	}

	private void ApplyFloatingShadow() =>
		_scrollToLatestFloat.ShadowColor = Color.FromArgb(AppTheme.IsLightTheme ? (byte)0x22 : (byte)0x96, 0, 0, 0);

	/// 挂窗后把浮层宿主升入窗口 OverlayLayer：浮层与正文是两个独立的绘制根，
	/// 时间线行整块重绘时不会盖掉与自己重叠的按钮像素。
	/// 未挂窗时（单元测试直接排布 <c>tab.View</c>）宿主留在主区，位置算法相同。
	private void HandleFloatingRootChanged(Element? oldRoot, Element? newRoot)
	{
		if (newRoot is Window window)
		{
			if (_floatingHosted)
			{
				if (ReferenceEquals(_floatingWindow, window)) return;
				DetachFloatingButton();
			}

			if (ReferenceEquals(_scrollToLatestFloatHost.Parent, _mainArea)) _mainArea.Remove(_scrollToLatestFloatHost);
			window.OverlayLayer.Add(_scrollToLatestFloatHost);
			_floatingWindow = window;
			_floatingHosted = true;
			// 换根后客户区坐标下的锚点边界要立刻生效，不等下一次尺寸变化。
			_scrollToLatestFloatHost.InvalidateArrange();
		}
		else if (newRoot is null)
		{
			DetachFloatingButton();
		}
	}

	private void DetachFloatingButton()
	{
		if (!_floatingHosted) return;
		_floatingHosted = false;
		_floatingWindow?.OverlayLayer.Remove(_scrollToLatestFloatHost);
		_floatingWindow = null;
		if (_scrollToLatestFloatHost.Parent is null) _mainArea.Children(_scrollToLatestFloatHost);
	}

	/// 浮层宿主：把圆钮摆在 <see cref="Anchor"/> 的水平居中、下缘越过其底边 <see cref="Overlap"/> 的位置。
	/// 每轮 arrange 按锚点实时的 Bounds 计算，正文区宽高怎么变（分栏拖动、侧栏折叠、
	/// 待办卡展开收起、窗口缩放）都不用同步代码；OverlayLayer 只约束客户区矩形，
	/// 锚点要自己读，不能把边界换算成 margin 存起来。
	/// 自身对命中透明：只有圆钮（经 ShadowDecorator 转发给子级）可点，其余区域照常滚正文。
	private sealed class FloatingAnchor : Panel
	{
		internal Element? Anchor;

		internal double Overlap;

		protected override Size MeasureContent(Size availableSize)
		{
			var constraint = double.IsFinite(availableSize.Width) && double.IsFinite(availableSize.Height)
				? availableSize
				: new Size(10_000, 10_000);
			foreach (Element child in Children)
			{
				child.Measure(constraint);
			}

			// 浮层不给父级添尺寸负担：摆位只看锚点的实时边界。
			return Size.Empty;
		}

		protected override void ArrangeContent(Rect bounds)
		{
			// 锚点还没布局时退回自己的槽位：正文区在浮层之前排版，正常路径拿到的总是实时边界，
			// 但首轮不能因为拿到空矩形就整个不摆（那会让圆钮第一帧不出现）。
			var area = Anchor?.Bounds is { Width: > 0, Height: > 0 } anchorArea ? anchorArea : bounds;
			if (area.Width <= 0 || area.Height <= 0)
			{
				return;
			}

			foreach (Element element in Children)
			{
				if (element is not UIElement child)
				{
					continue;
				}

				var size = child.DesiredSize;
				if (size.Width <= 0 || size.Height <= 0)
				{
					continue;
				}

				// DesiredSize 含阴影留白：按圆钮（去掉底部留白）的下缘定位，才与正文区底边对齐。
				double padBottom = child is ShadowDecorator decorator ? decorator.ShadowPadding.Bottom : 0;
				double top = area.Bottom + Overlap + padBottom - size.Height;
				double left = area.X + (area.Width - size.Width) / 2;
				child.Arrange(new Rect(left, top, size.Width, size.Height));
			}
		}

		/// 宿主铺满正文区，只有圆钮可命中，其余位置穿透，滚轮与悬停照常落到正文。
		protected override UIElement? OnHitTest(Point point)
		{
			if (!IsVisible || !IsHitTestVisible)
			{
				return null;
			}

			for (var index = Children.Count - 1; index >= 0; index--)
			{
				if (Children[index] is UIElement child && child.HitTest(point) is { } hit)
				{
					return hit;
				}
			}

			return null;
		}
	}

	/// 浮层驱动器：跟踪本标签页的视觉根（挂层/摘层），正文区重新摆位时要求浮层重排。
	/// 它自己铺满正文区，因此正文区的任何移动或缩放都会走到它的 ArrangeContent。
	private sealed class FloatingTracker : Grid
	{
		public Action<Element?, Element?>? Changed;
		public Action? Arranged;

		protected override void OnVisualRootChanged(Element? oldRoot, Element? newRoot)
		{
			base.OnVisualRootChanged(oldRoot, newRoot);
			Changed?.Invoke(oldRoot, newRoot);
		}

		protected override void ArrangeContent(Rect bounds)
		{
			base.ArrangeContent(bounds);
			Arranged?.Invoke();
		}
	}

	private void ScrollToLatest() => _conversationScroll.ScrollToLatest();

	private void ToggleSearch()
	{
		var show = !_searchHost.IsVisible;
		_searchHost.IsVisible(show);
		_searchToggle.StyleName(show ? AppStyles.SelectedButton : AppStyles.GhostButton);

		if (show)
		{
			_searchHint.IsVisible(_searchBox.Text is not { Length: > 0 });
			_searchBox.Focus();
			return;
		}

		// 输入框的文本变化会走 ApplyFilter，清空后恢复到搜索前的阅读位置。
		if (_searchBox.Text is { Length: > 0 }) _searchBox.Text = string.Empty;
		else ApplyFilter(string.Empty);
	}

	/// 会话内过滤是显式搜索：进入时取消跟底并回到第一条命中，清空时回到搜索前的行（或末尾）。
	/// 否则虚拟化列表按旧偏移重新投影，读者会落在与搜索无关的位置。
	private void ApplyFilter(string next)
	{
		if (string.Equals(next, _filter, StringComparison.Ordinal)) return;
		var entering = _filter.Length == 0 && next.Length > 0;
		var leaving = _filter.Length > 0 && next.Length == 0;
		if (entering)
		{
			_filterAnchor = _timeline.CurrentReadingAnchor();
			_filterWasFollowing = _conversationScroll.Following;
		}

		_filter = next;
		_matchIndex = 0;
		if (next.Length > 0)
		{
			_conversationScroll.FollowSuspended = true;
			_conversationScroll.Browse();
			Render();
			_timeline.ApplySearchHighlight(_filter);
			UpdateSearchNavigation();
			// 过滤后的第一行才是搜索结果的开头；不沿用旧偏移，也不追随原会话末尾。
			_timeline.JumpToRow(0);
			return;
		}

		_conversationScroll.FollowSuspended = false;
		Render();
		_timeline.ApplySearchHighlight(string.Empty);
		UpdateSearchNavigation();
		if (!leaving) return;
		if (_filterWasFollowing)
		{
			_conversationScroll.ScrollToLatest();
		}
		else if (_timeline.IndexOfEntryId(_filterAnchor.EntryId) is var index && index >= 0)
		{
			_conversationScroll.Browse();
			_timeline.JumpToRow(index, _filterAnchor.WithinRow);
		}
		_filterAnchor = default;
	}

	private void StepMatch(int delta)
	{
		int count = _timeline.RowCount;
		if (_filter.Length == 0 || count == 0) return;
		_matchIndex = Math.Clamp(_matchIndex, 0, count - 1);
		_matchIndex = (_matchIndex + delta + count) % count;
		_timeline.JumpToRow(_matchIndex);
		UpdateSearchNavigation();
	}

	private void UpdateSearchNavigation()
	{
		int count = _filter.Length == 0 ? 0 : _timeline.RowCount;
		if (count > 0) _matchIndex = Math.Clamp(_matchIndex, 0, count - 1);
		bool visible = count > 0;
		if (_searchNavVisible != visible)
		{
			_searchNavVisible = visible;
			_matchNav.IsVisible(visible);
		}
		bool enabled = count > 1;
		if (_matchPrev.IsEnabled != enabled) _matchPrev.IsEnabled = enabled;
		if (_matchNext.IsEnabled != enabled) _matchNext.IsEnabled = enabled;
	}

	/// 一条聊天记录是否命中当前过滤关键字（正文、思考、工具名，以及执行过程里的步骤）。
	/// 过程组行本身不带正文，不展开成员会让工具输出成为搜索盲区。
	internal static bool Matches(ChatEntry entry, string filter)
	{
		if (filter.Length == 0) return true;
		if (entry.ContainsText(filter, StringComparison.OrdinalIgnoreCase)) return true;
		if (entry.ContainsThinking(filter, StringComparison.OrdinalIgnoreCase)) return true;
		if (entry.ToolName is { } toolName && toolName.Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
		// 全局正文搜索直接扫 JSONL 全文，会命中工具参数/补丁/标签；会话内过滤补齐这些
		// 可见字段，避免搜索弹窗说“正文命中”而打开后过滤出 0 条。
		if (entry.ToolArguments is { } arguments && arguments.Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
		if (entry.Patch is { } patch && patch.Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
		if (entry.Label is { } label && label.Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
		var changed = entry.ChangedFiles;
		for (int i = 0; i < changed.Count; i++)
		{
			if (changed[i].Path.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
				changed[i].Patch.Contains(filter, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		var members = entry.ProcessEntries;
		for (int i = 0; i < members.Count; i++)
		{
			if (Matches(members[i], filter)) return true;
		}
		return false;
	}

	public void ShowBranches() => ShowView(showChat: false);

	public void ShowChat() => ShowView(showChat: true);

	public IReadOnlyList<string> SlashCommands() => [.. Commands().Select(static command => command.Name)];

	public void Prefill(string text)
	{
		SetComposerTextUndoable(text, text.Length);
		RefreshCommandBar();
		_composer.Focus();
	}

	private void ShowView(bool showChat)
	{
		_conversationScroll.Stop();
		_messages.IsVisible(showChat);
		_chatViewButton.StyleName(showChat ? AppStyles.SelectedButton : AppStyles.GhostButton);
		_branchViewButton.StyleName(showChat ? AppStyles.GhostButton : AppStyles.SelectedButton);
		UpdateOutlineVisibility();
		SetEmptyState(showChat && _chat.Entries().Count == 0);
		_noMatches.IsVisible(showChat && _filter.Length > 0 && _timeline.RowCount == 0);
		_branchPanel.View.IsVisible(!showChat);

		if (showChat)
		{
			SetScrollToLatestVisible(!_conversationScroll.Following);
			Render();
			if (_pendingHibernationScroll) SchedulePendingHibernationScroll();
		}
		else
		{
			SetScrollToLatestVisible(false);
			_branchPanel.Refresh();
		}
	}

	/// 空会话：提示文本与输入区（含状态栏）作为一个整体居中，落在消息区正中；
	/// 有记录后输入区回到贴底的自适应行。只换网格行，不重建输入框，草稿、附件与焦点都保留。
	private void SetEmptyState(bool empty)
	{
		_emptyCard.IsVisible(empty);
		var row = empty ? 2 : 3;
		if (Grid.GetRow(_composerColumn) != row)
		{
			// 换行只发生在有/无记录之间：整棵树重排一次，行高与对齐立刻生效。
			Grid.SetRow(_composerColumn, row);
			View.InvalidateMeasure();
		}

		_composerColumn.VerticalAlignment(empty ? VerticalAlignment.Center : VerticalAlignment.Stretch);
	}

	/// 空会话的三枚起步建议：点击只把提示词填进输入框，不代替用户发送。
	/// 用 WrapPanel 而不是三列等宽网格：窄窗口下整枚 chip 换行，不会把文字压成两行。
	private UIElement BuildStarterPrompts() => StarterPrompts.Build(Prefill);

	private async Task AttachImageAsync()
	{
		string[]? files;
		try
		{
			files = await FileDialog.OpenFilesAsync(new OpenFileDialogOptions
			{
				Title = Strings.AttachFiles,
				Filters = [new FileFilter(Strings.AllFiles, "*.*")],
				Multiselect = true,
			});
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Choose image attachment", ex);
			NotifyError(Strings.AttachFailed(ex.Message));
			return;
		}

		if (files is null)
		{
			return;
		}

		await AddFilesAsync(files);
	}

	private void RefreshAttachments()
	{
		_attachmentBar.Clear();

		if (_attachments.Count == 0 && _loadingAttachmentPaths.Count == 0)
		{
			_attachmentBar.IsVisible(false);
			RefreshPrimaryAction();
			return;
		}

		foreach (var (path, content) in _attachments)
		{
			var captured = path;
			var displayName = path.StartsWith(EditImagePrefix, StringComparison.Ordinal)
				? Strings.EditImageLabel
				: Path.GetFileName(path);
			_attachmentBar.Children(ComposerAttachmentChips.Attachment(displayName, content, PreviewAttachment, () =>
			{
				_attachments.RemoveAll(item => ComposerDrop.PathComparer.Equals(item.Path, captured));
				RefreshAttachments();
			}));
		}

		var loading = new HashSet<string>(ComposerDrop.PathComparer);
		foreach (var path in _loadingAttachmentPaths)
		{
			if (loading.Add(path)) _attachmentBar.Children(ComposerAttachmentChips.Loading(path));
		}

		_attachmentBar.IsVisible(true);
		RefreshPrimaryAction();
	}

	private bool? CopyLastReply()
	{
		var text = _chat.LastAssistantText();
		if (string.IsNullOrEmpty(text))
		{
			Notify(Strings.NothingToCopy);
			return null;
		}

		return CopyText(text);
	}

	private bool CopyText(string text) => CopyFeedback.TryCopy(text);

	private async Task RetryAsync()
	{
		var text = _chat.LastUserText();
		if (string.IsNullOrEmpty(text))
		{
			return;
		}

		await SendAsync(text).ConfigureAwait(false);
	}

	public void ShowModelPicker()
	{
		if (!IsStreaming && !_disposed)
		{
			_modelPicker.Show(View);
		}
	}

	/// 仅 <c>--ui-smoke thinking</c>：打开思考强度弹层供外部脚本截图。
	internal void ShowThinkingPickerForSmoke()
	{
		ShowThinkingPicker();
		Console.WriteLine($"thinking-picker-open:{_thinkingPicker.IsOpen} level={Session.ThinkingLevel}");
	}

	private void SelectModel(Model model)
	{
		if (IsStreaming || _disposed)
		{
			return;
		}

		Session.SetModel(model);
		Session.SetThinkingLevel(ThinkingDefaults.OnModelSwitch(model, Session.Settings, Session.ThinkingLevel));
		try
		{
			DesktopPreference.Load().RememberModel(model.Provider, model.Id).Save();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Save recent model", ex);
		}
		RefreshPickers();
		Render();
	}

	private async Task TestConnectionAsync()
	{
		if (_testing || _sending || _chat.IsStreaming || _disposed)
		{
			return;
		}

		_testing = true;
		Dispatch(() => Notify(Strings.TestingConnection));
		try
		{
			var result = await Session.TestConnectionAsync().ConfigureAwait(false);
			Dispatch(() =>
			{
				if (result.Ok)
					Toasts.Success(View, Strings.ConnectionOk(Session.Model.Provider, Session.Model.Id, result.LatencyMs));
				else
					NotifyError(Strings.ConnectionFailed(result.Error ?? "unknown"));
			});
		}
		finally
		{
			_testing = false;
			Dispatch(() => Render());
		}
	}

	public bool IsTerminalOpen => _terminalOpen;

	public void ToggleTerminal() => SetTerminalOpen(!_terminalOpen);

	/// 展开或收起底部终端。终端在第一次展开时才创建（会真的启动伪终端），之后收起只隐藏，
	/// shell 的历史与工作目录都不丢；展开时把键盘焦点交给它。
	public void SetTerminalOpen(bool open)
	{
		if (_disposed || _terminalOpen == open)
		{
			return;
		}

		if (!open)
		{
			// 收起前记下当前高度，下次展开沿用。
			if (_terminalPane.Bounds.Height >= AppTheme.TerminalDockMinHeight - 0.5)
			{
				_terminalDockHeight = Math.Clamp(_terminalPane.Bounds.Height,
					AppTheme.TerminalDockMinHeight, AppTheme.TerminalDockMaxHeight);
			}

			_terminalOpen = false;
			_terminalPane.IsVisible(false);
			UpdateTerminalButton();
			FocusComposer();
			return;
		}

		if (_terminal is null)
		{
			_terminal = new TerminalDock(() => Session.WorkingDirectory, compact: true, onClose: () => SetTerminalOpen(false));
			_terminalPane.Child(_terminal.View);
		}

		_terminalOpen = true;
		_terminalPane.IsVisible(true);
		_terminalSplit.SecondLength = GridLength.Pixels(_terminalDockHeight);
		UpdateTerminalButton();
		FocusTerminalSoon();
	}

	private void UpdateTerminalButton() =>
		_terminalButton.StyleName(_terminalOpen ? AppStyles.SelectedButton : AppStyles.GhostButton);

	private void FocusTerminalSoon()
	{
		var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
		if (dispatcher is null)
		{
			_terminal?.FocusTerminal();
			return;
		}

		dispatcher.BeginInvoke(() =>
		{
			if (!_disposed)
			{
				_terminal?.FocusTerminal();
			}
		});
	}

	/// 设置页保存安全配置后由宿主推给每个已打开的会话：档位是每次工具调用时读的，
	/// 不推的话界面显示的还是旧档，用户会以为改动没生效。
	public void ApplySecurityConfig(SecurityConfig config)
	{
		if (_disposed)
		{
			return;
		}

		Session.Security = config;
		RefreshPickers();
	}

	private string SecurityKey => Session.Session.SessionFile ?? $"session:{Session.Session.SessionId}";

	/// 仅供 --ui-smoke composer-security：打开安全档位菜单，外部脚本趁机截图。
	internal void PrepareSecurityMenuSmoke() => ShowSecurityMenu();

	/// 档位按钮的提示要说清「现在生效的是哪档、为什么」。总开关关掉时档位标签有欺骗性，
	/// 要写明门没开，不能显示一个看起来像在管的档位名。
	private void UpdateSecurityButton()
	{
		var config = Session.Security;
		var level = config.Resolve(SecurityKey);
		var overridden = config.Enabled &&
			config.SessionLevels.TryGetValue(SecurityKey, out var assigned) &&
			!string.Equals(assigned, config.DefaultLevelId, StringComparison.Ordinal);

		// 盾形图标表达保护强度：停用与关闭档都是划掉盾，严格档是警报盾。
		var icon = config.Enabled ? SecurityMenu.IconFor(level.Level) : "shield-off";
		_securityOffIcon.IsVisible(icon == "shield-off");
		_securityAlertIcon.IsVisible(icon == "shield-alert");
		_securityCheckIcon.IsVisible(icon == "shield-check");
		_securityCustomIcon.IsVisible(icon == "shield");
		_securityButton.Opacity = config.Enabled ? 1 : 0.6;

		_securityButton.HoverTip(!config.Enabled
			? Strings.SecurityDisabledHint
			: overridden
				? Strings.SecurityOverrideHint(level.Name, level.Description)
				: Strings.SecurityFollowHint(level.Name, level.Description));
	}

	/// 按会话切换安全档位。总开关关闭时也打开菜单：顶部的提示行说明为什么不能选，
	/// 比只弹一句 toast 更容易找到恢复路径。
	private void ShowSecurityMenu()
	{
		if (_disposed)
		{
			return;
		}

		var config = SecurityConfig.Load();
		var effective = config.Resolve(SecurityKey);
		var hasOverride = config.Enabled &&
			config.SessionLevels.TryGetValue(SecurityKey, out var assigned) &&
			!string.Equals(assigned, config.DefaultLevelId, StringComparison.Ordinal);

		HoverHints.Cancel(_securityButton);
		_securityMenu.Show(_securityButton, config.Enabled, config.Levels, effective.Level, hasOverride, ApplySecurityLevel);
	}

	private void ApplySecurityLevel(string? levelId)
	{
		var key = SecurityKey;
		try
		{
			var updated = SecurityConfig.Load().WithSessionLevel(key, levelId).Sanitized();
			SecurityConfig.Save(updated);
			Session.Security = updated;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
		{
			Toasts.Error(View, Strings.SecuritySaveFailed(exception.Message));
			return;
		}

		RefreshPickers();
	}

	private void ShowThinkingPicker()
	{
		if (IsStreaming || _disposed)
		{
			return;
		}

		var levels = ThinkingLevelResolver.GetSupported(Session.Model);
		if (levels.Count == 0)
		{
			return;
		}

		// 点击后指针仍在按钮上，先收起悬停提示，避免它压在刚打开的弹层上。
		HoverHints.Cancel(_thinkingButton);
		_thinkingPicker.Show(
			_thinkingButton,
			levels,
			ThinkingLevelResolver.Clamp(Session.Model, Session.ThinkingLevel),
			SelectThinkingLevel);
	}

	private void SelectThinkingLevel(string level)
	{
		if (IsStreaming || _disposed)
		{
			return;
		}

		Session.SetThinkingLevel(level);
		// 每模型默认档位（pi settings.json 的 modelThinkingLevels）：这次点选就是该模型下一次的默认，
		// 新建会话 / 重新打开都用它（PiDeck 的 launchDefaults 同序：每模型默认 > 全局默认）。
		// 与「最近模型」一样，这条写入只在用户真的点过档位时发生。
		try
		{
			PiWeft.CodingAgent.Settings.CodingAgentSettings.SetModelThinkingLevel(Session.Model.Provider, Session.Model.Id, Session.ThinkingLevel);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Save model thinking level", ex);
		}

		RefreshPickers();
		Render();
	}

	/// 输入以 <c>/</c> 开头时，在输入框上方列出匹配的斜杠命令（提示词模板与技能），点击即补全。
	/// 命令数据来自会话发现的结果，与 RPC 的 <c>get_commands</c> 同源。
	/// 创建占位提示：样式与命中设置在这一处配齐。提示叠在输入框上，
	/// 每一枚（构造的或换新的）都要 IsHitTestVisible(false)，点击才能穿到输入框。
	private static TextBlock BuildComposerHint(string text) => ComposerHints.Build(text);

	/// 显隐占位提示。显示即换一枚新实例：
	/// 保留场景把提示节点首次录制的光栅固化在节点上。此后强制重绘、文本重建都换不掉，
	/// 删掉输入内容再重放，留下的仍是那截被裁掉的占位；新实例没有旧录制，完整绘制。
	/// 换新延迟一拍，让「无提示」先被完整录制一帧，避免新旧光栅混在同一脏区。
	private void ShowComposerHint(bool visible)
	{
		if (_disposed) return;

		// 输入法组合期间永不让占位出现：组合串就画在同一行，叠上去就是两层字。
		if (visible && IsComposingNow()) visible = false;

		if (!visible)
		{
			CancelComposerHintSwap();
			_composerHint.IsVisible(false);
			return;
		}

		_composerHint.IsVisible(false);
		// 复用同一个定时器并把 200 ms 重新起算：连续打字时每键一次 Stop/Start，
		// 不每键 new + Dispose 一个 DispatcherTimer，后者每次都要排一次调度器注册。
		var timer = _composerHintTimer;
		if (timer is null)
		{
			timer = _composerHintTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200));
			timer.Tick += () =>
			{
				timer.Stop();
				// 这一拍（200ms）里用户可能又输入了内容、或输入法重新进入组合：
				// 到点时重新求值，不沿用调用瞬间的判断。
				if (_composer.Text.Length > 0 || IsComposingNow()) return;
				SwapComposerHint();
			};
		}
		else
		{
			timer.Stop();
		}

		timer.Start();
	}

	/// 现在是否在组合。以框架的 <see cref="ITextCompositionClient.IsComposing"/> 为准；
	/// 它在组合提交/取消时由框架自己复位；我们记的事件状态只作为兜底。
	/// 只认事件状态时，「组合已结束但 End 没到」会让占位永久消失（中文输入后删空文本即复现）。
	private bool IsComposingNow() =>
		_composer is ITextCompositionClient composition ? composition.IsComposing : _composing;

	internal void ComposerCompositionStarted()
	{
		if (_disposed) return;
		_composing = true;
		CancelComposerHintSwap();
		_composerHint.IsVisible(false);
	}

	/// 组合结束：按提交后的正文决定占位要不要回来（取消组合时正文仍为空）。
	/// 这里显式清掉事件状态，并重新按「文本为空」求值。即使 End 之后又来一次
	/// 迟到的 Update 把状态置回 true，<see cref="IsComposingNow"/> 仍以框架状态为准。
	internal void ComposerCompositionEnded()
	{
		_composing = false;
		if (_disposed) return;
		ShowComposerHint(_composer.Text.Length == 0);
	}

	private void CancelComposerHintSwap() => _composerHintTimer?.Stop();

	internal void SwapComposerHint()
	{
		if (_disposed) return;
		// 手动/自动换新都先把定时器收口：否则复用中的定时器到点会再换一次。
		CancelComposerHintSwap();
		var grid = _composerHintHost;
		if (grid is null || !grid.Children.Any(child => ReferenceEquals(child, _composer))) return;
		var fresh = BuildComposerHint(Strings.ComposerPlaceholderFor(Mode));
		// 换新发生在组合中（或组合刚结束还没拿到正文）时，新实例也不能默认可见。
		if (IsComposingNow() || _composer.Text.Length > 0) fresh.IsVisible(false);
		grid.Remove(_composerHint);
		grid.Add(fresh);
		_composerHint = fresh;
	}

	private IEnumerable<(string Name, string Description)> Commands()
	{
		// 系统命令排前面，候选面板可滚动，不再截断模板与技能。
		foreach (var command in ComposerCommandCatalog.SystemCommands)
		{
			yield return command;
		}

		foreach (var template in Session.PromptTemplates)
		{
			yield return (template.Name, string.Empty);
		}

		foreach (var skill in Session.DiscoveredSkills)
		{
			yield return ($"skill:{skill.Name}", skill.Description);
		}
	}

	/// 行内命令 chip 的白名单：系统命令 + 当前会话的提示词模板。
	/// 技能仍由 /skill: 解析器处理；模板列表引用变了（例如 /reload）才重建这份集合。
	private IReadOnlySet<string> ReferenceCommandNames()
	{
		var templates = Session.PromptTemplates;
		if (_referenceCommands is { } cached && ReferenceEquals(templates, _referenceCommandTemplates))
		{
			return cached;
		}

		var names = new HashSet<string>(StringComparer.Ordinal) { "plan", "goal", "reload" };
		foreach (var template in templates)
		{
			names.Add(template.Name);
		}

		_referenceCommandTemplates = templates;
		_referenceCommands = names;
		return names;
	}

	private void RefreshPickers()
	{
		var modelName = Session.Model.Name.Length > 0 ? Session.Model.Name : Session.Model.Id;
		var billing = Session.BillingLabel is { Length: > 0 } label ? $" {label}" : string.Empty;
		// 铭牌在窄列里只写模型名：provider 前缀完整写在提示里，不为了它把工具条挤成两行。
		_modelLabel.Text((_compactComposer ? modelName : $"{Session.Model.Provider}/{modelName}") + billing)
			.TextTrimming(TextTrimming.CharacterEllipsis);
		_modelButton.HoverTip($"{Session.Model.Provider}/{Session.Model.Id}{billing}\n{Strings.ModelCapabilities(Session.Model)}");

		UpdateSecurityButton();

		var thinking = Strings.ThinkingLevelName(Session.ThinkingLevel);
		// 铭牌跟 PiDeck 同款拼成一行：provider/model · max ▾；级别用原始短名，中文全名放在提示里。
		_thinkingLabel.Text($"· {Session.ThinkingLevel}");
		_thinkingButton.HoverTip($"{Strings.ThinkingLevelTitle}：{thinking}");
	}

	/// 正文列窄到下一档时压缩模型铭牌。阈值取工具条三群自然宽度之和：
	/// 低于它时 Grid 的 1* 列分不到左群需要的宽度，WrapPanel 会把尾部的图标单独折到下一行。
	private const double CompactComposerWidth = 560;

	/// 工具条里除模型铭牌之外的固定宽度：左群四键、右群测试与发送、思考强度与间距。
	private const double ToolbarModelReserve = 328;

	private void UpdateComposerDensity(double width)
	{
		if (_disposed)
		{
			return;
		}

		var compact = width is > 0 and < CompactComposerWidth;
		if (compact == _compactComposer)
		{
			return;
		}

		_compactComposer = compact;
		// 压缩态把铭牌的内边距收窄，窄工具条里多出几个字的空间；宽列恢复原样。
		_modelButton.Padding(compact ? new Thickness(2, 0, 2, 0) : new Thickness(6, 0, 6, 0));
		RefreshPickers();
	}

	/// 会话进行态（PiDeck respondingKind 同语义）。判定与措辞都在
	/// <see cref="RespondingStatusPolicy"/>：这一轮还在跑就有一句可说，
	/// 不会出现「完全没提示」的空窗（首轮发送后到首 token 之前就是这一段）。
	/// 本回合的一帧事实。状态条的措辞与尾部占位行都从这一份输入派生，
	/// 两处不会各算一遍（否则每一试就多一次 O(n) 扫描，也容易走偏）；
	/// 占位行是否真的显示要等这份输入出来才能定（见 <see cref="RespondingStatusPolicy.NeedsPendingRow"/>）。
	private RespondingInput TurnState(IReadOnlyList<ChatEntry> rows, bool pendingRowVisible)
	{
		var retry = _chat.Retry;
		var (liveTool, liveBody, liveThinking) = LiveActivity(rows);
		return new RespondingInput(
			TurnElapsedMs(),
			TurnHasOutput(rows),
			pendingRowVisible,
			liveBody,
			liveThinking,
			liveTool,
			Session.IsCompacting,
			retry is { Running: true },
			retry?.Attempt ?? 0,
			retry?.MaxAttempts ?? 0,
			retry is { } scheduled ? RetrySecondsRemaining(scheduled.RetryAtUnixMs) : 0,
			ProviderSilenceMs());
	}

	/// 上游已经多久没有新数据：从会话记录的最近一次上游活动（发请求、响应头、流内字节）算起。
	/// 本回合还没发过请求时返回 0：发送前的检查点与 MCP 等待不能冒充上游静默。
	private double ProviderSilenceMs()
	{
		var onProvider = Session.LastProviderActivity;
		var started = _turnStarted;
		var agent = _chat.TurnStarted;
		if (agent != 0 && (started == 0 || agent > started)) started = agent;
		var last = started != 0 && onProvider >= started ? onProvider : 0;
		return last == 0 ? 0 : Stopwatch.GetElapsedTime(last).TotalMilliseconds;
	}

	/// 预热期要不要在时间线尾部补一行「在等回复」的占位。判定在
	/// <see cref="RespondingStatusPolicy.NeedsPendingRow"/>：屏幕最后一行还是用户自己那条、
	/// 且没有任何一行在流，才是真的在等首 token。过滤与「表里有没有行」是界面自己的事实。
	private bool PendingRowVisible(in RespondingInput input) =>
		RespondingStatusPolicy.NeedsPendingRow(input) && _filter.Length == 0;

	/// 从最新条目向回找第一个仍在流式的活动。每帧都走，因此只看 O(1) 的长度与标记：
	/// 读 <see cref="ChatEntry.Text"/> 会把整篇流式正文物化一遍。
	private static (bool Tool, bool Body, bool Thinking) LiveActivity(IReadOnlyList<ChatEntry> rows)
	{
		for (var index = rows.Count - 1; index >= 0; index--)
		{
			var row = rows[index];
			if (row.Role == ChatRole.Process)
			{
				var members = row.ProcessEntries;
				for (var member = members.Count - 1; member >= 0; member--)
				{
					var item = members[member];
					if (item.IsStreaming || item.IsThinking) return KindOf(item);
				}

				continue;
			}

			if (row.IsStreaming) return KindOf(row);

			// 继续生成的收据开的是新的一轮，前面不可能还有在跑的行：
			// 等首 token 的每一帧都倒扫到底的话，长会话就是白烧。
			if (row.Role == ChatRole.Notice) break;
		}

		return (false, false, false);

		static (bool, bool, bool) KindOf(ChatEntry item) => item.Role switch
		{
			ChatRole.Tool => (true, false, false),
			ChatRole.Assistant when item.TextLength > 0 || item.Images.Count > 0 => (false, true, false),
			_ => (false, false, true),
		};
	}

	/// 本回合有没有已经落下可见的行。屏幕上最后一行还是用户自己那条，就说明请求还没换回
	/// 任何东西。这一段是「预热 + 等首 token」，和「工具收口、下一段还没开始」的空窗不同：
	/// 前者看不见子阶段，可以轮换几句；后者只能说「正在处理」。
	private static bool TurnHasOutput(IReadOnlyList<ChatEntry> rows) =>
		rows.Count > 0 && rows[^1].Role is not (ChatRole.User or ChatRole.Notice);

	private double TurnElapsedMs()
	{
		var started = _turnStarted;
		var agent = _chat.TurnStarted;
		if (agent != 0 && (started == 0 || agent > started)) started = agent;
		return started == 0 ? 0 : Stopwatch.GetElapsedTime(started).TotalMilliseconds;
	}

	/// 右侧功能提示：只在屏幕自己不动的时候占位（推流期眼睛在正上文中，不抢视线），
	/// 每 7 秒换一条；设置里关掉就整段不占位。
	private void ApplyRespondingTip(RespondingStatus status)
	{
		var quiet = status.Kind is RespondingKind.Starting or RespondingKind.Waiting
			or RespondingKind.Executing or RespondingKind.Compacting or RespondingKind.Retrying;
		var tip = quiet ? RespondingTips.Current(status.ElapsedMs, _turnStarted) : null;
		var show = tip is { Length: > 0 };
		_busyDivider.IsVisible(show);
		_busyTip.IsVisible(show);
		if (tip is { Length: > 0 } text && _busyTip.Text != text)
		{
			_busyTip.Text(text);
		}
	}

	/// 预热期在时间线尾部补一行「在等回复」的占位：首轮等待时正文区只有用户自己的气泡，
	/// 看不出请求是否被受理。它不是会话内容：不进投影、不进大纲、不进模型上下文，
	/// 只接在投影结果后面交给行宿主；首 token 一到就自然被真的流式行顶掉。
	private IReadOnlyList<ChatEntry> AppendPending(IReadOnlyList<ChatEntry> entries)
	{
		// 复用同一个实例：ConversationTimeline 按引用判同一行，实例不变就不会每一拍拆了重建，
		// 那一行的心跳也才有意义。
		_pendingRow ??= new ChatEntry
		{
			Role = ChatRole.Assistant,
			EntryId = PendingReplyEntryId,
			Text = string.Empty,
			Timestamp = _turnStarted == 0 ? 0 : DateTimeOffset.Now.ToUnixTimeMilliseconds(),
		};
		return [.. entries, _pendingRow];
	}

	/// 副本标记跟着会话当前目录走：进入/退出后由主窗口调用，Render 也会兜底一次。
	internal void RefreshWorktreeState()
	{
		if (_disposed)
		{
			return;
		}

		var current = Session.CurrentWorktree;
		if (current is null)
		{
			if (_renderedWorktree is not null)
			{
				_renderedWorktree = null;
				_worktreeChip.IsVisible(false);
			}

			return;
		}

		var key = (current.Path, current.Branch);
		if (_renderedWorktree == key)
		{
			return;
		}

		_renderedWorktree = key;
		_worktreeChipLabel.Text(Strings.WorktreeChip(current.Branch));
		_worktreeChip.HoverTip(Strings.WorktreeChipTip(current.Path, current.Branch));
		_worktreeChip.IsVisible(true);
	}

	/// <summary>状态铭牌的错误摘要：压成一行并限长。</summary>
	/// <remarks>
	/// 供应商失败常回整页 HTML，带几十个换行。TextBlock 遇到显式换行会强制多行，把标题行撑高到
	/// 盖住时间线，右侧动作簇也被拉成竖排；完整错误仍留在错误卡片里。
	/// </remarks>
	private const int StatusErrorLimit = 200;

	private static string StatusErrorSummary(string error)
	{
		var flat = string.Join(' ', error.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
		return flat.Length <= StatusErrorLimit ? flat : string.Concat(flat.AsSpan(0, StatusErrorLimit), "…");
	}

	private void Render(bool force = false)
	{
		// 后台标签与隐藏窗口不画帧：切回/恢复时 SetActive/SetWindowVisible 会补一帧，
		// 事件回调里的直接 Render() 也不该在后台把整条时间线重新投影一遍。
		if (_disposed || !_active || !_windowVisible)
		{
			return;
		}

		RefreshWorktreeState();

		// 应用侧重绘请求：帧档用「请求 → 呈现」量真实成本，把按请求重绘前的空闲切掉。
		Diagnostics.NoteFrameRequest();
		// 流式期每 40 ms 合并一次渲染；只把明显慢的帧记进诊断，否则文件会被无害抖动填满。
		var renderWatch = Diagnostics.Enabled ? Stopwatch.StartNew() : null;

		var all = _chat.Entries();
		var projected = !ReferenceEquals(_projectedSource, all) || _projectedFilter != _filter || _projectedBusy != IsStreaming;
		if (projected)
		{
			IReadOnlyList<ChatEntry> matched;
			if (_filter.Length == 0)
			{
				matched = all;
				_projectedMatchedCount = all.Count;
			}
			else
			{
				List<ChatEntry> filtered = [with(capacity: all.Count)];
				for (int i = 0; i < all.Count; i++)
				{
					var entry = all[i];
					var cache = _filterMatches.GetOrCreateValue(entry);
					if (!string.Equals(cache.Filter, _filter, StringComparison.Ordinal))
					{
						cache.Filter = _filter;
						cache.Match = Matches(entry, _filter);
					}
					if (cache.Match) filtered.Add(entry);
				}
				matched = filtered;
				_projectedMatchedCount = filtered.Count;
			}

			var project = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
			_projectedRows = _projector.Project(matched, IsStreaming);
			// 尾投每帧都发生，常态只计数；只有全量重投或慢帧才落明细，否则诊断自己就是垃圾源。
			if (project is not null)
			{
				if (!_projector.LastPrefixReused)
				{
					Diagnostics.Record("timeline.project", project,
						$"rows={_projectedRows.Count}, mode=full, tail={_projector.TailPasses}, full={_projector.FullPasses}");
				}
				else
				{
					Diagnostics.Slow("timeline.project", project, 4,
						static rows => $"rows={rows}, mode=tail", _projectedRows.Count);
				}
			}

			_projectedSource = all;
			_projectedFilter = _filter;
			_projectedBusy = IsStreaming;
		}
		var entries = _projectedRows;
		// 这一帧复用上一帧的投影时，行表与大纲都已经是同一份数组；不能沿用上一次
		// 「全量重投」的标记，否则每个无事件的重绘都会重新迁移高度、重建大纲。
		var prefixReused = !projected || _projector.LastPrefixReused;

		if (_filter.Length > 0)
		{
			_filterStatus.Text(Strings.FilterMatches(_projectedMatchedCount, all.Count));
			_filterStatus.IsVisible(true);
		}
		else
		{
			_filterStatus.IsVisible(false);
		}

		_headerRow.IsVisible(entries.Count > 0);

		var statusKey = (Session.Model.Id, Session.Model.Provider, Session.ThinkingLevel, _chat.Error);
		if (statusKey != _statusKey)
		{
			_statusKey = statusKey;
			var status = $"{Session.Model.Provider} / {Session.Model.Id} · {Strings.ThinkingShort(Session.ThinkingLevel)}";
			if (_chat.Error is { Length: > 0 } error)
			{
				status = $"{status}  ·  {Strings.RoleError}: {StatusErrorSummary(error)}";
			}

			_status.Text(status).HoverTip(status);
		}
		var statsWatch = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
		var display = StatisticsDisplay();
		if (!ReferenceEquals(_renderedStatistics, display))
		{
			// 每次修订都是新 record 实例：文本没变就别重写三个控件，否则流式期每帧都触发文本重排与进度条失效。
			var summary = display.Summary();
			if (!string.Equals(summary, _renderedStatisticsSummary, StringComparison.Ordinal))
			{
				_statisticsLine.Text(summary).HoverTip(summary);
				_renderedStatisticsSummary = summary;
			}

			var contextLabel = display.ContextLabel;
			if (!string.Equals(contextLabel, _renderedContextLabel, StringComparison.Ordinal))
			{
				_contextLabel.Text(contextLabel);
				_renderedContextLabel = contextLabel;
			}

			var percent = Math.Clamp(display.ContextPercent ?? 0, 0, 100);
			if (Math.Abs(percent - _renderedContextValue) >= 0.01 || double.IsNaN(_renderedContextValue))
			{
				_contextBar.Value(percent);
				_renderedContextValue = percent;
			}

			_renderedStatistics = display;
		}
		var todo = Session.CurrentTodo();
		if (!ReferenceEquals(todo, _renderedTodo))
		{
			_renderedTodo = todo;
			RefreshTodoStrip(todo);
		}
		var queued = _chat.QueuedMessages();
		if (!ReferenceEquals(queued, _renderedQueue))
		{
			_renderedQueue = queued;
			RefreshQueueStrip(queued);
		}
		var goal = Session.Goal;
		var goalElapsedSecond = goal.Running ? Session.GoalElapsedMs() / 1000 : 0;
		if (!ReferenceEquals(goal, _renderedGoalState) || goalElapsedSecond != _renderedGoalElapsedSecond)
		{
			RefreshGoalStrip();
		}
		if (statsWatch is not null)
		{
			// 渲染每帧都发生：常态只计数，慢的那几次才落明细，否则诊断自身就是垃圾源。
			Diagnostics.Slow("render.stats", statsWatch, 8, static rows => $"rows={rows}", all.Count);
		}

		var busy = IsStreaming;
		// 只要这一轮还在跑，状态条就一直在那儿：以前「没有流式行」直接不显示，
		// 首轮发送后到首 token 之前那段最长的等待反而一片空白。
		// 占位行是否显示变成本帧输入的一部分：它决定谁在报「本轮已 N 秒」。
		var pending = false;
		RespondingStatus? responding = null;
		if (busy)
		{
			var state = TurnState(all, pendingRowVisible: false);
			pending = all.Count > 0 && PendingRowVisible(state);
			responding = RespondingStatusPolicy.Compose(pending ? state with { PendingRowVisible = true } : state);
		}
		_busyStatus = responding;
		var busyVisible = responding is not null;
		if (_busyColumn.IsVisible != busyVisible)
		{
			_busyColumn.IsVisible(busyVisible);
			RefreshWidgetColumn();
		}
		if (responding is { } active)
		{
			// 静默警告与普通思考的 Kind 相同、图标与角色不同：按视觉键判断，不能只看 Kind。
			var visualKey = (active.Icon, active.Role);
			if (visualKey != _busyVisualKey)
			{
				_busyVisualKey = visualKey;
				_busyIcon.Source(AppIcons.Get(active.Icon, AppStyles.ColorForRole(active.Role)));
				// 文案与呼吸点同色：状态本身就是这一个语义（思考紫、工具蓝、空窗弱色）。
				_busyText.Role(active.Role);
				_busyPulse.Role(active.Role);
			}

			// 倒计时、已等待时长与轮播短语都会变而 Kind 不变：逐段比一下，没变就不碰排版。
			if (_busyPulse.Text != active.Pulse) _busyPulse.Text(active.Pulse);
			var second = active.ShowElapsed ? (long)(active.ElapsedMs / 1000) : -1;
			var textKey = (active.Kind, active.Phrase, second);
			if (textKey != _busyTextKey)
			{
				_busyTextKey = textKey;
				var line = active.Text;
				if (_busyText.Text != line) _busyText.Text(line);
			}
			ApplyRespondingTip(active);
		}

		// 心跳只在跑回合的时候开：推流期数据帧自己会把帧打进来，但模型一旦卡顿、工具一旦跑久，
		// 屏幕就不再有事件。没有这一拍，呼吸点会停在半道上，看起来像卡死了。
		if (busy && _windowVisible && _active)
		{
			if (!_busyTimer.IsEnabled) _busyTimer.Start();
		}
		else if (_busyTimer.IsEnabled)
		{
			_busyTimer.Stop();
		}

		// 重试收口提示：失败卡/成功回复本身已在时间线，toast 只负责即时告知。
		if (_chat.TakeRetryNotice() is { } notice)
		{
			if (notice.Success) Toasts.Success(View, Strings.RetrySucceeded(notice.Attempt));
			else NotifyError(Strings.RetryFailed(notice.Attempt, notice.MaxAttempts,
				notice.FinalError is { Length: > 0 } reason ? StatusErrorSummary(reason) : notice.FinalError));
		}
		if (_statisticsPanel.IsOpen)
		{
			_statisticsPanel.Update(display, busy);
			_usageSummary.Show();
		}
		if (_lastBusy != busy)
		{
			// 目标续轮、关联会话回报也会拉起一轮，它们不走 SendAsync：状态条的时钟在这里对齐。
			if (busy && !_sending) _turnStarted = Stopwatch.GetTimestamp();
			_lastBusy = busy;
			StateChanged?.Invoke(this);
		}
		ApplyPrimaryAction(busy);

		_sendMenuButton.IsEnabled = _chat.IsStreaming;
		_modelButton.IsEnabled = !busy;
		_thinkingButton.IsEnabled = !busy;
		var mode = Mode;
		if (mode != _renderedMode)
		{
			_renderedMode = mode;
			UpdateModeChip();
		}

		// 流式结束：待切换的模式这时才真正落盘，避免运行中换工具集。
		if (_pendingMode is { } queuedMode && !busy)
		{
			_pendingMode = null;
			ApplyMode(queuedMode);
			return;
		}

		// 模式 chip 在流式期间也能点：切换排队，不再把入口禁用。
		// 不要再每帧写 IsEnabled：同值写入也会走属性管线。
		if (!_modeChip.IsEnabled)
		{
			_modeChip.IsEnabled = true;
		}
		_testButton.IsEnabled = !busy && !_testing;
		// 这两个开关以前每帧都整表扫描一遍（流式期就是每 40 ms 扫两千行，还各分配一个枚举器）。
		// 用户行与「有没有正文」只随投影结果变化，按行数、末行长度与过滤条件缓存即可。
		var tailLength = entries.Count > 0 ? entries[entries.Count - 1].TextLength : 0;
		if (entries.Count != _chromeRowCount || _filter != _chromeFilter || tailLength != _chromeTailLength)
		{
			_chromeRowCount = entries.Count;
			_chromeFilter = _filter;
			_chromeTailLength = tailLength;
			_rowsHaveUser = false;
			_rowsHaveReply = false;
			foreach (var row in entries)
			{
				if (row.Role == ChatRole.User) _rowsHaveUser = true;
				else if (row.Role == ChatRole.Assistant && row.TextLength > 0) _rowsHaveReply = true;
				if (_rowsHaveUser && _rowsHaveReply) break;
			}
		}

		_retry.IsEnabled = !busy && _rowsHaveUser;
		_copyReply.IsEnabled = _rowsHaveReply;

		// 预热占据位：大纲、计数、空会话判定都继续看真投影，这一行只给行宿主看。
		var timelineRows = pending ? AppendPending(entries) : entries;
		var realize = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
		_timeline.SetEntries(timelineRows, force, _projector.LastStablePrefix, prefixReused);
		var setElapsed = realize?.Elapsed ?? TimeSpan.Zero;
		if (_filter.Length > 0) UpdateSearchNavigation();
		var searchElapsed = (realize?.Elapsed ?? TimeSpan.Zero) - setElapsed;
		SyncOutline(entries, _projector.LastStablePrefix, prefixReused);
		if (realize is not null)
		{
			var outlineElapsed = realize.Elapsed - setElapsed - searchElapsed;
			Diagnostics.Slow("timeline.realize", realize, 8,
				static state => $"rows={state.Rows}, set={state.Set.TotalMilliseconds:0.0}ms, search={state.Search.TotalMilliseconds:0.0}ms, outline={state.Outline.TotalMilliseconds:0.0}ms",
				(Rows: timelineRows.Count, Set: setElapsed, Search: searchElapsed, Outline: outlineElapsed));
		}
		SetEmptyState(all.Count == 0 && _messages.IsVisible);
		_noMatches.IsVisible(all.Count > 0 && entries.Count == 0 && _messages.IsVisible);
		if (all.Count == 0)
		{
			_conversationScroll.Stop();
		}

		foreach (var row in _timeline.VisibleRows)
		{
			if (row is FrameworkElement { Tag: StackPanel actions })
			{
				// 复制按钮在 actions.Tag 上缓存：每帧查 HoverHints 表只为认出它太贵，
				// 且只有状态真的变化时才写 IsEnabled。
				var copyAction = actions.Tag as Button;
				foreach (var child in actions.Children)
				{
					if (child is Button action)
					{
						var enabled = !busy || ReferenceEquals(action, copyAction);
						if (action.IsEnabled != enabled)
						{
							action.IsEnabled = enabled;
						}
					}
				}
			}
		}

		_conversationScroll.FollowContent();
		if (_pendingHibernationScroll) SchedulePendingHibernationScroll();

		if (renderWatch is not null)
		{
			var elapsed = renderWatch.Elapsed.TotalMilliseconds;
			Diagnostics.Slow("ui.render", elapsed, 8,
				static state => $"rows={state.Rows}, visible={state.Visible}",
				(Rows: entries.Count, Visible: _timeline.VisibleRowCount));
		}
	}


	private void RefreshTodoStrip(TodoState state)
	{
		var plan = state.ActivePlan;
		if (plan is null || plan.Items.Count == 0)
		{
			if (_renderedPlan is not null)
			{
				_renderedPlan = null;
				_todoRows.Clear();
			}
			_todoCard.Show(false);
			RefreshWidgetColumn();
			return;
		}

		var completed = 0;
		var inProgress = 0;
		foreach (var item in plan.Items)
		{
			if (item.Status == "completed") completed++;
			else if (item.Status == "in_progress") inProgress++;
		}

		_todoCard.Meta = Strings.TodoPlanProgress(completed, inProgress, plan.Items.Count - completed - inProgress);
		// 计划没变（例如只是重新渲染）时保留已建的行，避免每 40ms 抖动一次。
		if (!ReferenceEquals(_renderedPlan, plan))
		{
			_renderedPlan = plan;
			_todoRows.Clear();
			foreach (var item in plan.Items)
			{
				_todoRows.Children(TodoRow(item));
			}
		}

		_todoCard.Show(!Session.PlanExecutionEnabled);
		RefreshWidgetColumn();
	}

	private static UIElement TodoRow(TodoItem item)
	{
		var text = new TextBlock()
			.Text(item.Text.Replace('\n', ' '))
			.FontSize(AppTheme.FontSizeCaption)
			.MutedText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.TextWrapping(TextWrapping.NoWrap)
			.VerticalAlignment(VerticalAlignment.Center)
			.Margin(new Thickness(AppTheme.Space2 + 2, 0, 0, 0))
			.HoverTip(item.Text);

		if (item.Status == "completed") text.SubtleText();

		return new DockPanel()
			.LastChildFill()
			.MinHeight(20)
			.Children(new TodoStatusGlyph(item.Status).DockLeft(), text);
	}

	/// 重建「排队中」卡：运行中再发的消息还没进会话投影，只能在队列快照里看到，
	/// 这一块就是它们唯一的可见处。撤回 / 丢弃会改队列，下一次 queue_update 再刷新。
	private void RefreshQueueStrip(IReadOnlyList<ChatQueuedMessage> queued)
	{
		if (queued.Count == 0)
		{
			if (_queueRows.Children.Count > 0) _queueRows.Clear();
			_queueCard.Show(false);
			RefreshWidgetColumn();
			return;
		}

		var steer = 0;
		foreach (var item in queued)
		{
			if (item.Steer) steer++;
		}

		_queueCard.Meta = Strings.QueuedMessagesMeta(queued.Count, steer, queued.Count - steer);
		_queueRows.Clear();
		for (var index = 0; index < queued.Count; index++)
		{
			_queueRows.Children(QueuedRow(queued[index], index + 1));
		}

		_queueCard.Show(true);
		RefreshWidgetColumn();
	}

	/// 一条排队消息：序号 + 投递时机徽标 + 预览 + 「撤回」「丢弃」。
	/// 版式对齐 PiDeck 的排队行：徽标在左、正文占满、动作贴右；悬停给全文，行内只留一行省略号。
	private UIElement QueuedRow(ChatQueuedMessage queued, int index)
	{
		var preview = Strings.QueuedPreview(queued.Text, queued.ImageCount);
		var text = new TextBlock()
			.Text(preview)
			.FontSize(AppTheme.FontSizeCaption)
			.MutedText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.TextWrapping(TextWrapping.NoWrap)
			.VerticalAlignment(VerticalAlignment.Center)
			.HoverTip(queued.IsUserAuthored
				? Strings.QueuedRowTip(index, queued.Steer, preview)
				: Strings.QueuedInjectedTip(preview));

		// 徽标在左（PiDeck 的排队行同位置）：它是分类，不是动作，别和按钮挤在右边。
		var badge = new TextBlock()
			.Text(queued.IsUserAuthored
				? queued.Steer ? Strings.QueuedSteer : Strings.QueuedFollowUp
				: Strings.QueuedInjected)
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.VerticalAlignment(VerticalAlignment.Center)
			.Margin(new Thickness(0, 0, AppTheme.Space2, 0))
			.DockLeft();

		var row = new DockPanel().LastChildFill().MinHeight(20).Children(badge);

		// 注入的回报没有「撤回/丢弃」：它不是用户的草稿，撤回到输入框只会把机器文本塞进草稿。
		// DockRight 先加的在最右：丢弃贴边，向左依次是撤回、切换投递方式、立即发送。
		if (queued.IsUserAuthored)
		{
			row.Children(
				AppIcons.Button("x", Strings.QueuedDiscard, () => DiscardQueued(queued))
					.StyleName(AppStyles.GhostButton).DockRight(),
				AppIcons.Button("pencil", Strings.QueuedRetract, () => RetractQueued(queued))
					.StyleName(AppStyles.GhostButton).DockRight(),
				AppIcons.Button(queued.Steer ? "list-ordered" : "arrow-up-to-line",
					queued.Steer ? Strings.QueuedSwitchToFollowUp : Strings.QueuedSwitchToSteer,
					() => ToggleQueuedDelivery(queued))
					.StyleName(AppStyles.GhostButton).DockRight(),
				AppIcons.Button("send-horizontal", Strings.QueuedSendNow, () => SendQueuedNow(queued))
					.StyleName(AppStyles.GhostButton)
					.HoverTip($"{Strings.QueuedSendNow}\n{Strings.QueuedSendNowHint}").DockRight());
		}

		// 正文最后加：LastChildFill 只认最后一个子级，早加会让它去填充按钮，被拉成一条长条。
		row.Children(text);

		// 序号用等宽小字：多条时能对得上「第几条」，但比图标省宽度。
		return new DockPanel()
			.LastChildFill()
			.MinHeight(24)
			.Children(new TextBlock()
				.Text(index.ToString(System.Globalization.CultureInfo.InvariantCulture))
				.FontFamily(AppTheme.MonoFont)
				.FontSize(AppTheme.FontSizeMicro)
				.SubtleText()
				.VerticalAlignment(VerticalAlignment.Center)
				.Width(18)
				.DockLeft(), row);
	}

	/// 撤回：从队列拿掉并把内容放回输入框。与 PiDeck 的 retractQueuedPromptForEdit 同语义：
	/// 撤回的文本排在已有草稿**前面**、空行分隔（用户刚写的那半句不会被吞掉），
	/// 图片前插到附件列表，光标落在撤回文本末尾。
	internal void RetractQueued(ChatQueuedMessage queued)
	{
		if (_disposed) return;
		if (!_chat.RetractQueued(queued))
		{
			Notify(Strings.QueuedGone);
			return;
		}

		var draft = _composer.Text;
		var restored = string.IsNullOrWhiteSpace(draft)
			? queued.Text
			: string.IsNullOrWhiteSpace(queued.Text) ? draft : $"{queued.Text.TrimEnd()}\n\n{draft}";
		// 撤回也应可撤销：整段替换走 ReplaceRange，Ctrl+Z 能回到撤回前的草稿。
		var caret = Math.Min(restored.Length, queued.Text.TrimEnd().Length);
		SetComposerTextUndoable(restored, caret);

		if (queued.Message is UserMessage { Content.Blocks: { } blocks })
		{
			InsertAttachmentsFirst([.. blocks.OfType<ImageContent>()]);
		}

		Notify(Strings.QueuedRetracted);
		FocusComposer();
		// 光标停在撤回内容之后：接着写的那一句紧跟着被撤回的消息，不跑到末尾。
		// 放在 Focus 之后：聚焦本身可能把光标规范化到末尾。
		_composer.CaretPosition = Math.Min(restored.Length, queued.Text.TrimEnd().Length);
	}

	internal void ToggleQueuedDelivery(ChatQueuedMessage queued)
	{
		if (_disposed) return;
		var steer = !queued.Steer;
		if (!_chat.ChangeQueuedDelivery(queued, steer))
		{
			Notify(Strings.QueuedGone);
			return;
		}

		Notify(steer ? Strings.QueuedMovedToSteer : Strings.QueuedMovedToFollowUp);
		FocusComposer();
	}

	/// 「立即发送」：运行中置顶并改成加入当前回合；空闲时直接移出队列起一轮。
	internal void SendQueuedNow(ChatQueuedMessage queued)
	{
		if (_disposed) return;
		if (_chat.IsStreaming || Session.IsRunning)
		{
			if (!_chat.ChangeQueuedDelivery(queued, steer: true, promote: true))
			{
				Notify(Strings.QueuedGone);
				return;
			}

			Notify(Strings.QueuedPromoted);
			FocusComposer();
			return;
		}

		if (_sending) return;
		_sending = true;
		_turnStarted = Stopwatch.GetTimestamp();
		_pendingSend = SendQueuedNowAsync(queued);
		Notify(Strings.QueuedStarted);
		FocusComposer();
	}

	private async Task SendQueuedNowAsync(ChatQueuedMessage queued)
	{
		var started = false;
		try
		{
			started = await _chat.SendQueuedNowAsync(queued).ConfigureAwait(false);
		}
		finally
		{
			var error = _chat.Error;
			Dispatch(() =>
			{
				_sending = false;
				if (_disposed) return;
				if (!started)
				{
					Notify(Strings.QueuedGone);
				}
				else if (error is { Length: > 0 })
				{
					NotifyError(Strings.SendFailed(error));
				}

				Render();
			});
		}
	}

	/// 把图片插到附件列表最前面（与 PiDeck 的 `[...prompt.images, ...current]` 一致）。
	/// 仍走输入区的容量上限：撤回不是绕过 10 张 / 20 MiB 限制的入口。
	private void InsertAttachmentsFirst(IReadOnlyList<ImageContent> images)
	{
		if (images.Count == 0) return;
		InsertDraftAttachmentsFirst([.. images.Select(static image => ($"queue-retract:{Guid.NewGuid():N}", image))]);
	}

	internal void DiscardQueued(ChatQueuedMessage queued)
	{
		if (_disposed) return;
		if (!_chat.RetractQueued(queued)) Notify(Strings.QueuedGone);
	}

	/// 计划步骤卡：优先读会话的结构化步骤，widget 行只在没有会话状态时兜底
	/// （合成测试/旧回放）。首行摘要放卡头，执行态给进度条与结束入口，草案态给开始入口。
	private void RefreshPlanCard(IReadOnlyList<string>? lines)
	{
		var steps = Session.ActivePlanSteps;
		var executing = Session.PlanExecutionEnabled;
		if (steps.Count == 0)
		{
			if (lines is not { Count: > 1 })
			{
				_planRows.Clear();
				_planCard.Show(false);
				RefreshWidgetColumn();
				RefreshModeMarker();
				return;
			}

			steps = ParsePlanLines(lines);
			executing = false;
		}

		_planRows.Clear();
		_planActions.Clear();
		var completed = 0;
		for (var index = 0; index < steps.Count; index++)
		{
			if (steps[index].Completed)
			{
				completed++;
			}
		}

		_planCard.Meta = executing
			? Strings.PlanProgress(completed, steps.Count)
			: PlanSteps.Summary(steps, executing);
		if (executing)
		{
			_planRows.Children(new ProgressBar()
				.Minimum(0).Maximum(steps.Count)
				.Value(completed)
				.Height(3)
				.Margin(new Thickness(0, 0, 0, AppTheme.Space1)));
		}

		// 第一行未完成步骤是「当前步」：它决定这一轮做什么，给正文色；已完成的行退到最弱。
		var currentSeen = false;
		var interactive = executing && !IsStreaming;
		for (var index = 0; index < steps.Count; index++)
		{
			var step = steps[index];
			var current = !step.Completed && !currentSeen;
			if (!step.Completed) currentSeen = true;
			var text = new TextBlock()
				.Text($"{(step.Completed ? "☑" : "☐")} {step.Step}. {step.Text}")
				.FontSize(AppTheme.FontSizeCaption)
				.TextWrapping(TextWrapping.Wrap);
			if (current) text.PrimaryText();
			else if (step.Completed) text.FaintText();
			else text.MutedText();
			_planRows.Children(interactive ? PlanStepRow(step, text) : text);
		}

		// 草案与执行态都要有出口：一个开始，一个结束。
		if (executing)
		{
			_planActions.Children(PlanAction(Strings.PlanStopExecution, StopPlanExecution));
		}
		else if (Session.PlanModeEnabled)
		{
			_planActions.Children(PlanAction(Strings.PlanStartExecution, StartPlanExecutionFromDraft));
		}

		// 执行态的计划卡就是进度源：待办卡再列一份会给出两个「当前步」。
		if (_renderedPlan is not null)
		{
			_todoCard.Show(!executing);
		}

		_planCard.Show(true);
		RefreshWidgetColumn();
		RefreshModeMarker();
	}

	/// 旧回放只有 widget 行：还原成步骤，交给同一套渲染。新路径不解析文本。
	private static IReadOnlyList<PlanStep> ParsePlanLines(IReadOnlyList<string> lines)
	{
		var steps = new List<PlanStep>(lines.Count - 1);
		for (var index = 1; index < lines.Count; index++)
		{
			var line = lines[index];
			if (string.IsNullOrWhiteSpace(line)) continue;
			var completed = line.StartsWith('☑');
			var text = line.Length > 2 ? line[2..].TrimStart() : line;
			// 兜底行形如「1. First step」：把序号去掉，渲染时统一补 `Step.`。
			var space = text.IndexOf(' ');
			if (space > 0 && char.IsDigit(text[0]))
			{
				text = text[(space + 1)..];
			}

			steps.Add(new PlanStep(steps.Count + 1, text, completed));
		}

		return steps;
	}

	/// 执行态的步骤行可点：模型漏写 [DONE:n] 时，用户能自己补勾。
	/// 只在非流式可点，避免和回合结束时的自动勾选并发改同一份步骤表。
	private UIElement PlanStepRow(PlanStep step, TextBlock text) => new Button()
		.Ghost()
		.Content(text)
		.HorizontalAlignment(HorizontalAlignment.Stretch)
		.Padding(new Thickness(0, 1, 0, 1))
		.OnClick(() =>
		{
			if (!_disposed)
			{
				Session.SetPlanStepCompleted(step.Step, !step.Completed);
			}
		});

	private static Button PlanAction(string label, Action onClick) => new Button()
		.Ghost()
		.Content(new TextBlock().Text(label)
			.FontSize(AppTheme.FontSizeCaption)
			.MutedText())
		.HorizontalAlignment(HorizontalAlignment.Left)
		.Padding(new Thickness(AppTheme.Space2, 2, AppTheme.Space2, 2))
		.OnClick(onClick);

	private void StopPlanExecution()
	{
		if (_disposed || !Session.PlanExecutionEnabled)
		{
			return;
		}

		// 步骤留在草案态：结束的是自动推进，不是用户已经看过的计划。
		Session.StopPlanExecution(keepSteps: true);
	}

	private void StartPlanExecutionFromDraft()
	{
		if (_disposed || IsStreaming || !Session.PlanModeEnabled || Session.PlanExecutionEnabled)
		{
			return;
		}

		_ = StartPlanExecutionFromDraftAsync();
	}

	private async Task StartPlanExecutionFromDraftAsync()
	{
		try
		{
			await Session.StartPlanExecutionFromDraftAsync();
		}
		catch (OperationCanceledException)
		{
			// 用户中断：与发送路径一致，不当作错误。
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Start plan execution", ex);
			if (!_disposed)
			{
				NotifyError(ex.Message);
			}
		}
	}

	private void RefreshExtensionWidgets()
	{
		_extensionBody.Clear();
		if (_extensionWidgets.Count == 0)
		{
			_extensionCard.Show(false);
			RefreshWidgetColumn();
			return;
		}

		foreach (var (key, lines) in _extensionWidgets.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
		{
			var section = new StackPanel().Spacing(4);
			section.Children(new TextBlock()
				.Text(ExtensionKeyLabel(key))
				.FontFamily(AppTheme.MonoFont)
				.FontSize(AppTheme.FontSizeMicro)
				.SubtleText());
			foreach (var line in lines)
			{
				if (string.IsNullOrWhiteSpace(line)) continue;
				section.Children(new TextBlock()
					.Text(line)
					.FontSize(AppTheme.FontSizeCaption)
					.MutedText()
					.TextWrapping(TextWrapping.Wrap));
			}
			_extensionBody.Children(section);
		}

		_extensionCard.Meta = Strings.ExtensionWidgetsCount(_extensionWidgets.Count);
		_extensionCard.Show(true);
		RefreshWidgetColumn();
	}

	private static string ExtensionKeyLabel(string key)
	{
		foreach (var prefix in new[] { "pi-deck-", "piweft-", "pi-" })
		{
			if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			{
				return key[prefix.Length..].Replace('-', ' ').Replace('_', ' ');
			}
		}

		return key.Replace('-', ' ').Replace('_', ' ');
	}

	private void RefreshWidgetColumn()
	{
		// IsVisible 的同值写入也会触发失效：待办/计划/队列/扩展/子会话/目标六处都会调这里，先比较再写。
		_workbench.Refresh();
		var visible = _busyColumn.IsVisible || _workbench.IsShown;
		if (_widgetColumn.IsVisible != visible) _widgetColumn.IsVisible(visible);
	}

	/// 轨迹页的数据源：当前分支的会话条目（已落盘事实）+ 聊天投影里还没落盘的流式尾行。
	/// 不另开读取通道：会话文件与聊天投影同属这个标签，切换面板不需要等待 IO。
	internal TrajectorySource TrajectorySnapshot() => new(
		Session.Session.GetBranch(),
		_chat.Entries(),
		IsStreaming || Session.IsCompacting,
		_chat.ThinkingTimings,
		_chat.ThinkingTimingsRevision);

	private SessionStatisticsDisplay StatisticsDisplay()
	{
		var manager = Session.Session;
		var window = Session.Model.ContextWindow;
		if (_statisticsDisplay is null || !ReferenceEquals(_statisticsManager, manager) ||
			_statisticsRevision != manager.Revision || _statisticsWindow != window)
		{
			_statisticsRevision = manager.Revision;
			_statisticsDisplay = SessionStatisticsDisplay.Create(Session);
			_statisticsManager = manager;
			_statisticsWindow = window;
		}
		return _statisticsDisplay;
	}

	public void ShowStatistics() => _statisticsPanel.Show(_statisticsTrigger, StatisticsDisplay(), IsStreaming || Session.IsCompacting);

	public void SetAvailableModels(Func<IReadOnlyList<Model>> availableModels) => _modelPicker.SetSource(availableModels);

	/// 选择器的刷新按钮要真重读 models.json：宿主丢掉这个 cwd 的环境缓存后重建。
	public void SetModelSourceReload(Func<IReadOnlyList<Model>?> reload) => _modelPicker.SetReloadSource(reload);

	/// 休眠快照里的模型是旧环境实例；恢复前经这个解析器换成当前 registry 的同 id 模型，
	/// 否则设置里改过的 thinkingLevelMap 不会生效。
	internal Func<Model, Model>? ModelResolver { get; set; }

	/// 配置保存后宿主推来新的默认思考档：未被用户显式选过的会话按新默认重解析，
	/// 主输入框立即跟随设置变化，不用重开会话。
	internal void ApplyThinkingDefault(CodingAgentSettings settings)
	{
		if (_disposed)
		{
			return;
		}

		Session.SetThinkingLevel(ThinkingDefaults.Resolve(Session.Model, settings));
		RefreshPickers();
	}

	/// 模型目录重建后把会话的模型引用换到新 registry 的同 id 模型（带最新 thinkingLevelMap），
	/// 再按新档位表收敛思考强度。只有改了思考默认的配置才重解析默认档，
	/// 认证或目录刷新不能覆盖会话已有的档位。
	internal void SyncModelFromRegistry(ModelRegistry registry, CodingAgentSettings settings, bool followDefault)
	{
		if (_disposed)
		{
			return;
		}

		var current = Session.Model;
		if (registry.Get(current.Provider, current.Id) is { } fresh && !ReferenceEquals(fresh, current))
		{
			Session.SetModel(fresh);
		}

		if (followDefault)
		{
			ApplyThinkingDefault(settings);
		}
		else
		{
			Session.SetThinkingLevel(ThinkingLevelResolver.Clamp(Session.Model, Session.ThinkingLevel));
			RefreshPickers();
		}

		Render();
	}

	public void ShowStatisticsDetails()
	{
		ShowStatistics();
		_statisticsPanel.ShowDetails();
	}
	public void HideStatistics() => _statisticsPanel.Hide();
	public void ShowProviderUsage() => _usagePanel.Show(View);
	private void ConfigureProviderUsage()
	{
		// 马上要换成用量配置浮层：淡出只会让旧卡片在新浮层上方多留 120ms。
		_statisticsPanel.CloseInstantly();
		_usagePanel.Show(View);
		_returnToStatistics = true;
	}
	internal void HideTransientPanels()
	{
		_outline.HidePreview();
		_returnToStatistics = false;
		_imagePreview.Hide();
		_fileDiffPreview.Hide();
		// 页签内容摘下时框架可能已经收掉弹层；这里兑底立即收，不做淡出。
		_statisticsPanel.CloseInstantly();
		_modelPicker.Hide();
		// 切标签时弹层跟着走：淡出只会把旧菜单多留在窗口上，直接收。
		_composerAddMenu.CloseInstantly();
		_composerPicker.Hide();
		// 弹层是原生 Popup：切标签时淡出会把旧清单留在新会话上，直接收。
		_quickMessages.CloseInstantly();
		_securityMenu.CloseInstantly();
		_usagePanel.Hide();
	}

	/// <summary>当前会话是否可发起手动折叠：折叠启用、不在流式回合中。</summary>
	public bool CanFoldContext => Session.Fold is not null && !IsStreaming && !_disposed;

	/// <summary>把摘要块覆盖的原文恢复到请求视图，下一次请求重新带上这些消息。</summary>
	public void DecompressBlock(string blockId)
	{
		if (_disposed || IsStreaming || Session.IsCompacting || Session.Fold is not { } fold || string.IsNullOrWhiteSpace(blockId))
		{
			return;
		}

		FoldActions.DecompressOutcome outcome;
		try
		{
			lock (fold.SyncRoot)
			{
				var turn = fold.Snapshot();
				outcome = FoldActions.Decompress(turn.State, turn.Items, blockId, full: true, inline: true, toFile: null, cwd: Session.WorkingDirectory);
				if (outcome.State is { } state)
				{
					fold.Commit(state);
				}
			}
		}
		catch (Exception exception)
		{
			// 这是 UI 边界：折叠存储损坏或写盘失败只该给用户一条提示，不能把点击变成进程级异常。
			AppLog.Failure(AppLog.For<SessionTab>(), "Decompress fold block", exception);
			Notify(exception.Message);
			return;
		}

		if (!outcome.Ok)
		{
			Notify(outcome.Text);
			return;
		}

		// 统计快照按会话修订缓存；提交折叠状态后必须丢掉它，弹层才会显示新的块状态。
		_statisticsDisplay = null;
		ShowStatistics();
		Notify(Strings.StatisticsDecompressed(blockId));
	}

	/// <summary>恢复摘要块改写前的上一版摘要；覆盖的消息与 token 记账不变。</summary>
	public void RollbackBlock(string blockId)
	{
		if (_disposed || IsStreaming || Session.IsCompacting || Session.Fold is not { } fold || string.IsNullOrWhiteSpace(blockId))
		{
			return;
		}

		FoldActions.BlockOpOutcome outcome;
		try
		{
			lock (fold.SyncRoot)
			{
				var turn = fold.Snapshot();
				outcome = FoldActions.RevertRewrite(turn.State, blockId);
				if (outcome.State is { } state)
				{
					fold.Commit(state);
				}
			}
		}
		catch (Exception exception)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Roll back fold block", exception);
			Notify(exception.Message);
			return;
		}

		if (!outcome.Ok)
		{
			Notify(outcome.Text);
			return;
		}

		_statisticsDisplay = null;
		ShowStatistics();
		Notify(Strings.StatisticsRolledBack(blockId));
	}

	/// <summary>停用一个活动摘要块：摘要退出视图，覆盖消息仍隐藏且可恢复。</summary>
	public void RetireBlock(string blockId) => ToggleBlockVisibility(blockId, retire: true);

	/// <summary>把停用的摘要块恢复到请求视图。</summary>
	public void RestoreBlock(string blockId) => ToggleBlockVisibility(blockId, retire: false);

	private void ToggleBlockVisibility(string blockId, bool retire)
	{
		if (_disposed || IsStreaming || Session.IsCompacting || Session.Fold is not { } fold || string.IsNullOrWhiteSpace(blockId))
		{
			return;
		}

		FoldActions.BlockOpOutcome outcome;
		try
		{
			lock (fold.SyncRoot)
			{
				var turn = fold.Snapshot();
				outcome = retire ? FoldActions.Retire(turn.State, blockId) : FoldActions.Restore(turn.State, blockId);
				if (outcome.State is { } state)
				{
					fold.Commit(state);
				}
			}
		}
		catch (Exception exception)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), retire ? "Retire fold block" : "Restore fold block", exception);
			Notify(exception.Message);
			return;
		}

		if (!outcome.Ok)
		{
			Notify(outcome.Text);
			return;
		}

		_statisticsDisplay = null;
		ShowStatistics();
		Notify(retire ? Strings.StatisticsRetired(blockId) : Strings.StatisticsRestored(blockId));
	}

	/// <summary>把固定的折叠指令发给模型。摘要由模型写，桌面只负责发起。</summary>
	public void FoldContext()
	{
		if (!CanFoldContext) return;
		// 先看一次推荐区间：没有候选时发指令只会白跑一轮模型；有候选时把区间写进
		// 消息，模型不必再调一次 acp_status。快照只做一次区间扫描，通常不到一帧。
		FoldRecommendation? recommendation = null;
		var preflightFailed = false;
		try
		{
			recommendation = Session.Fold?.Snapshot().Recommendation;
		}
		catch (Exception exception)
		{
			preflightFailed = true;
			AppLog.Failure(AppLog.For<SessionTab>(), "Fold context preflight", exception);
		}

		var ranges = recommendation?.Compressible.Where(static range =>
			range.StartRef.Length > 0 && range.EndRef.Length > 0).ToArray() ?? [];
		if (!preflightFailed && ranges.Length == 0)
		{
			Notify(Strings.FoldNoCandidates);
			return;
		}

		var prompt = Strings.FoldContextPrompt;
		if (ranges.Length > 0)
		{
			const int promptRanges = 8;
			var listed = string.Join("、", ranges.Take(promptRanges).Select(static range =>
				$"{range.StartRef}–{range.EndRef}（{SessionStatisticsDisplay.Compact(range.Tokens)} tok）"));
			if (ranges.Length > promptRanges) listed += $"；另有 {ranges.Length - promptRanges} 段";
			prompt = Strings.FoldContextPromptWithRanges(listed);
		}

		_statisticsPanel.Hide();
		_ = SendAsync(prompt);
	}

	private async Task CompactAsync()
	{
		if (IsStreaming || Session.IsCompacting || _disposed) return;
		var cancellation = new CancellationTokenSource();
		_compactionAbort = cancellation;
		_sending = true;
		_turnStarted = Stopwatch.GetTimestamp();
		string? failure = null;
		Render();
		try
		{
			await Session.CompactAsync(cancellationToken: cancellation.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Compact context", ex);
			failure = ex.Message;
		}
		finally
		{
			Dispatch(() =>
			{
				_compactionAbort = null;
				cancellation.Dispose();
				_sending = false;
				if (_disposed) return;
				Render();
				if (failure is not null) NotifyError(Strings.SendFailed(failure));
			});
		}
	}

	private UIElement Row(ChatEntry entry)
	{
		// 等待占位行按身份认，不按 Role：它看上去是助手侧的第一行，但不是助手回复。
		if (entry.EntryId == PendingReplyEntryId) return new PendingReplyView(TurnElapsedMs);
		var row = entry.Role switch
		{
			ChatRole.User => Bubble(entry),
			ChatRole.Process => new ExecutionProcessView(entry, Row, _textFocus).View,
			ChatRole.Tool => new ToolMessageView(entry, _textFocus, PreviewImage, copy: null, tryCopy: CopyText,
				searchQuery: () => _filter).View,
			ChatRole.Error => Card(entry, Strings.RoleError),
			ChatRole.Notice => NoticeRow(entry),
			ChatRole.Report => ReportRow(entry),
			ChatRole.System => SystemRow(entry),
			_ => new AssistantMessageView(entry, copy: null, _textFocus, PreviewImage, OpenMessageLink, null, ShowFileDiff, BeginAssistantEdit, () => Session.WorkingDirectory, tryCopy: CopyText,
				searchQuery: () => _filter).View,
		};
		_textFocus.TrackTree(row);
		if (_filter.Length > 0) SearchHighlight.ApplyToTree(row, _filter);
		return row;
	}

	/// 继续生成的收据：一行图标 + 文案。它开一轮新请求，但用户没有写字，
	/// 所以不用用户气泡也不用错误卡。
	private static UIElement NoticeRow(ChatEntry entry) =>
		new Border()
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space1, AppTheme.Space3, AppTheme.Space1))
			.VerticalAlignment(VerticalAlignment.Center)
			.Child(new StackPanel()
				.Orientation(Orientation.Horizontal)
				.Spacing(AppTheme.Space2)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					AppIcons.Icon("play", AppStyles.RoleSubtle, 12),
					new TextBlock().Text(entry.Text).FontSize(AppTheme.FontSizeMicro).SubtleText()));

	/// 模式状态：目标结束、计划执行/完成。独立一行，不借过程组的「收到子代理回报」外壳。
	private UIElement SystemRow(ChatEntry entry)
	{
		var icon = entry.Label?.StartsWith("目标", StringComparison.Ordinal) == true ? "target" : "list-checks";
		var header = new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
			.Children(
				AppIcons.Icon(icon, AppStyles.RoleSubtle, 12),
				new TextBlock().Text(entry.Label ?? string.Empty)
					.FontSize(AppTheme.FontSizeMicro).MutedText());
		return new Border()
			.CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(0, 2, 0, 2))
			.MaxWidth(AppTheme.MessageMaxWidth)
			.Child(new StackPanel().Spacing(2).Children(
				header,
				new TextBlock().Text(entry.Text)
					.FontSize(AppTheme.FontSizeCaption)
					.MutedText()
					.TextWrapping(TextWrapping.Wrap)));
	}

	/// 注入的回报：过程组里的一步。默认一行（标题 + 首行预览），展开才读全文。
	/// 它是模型看到的 user 消息，但用户没写它，所以不进用户气泡，也没有「撤回输入框」。
	private UIElement ReportRow(ChatEntry entry)
	{
		var title = new TextBlock()
			.Text(entry.Label ?? Strings.ReportSubagentResult)
			.FontSize(AppTheme.FontSizeCaption)
			.PrimaryText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.VerticalAlignment(VerticalAlignment.Center);
		var preview = new TextBlock()
			.Text(InjectedContext.Preview(entry.Text, 80))
			.FontSize(AppTheme.FontSizeMicro)
			.MutedText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.TextWrapping(TextWrapping.NoWrap)
			.VerticalAlignment(VerticalAlignment.Center);
		var time = new TextBlock()
			.Text(entry.Timestamp > 0
				? DateTimeOffset.FromUnixTimeMilliseconds(entry.Timestamp).ToLocalTime().ToString("HH:mm")
				: string.Empty)
			.FontSize(AppTheme.FontSizeMicro)
			.FaintText()
			.VerticalAlignment(VerticalAlignment.Center);

		var header = new Grid()
			.Columns("Auto,Auto,*,Auto")
			.Spacing(6)
			.Children(
				AppIcons.Icon("git-branch", AppStyles.RoleInfo, 12).Column(0),
				title.Column(1),
				preview.Column(2).Margin(new Thickness(AppTheme.Space2, 0, 0, 0)),
				time.Column(3));

		var expander = new StickyExpander()
			.Header(header)
			.IsExpanded(false)
			.HoverTip(Strings.ReportExpandHint);
		expander.ExpandedChanged += expanded =>
		{
			if (!expanded || expander.Content is not null)
			{
				return;
			}

			expander.Content(ReportBody(entry));
			ConversationTimeline.InvalidateMeasureTree(expander);
		};

		return new Border()
			.CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(0, 2, 0, 2))
			.MaxWidth(AppTheme.MessageMaxWidth)
			.Child(expander);
	}

	/// 展开后的正文：与助手回复同一套 Markdown 接线，右上角给整段复制。
	private UIElement ReportBody(ChatEntry entry)
	{
		var markdown = MarkdownViews.Create(
			AppTheme.FontSizeChat,
			_textFocus,
			PreviewImage,
			OpenMessageLink).BodyText();
		markdown.SearchQuery = _filter;
		markdown.Source = entry.Text;

		var copy = CopyFeedback.Button(Strings.CopyReport, () => CopyText(entry.Text), size: 12);
		var bar = new DockPanel().LastChildFill().Children(copy.DockRight(),
			new TextBlock().Text(entry.Label ?? Strings.ReportSubagentResult)
				.FontSize(AppTheme.FontSizeMicro).SubtleText()
				.VerticalAlignment(VerticalAlignment.Center));

		// 回报正文直接在时间线里展开，不再套一层自己的滚动：外层已经在滚，嵌套滚轮会把鼠标困在里面。
		return new Border()
			.Padding(new Thickness(0, AppTheme.Space2, 0, 0))
			.Child(new StackPanel().Spacing(AppTheme.Space1).Children(bar, markdown));
	}

	/// 用户消息：右侧内嵌气泡，与助手回复（左侧正文）一眼分开；技能上下文收成 chip，
	/// 文件引用在正文里由投影层显示成行内 chip。正文保持可选中，时间与操作在气泡下方，图片缩略图在气泡上方。
	/// 外层 StackPanel 挂 actions（Tag 约定）。
	private UIElement Bubble(ChatEntry entry)
	{
		var (skills, text) = UserMessageText.Parse(entry.Text);
		var (collapsedText, collapsible) = UserMessageText.Collapse(text);
		var expanded = false;

		var bubble = new StackPanel().Spacing(AppTheme.Space2);
		if (skills.Count > 0)
		{
			var chips = new WrapPanel().Spacing(AppTheme.Space1).HorizontalAlignment(HorizontalAlignment.Left);
			foreach (var skill in skills) chips.Children(SkillChip(skill));
			bubble.Children(chips);
		}

		MultiLineTextBox? body = null;
		if (text.Length > 0)
		{
			body = MessageText.Create(collapsible ? collapsedText : text).BodyText();
			UserReferenceRichText.Attach(body, editable: false,
				onOpen: path => Shell.OpenMessageLink(path, Session.WorkingDirectory, message => NotifyError(message)),
				cwdProvider: () => Session.WorkingDirectory, skillLocation: SkillLocation, commandNames: ReferenceCommandNames);
			_textFocus.Track(body);
			bubble.Children(body);
		}

		if (body is not null && collapsible)
		{
			var expandLabel = new TextBlock().Text(Strings.MessageExpand)
				.FontSize(AppTheme.FontSizeMicro).MutedText();
			bubble.Children(new Button().Ghost()
				.Padding(new Thickness(AppTheme.Space1, 0, AppTheme.Space1, 0))
				.MinHeight(22)
				.HorizontalAlignment(HorizontalAlignment.Right)
				.Content(expandLabel)
				.OnClick(() =>
				{
					expanded = !expanded;
					MessageText.Update(body, expanded ? text : collapsedText);
					expandLabel.Text(expanded ? Strings.MessageCollapse : Strings.MessageExpand);
				}));
		}

		var card = new Border()
			.StyleName(AppStyles.UserMessage)
			.CornerRadius(AppTheme.RadiusMd)
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.MaxWidth(AppTheme.MessageMaxWidth)
			.HorizontalAlignment(HorizontalAlignment.Right)
			.Child(bubble);
		card.IsVisible(text.Length > 0 || skills.Count > 0);

		var actions = new StackPanel().Orientation(Orientation.Horizontal).Spacing(0);
		if (entry.Text.Length > 0)
		{
			var copyAction = CopyFeedback.Button(Strings.CopyUserMessage, () => CopyText(entry.Text), size: 14);
			actions.Tag = copyAction;
			actions.Children(copyAction);
		}
		if (entry.EntryId is { Length: > 0 } entryId)
		{
			if (entry.Text.Length > 0)
			{
				actions.Children(
					AppIcons.Button("pencil", Strings.EditAndResend,
						() => PrepareEdit(entryId, entry.Text, entry.Images), size: 14)
						.IsEnabled(!IsStreaming));
			}
			actions.Children(
				AppIcons.Button("git-branch", Strings.BranchHere, () => BranchAt(entryId), size: 14)
					.IsEnabled(!IsStreaming));
		}

		var time = Timestamp(entry);
		var footer = new StackPanel()
			.Orientation(Orientation.Horizontal)
			.Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center)
			.HorizontalAlignment(HorizontalAlignment.Right)
			.Margin(new Thickness(0, 0, AppTheme.Space1, 0))
			.Children(actions);
		if (time.Length > 0)
		{
			footer.Children(new TextBlock().Text(time).FontSize(AppTheme.FontSizeMicro)
				.FontFamily(AppTheme.MonoFont).SubtleText());
		}
		footer.IsVisible(time.Length > 0 || actions.Children.Count > 0);

		var images = new WrapPanel().Spacing(AppTheme.Space2).HorizontalAlignment(HorizontalAlignment.Right);
		foreach (var image in entry.Images)
		{
			images.Children(ChatImages.CreateThumbnail(image, PreviewImage));
		}
		images.IsVisible(entry.Images.Count > 0);

		var row = new StackPanel()
			.Spacing(AppTheme.Space1)
			.HorizontalAlignment(HorizontalAlignment.Right)
			.Children(images, card, footer);
		// 忙碌时由 Render 统一切换复制之外的动作；Tag 保持与旧布局一致。
		row.Tag = actions;
		return row;
	}

	private string? SkillLocation(string name)
	{
		foreach (var skill in Session.DiscoveredSkills)
		{
			if (string.Equals(skill.Name, name, StringComparison.Ordinal)) return skill.FilePath;
		}
		return null;
	}

	private static UIElement SkillChip(UserSkillChip skill)
	{
		return new Border()
			.BorderThickness(0)
			.CornerRadius(AppTheme.RadiusXs)
			.Padding(new Thickness(6, 2, 7, 2))
			.WithTheme((theme, border) => border.Background = AppTheme.For(theme).Thinking.WithAlpha(0x1f))
			.HoverTip(skill.Location.Length > 0 ? skill.Location : skill.Name)
			.Child(new StackPanel()
				.Orientation(Orientation.Horizontal)
				.Spacing(4)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					AppIcons.Icon("sparkles", AppStyles.RoleThinking, 12),
					new TextBlock().Text(skill.Name).FontSize(AppTheme.FontSizeMicro)
						.ThinkingText().VerticalAlignment(VerticalAlignment.Center)));
	}

	private static string Timestamp(ChatEntry entry) => entry.Timestamp > 0
		? DateTimeOffset.FromUnixTimeMilliseconds(entry.Timestamp).ToLocalTime().ToString("HH:mm")
		: string.Empty;

	/// 回到这条用户消息之前重开一条分支：会话文件会换成新文件（旧文件保留在历史里），
	/// 之后输入的内容都落在新分支上。
	private void BranchAt(string entryId)
	{
		if (IsStreaming)
		{
			return;
		}

		try
		{
			Session.ForkAt(entryId);
			RefreshPickers();
			Render();
			RefreshTitle();
			Forked?.Invoke(this);
			Toasts.Success(View, Strings.Branched(Session.Session.SessionFile ?? string.Empty));
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Fork session", ex);
			NotifyError(Strings.BranchFailed(ex.Message));
		}
	}

	internal static UIElement ImageView(ChatImage image, Action<ImageSource>? preview = null) => ChatImages.Create(image, preview);

	private void OpenMessageLink(string url) => Shell.OpenMessageLink(url, Session.WorkingDirectory, message => NotifyError(message));

	private void PreviewImage(ImageSource source) => _imagePreview.Show(View, source);

	/// 轮末文件 chip 的左键：打开本轮该文件的补丁浮层。
	private void ShowFileDiff(ChatFileChange file)
	{
		var fullPath = MessageLinkTarget.Resolve(file.Path, Session.WorkingDirectory)?.Target ?? file.Path;
		_fileDiffPreview.Show(
			View,
			new DiffPreviewContent(file.FileName, string.Empty, fullPath, file.Added, file.Removed, file.Patch),
			OpenChangedFile,
			AppendToComposer);
	}

	/// 工具参数里可能是相对路径；编辑器和提示里都用解析后的绝对路径。
	private void OpenChangedFile(string path)
	{
		if (!Shell.OpenInEditor(path)) NotifyError(Strings.OpenFailed(path));
	}

	private void PreviewAttachment(ImageContent image)
	{
		if (ChatImages.Source(ChatImage.From(image)) is not { } source)
		{
			NotifyError(Strings.BrokenImage);
			return;
		}

		PreviewImage(source);
	}

	/// 运行中发送键右侧的菜单（PiDeck 的 Split Send 下拉同款）：每项是「标题 + 生效时机」
	/// 两行。投递方式是发送前最难猜的部分，「— steer」这种尾缀说明不了它什么时候生效，
	/// 所以协议名与时机写在第二行。
	/// 运行中发送键：有草稿时默认排队到下一轮；Ctrl/Cmd+Enter 反向加入当前回合。
	/// 空草稿返回 false，交回 <see cref="Send"/> 走中断。
	private bool TryHandleBusySendKey(KeyEventArgs key)
	{
		if (!IsStreaming || !HasComposerContent) return false;
		if (ShortcutMap.MatchesSend(key))
		{
			key.Handled = true;
			QueueDraft(steer: false);
			return true;
		}

		if (key.Key == Key.Enter && key.PrimaryKey && !key.ShiftKey && !key.AltKey)
		{
			key.Handled = true;
			QueueDraft(steer: true);
			return true;
		}

		return false;
	}

	private void ShowSendMenu()
	{
		if (_disposed) return;
		if (!IsStreaming) return;

		HoverHints.Cancel(_sendMenuButton);
		_sendMenu.Show(
			_sendMenuButton,
			[
				new SendOptionsMenu.Item("arrow-up", Strings.SteerCurrentTurn, Strings.SteerCurrentTurnHint, () => QueueDraft(steer: true)),
				new SendOptionsMenu.Item("list-ordered", Strings.QueueNextTurn, Strings.QueueNextTurnHint, () => QueueDraft(steer: false)),
				// 中断是破坏性动作：图标转红，并用分隔线与两种投递方式分组。
				new SendOptionsMenu.Item("x", Strings.Abort, Strings.AbortHint, AbortRun, AppStyles.RoleError, SeparatorBefore: true),
			]);
	}

	internal void QueueDraft(bool steer)
	{
		if (_disposed || !IsStreaming) return;
		if (_loadingAttachments > 0)
		{
			Notify(Strings.AttachmentLoading);
			return;
		}
		var text = _composer.Text;
		if (string.IsNullOrWhiteSpace(text) && _attachments.Count == 0) return;
		if (_attachments.Count > 0 && !Session.Model.SupportsImages)
		{
			NotifyError(Strings.ImageModelRequired);
			return;
		}

		try
		{
			var images = _attachments.Select(static item => item.Content).ToArray();
			var outgoing = ComposerPrompt.Compose(text, Mode);
			var queued = steer ? _chat.Steer(outgoing, images) : _chat.FollowUp(outgoing, images);
			if (!queued) return;
			_composer.Text = string.Empty;
			_attachments.Clear();
			RefreshAttachments();
			Notify(steer ? Strings.SteerQueued : Strings.FollowUpQueued);
			FocusComposer();
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Queue running message", ex);
			NotifyError(Strings.SendFailed(ex.Message));
		}
	}

	private async ValueTask PasteFromClipboardAsync(CancellationToken cancellationToken)
	{
		if (_disposed) return;
		if (ClipboardImages.Service is { } service)
		{
			if (await service.HasFilesAsync().ConfigureAwait(true))
			{
				await PasteFilesAsync(service).ConfigureAwait(true);
				return;
			}
			if (await service.HasImageAsync().ConfigureAwait(true))
			{
				await PasteImageAsync(service).ConfigureAwait(true);
				return;
			}
		}

		if (await PasteTextFromClipboardAsync(cancellationToken).ConfigureAwait(true)) return;
		if (_disposed) return;
		UserReferenceRichText.NormalizeForEdit(_composer);
		await _composer.PasteAsync(cancellationToken);
	}

	private IClipboardService? ClipboardTextService() =>
		_composer.ClipboardService ??
		(Application.IsRunning ? Application.Current.PlatformServices.Clipboard : null);

	private void CutFromComposer()
	{
		if (_disposed) return;
		UserReferenceRichText.NormalizeForEdit(_composer);
		_composer.Cut();
	}

	private bool CanPasteFromClipboard()
	{
		if (_disposed || _composer.IsReadOnly) return false;
		// 菜单 CanExecute 在 UI 线程同步跑：先看各平台都能即时判断的文本，
		// X11 的图片/文件探测要等外部进程，只放在异步粘贴路径里。
		if (ClipboardTextService()?.HasText() == true) return true;
		return ClipboardImages.Service is { } service && (service.HasFiles() || service.HasImage());
	}

	/// 键盘粘贴入口：路径列表优先，位图次之，文本里超长的落盘成引用，其余交给文本框。
	/// 没有剪贴板服务时保留旧契约：不吞按键，由框架处理文本粘贴。
	private bool StartClipboardPaste()
	{
		if (_disposed || _composer.IsReadOnly) return false;
		if (ClipboardImages.Service is not { } service) return false;
		if (service.HasFiles())
		{
			_pendingPaste = PasteFilesAsync(service);
			return true;
		}
		if (service.HasImage())
		{
			_pendingPaste = PasteImageAsync(service);
			return true;
		}

		if (ClipboardTextService() is null) return false;
		// 同步探测没命中不代表没有内容：X11 的图片/文件探测不在按键线程等外部进程。
		_pendingPaste = PasteFromClipboardAsync(CancellationToken.None).AsTask();
		return true;
	}

	/// <summary>读取文本剪贴板并粘贴；没有可粘贴的文本时返回 false，供调用方退回框架粘贴或报图片失败。</summary>
	private async Task<bool> PasteTextFromClipboardAsync(CancellationToken cancellationToken = default)
	{
		var clipboard = ClipboardTextService();
		if (clipboard is null) return false;
		string? text;
		try
		{
			text = await clipboard.GetTextAsync(cancellationToken).ConfigureAwait(true);
		}
		catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
		{
			return false;
		}

		if (_disposed) return true;
		if (string.IsNullOrEmpty(text)) return false;
		UserReferenceRichText.NormalizeForEdit(_composer);
		if (text.Length >= ComposerPasteFiles.MaxInlineChars)
		{
			await PasteLongTextAsync(text).ConfigureAwait(true);
			return true;
		}

		await _composer.PasteAsync(cancellationToken).ConfigureAwait(true);
		return true;
	}

	private async Task PasteLongTextAsync(string text)
	{
		string? path = null;
		try
		{
			path = await Task.Run(() => ComposerPasteFiles.SaveText(text)).ConfigureAwait(true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Save pasted text", ex);
		}

		if (_disposed) return;
		if (path is null)
		{
			NotifyError(Strings.PastedFileFailed);
			return;
		}

		UserReferenceRichText.NormalizeForEdit(_composer);
		var current = _composer.Text;
		var start = Math.Clamp(_composer.SelectionStart, 0, current.Length);
		var length = Math.Clamp(_composer.SelectionLength, 0, current.Length - start);
		var insertion = ComposerDrop.Reference(path) + " ";
		SetComposerTextUndoable(current.Remove(start, length).Insert(start, insertion), start + insertion.Length);
		FocusComposer();
		Notify(Strings.PastedAsFile(Path.GetFileName(path)));
	}

	private async Task PasteFilesAsync(IClipboardImages service)
	{
		IReadOnlyList<string> paths;
		try
		{
			paths = await service.ReadFilesAsync().ConfigureAwait(true);
		}
		catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Paste clipboard files", ex);
			Dispatch(() => { if (!_disposed) NotifyError(Strings.ClipboardFileUnavailable); });
			return;
		}

		if (_disposed) return;
		var existing = paths.Where(static path => File.Exists(path) || Directory.Exists(path)).ToArray();
		if (existing.Length == 0)
		{
			NotifyError(Strings.ClipboardFileUnavailable);
			return;
		}

		await AddFilesAsync(existing).ConfigureAwait(true);
		FocusComposer();
	}

	internal Task PendingPaste => _pendingPaste;

	internal ImagePreview ImagePreview => _imagePreview;

	private async Task PasteImageAsync(IClipboardImages service)
	{
		IReadOnlyList<ClipboardAttachment> attachments = [];
		try
		{
			attachments = await service.ReadAsync().ConfigureAwait(true);
		}
		catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
		{
			AppLog.Failure(AppLog.For<SessionTab>(), "Paste clipboard image", ex);
		}

		if (_disposed) return;
		if (attachments.Count > 0)
		{
			foreach (var attachment in attachments)
			{
				AddImage(attachment.Path ?? attachment.Name, attachment.Content);
			}
			FocusComposer();
			return;
		}

		// 声明了图片却没有可用数据：退回文本粘贴，别把 Ctrl+V 吞掉。
		if (await PasteTextFromClipboardAsync().ConfigureAwait(true)) return;
		if (_disposed) return;
		NotifyError(Strings.ClipboardImageUnavailable);
	}

	private UIElement Card(ChatEntry entry, string label)
	{
		var text = MessageText.Create(entry.Text, fontSize: AppTheme.FontSizeCaption)
			.WithTheme((theme, element) => element.Foreground = AppTheme.For(theme).Error);
		text.Tag = null;
		_textFocus.Track(text);
		var content = new StackPanel()
			.Spacing(4)
			.Children(Header(string.Empty, entry, label), text);

		// 最终失败保留自动重试的次数与原因：默认收起，不占时间线高度。
		if (entry.RetryAttempts > 0 && entry.RetryErrors is { Count: > 0 } retryErrors)
		{
			var reasons = new StackPanel().Spacing(2);
			foreach (var reason in retryErrors)
			{
				reasons.Children(new TextBlock().Text(reason)
					.FontSize(AppTheme.FontSizeMicro).MutedText().TextWrapping(TextWrapping.Wrap));
			}

			content.Children(new Expander()
				.Header(new TextBlock().Text(Strings.RetryAttempts(entry.RetryAttempts))
					.FontSize(AppTheme.FontSizeCaption).MutedText())
				.IsExpanded(false)
				.Content(reasons));
		}

		// 错误同样走「纬线」形态：左缘红线 + 内嵌底，不再包整圈边框。
		var thread = new Border()
			.Width(AppTheme.ThreadWidth)
			.CornerRadius(AppTheme.RadiusXs)
			.VerticalAlignment(VerticalAlignment.Stretch)
			.WithTheme((theme, element) => element.Background = AppTheme.For(theme).Error);

		return new DockPanel().LastChildFill()
			.Children(thread.DockLeft(), new Border()
				.WithTheme((theme, element) => element.Background = AppTheme.For(theme).CardBackgroundAlt)
				.CornerRadius(AppTheme.RadiusSm)
				.Padding(new Thickness(AppTheme.Space3))
				.Margin(new Thickness(AppTheme.Space2, 0, 0, 0))
				.MaxWidth(AppTheme.MessageMaxWidth)
				.Child(content));
	}

	private static UIElement Header(string prefix, ChatEntry entry, string label)
	{
		var name = prefix.Length > 0 ? $"{prefix}{label}" : label;
		var time = entry.Timestamp > 0
			? DateTimeOffset.FromUnixTimeMilliseconds(entry.Timestamp).ToLocalTime().ToString("HH:mm")
			: string.Empty;

		// 角色铭牌：等宽小字，工坊铭牌而非标题。
		return new TextBlock()
			.Text(time.Length > 0 ? $"{name}  ·  {time}" : name)
			.FontSize(AppTheme.FontSizeMicro)
			.FontFamily(AppTheme.MonoFont)
			.SubtleText();
	}

	private static int RetrySecondsRemaining(long retryAtUnixMs)
	{
		if (retryAtUnixMs <= 0) return 0;
		var remaining = retryAtUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		return remaining <= 0 ? 0 : (int)Math.Ceiling(remaining / 1000.0);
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
