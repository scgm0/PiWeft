using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Markdown;

namespace PiWeft.Desktop;

internal sealed class AssistantMessageView : IDisposable
{
	private readonly TextBlock _header = new();
	private readonly DockPanel _headerRow;
	private readonly TextBlock _thinkingHeader = new();
	private readonly TextBlock _thinkingPreview = new();
	// 思考中的秒表：只在本段思考进行时显示；结束后由标题的「思考了 X」接手，不重复报数。
	private readonly LiveDurationText _thinkingTimer = new(0);
	// 跑马灯容器：流式期把最新一行的行尾贴到右边缘，定稿后回到行首 + 省略号。
	private readonly MarqueeLine _previewLine;
	// 逐字推进：思考与正文各一把打字机，共用一条帧泵。网络一次推一整块，画面每帧只多露几个字，
	// 跑马灯与流式正文才有流动感，不会整块跳出来。
	private readonly Typewriter _thinkingType = new();
	private readonly Typewriter _bodyType = new();
	private readonly StreamPump _pump;
	private readonly Image _thinkingIcon;
	// 思考与正文各持有一个增量 Markdown 视图：流式期间只更新尾块，定稿只切状态。
	private MarkdownView? _thinkingMarkdown;
	private MarkdownView? _bodyMarkdown;
	// 每个视图记住「已经写到可见前缀的第几个字」：下一帧只追加新露出的那几个字，不整串拷贝。
	private readonly MarkdownFeed _thinkingFeed = new();
	private readonly MarkdownFeed _bodyFeed = new();
	private readonly Expander _thinking;
	private readonly Border _body = new();
	private readonly StackPanel _content;
	// 轮末 chip 按需创建：大多数助手行没有文件改动，没必要每行都搭一排按钮。
	private ChangedFilesView? _changedFiles;
	private readonly Func<ChatFileChange, string> _fileHint;
	private readonly Action<ChatFileChange>? _openDiff;
	private readonly Button _copy;
	private readonly Button? _edit;
	private readonly TextFocusScrollGuard _focus;
	private readonly Action<string> _openLink;
	private readonly Action<ImageSource>? _previewImage;
	private readonly Func<string>? _searchQuery;
	private ChatEntry? _entry;
	// 展开中的思考是否正在跟随内容增长：只在流式思考期间保持，避免结束后把阅读位置拉走。
	private bool _followingThinking;

	public AssistantMessageView(ChatEntry entry, Action<string>? copy, TextFocusScrollGuard focus, Action<ImageSource>? preview = null,
		Action<string>? openLink = null, string? cwd = null, Action<ChatFileChange>? openDiff = null,
		Action<ChatEntry>? edit = null, Func<string>? cwdProvider = null, Func<string, bool>? tryCopy = null,
		Func<string>? searchQuery = null)
	{
		_focus = focus;
		_searchQuery = searchQuery;
		_openLink = openLink ?? (url => Shell.OpenMessageLink(url, Environment.CurrentDirectory));
		_previewImage = preview;
		_fileHint = cwdProvider is not null
			? file => MessageLinkTarget.Resolve(file.Path, cwdProvider())?.Target ?? file.Path
			: cwd is { Length: > 0 }
				? file => MessageLinkTarget.Resolve(file.Path, cwd)?.Target ?? file.Path
				: static file => file.Path;
		_openDiff = openDiff;
		_header.FontSize(AppTheme.FontSizeMicro).FontFamily(AppTheme.MonoFont).SubtleText();
		_thinkingHeader.ProcessRowText().FontWeight(FontWeight.Medium)
			.WithTheme((theme, text) => text.Foreground = AppTheme.For(theme).Thinking);
		_thinkingTimer.ProcessDetailText().FontFamily(AppTheme.MonoFont).SubtleText()
			.TextAlignment(TextAlignment.Right).MinWidth(44).IsVisible(false)
			.VerticalAlignment(VerticalAlignment.Center);
		_thinkingPreview.ProcessDetailText().FontFamily(AppTheme.MonoFont).SubtleText()
			.TextTrimming(TextTrimming.CharacterEllipsis).VerticalAlignment(VerticalAlignment.Center);
		_previewLine = new MarqueeLine(_thinkingPreview).VerticalAlignment(VerticalAlignment.Center);

		_thinkingIcon = AppIcons.Icon("sparkles", AppStyles.RoleThinking, 12);
		// Expander 自带折叠箭头，不在标题内再画一个。
		var thinkingTitle = new Grid().Columns("Auto,Auto,Auto,*").HorizontalAlignment(HorizontalAlignment.Stretch)
			.Children(
				_thinkingIcon.Column(0),
				_thinkingHeader.Column(1).Margin(new Thickness(5, 0, 0, 0)),
				_thinkingTimer.Column(2).Margin(new Thickness(6, 0, 0, 0)),
				_previewLine.Column(3).Margin(new Thickness(6, 0, 0, 0)));
		// 组体内吸顶用（未挂组体视口时行为与普通 Expander 相同）。
		_thinking = new StickyExpander()
			.Header(thinkingTitle)
			.IsExpanded(false);
		_thinking.ExpandedChanged += expanded =>
		{
			if (expanded)
			{
				_previewLine.IsVisible = false;
				EnsureThinkingBody();
				// 用户展开：记住这次阅读意图。若思考正在流式输出就立即贴住末尾；
				// 尚未开始时由后续 Update 在首个 thinking delta 到来后接管。
				// 从回收缓存恢复状态时不算一次用户展开，不重新贴底。
				if (!_focus.SuppressGrowthFollow)
				{
					_followingThinking = true;
					if (_entry?.IsThinking == true) _focus.FollowGrowth(_thinking);
				}
				return;
			}

			_followingThinking = false;
			_focus.StopGrowth(_thinking);
			// 展开期间 RefreshPreview 不跑；收起时补算，否则预览可能停在展开前的空值，
			// 折叠后只剩一条没有内容的「思考了 X」。
			if (_entry is { } entry) RefreshPreview(entry);
			_previewLine.IsVisible = _previewText.Length > 0;
		};

		// 思考行内部由组体/跟随增长处理；不要用外层锚点把会话滚动位置带走。
		_focus.TrackFold(_thinking, preserveAnchor: false);
		_copy = tryCopy is not null
			? CopyFeedback.Button(Strings.CopyMessage, () => tryCopy(_entry?.Text ?? string.Empty), size: 14)
			: AppIcons.Button("copy", Strings.CopyMessage, () => copy!(_entry?.Text ?? string.Empty), size: 14);
		// 流式行先建好按钮、保持隐藏：定稿时 EntryId 会从 live- 换成真实 id，
		// 行内复用 Update 不重建视图，按钮必须已经挂在头部。
		_edit = edit is not null
			? AppIcons.Button("pencil", Strings.EditAssistantMessage, () =>
			{
				if (_entry is { } current) edit(current);
			}, size: 14)
			: null;
		_headerRow = new DockPanel().LastChildFill();
		if (_edit is not null)
		{
			_headerRow.Children(_edit.DockRight());
		}

		_headerRow.Children(_copy.DockRight(), _header);
		_content = new StackPanel().Spacing(AppTheme.Space2).Children(
			_headerRow,
			_thinking,
			_body);

		foreach (var image in entry.Images)
		{
			_content.Children(SessionTab.ImageView(image, preview));
		}

		// 供应商侧提示：丢弃的思考块与明显的缓存未命中，各占一行小字。
		if (entry.DiagnosticNotice is { Length: > 0 } diagnosticNotice)
		{
			_content.Children(NoticeLine(diagnosticNotice));
		}

		if (entry.CacheMissNotice is { Length: > 0 } cacheMissNotice)
		{
			_content.Children(NoticeLine(cacheMissNotice));
		}

		View = new Border()
			.Padding(entry.Compact ? new Thickness(0, 0, 0, 0) : new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.MaxWidth(AppTheme.MessageMaxWidth)
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.Child(_content);
		View.Tag = this;
		// 帧泵挂在本行的根元素上：它按可见性自己止损，宿主不需要记得为「收起/滚出视口」停帧。
		_pump = new StreamPump(View, PumpFrames);
		Update(entry);
	}

	public Border View { get; }

	private static UIElement NoticeLine(string text) =>
		new StackPanel()
			.Orientation(Orientation.Horizontal)
			.Spacing(AppTheme.Space2)
			.Children(
				AppIcons.Icon("triangle-alert", AppStyles.RoleInfo, 12),
				new TextBlock()
					.Text(text)
					.ProcessDetailText()
					.WithTheme((theme, block) => block.Foreground = AppTheme.For(theme).Info));

	private sealed class MarkdownFeed
	{
		internal MarkdownView? View;
		internal StreamText Source;
		internal bool HasSource;
		internal int Shown;

		internal void Clear()
		{
			View = null;
			Source = default;
			HasSource = false;
			Shown = 0;
		}
	}

	public void Dispose()
	{
		_pump.Dispose();
		if (_bodyMarkdown is not null)
		{
			UiLifetime.Release(_bodyMarkdown);
			_bodyMarkdown = null;
		}
		if (_thinkingMarkdown is not null)
		{
			UiLifetime.Release(_thinkingMarkdown);
			_thinkingMarkdown = null;
		}
		_bodyFeed.Clear();
		_thinkingFeed.Clear();
	}

	public void Update(ChatEntry entry)
	{
		_entry = entry;
		// 头部文本的输入只有这几项：流式期每帧都重新格式化并转换时区，是纯粹的字符串垃圾。
		var headerKey = (entry.Timestamp, entry.IsStreaming, entry.DurationMs, entry.ModelLabel);
		if (headerKey != _headerKey)
		{
			_headerKey = headerKey;
			var time = entry.Timestamp > 0
				? DateTimeOffset.FromUnixTimeMilliseconds(entry.Timestamp).ToLocalTime().ToString("HH:mm")
				: string.Empty;
			var role = entry.IsStreaming ? Strings.RoleAssistantStreaming : Strings.RoleAssistant;
			var timing = !entry.IsStreaming && entry.DurationMs is { } duration
				? $"  ·  {Strings.ResponseDuration(duration)}"
				: string.Empty;
			var model = entry.ModelLabel is { Length: > 0 } label ? $"  ·  {label}" : string.Empty;
			_header.Text(time.Length > 0 ? $"{role}  ·  {time}{model}{timing}" : $"{role}{model}{timing}");
		}
		_headerRow.IsVisible(!entry.Compact);
		_thinking.IsVisible(entry.ThinkingLength > 0 || entry.IsThinking);
		_thinkingIcon.IsVisible(!entry.Compact);
		var thinkingLabel = entry.IsThinking ? Strings.ThinkingActive
			: entry.ThinkingDurationMs is { } measured ? Strings.ThinkingDuration(measured)
			: entry.Compact && entry.DurationMs is { } thinkingMs ? Strings.ThinkingDuration(thinkingMs)
			: Strings.ThinkingComplete;
		if (!string.Equals(thinkingLabel, _thinkingLabel, StringComparison.Ordinal))
		{
			_thinkingLabel = thinkingLabel;
			_thinkingHeader.Text(thinkingLabel);
		}
		// 思考进行中才跑秒表；结束时刻一到，标题已经改成固定的「思考了 X」。
		if (entry.IsThinking && entry.ThinkingStartedAt is { } thinkingStartedAt)
		{
			_thinkingTimer.IsVisible(true);
			_thinkingTimer.SetSpan(thinkingStartedAt, null);
		}
		else
		{
			_thinkingTimer.IsVisible(false);
			// 显式收口跨度：LiveDurationText 不可见时只跳不写、不再停表（见其类注释），
			// 不收口的话这条历史消息会每 100ms 空跳一次，直到行被释放。
			_thinkingTimer.SetSpan(0, null);
		}

		// 打字机与预览缓存属于这一条消息：行视图会被回收给另一条，身份一变就整体重来。
		// 比 id + 时间戳，不比引用：同一条消息的每个流式帧都是新的 record。
		var identity = (entry.EntryId, entry.Timestamp);
		if (identity != _streamIdentity)
		{
			_streamIdentity = identity;
			_previewSettled = false;
			_thinkingType.Reset();
			_bodyType.Reset();
		}
		// 逐字只对正在流的那一段生效；已定稿的行与打开的旧会话直接全量显示。
		// 几百 KB 的历史思考从头打一遍没法看。
		var paced = PacedStream && !DesktopMotion.ReducedMotion;
		_thinkingType.Set(entry.ThinkingSource, paced && entry.IsThinking);
		_bodyType.Set(entry.BodyText, paced && entry.IsStreaming);
		// 数据帧自己也推一格：没有帧泵（自检/单测）时这就是唯一的推进通道。
		_thinkingType.Advance();
		_bodyType.Advance();

		RefreshPreview(entry);
		_previewLine.IsVisible(!_thinking.IsExpanded && _previewText.Length > 0);
		if (_thinking.IsExpanded)
		{
			EnsureThinkingBody(entry);
			// 已经由用户展开并进入跟随的思考继续贴住末尾；恢复出来的展开状态不自动开始跟随。
			if (entry.IsThinking)
			{
				// 续跟：读者自己上滚后就地停止，不能每帧把会话锁回末尾。
				if (_followingThinking) _focus.FollowGrowth(_thinking, byReader: false);
			}
			else if (_followingThinking)
			{
				// 思考结束只停思考自身的跟底，不关已置底的组体自动跟随：
				// 组体滚动条还在底部时，后续工具步骤要继续贴底；用户上滚时 SmoothScroll 会自己退出。
				_followingThinking = false;
			}
		}
		else
		{
			_followingThinking = false;
		}
		var showChanges = !entry.IsStreaming && !entry.Compact && entry.ChangedFiles.Count > 0;
		if (showChanges)
		{
			if (_changedFiles is null)
			{
				_changedFiles = new ChangedFilesView();
				// 固定前缀是「头部、思考、正文」：chip 行插在正文之后、图片之前。
				_content.Insert(3, _changedFiles.View);
			}

			_changedFiles.Update(entry.ChangedFiles, _fileHint, _openDiff);
		}

		if (_changedFiles is not null) _changedFiles.IsVisible = showChanges;
		RefreshBodyText(entry);
		SyncPump();
	}

	/// 折叠预览：流式中跟着「已经露出的最新一行」跑（尾随 = 跑马灯），定稿后回到首行 + 省略号。
	/// 展开时不算：正文已经整块在屏幕上，再算一遍单行是白烧。
	private void RefreshPreview(ChatEntry entry)
	{
		if (_thinking.IsExpanded) return;
		if (entry.IsThinking)
		{
			// 思考还在写：首行随时会被新的一行顶掉，每帧跟着最新一行走。
			_previewSettled = false;
			SetPreview(ThinkingPreview.LatestLineSpan(entry.ThinkingSource, _thinkingType.Shown), followTail: true);
		}
		else if (!_previewSettled)
		{
			var preview = ThinkingPreview.FirstLine(entry.ThinkingSource, out var settled);
			_previewSettled = settled;
			SetPreview(preview, followTail: false);
		}
	}

	/// 回答正文：打字机露出多少就喂多少，视图里已有的部分只追加新露出的那几个字。
	/// 只有思考、还没有可见正文时不预建空的 Markdown 视图（过程组里每行都建一个是白烧布局）。
	private void RefreshBodyText(ChatEntry entry)
	{
		var shown = _bodyType.Shown;
		_body.IsVisible(shown > 0);
		_copy.IsVisible(!entry.Compact && !entry.IsStreaming && entry.TextLength > 0);
		var entryId = entry.EntryId;
		_edit?.IsVisible(!entry.Compact && !entry.IsStreaming && entry.TextLength > 0 &&
			entryId is { Length: > 0 } && !entryId.StartsWith("live-", StringComparison.Ordinal));
		if (shown > 0)
		{
			var view = EnsureBodyMarkdown();
			if (!ReferenceEquals(_body.Child, view))
			{
				var previous = _body.Child;
				_body.Child(view);
				if (previous is not null) UiLifetime.Release(previous);
			}
			view.IsStreaming = entry.IsStreaming;
			FeedMarkdown(view, _bodyFeed, entry.BodyText, shown, entry.IsStreaming, "markdown.stream", "markdown.finalize");
			return;
		}
		var detached = _body.Child;
		if (detached is null) return;
		_body.Child(null);
		UiLifetime.Release(detached);
		if (ReferenceEquals(detached, _bodyMarkdown)) _bodyMarkdown = null;
		_bodyFeed.Clear();
	}

	/// 逐字推进能不能摊平：只有挂在窗口上的行才有渲染脉冲可跟。没窗口（自检/无头布局测试）
	/// 或这一行还没接进树（时间线先建视图再挂父级）时直接全露出，既省掉一次假动画，
	/// 也让无窗口路径的结果与真实首屏一致：已经写好的内容不重打一遍。
	private bool PacedStream => PaceStreamForTest || (Application.IsRunning && View.FindVisualRoot() is Window);

	internal bool PaceStreamForTest { get; set; }

	internal void PumpStreamFrameForTest() => PumpFrames();

	/// 帧泵的每一拍：推进两把打字机，只把新露出的那几个字交给对应消费端。
	/// 消费端都有「可见前缀没变就不写」的短路，所以没打到字的那些帧不会带来任何布局工作。
	private void PumpFrames()
	{
		var entry = _entry;
		if (entry is null)
		{
			_pump.Stop();
			return;
		}

		// 逐字推进就是一次重绘请求：没有它，帧档只能看到隔帧的空闲。
		Diagnostics.NoteFrameRequest();
		if (_thinkingType.Advance())
		{
			// 与 Update 走同一对消费端：展开着就长正文，收起着就长跑马灯预览。
			if (_thinking.IsExpanded) EnsureThinkingBody(entry);
			else RefreshPreview(entry);
		}
		if (_bodyType.Advance()) RefreshBodyText(entry);
		SyncPump();
	}

	/// 还有没打出的字就继续吃帧，打完立刻停泵：持续渲染会整窗心跳，
	/// 下一块 delta 到达时 Update 会再把泵开起来。
	private void SyncPump()
	{
		if (_thinkingType.CaughtUp && _bodyType.CaughtUp) _pump.Stop();
		else _pump.Start();
	}

	/// 写预览行：文本没变就不碰 TextBlock（Text 是 AffectsLayout，赋值会把整行重新测量），
	/// 但排布模式每帧都要对一下，流式结束那一帧正是从尾随切回首行的时机。
	private void SetPreview(ReadOnlySpan<char> text, bool followTail)
	{
		if (!text.SequenceEqual(_previewText))
		{
			_previewText = text.ToString();
			_thinkingPreview.Text = _previewText;
		}
		_previewLine.FollowTail = followTail;
	}

	private (long Timestamp, bool Streaming, double? Duration, string? Model) _headerKey;
	private string? _thinkingLabel;
	private string _previewText = string.Empty;
	private bool _previewSettled;
	// 流式推进与预览缓存属于哪一条消息：行视图会被回收，身份一变就要重来。
	private (string? Id, long Timestamp) _streamIdentity;

	/// 展开的思考：同一个增量 Markdown 视图从流式第一帧用到定稿，不再做纯文本→Markdown 的替换。
	/// 视图里只写打字机已经露出的那段，所以「展开着看流式」也是逐字在长。
	private void EnsureThinkingBody(ChatEntry? entry = null)
	{
		var current = entry ?? _entry;
		if (current is null) return;
		var thinking = current.ThinkingSource;
		// 打字机没跟着这条文本走（视图刚建、或行被回收给别的消息）时按全文显示，不能显示半句。
		var shown = _thinkingType.Target.SameAs(thinking) ? Math.Min(_thinkingType.Shown, thinking.Length) : thinking.Length;
		if (shown == 0)
		{
			if (_thinkingMarkdown is not null) _thinkingMarkdown.Source = string.Empty;
			_thinkingFeed.Clear();
			return;
		}
		_thinkingMarkdown ??= CreateMarkdownView(AppTheme.FontSizeChatDetail, muted: true).ProcessDetailText();
		SetThinkingContent(_thinkingMarkdown);
		_thinkingMarkdown.IsStreaming = current.IsThinking;
		FeedMarkdown(
			_thinkingMarkdown, _thinkingFeed, thinking, shown, current.IsThinking,
			"markdown.thinking.stream", "markdown.thinking.finalize");
	}

	/// 把打字机的可见前缀喂给 Markdown 视图：视图里已经有 text[..feed.Shown]、且新文本仍是上一次的继续时，
	/// 只 Append 新露出的那几个字：增量小，解析由控件按尾块增量完成，宿主不整串比较、不整串拷贝。
	/// 文本被改写（编辑重发、换行绑定、收缩）、视图换了或已经定稿时退回整篇赋值；
	/// 可见前缀一个字都没多（只是尾部又长了一点）时什么都不做。
	private void FeedMarkdown(
		MarkdownView view,
		MarkdownFeed feed,
		in StreamText text,
		int shown,
		bool streaming,
		string streamEvent,
		string finalizeEvent)
	{
		shown = Math.Min(shown, text.Length);
		// 可见前缀仍然成立 = 权威文本还是上一次的继续。流式来源按「同回合 + 长度不减」判定，
		// 不需要整串比较；普通字符串仍按引用/前缀比较（同一行的记录会在帧间复用它）。
		var continues = ReferenceEquals(view, feed.View) && feed.HasSource && text.Continues(feed.Source);
		if (continues)
		{
			if (shown == feed.Shown)
			{
				// 可见部分一个字都没多：这一帧没有要写的东西（定稿后的重复状态帧同理）。
				feed.Source = text;
				view.IsStreaming = streaming;
				return;
			}
			if (streaming && shown > feed.Shown)
			{
				var watch = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
				// 只切新露出的那几个字：流式正文不整篇复制。
				view.Append(text.Slice(feed.Shown, shown - feed.Shown));
				if (watch is not null)
				{
					Diagnostics.Slow(streamEvent, watch, 4,
						static state => $"delta={state.Delta} chars={state.Chars}",
						(Delta: shown - feed.Shown, Chars: shown));
				}
				feed.Source = text;
				feed.Shown = shown;
				return;
			}
		}
		var full = Diagnostics.Enabled ? Stopwatch.StartNew() : null;
		// 整篇赋值只发生在视图新建/文本被改写/定稿：此时才物化可见前缀。
		view.Source = shown >= text.Length ? text.Materialize() : text.Slice(0, shown);
		if (full is not null)
		{
			Diagnostics.Record(streaming ? streamEvent : finalizeEvent, full, $"chars={shown}");
		}
		feed.View = view;
		feed.Source = text;
		feed.HasSource = true;
		feed.Shown = shown;
	}

	private void SetThinkingContent(UIElement content)
	{
		if (_thinking.Content is Border { Child: var current } && ReferenceEquals(current, content)) return;
		_thinking.Content(new Border()
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, 0, AppTheme.Space2))
			.Child(content));
	}

	internal static MultiLineTextBox CreateCodeText(string code, string? language, TextFocusScrollGuard focus)
	{
		var text = MessageText.Create(code, mono: true, wrap: false, fontSize: AppTheme.FontSizeCaption);
		ConfigureCodeText(text, language, focus, muted: false);
		return text;
	}

	internal static void ConfigureCodeText(MultiLineTextBox text, string? language, TextFocusScrollGuard focus, bool muted)
	{
		focus.Track(text);
		// MarkdownCodeBlockView 直接 new MultiLineTextBox，不经过 MessageText.Create；
		// 这里补上 Linux PRIMARY selection（选中即复制，中键粘贴到输入框）。
		text.PrimarySelection(smoothScroll: false);
		// 代码块的横向视口在 Markdown 建块时才出现（MarkdownView 建树早于它）：
		// 这里补装同一个平滑滚动控制器，触控板横向滑动才不会落进 ScrollViewer 的即时跳变。
		for (var parent = text.Parent; parent is not null; parent = parent.Parent)
		{
			if (parent is not ScrollViewer viewport) continue;
			viewport.SmoothScrolling();
			break;
		}
		text.Tag = muted ? AppStyles.RoleMuted : AppStyles.RolePrimary;
		// 文档交给分类器：长行被切片后按整行重新分类，不再逐段丢上下文。
		text.Extensions.Classifiers.Add(new KeywordClassifier(language, text.Document));
		// 换肤后重建视图并重新排布，避免代码块只剩背景（见 AppStyles.RefreshTextView）。
		text.WithTheme((theme, view) => AppStyles.RefreshTextView(view));
	}

	private MarkdownView EnsureBodyMarkdown() => _bodyMarkdown ??= CreateMarkdownView(AppTheme.FontSizeChat).BodyText();

	/// 全部消息视图共享同一份 Options 与 Theme 实例：两者都进高度缓存的 MeasureKey，而 record
	/// 对 HashSet 与委托字段按实例比较，每视图新建一份会让跨实例缓存不命中。
	internal static readonly MarkdownOptions SharedMarkdownOptions = new()
	{
		// 本地 file 链接由 MessageLinkTarget/Shell 再校验存在与行号；图片单独收紧，
		// 不让模型输出的 ![x](file:///...) 触发本地文件读取。
		LinkSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "http", "https", "file" },
		ImageSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "http", "https" },
	};

	internal static readonly MarkdownTheme SharedMarkdownTheme = new()
	{
		CodeFontFamily = AppTheme.MonoFont,
		CodeFontSize = AppTheme.FontSizeCaption,
		CodeCopyLabel = Strings.TerminalCopy,
		CodeCopyTooltip = Strings.CopyCodeTooltip,
		// 图标一律走 Lucide 内嵌 SVG（tools/fetch-lucide-icons.sh 取的那一套），
		// 控件库自己不画图标；复制成功换成对勾，1.1 秒后退回复制图标。
		CodeCopyIcon = size => AppIcons.Icon("copy", AppStyles.RoleSubtle, size),
		CodeCopiedIcon = size => AppIcons.Icon("check", AppStyles.RoleSuccess, size),
		// 悬浮提示统一走应用的延迟悬浮层（350 ms），与其它提示同一套延迟与样式；
		// 库里缺省的内建 ToolTip 是悬停立即弹出。
		AttachToolTip = (element, text) => element.HoverTip(text),
		BlockSpacing = AppTheme.Space2,
		ListIndent = 28,
		// 行距跟阅读偏好走：设置里换档不重建 Markdown 实例，下次布局读新值。
		LineHeightScaleProvider = () => ReadingPreferences.LineHeight,
		// 搜索命中底色：深色底上用强调色半透明叠在正文后方，不换字形色。
		SearchHighlightBackgroundSelector = theme => AppTheme.For(theme).Warning.WithAlpha(0x55),
		CardCornerRadius = AppTheme.RadiusXl,
		// 代码块底色比页面低一档：深色主题 Page #141414 → 块 #252525，浅色 #ffffff → #f0f0f0。
		// 用 CodeBackground（#0f0f0f / #f6f6f6）在页面上几乎看不出块边界。
		CodeBackgroundSelector = theme => AppTheme.For(theme).CardBackgroundAlt,
		InlineCodeBackgroundSelector = theme => AppTheme.For(theme).CodeBackground.Lerp(AppTheme.For(theme).CardBackgroundAlt, 0.5),
		InlineCodeBorderSelector = theme => AppTheme.For(theme).Border,
		// GFM alerts：NOTE/TIP/IMPORTANT/WARNING/CAUTION 的语义色与中文标签。
		AlertColorSelector = (theme, kind) => kind switch
		{
			"NOTE" => AppTheme.Info,
			"TIP" => AppTheme.Success,
			"IMPORTANT" => AppTheme.Thinking,
			"WARNING" => AppTheme.Error.Lerp(AppTheme.Accent, 0.45),
			"CAUTION" => AppTheme.Error,
			_ => null,
		},
		AlertLabel = kind => kind switch
		{
			"NOTE" => Strings.AlertNote,
			"TIP" => Strings.AlertTip,
			"IMPORTANT" => Strings.AlertImportant,
			"WARNING" => Strings.AlertWarning,
			"CAUTION" => Strings.AlertCaution,
			_ => null,
		},
	};

	private MarkdownView CreateMarkdownView(double fontSize, bool muted = false)
	{
		var view = MarkdownViews.Create(fontSize, _focus, _previewImage, _openLink, muted);
		if (_searchQuery?.Invoke() is { Length: > 0 } query) view.SearchQuery = query;
		return view;
	}

}
