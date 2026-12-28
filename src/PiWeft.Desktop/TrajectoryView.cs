using System.Globalization;
using System.Runtime.InteropServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using PiWeft.CodingAgent.Session;

namespace PiWeft.Desktop;

/// 会话轨迹页（右侧面板的「轨迹」分段，对齐 PiDeck 的会话复盘）：
/// 顶部是轮数/记录数与被折叠记录入口，中间是四条泳道的概览，下面是按轮分组的账本，
/// 底部检查器显示选中记录的入参、输出与耗时。
/// 数据只来自会话分支（<see cref="SessionEntry"/>）与聊天投影里还没落盘的流式尾行，
/// 不另开读取通道、不复制历史正文：摘要按前缀生成，全文只在检查器选中时提取。
/// 面板打开期间由 <see cref="RightPanel"/> 每秒调用一次 <see cref="Refresh"/>；入口签名没变时
/// 只推进「进行中」的秒表，不重建账本。
internal sealed class TrajectoryView : IDisposable
{
	private static readonly TrajectoryLane[] LaneOrder =
	[TrajectoryLane.Input, TrajectoryLane.Model, TrajectoryLane.Tools, TrajectoryLane.Process];

	private const double RowHeight = 28;

	private const int InspectorTextLimit = 20_000;

	internal const double DefaultInspectorHeight = 222;

	internal const double MinInspectorHeight = 140;

	internal const double MaxInspectorHeight = 560;

	private const double InspectorReservedHeight = 260;

	private const double InspectorTextMaxHeight = 200;

	private readonly Func<TrajectorySource> _source;
	private readonly ItemsControl _ledger;
	private readonly ItemsView<LedgerRow> _ledgerItems;
	private readonly ScrollViewer _ledgerScroll;
	private readonly PanelEmptyState _empty = new("activity", centered: true);
	private readonly StackPanel _inspectorBody = new();
	private readonly ScrollViewer _inspectorScroll;
	private readonly Border _inspectorHost;
	private readonly PaneSash _inspectorSash;
	private double _inspectorHeight;
	private readonly TrajectoryOverview _overview = new();
	private readonly Border _overviewHost;
	private readonly TextBlock _turns = new();
	private readonly TextBlock _recordCount = new();
	private readonly TextBlock _foldAllLabel;
	private readonly Button _foldAll;
	private readonly Button _loadOlder;
	private readonly TextBox _searchBox = new();
	private readonly Button _clearSearch;
	private readonly Button _clearRange;
	private readonly Dictionary<string, TrajectoryRecord> _byId = new(StringComparer.Ordinal);
	private readonly TrajectoryProjector _projector = new();
	private readonly List<LedgerRow> _ledgerRows = [];
	private readonly Dictionary<string, int> _rowIndexById = new(StringComparer.Ordinal);
	private readonly HashSet<int> _folded = [];
	private readonly HashSet<int> _filterFolded = [];
	private readonly List<int> _filteredTurns = [];
	private readonly HashSet<string> _expandedGroups = new(StringComparer.Ordinal);
	private readonly Dictionary<int, (TextBlock Label, long StartedAt)> _liveDurations = [];
	private readonly Dictionary<string, SearchCache> _searchIndex = new(StringComparer.Ordinal);

	private TrajectoryModel _model = TrajectoryModel.Empty;
	private SourceSignature? _signature;
	private InspectorSignature? _inspectorSignature;
	private string? _inspectedId;
	private string? _selectedId;
	private string _searchQuery = string.Empty;
	private string[] _searchTerms = [];
	private TrajectoryTimeRange? _range;
	private int _matchedRecordCount;
	private double _preFilterOffset;
	private bool _preFilterFollowing;
	private bool _hasFilterSnapshot;
	private bool _emptyNoMatches;
	private int _turnWindow = TrajectoryLedger.TurnWindowStep;
	private bool _foldInitialized;
	private bool _hasRendered;
	private bool _disposed;

	public TrajectoryView(Func<TrajectorySource> source)
	{
		_source = source;

		_turns.FontSize(AppTheme.FontSizeMicro).MutedText().VerticalAlignment(VerticalAlignment.Center);
		_recordCount.FontSize(AppTheme.FontSizeMicro).MutedText().VerticalAlignment(VerticalAlignment.Center);
		var dot = new TextBlock().Text("·").FontSize(AppTheme.FontSizeMicro).FaintText()
			.VerticalAlignment(VerticalAlignment.Center);

		_foldAllLabel = new TextBlock()
			.FontSize(AppTheme.FontSizeMicro)
			.AccentText()
			.VerticalAlignment(VerticalAlignment.Center);
		_foldAll = LinkButton(_foldAllLabel, ToggleAllTurns);
		_loadOlder = LinkButton(Strings.TrajectoryLoadOlder, LoadOlder);
		_loadOlder.IsVisible(false);
		_clearSearch = LinkButton(Strings.TrajectoryClearSearch, ClearSearch);
		_clearSearch.IsVisible(false);
		_clearRange = LinkButton(Strings.TrajectoryClearRange, ClearRange);
		_clearRange.IsVisible(false);
		_searchBox
			.PrimarySelection()
			.StyleName(AppStyles.TextInputLine)
			.CornerRadius(AppTheme.RadiusMd)
			.Height(AppTheme.ControlHeightSm)
			.FontSize(AppTheme.FontSizeMicro)
			.Width(132)
			.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space2, 0))
			.VerticalAlignment(VerticalAlignment.Center)
			.Placeholder(Strings.TrajectorySearchPlaceholder)
			.OnTextChanged(value => ApplySearch(value))
			.OnKeyDown(key =>
			{
				if (key.Key == Key.Escape)
				{
					key.Handled = true;
					if (_searchQuery.Length > 0 || _searchBox.Text is { Length: > 0 })
					{
						ClearSearch();
					}
				}
				else if (key.Key == Key.Enter)
				{
					key.Handled = true;
					StepSearchMatch((key.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
				}
			});

		var info = new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(
				AppIcons.Icon("activity", AppStyles.RoleSubtle, 14),
				_turns,
				dot,
				_recordCount,
				_foldAll);
		var actions = new StackPanel().Orientation(Orientation.Horizontal).Spacing(2)
			.HorizontalAlignment(HorizontalAlignment.Right).VerticalAlignment(VerticalAlignment.Center)
			.Children(_clearSearch, _clearRange, _searchBox, _loadOlder);
		var header = new Border()
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.BorderThickness(new Thickness(0, 0, 0, 1))
			.WithTheme((theme, border) => border.BorderBrush = AppTheme.For(theme).BorderSubtle)
			.Child(new Grid().Columns("*,Auto")
				.Children(info.Column(0), actions.Column(1)));

		_overview.HorizontalAlignment(HorizontalAlignment.Stretch);
		_overview.RecordSelected += id => Select(id, scroll: true);
		_overview.RangeSelected += range => ApplyRange(range);
		_overview.RangeCleared += () => ApplyRange(null);
		var laneLabels = new StackPanel().Spacing(0);
		foreach (var lane in LaneOrder)
		{
			laneLabels.Children(new TextBlock()
				.Text(LaneLabel(lane))
				.FontSize(AppTheme.FontSizeMicro)
				.SubtleText()
				.Height(TrajectoryOverview.LaneHeight)
				.VerticalAlignment(VerticalAlignment.Center));
		}

		_overviewHost = new Border()
			.BorderThickness(new Thickness(0, 0, 0, 1))
			.WithTheme((theme, border) => border.BorderBrush = AppTheme.For(theme).BorderSubtle)
			.Child(new Grid()
				.Columns(GridLength.Pixels(40), GridLength.Stars(1))
				.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
				.Children(laneLabels.Column(0), _overview.Column(1)));

		// 账本只实现视口附近的行：一条会话可能有几百上千条记录，全部建控件会让打开轨迹变成
		// 一次几百毫秒的布局。固定行高（轮头/记录/折叠组同为 28）是这里唯一的排版约定。
		_ledger = new ItemsControl()
			.ItemsLayout(new RowsLayout { ItemHeight = RowHeight })
			.ItemPadding(Thickness.Zero)
			.BorderThickness(0)
			.Background(AppTheme.Transparent)
			.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space2, AppTheme.Space2));
		_ledger.ItemTemplate = new DelegateTemplate<LedgerRow>(
			_ => CreateRowView(),
			(view, row, _, _) => BindRow((LedgerRowView)view, row));
		// 数据源只建一次，刷新时 Invalidate 就地重绑可见行：换 ItemsSource 会 RecycleAll 掉所有
		// 行容器，进行中的按下被回收，松开时捕获已失、点击被吞（流式每秒重建时几乎点不中记录）。
		_ledgerItems = ItemsView.Create(
			_ledgerRows,
			static _ => string.Empty,
			static row => row.Key);
		_ledger.ItemsSource = _ledgerItems;
		ScrollViewer? ledgerScroll = null;
		((IVisualTreeHost)_ledger).VisitChildren(child =>
		{
			ledgerScroll = child as ScrollViewer;
			return false;
		});
		_ledgerScroll = ledgerScroll ?? throw new InvalidOperationException("The trajectory ledger requires a scroll viewport.");
		_ledgerScroll.SmoothScrolling().NoHorizontalScroll();
		_ledgerScroll.AutoHideScrollBars = true;

		_inspectorScroll = new ScrollViewer()
			.SmoothScrolling()
			.Content(_inspectorBody)
			.AutoVerticalScroll()
			.NoHorizontalScroll();
		_inspectorScroll.AutoHideScrollBars = true;

		// 检查器高度可拖：与 Git 面板同一条 PaneSash 路径（锚定按下时的高度，拖完再落盘）。
		// 分隔条自己就是分界线，检查器不再另画一条上边框。
		_inspectorHeight = Math.Clamp(
			DesktopPreference.Load().TrajectoryInspectorHeight, MinInspectorHeight, MaxInspectorHeight);
		_inspectorSash = new PaneSash(() => _inspectorHeight, SetInspectorHeight, SaveInspectorHeight);
		_inspectorHost = new Border()
			.Height(_inspectorHeight)
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.Child(_inspectorScroll);

		_empty.Show(Strings.TrajectoryEmptyTitle, Strings.TrajectoryEmptyHint);
		View = new Border().Child(new Grid().Rows("Auto,Auto,*,Auto,Auto")
			.Children(
				header.Row(0),
				_overviewHost.Row(1),
				new Grid().Children(
					_ledger,
					_empty.View.HorizontalAlignment(HorizontalAlignment.Center)
						.VerticalAlignment(VerticalAlignment.Center)
						.MaxWidth(360)
						.Margin(new Thickness(AppTheme.Space4, 0, AppTheme.Space4, 0))).Row(2),
				_inspectorSash.Row(3),
				_inspectorHost.Row(4)));

		ShowInspector(null);
		// 面板可能在构造后才被绑定数据源；这里先取一帧，避免首次切到轨迹分段时
		// 要等下一次秒表才看见内容。
		Refresh();
	}

	public UIElement View { get; }

	internal double InspectorHeightForTests => _inspectorHeight;

	internal Border InspectorHostForTests => _inspectorHost;

	internal TrajectoryModel ModelForTests => _model;

	internal TrajectoryTimeRange? RangeForTests => _range;

	internal int MatchedRecordCountForTests => _matchedRecordCount;

	internal int LedgerRowCountForTests => _ledgerRows.Count;

	internal void SetInspectorHeightForTests(double height) => SetInspectorHeight(height);

	private void SetInspectorHeight(double height)
	{
		_inspectorHeight = ClampInspectorHeight(height);
		_inspectorHost.Height(_inspectorHeight);
	}

	private double ClampInspectorHeight(double height)
	{
		var available = View is { } view ? view.Bounds.Height : 0;
		var max = available > 0
			? Math.Min(MaxInspectorHeight, Math.Max(MinInspectorHeight, available - InspectorReservedHeight))
			: MaxInspectorHeight;
		return Math.Clamp(height, MinInspectorHeight, max);
	}

	private void EnsureInspectorHeightFits()
	{
		if (View.Bounds.Height <= 0)
		{
			return;
		}

		var clamped = ClampInspectorHeight(_inspectorHeight);
		if (Math.Abs(clamped - _inspectorHeight) < 0.5)
		{
			return;
		}

		_inspectorHeight = clamped;
		_inspectorHost.Height(clamped);
	}

	private void SaveInspectorHeight()
	{
		try
		{
			(DesktopPreference.Load() with { TrajectoryInspectorHeight = _inspectorHeight }).Save();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// 布局记住失败不影响使用，下一次拖动再试。
		}
	}

	public void Refresh()
	{
		if (_disposed)
		{
			return;
		}

		EnsureInspectorHeightFits();

		TrajectorySource source;
		try
		{
			source = _source();
		}
		catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
		{
			// 会话正在关闭（切标签/关窗）时数据源可能已经释放：保持上一帧，不把异常抛给秒表。
			return;
		}

		var signature = SignatureOf(source);
		var previousSignature = _signature;
		var timingOnlyChange = previousSignature is { } previous &&
			previous.ThinkingTimingsRevision != signature.ThinkingTimingsRevision &&
			(previous with { ThinkingTimingsRevision = signature.ThinkingTimingsRevision }) == signature;
		if (_signature == signature && (_foldInitialized || _model.Turns.Count == 0))
		{
			// 入口没变：只推进进行中的轮头秒表与概览时间域，不重建虚拟列表。
			// 空会话的 _foldInitialized 还没置位，但内容确实没变，不必每秒空建一次。
			TickLiveDurations();
			// 签名按 64 字符分桶，摘要不必每字重建；但检查器就在眼前，选中流式记录时得继续长。
			RefreshSelectedLive(source);
			return;
		}

		var now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
		if (timingOnlyChange)
		{
			// 条目先落盘、思考起止后到：最后一轮可能已被复用，尾重建补不到，强制全量一次。
			_projector.Invalidate();
		}

		var previousModel = _model;
		_model = _projector.Project(source.Entries, source.LiveRows, now, source.Busy, source.ThinkingTimings);
		// 尾重建只替换最后几轮：只摘掉旧尾、补上新尾，不再每秒清空重插 13k 条。
		var changedFrom = _model.FirstChangedTurn;
		var incremental = _model.ReusesPrefixOf(previousModel);
		if (incremental)
		{
			for (var index = changedFrom; index < previousModel.Turns.Count; index++)
			{
				foreach (var record in previousModel.Turns[index].Records)
				{
					_byId.Remove(record.Id);
				}
			}
		}
		else
		{
			_byId.Clear();
			if (_searchTerms.Length > 0)
			{
				_searchIndex.Clear();
			}
		}

		for (var index = incremental ? changedFrom : 0; index < _model.Turns.Count; index++)
		{
			foreach (var record in _model.Turns[index].Records)
			{
				_byId[record.Id] = record;
			}
		}
		if (!_foldInitialized)
		{
			// 空会话的首帧不初始化：等第一批轮次真正到来时再默认「只展开最后一轮」，
			// 否则新会话的所有轮都会以展开态出现。
			if (_model.Turns.Count > 0)
			{
				_foldInitialized = true;
				foreach (var index in TrajectoryLedger.DefaultFoldedTurns(_model.Turns))
				{
					_folded.Add(index);
				}
			}
		}
		else
		{
			_folded.RemoveWhere(index => index >= _model.Turns.Count);
		}

		// 窗口至少保底一步；选中的记录若落在窗口外，先把窗口扩到它所在的轮。
		var turnCount = Math.Max(1, _model.Turns.Count);
		_turnWindow = Math.Min(Math.Max(TrajectoryLedger.TurnWindowStep, _turnWindow), turnCount);
		if (_selectedId is { } selectedId)
		{
			if (_byId.TryGetValue(selectedId, out var selected))
			{
				// 只保证选中的轮在渲染窗口里；用户手动折叠它时不要在每次刷新时又展开。
				EnsureTurnInWindow(selected.TurnIndex);
			}
			else
			{
				_selectedId = null;
			}
		}

		var offset = _ledgerScroll.VerticalOffset;
		// 首次布局前 extent 还是 0，IsAtBottom 会把「刚打开」误判成「停在底部」；
		// 第一帧固定从轮头开始，之后才沿用读者的位置。
		var follow = _hasRendered && IsAtBottom();
		Render(keepScroll: true, offset, follow);
		// 渲染成功后才记签名：构建或渲染抛错时下一次秒表会重试，不永久跳过。
		_signature = signature;
		_hasRendered = true;
	}

	public void ReportForSmoke()
	{
		var folded = _model.Turns.Count(turn => _folded.Contains(turn.Index));
		var window = TrajectoryLedger.Window(_model.Turns, _turnWindow);
		var max = SmoothScroll.For(_ledgerScroll).MaxVerticalOffset;
		var filter = IsFiltering
			? $" filter={(_searchTerms.Length > 0 ? "search" : "-")}/{(_range is null ? "-" : "range")} matched={_matchedRecordCount}"
			: string.Empty;
		Console.WriteLine(
			$"PiWeft: trajectory turns={_model.Turns.Count} records={_model.RecordCount} " +
			$"folded={folded} window={window.Count} rows={_ledgerRows.Count} selected={_selectedId ?? "-"} " +
			$"ledger={_ledger.Bounds.Width:0}x{_ledger.Bounds.Height:0} offset={_ledgerScroll.VerticalOffset:0}/{max:0} " +
			$"turn0={(_model.Turns.Count > 0 ? $"{TrajectoryFormat.Time(_model.Turns[0].StartedAt)}..{TrajectoryFormat.Time(_model.Turns[0].EndedAt ?? 0)} dur={_model.Turns[0].DurationMs:0} live={_model.Turns[0].InFlight}" : "-")}{filter}");
	}

	public void SelectForSmoke() => SelectForSmoke(null);

	/// 选一条指定记录（测试/冒烟用）；默认选最后一轮里的工具记录。
	public void SelectForSmoke(string? id)
	{
		if (id is not null)
		{
			Select(id, scroll: true);
			return;
		}

		// 选最后一轮里的工具记录：窗口仍是默认的尾部三轮，「加载更早记录」不会被选中动作撑开。
		var lastTurn = _model.Turns.Count > 0 ? _model.Turns[^1] : null;
		var target = lastTurn?.Records.FirstOrDefault(static record => record.Kind == TrajectoryKind.Tool && !record.InFlight)
			?? _model.Records.FirstOrDefault(static record => record.Kind == TrajectoryKind.Tool && !record.InFlight)
			?? _model.Records.FirstOrDefault();
		if (target is not null)
		{
			Select(target.Id, scroll: true);
		}
	}

	public void ApplyTheme()
	{
		AppStyles.ApplyTextColors(View);
		_overview.InvalidateVisual();
	}

	public void Dispose()
	{
		_disposed = true;
		UiLifetime.Release(View);
	}

	private void Render(bool keepScroll, double offset = 0, bool follow = false)
	{
		var selected = _selectedId is { } id && _byId.TryGetValue(id, out var found) ? found : null;
		_overview.SetData(_model, selected);
		_overview.SetRange(_range);
		BuildLedgerRows();
		var filtering = IsFiltering;
		SetText(_turns, Strings.TrajectoryTurns(_model.Turns.Count));
		SetText(_recordCount, filtering
			? Strings.TrajectoryFilteredRecords(_matchedRecordCount, _model.RecordCount)
			: Strings.TrajectoryRecords(_model.RecordCount));
		var allFolded = filtering
			? _filteredTurns.Count > 0 && _filteredTurns.All(_filterFolded.Contains)
			: _model.Turns.Count > 0 && _model.Turns.All(turn => _folded.Contains(turn.Index));
		SetText(_foldAllLabel, allFolded ? Strings.TrajectoryUnfoldAll : Strings.TrajectoryFoldAll);
		_loadOlder.IsVisible(!filtering && _model.Turns.Count > _turnWindow);
		_clearSearch.IsVisible(_searchQuery.Length > 0);
		_clearRange.IsVisible(_range is not null);

		// 空会话不画四条空泳道和检查器；筛选无命中时保留概览与检查器，读者才能清除条件。
		var empty = _ledgerRows.Count == 0;
		var noModel = _model.RecordCount == 0;
		if (noModel)
		{
			if (_emptyNoMatches)
			{
				_empty.Show(Strings.TrajectoryEmptyTitle, Strings.TrajectoryEmptyHint);
				_emptyNoMatches = false;
			}
		}
		else if (empty && !_emptyNoMatches)
		{
			_empty.Show(Strings.TrajectoryNoMatchesTitle, Strings.TrajectoryNoMatchesHint);
			_emptyNoMatches = true;
		}

		_empty.View.IsVisible(empty);
		_ledger.IsVisible(!empty);
		_overviewHost.IsVisible(!noModel);
		_inspectorSash.IsVisible(!noModel);
		_inspectorHost.IsVisible(!noModel);
		_foldAll.IsVisible(!noModel);
		// 重建会换掉所有行视图：先丢掉旧的进行中标签，等新行绑定时再登记。
		_liveDurations.Clear();
		_ledgerItems.Invalidate();

		// 进行中的一轮每秒会重渲染账本；检查器只有内容真的变了才重建，
		// 否则读者正在看的入参/结果会被每秒弹回顶部。
		SyncInspector(selected);

		if (keepScroll)
		{
			RestoreScroll(offset, follow);
		}
	}

	private static void SetText(TextBlock block, string text)
	{
		// 每秒刷新时轮数/记录数通常没变；同值写入仍会失效文本布局。
		if (!string.Equals(block.Text, text, StringComparison.Ordinal))
		{
			block.Text(text);
		}
	}

	private bool IsFiltering => _searchTerms.Length > 0 || _range is not null;

	private void BuildLedgerRows()
	{
		_ledgerRows.Clear();
		_rowIndexById.Clear();
		_filteredTurns.Clear();
		_matchedRecordCount = 0;
		if (IsFiltering)
		{
			// 筛选遍历整份会话而不是尾部窗口：搜索与时间区间要能找到更早轮次里的记录。
			// 命中项直接平铺，不再折叠工具组；自动展开所属轮，读者点击行头仍可收起。
			foreach (var turn in _model.Turns)
			{
				List<TrajectoryRecord>? matched = null;
				foreach (var record in turn.Records)
				{
					if (!MatchesFilter(record))
					{
						continue;
					}

					(matched ??= []).Add(record);
				}

				if (matched is not { Count: > 0 })
				{
					continue;
				}

				_filteredTurns.Add(turn.Index);
				_matchedRecordCount += matched.Count;
				_ledgerRows.Add(new LedgerRow.Header(turn));
				if (_filterFolded.Contains(turn.Index))
				{
					var peek = TrajectoryLedger.Peek(matched) ?? matched[0];
					AddRow(new LedgerRow.Entry(peek), peek.Id);
					continue;
				}

				foreach (var record in matched)
				{
					AddRow(new LedgerRow.Entry(record), record.Id);
				}
			}

			return;
		}

		foreach (var turn in TrajectoryLedger.Window(_model.Turns, _turnWindow))
		{
			_ledgerRows.Add(new LedgerRow.Header(turn));
			if (_folded.Contains(turn.Index))
			{
				if (TrajectoryLedger.Peek(turn.Records) is { } peek)
				{
					AddRow(new LedgerRow.Entry(peek), peek.Id);
				}

				continue;
			}

			foreach (var item in TrajectoryLedger.Fold(turn.Records))
			{
				switch (item)
				{
					case TrajectoryLedgerItem.Record single:
						AddRow(new LedgerRow.Entry(single.Value), single.Value.Id);
						break;

					case TrajectoryLedgerItem.Group group:
						if (_expandedGroups.Contains(group.Key))
						{
							foreach (var record in group.Records)
							{
								AddRow(new LedgerRow.Entry(record), record.Id);
							}
						}
						else
						{
							_ledgerRows.Add(new LedgerRow.ToolGroup(group));
						}

						break;
				}
			}
		}
	}

	private bool MatchesFilter(TrajectoryRecord record)
	{
		if (_searchTerms.Length > 0 && !MatchesSearch(record))
		{
			return false;
		}

		return _range is not { } range || range.Overlaps(record);
	}

	private bool MatchesSearch(TrajectoryRecord record)
	{
		var textLength = record.Live?.TextLength ?? 0;
		var thinkingLength = record.Live?.ThinkingLength ?? 0;
		if (!_searchIndex.TryGetValue(record.Id, out var cached) ||
			!ReferenceEquals(cached.Record, record) ||
			cached.TextLength != textLength ||
			cached.ThinkingLength != thinkingLength)
		{
			cached = new SearchCache(record, textLength, thinkingLength, TrajectorySearch.Document(record));
			_searchIndex[record.Id] = cached;
		}

		return TrajectorySearch.Matches(cached.Document, _searchTerms);
	}

	private void ApplySearch(string value)
	{
		var next = value.Trim();
		if (string.Equals(next, _searchQuery, StringComparison.Ordinal))
		{
			return;
		}

		var wasFiltering = IsFiltering;
		_searchQuery = next;
		_searchTerms = TrajectorySearch.Terms(next);
		if (_searchTerms.Length == 0)
		{
			_searchIndex.Clear();
		}

		ApplyFilterChange(wasFiltering, queryChanged: true);
	}

	private void ClearSearch()
	{
		_searchBox.Text = string.Empty;
		ApplySearch(string.Empty);
	}

	private void ClearRange() => ApplyRange(null);

	private void ApplyRange(TrajectoryTimeRange? range)
	{
		if (_range == range)
		{
			return;
		}

		var wasFiltering = IsFiltering;
		_range = range;
		ApplyFilterChange(wasFiltering, queryChanged: false);
	}

	private void ApplyFilterChange(bool wasFiltering, bool queryChanged)
	{
		var filtering = IsFiltering;
		if (!wasFiltering && filtering)
		{
			// 记住筛选前的阅读位置；清除筛选后回到那里，而不是漂在筛选结果对应的偏移上。
			_preFilterOffset = _ledgerScroll.VerticalOffset;
			_preFilterFollowing = _hasRendered && IsAtBottom();
			_hasFilterSnapshot = true;
			_filterFolded.Clear();
		}

		if (!filtering)
		{
			_filterFolded.Clear();
			if (wasFiltering && _hasFilterSnapshot)
			{
				var restoreOffset = _preFilterOffset;
				var restoreFollow = _preFilterFollowing;
				_hasFilterSnapshot = false;
				Render(keepScroll: false);
				RestoreScroll(restoreOffset, restoreFollow);
				return;
			}
		}

		if (filtering && queryChanged)
		{
			_filterFolded.Clear();
			Render(keepScroll: false);
			ScheduleAfterLayout(() => _ledgerScroll.SetScrollOffsets(0, 0));
			return;
		}

		var offset = _ledgerScroll.VerticalOffset;
		var follow = _hasRendered && IsAtBottom();
		Render(keepScroll: true, offset, follow);
	}

	private void StepSearchMatch(int delta)
	{
		if (_searchTerms.Length == 0)
		{
			return;
		}

		List<LedgerRow.Entry> matches = [];
		foreach (var row in _ledgerRows)
		{
			if (row is LedgerRow.Entry entry)
			{
				matches.Add(entry);
			}
		}

		if (matches.Count == 0)
		{
			return;
		}

		var current = -1;
		for (var index = 0; index < matches.Count; index++)
		{
			if (string.Equals(matches[index].Record.Id, _selectedId, StringComparison.Ordinal))
			{
				current = index;
				break;
			}
		}

		var next = current < 0
			? (delta >= 0 ? 0 : matches.Count - 1)
			: ((current + delta) % matches.Count + matches.Count) % matches.Count;
		Select(matches[next].Record.Id, scroll: true);
	}

	private bool IsTurnFolded(int index) => IsFiltering ? _filterFolded.Contains(index) : _folded.Contains(index);

	private sealed record SearchCache(TrajectoryRecord Record, int TextLength, int ThinkingLength, string Document);

	private void AddRow(LedgerRow row, string recordId)
	{
		_rowIndexById[recordId] = _ledgerRows.Count;
		_ledgerRows.Add(row);
	}

	private void TickLiveDurations()
	{
		var now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
		if (_model.HasInFlight && now > _model.DomainEnd)
		{
			// 进行中的会话右端跟着 now 生长：概览的开区间保持可见。
			_model = _model.WithDomainEnd(now);
			var selected = _selectedId is { } id && _byId.TryGetValue(id, out var found) ? found : null;
			_overview.SetData(_model, selected);
		}

		if (_liveDurations.Count == 0)
		{
			return;
		}

		foreach (var (label, startedAt) in _liveDurations.Values)
		{
			label.Text(TrajectoryFormat.Duration(Math.Max(0, now - startedAt)));
		}
	}

	/// 签名没变时不重建账本，但检查器里的流式正文仍要跟着长：
	/// 摘要按 64 字符分桶是有意的，选中记录的正文不能用同一个桶宽把自己锁住。
	private void RefreshSelectedLive(TrajectorySource source)
	{
		if (_selectedId is not { } id || !_byId.TryGetValue(id, out var record) || record.Live is not { } current)
		{
			return;
		}

		if (source.LiveRows is not { Count: > 0 } rows)
		{
			return;
		}

		// 行快照是不可变的：只在时间戳对得上（同一条流式回复）时换成最新的那一帧。
		var live = rows[^1];
		if (!live.IsStreaming || live.Role != ChatRole.Assistant || live.Timestamp != current.Timestamp)
		{
			return;
		}

		if (live.TextLength == current.TextLength && live.ThinkingLength == current.ThinkingLength)
		{
			return;
		}

		record.Live = live;
		SyncInspector(record);
	}

	/// 选中记录的内容真的变了才重建检查器；同一记录保留滚动位置，换选中项才回到顶部。
	private void SyncInspector(TrajectoryRecord? selected)
	{
		var signature = InspectorSignatureOf(selected);
		if (_inspectorSignature == signature)
		{
			return;
		}

		var sameRecord = string.Equals(_inspectedId, selected?.Id, StringComparison.Ordinal);
		var offset = sameRecord ? _inspectorScroll.VerticalOffset : 0;
		_inspectorSignature = signature;
		_inspectedId = selected?.Id;
		ShowInspector(selected);
		ScheduleAfterLayout(() =>
		{
			var max = SmoothScroll.For(_inspectorScroll).MaxVerticalOffset;
			_inspectorScroll.SetScrollOffsets(0, Math.Clamp(offset, 0, max));
		});
	}

	private void RestoreScroll(double offset, bool follow)
	{
		ScheduleAfterLayout(() =>
		{
			var max = SmoothScroll.For(_ledgerScroll).MaxVerticalOffset;
			_ledgerScroll.SetScrollOffsets(0, follow ? max : Math.Clamp(offset, 0, max));
		});
	}

	private bool IsAtBottom()
	{
		var max = SmoothScroll.For(_ledgerScroll).MaxVerticalOffset;
		return max <= 0 || _ledgerScroll.VerticalOffset >= max - 4;
	}

	private void ToggleAllTurns()
	{
		if (IsFiltering)
		{
			var allFolded = _filteredTurns.Count > 0 && _filteredTurns.All(_filterFolded.Contains);
			_filterFolded.Clear();
			if (!allFolded)
			{
				foreach (var turn in _filteredTurns)
				{
					_filterFolded.Add(turn);
				}
			}

			Render(keepScroll: false);
			ScheduleAfterLayout(() => _ledgerScroll.SetScrollOffsets(0, 0));
			return;
		}

		var normalAllFolded = _model.Turns.Count > 0 && _model.Turns.All(turn => _folded.Contains(turn.Index));
		_folded.Clear();
		if (!normalAllFolded)
		{
			foreach (var turn in _model.Turns)
			{
				_folded.Add(turn.Index);
			}
		}

		// 全局折叠/展开是总览动作：回到账本顶部（窗口第一轮），不停在旧偏移的中段；
		// 内容缩短后旧偏移会被夹到底部，看起来像跳到了另一轮。
		Render(keepScroll: false);
		ScheduleAfterLayout(() => _ledgerScroll.SetScrollOffsets(0, 0));
	}

	private void ToggleTurn(int index)
	{
		if (IsFiltering)
		{
			if (!_filterFolded.Add(index))
			{
				_filterFolded.Remove(index);
			}

			Render(keepScroll: true, _ledgerScroll.VerticalOffset, IsAtBottom());
			return;
		}

		if (!_folded.Add(index))
		{
			_folded.Remove(index);
		}

		Render(keepScroll: true, _ledgerScroll.VerticalOffset, IsAtBottom());
	}

	private void ToggleGroup(string key)
	{
		if (!_expandedGroups.Add(key))
		{
			_expandedGroups.Remove(key);
		}

		Render(keepScroll: true, _ledgerScroll.VerticalOffset, IsAtBottom());
	}

	private void LoadOlder()
	{
		if (IsFiltering || _model.Turns.Count <= _turnWindow)
		{
			return;
		}

		var offset = _ledgerScroll.VerticalOffset;
		var before = _ledgerRows.Count;
		_turnWindow = Math.Min(_model.Turns.Count, _turnWindow + TrajectoryLedger.TurnWindowStep);
		Render(keepScroll: false);
		var added = _ledgerRows.Count - before;
		// 固定行高的列表里，新轮只会在顶部插入：按新增行数平移阅读位置。
		ScheduleAfterLayout(() =>
		{
			var max = SmoothScroll.For(_ledgerScroll).MaxVerticalOffset;
			_ledgerScroll.SetScrollOffsets(0, Math.Clamp(offset + added * RowHeight, 0, max));
		});
	}

	private void Select(string id, bool scroll)
	{
		if (!_byId.TryGetValue(id, out var record))
		{
			return;
		}

		// 概览点到筛选范围之外的记录：抬掉区间限制，别让检查器显示一条账本里找不到的行。
		if (scroll && _range is { } range && !range.Overlaps(record))
		{
			_range = null;
			_filterFolded.Clear();
			_hasFilterSnapshot = false;
		}

		_selectedId = id;
		// 行点击时这条记录已经在眼前（所在轮和工具组都展开着）；只有概览跳转才需要
		// 扩窗口 / 展开轮与组，避免每次点行都重扫整轮找分组。
		if (scroll)
		{
			RevealRecord(record);
		}

		var offset = _ledgerScroll.VerticalOffset;
		Render(keepScroll: true, offset, IsAtBottom());
		if (scroll)
		{
			ScheduleAfterLayout(() =>
			{
				if (_rowIndexById.TryGetValue(id, out var index))
				{
					_ledger.ScrollIntoView(index);
				}
			});
		}
	}

	private void EnsureTurnInWindow(int turnIndex)
	{
		if (turnIndex < 0 || turnIndex >= _model.Turns.Count)
		{
			return;
		}

		var first = Math.Max(0, _model.Turns.Count - _turnWindow);
		if (turnIndex < first)
		{
			_turnWindow = Math.Min(_model.Turns.Count, _model.Turns.Count - turnIndex);
		}
	}

	private void RevealRecord(TrajectoryRecord record)
	{
		EnsureTurnInWindow(record.TurnIndex);
		_folded.Remove(record.TurnIndex);
		_filterFolded.Remove(record.TurnIndex);

		// 选中的记录可能藏在一段被折叠的连续工具里：那一段必须先展开。
		foreach (var item in TrajectoryLedger.Fold(_model.Turns[record.TurnIndex].Records))
		{
			if (item is TrajectoryLedgerItem.Group group && group.Records.Any(candidate => candidate.Id == record.Id))
			{
				_expandedGroups.Add(group.Key);
			}
		}
	}

	/// 列表行控件自带一行。MewUI 的 <c>Tag</c> 是 <see cref="MewProperty{object}"/>，读写都要走属性存储；
	/// 行只在绑定与点击时用，一个字段就够。基类是 <c>Button</c> 而不是 <c>Control</c>：
	/// 默认样式与具名样式都按基类链解析，子类直接沿用。
	private sealed class LedgerRowView : Button
	{
		public LedgerRow? Row;
	}

	private LedgerRowView CreateRowView()
	{
		var view = new LedgerRowView();
		view.Height(RowHeight)
			.MinHeight(RowHeight)
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.CornerRadius(0)
			.BorderThickness(0)
			.Padding(Thickness.Zero)
			.OnClick(() => Activate(view.Row));
		return view;
	}

	private void BindRow(LedgerRowView view, LedgerRow row)
	{
		if (view.Row is LedgerRow.Header previous)
		{
			_liveDurations.Remove(previous.Turn.Index);
		}

		view.Row = row;
		view.Content = new Border()
			.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space3, 0))
			.BorderThickness(row is LedgerRow.Header ? new Thickness(0) : new Thickness(0, 0, 0, 1))
			.WithTheme((theme, border) => border.BorderBrush = AppTheme.For(theme).BorderSubtle)
			.Child(BuildRowContent(row));
		view.StyleName(row is LedgerRow.Header
			? AppStyles.CardMutedButton
			: row is LedgerRow.Entry entry && entry.Record.Id == _selectedId
				? AppStyles.SelectedButton
				: AppStyles.GhostButton);
	}

	private void Activate(LedgerRow? row)
	{
		switch (row)
		{
			case LedgerRow.Header header:
				ToggleTurn(header.Turn.Index);
				break;

			case LedgerRow.Entry entry:
				Select(entry.Record.Id, scroll: false);
				break;

			case LedgerRow.ToolGroup group:
				ToggleGroup(group.Group.Key);
				break;
		}
	}

	private UIElement BuildRowContent(LedgerRow row) => row switch
	{
		LedgerRow.Header header => BuildTurnContent(header.Turn),
		LedgerRow.Entry entry => BuildRecordContent(entry.Record),
		LedgerRow.ToolGroup group => BuildGroupContent(group.Group),
		_ => new Grid(),
	};

	private UIElement BuildTurnContent(TrajectoryTurn turn)
	{
		var summary = TrajectoryLedger.Summarize(turn);
		var folded = IsTurnFolded(turn.Index);
		var chevron = new GlyphElement()
			.Kind(folded ? GlyphKind.ChevronRight : GlyphKind.ChevronDown)
			.GlyphSize(2.5)
			.VerticalAlignment(VerticalAlignment.Center)
			.WithTheme((theme, glyph) => glyph.Foreground = AppTheme.For(theme).TextFaint);
		var title = new TextBlock()
			.Text(Strings.TrajectoryTurn(turn.Index + 1))
			.FontSize(AppTheme.FontSizeMicro)
			.FontWeight(FontWeight.SemiBold)
			.PrimaryText()
			.VerticalAlignment(VerticalAlignment.Center);
		var left = new StackPanel().Orientation(Orientation.Horizontal).Spacing(5)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(chevron, title);

		var stats = new TextBlock()
			.Text(Strings.TrajectoryTurnStats(summary.Steps, summary.ToolCalls))
			.FontFamily(AppTheme.MonoFont)
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.VerticalAlignment(VerticalAlignment.Center)
			.HorizontalAlignment(HorizontalAlignment.Right);
		var hasTokens = summary.InputTokens + summary.OutputTokens > 0;
		var tokens = new TextBlock()
			.Text(hasTokens ? Strings.TrajectoryTokenPair(summary.InputTokens, summary.OutputTokens) : string.Empty)
			.FontFamily(AppTheme.MonoFont)
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.VerticalAlignment(VerticalAlignment.Center)
			.IsVisible(hasTokens);
		var middle = new StackPanel().Orientation(Orientation.Horizontal).Spacing(8)
			.HorizontalAlignment(HorizontalAlignment.Right).VerticalAlignment(VerticalAlignment.Center)
			.Children(stats, tokens);

		var duration = new TextBlock()
			.FontFamily(AppTheme.MonoFont)
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.VerticalAlignment(VerticalAlignment.Center)
			.HorizontalAlignment(HorizontalAlignment.Right)
			.Margin(new Thickness(AppTheme.Space2, 0, 0, 0));
		if (turn.InFlight)
		{
			duration.Text(TrajectoryFormat.Duration(Math.Max(0, DateTimeOffset.Now.ToUnixTimeMilliseconds() - turn.StartedAt)));
			_liveDurations[turn.Index] = (duration, turn.StartedAt);
		}
		else
		{
			duration.Text(turn.DurationMs is { } measured ? TrajectoryFormat.Duration(measured) : Strings.TrajectoryUnknownDuration);
		}

		var grid = new Grid().Columns("Auto,*,Auto")
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.Children(left.Column(0), middle.Column(1), duration.Column(2));

		return grid;
	}

	private UIElement BuildGroupContent(TrajectoryLedgerItem.Group group)
	{
		var tools = group.Records.Count;
		var running = group.Records.Any(static record => record.Status == "running");
		var failed = group.Records.Any(static record => record.IsError);
		var text = new TextBlock()
			.Text("… " + Strings.TrajectoryGroup(tools, tools))
			.FontSize(AppTheme.FontSizeMicro)
			.MutedText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.TextWrapping(TextWrapping.NoWrap)
			.VerticalAlignment(VerticalAlignment.Center);
		if (failed)
		{
			text.ErrorText();
		}

		var marker = new Border()
			.Width(6)
			.Height(6)
			.CornerRadius(3)
			.Margin(new Thickness(0, 0, 8, 0))
			.VerticalAlignment(VerticalAlignment.Center)
			.WithTheme((theme, border) => border.Background = failed
				? AppTheme.For(theme).Error
				: running ? AppTheme.For(theme).Info : AppTheme.For(theme).TextMuted);

		return new Grid().Columns("Auto,*")
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.Children(marker.Column(0), text.Column(1));
	}

	private UIElement BuildRecordContent(TrajectoryRecord record)
	{
		var marker = BuildMarker(record);
		var label = new TextBlock()
			.Text(KindLabel(record))
			.FontSize(AppTheme.FontSizeMicro)
			.FontWeight(FontWeight.Medium)
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.TextWrapping(TextWrapping.NoWrap)
			.VerticalAlignment(VerticalAlignment.Center)
			.Width(64)
			.Role(KindRole(record));
		var summary = new TextBlock()
			.Text(RowSummary(record))
			.FontSize(AppTheme.FontSizeMicro)
			.MutedText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.TextWrapping(TextWrapping.NoWrap)
			.VerticalAlignment(VerticalAlignment.Center)
			.Margin(new Thickness(0, 0, AppTheme.Space2, 0));
		if (record.Kind == TrajectoryKind.Tool)
		{
			summary.FontFamily(AppTheme.MonoFont);
		}

		var hasTokens = record.Usage is not null;
		var tokens = new TextBlock()
			.Text(record.Usage is { } usage
				? Strings.TrajectoryTokenPair(usage.Input, usage.Output)
				: string.Empty)
			.FontFamily(AppTheme.MonoFont)
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.VerticalAlignment(VerticalAlignment.Center)
			.Margin(new Thickness(0, 0, AppTheme.Space2, 0))
			.IsVisible(hasTokens);
		var time = new TextBlock()
			.Text(TimeLabel(record))
			.FontFamily(AppTheme.MonoFont)
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.VerticalAlignment(VerticalAlignment.Center)
			.HorizontalAlignment(HorizontalAlignment.Right);

		return new Grid().Columns("Auto,Auto,*,Auto,Auto")
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.Children(
				marker.Column(0),
				label.Column(1),
				summary.Column(2),
				tokens.Column(3),
				time.Column(4));
	}

	private static UIElement BuildMarker(TrajectoryRecord record)
	{
		if (record.IsError || record.Kind == TrajectoryKind.Error)
		{
			// 错误行沿用设计契约的「2px 纵向错误色短线」。
			return new Border()
				.Width(2)
				.Height(16)
				.CornerRadius(1)
				.Margin(new Thickness(3, 0, 7, 0))
				.VerticalAlignment(VerticalAlignment.Center)
				.WithTheme((theme, border) => border.Background = AppTheme.For(theme).Error);
		}

		return new Border()
			.Width(6)
			.Height(6)
			.CornerRadius(3)
			.Margin(new Thickness(1, 0, 9, 0))
			.VerticalAlignment(VerticalAlignment.Center)
			.WithTheme((theme, border) => border.Background = LaneColor(AppTheme.For(theme), record.Lane));
	}

	/// 虚拟列表里的一行：轮头、单条记录或一段被折叠的连续工具。
	/// <see cref="Key"/> 给固定行高 presenter 当复用键，滚动与重建时少换容器。
	private abstract record LedgerRow(string Key, string Text)
	{
		public sealed record Header(TrajectoryTurn Turn)
			: LedgerRow($"turn:{Turn.Index}", Strings.TrajectoryTurn(Turn.Index + 1));

		public sealed record Entry(TrajectoryRecord Record)
			: LedgerRow(Record.Id, Record.Summary);

		public sealed record ToolGroup(TrajectoryLedgerItem.Group Group)
			: LedgerRow(Group.Key, Strings.TrajectoryGroup(Group.Records.Count, Group.Records.Count));
	}

	private static InspectorSignature InspectorSignatureOf(TrajectoryRecord? record) => record is null
		? default
		: new InspectorSignature(
			record.Id,
			record.StartedAt,
			record.Status,
			record.EndedAt,
			record.DurationMs,
			record.Summary,
			record.IsError,
			record.Live?.TextLength ?? 0,
			record.Live?.ThinkingLength ?? 0);

	private readonly record struct InspectorSignature(
		string? Id,
		long StartedAt,
		string? Status,
		long? EndedAt,
		double? DurationMs,
		string? Summary,
		bool IsError,
		int LiveTextLength,
		int LiveThinkingLength);

	private void ShowInspector(TrajectoryRecord? record)
	{
		_inspectorBody.Clear();
		if (record is null)
		{
			_inspectorBody.Children(new TextBlock()
				.Text(Strings.TrajectoryInspectHint)
				.FontSize(AppTheme.FontSizeCaption)
				.MutedText()
				.TextWrapping(TextWrapping.Wrap)
				.Margin(new Thickness(0, AppTheme.Space2, 0, 0)));
			return;
		}

		var title = new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(
				AppIcons.Icon(record.Kind == TrajectoryKind.Tool ? "wrench" : "activity", KindRole(record), 14),
				new TextBlock()
					.Text(record.Kind == TrajectoryKind.Tool && record.ToolName is { Length: > 0 } name ? name : KindLabel(record))
					.FontSize(AppTheme.FontSizeControl)
					.FontWeight(FontWeight.SemiBold)
					.PrimaryText());
		_inspectorBody.Children(title);

		var fields = new StackPanel().Spacing(1).Margin(new Thickness(0, AppTheme.Space2, 0, 0));
		var details = new List<(string Label, string Value, bool Mono)>();
		if (record.StartedAt > 0)
		{
			details.Add((Strings.TrajectoryFieldTime, TrajectoryFormat.Time(record.StartedAt), true));
		}

		if (record.EndedAt is { } endedAt && endedAt > 0 && endedAt != record.StartedAt)
		{
			details.Add((Strings.TrajectoryFieldEndTime, TrajectoryFormat.Time(endedAt), true));
		}

		details.Add((Strings.TrajectoryFieldDuration, record.InFlight
			? Strings.TrajectoryInFlight
			: record.DurationMs is { } measured ? TrajectoryFormat.Duration(measured) : Strings.TrajectoryUnknownDuration, true));
		if (record.DurationMs is > 0 && record.Usage?.Output is > 0 && record.Usage.Output is { } outputTokens)
		{
			details.Add((Strings.TrajectoryFieldThroughput,
				Strings.TrajectoryThroughput(outputTokens / (record.DurationMs.Value / 1000.0)), true));
		}

		if (record.Status is { Length: > 0 } status)
		{
			details.Add((Strings.TrajectoryFieldStatus, StatusLabel(status), false));
		}

		if (record.Kind == TrajectoryKind.Tool && record.ToolName is { Length: > 0 } toolName)
		{
			details.Add((Strings.TrajectoryFieldTool, toolName, true));
		}

		if (record.ToolCallId is { Length: > 0 } callId)
		{
			details.Add((Strings.TrajectoryFieldCallId, callId, true));
		}

		if (record.Provider is { Length: > 0 } || record.ModelId is { Length: > 0 })
		{
			details.Add((Strings.TrajectoryFieldModel, $"{record.Provider}/{record.ModelId}".Trim('/'), false));
		}

		if (record.ThinkingLevel is { Length: > 0 } level)
		{
			details.Add((Strings.TrajectoryFieldThinkingLevel, level, false));
		}

		if (record.CustomType is { Length: > 0 } customType)
		{
			details.Add((Strings.TrajectoryFieldCustomType, customType, true));
		}

		if (record.Usage is { } usage)
		{
			details.Add((Strings.TrajectoryFieldInputTokens, usage.Input.ToString(CultureInfo.InvariantCulture), true));
			details.Add((Strings.TrajectoryFieldOutputTokens, usage.Output.ToString(CultureInfo.InvariantCulture), true));
			if (usage.CacheRead > 0)
			{
				details.Add((Strings.TrajectoryFieldCacheRead, usage.CacheRead.ToString(CultureInfo.InvariantCulture), true));
			}

			if (usage.CacheWrite > 0)
			{
				details.Add((Strings.TrajectoryFieldCacheWrite, usage.CacheWrite.ToString(CultureInfo.InvariantCulture), true));
			}

			if (usage.Reasoning is > 0)
			{
				details.Add((Strings.TrajectoryFieldReasoningTokens, usage.Reasoning.Value.ToString(CultureInfo.InvariantCulture), true));
			}
		}

		if (record.TokensBefore is { } tokensBefore)
		{
			details.Add((Strings.TrajectoryFieldTokensBefore, tokensBefore.ToString(CultureInfo.InvariantCulture), true));
		}

		if (record.Result is { } result && TrajectoryText.ImageCount(result.Content) is > 0 and var imageCount)
		{
			details.Add((Strings.TrajectoryFieldImages, Strings.TrajectoryImages(imageCount), false));
		}

		if (record.RelatedId is { Length: > 0 } relatedId)
		{
			var relatedLabel = record.Kind switch
			{
				TrajectoryKind.Compaction => Strings.TrajectoryFieldRelatedCompaction,
				TrajectoryKind.BranchSummary => Strings.TrajectoryFieldRelatedBranch,
				TrajectoryKind.ContextEdit or TrajectoryKind.Label => Strings.TrajectoryFieldRelatedTarget,
				_ => null,
			};
			if (relatedLabel is not null)
			{
				details.Add((relatedLabel, relatedId, true));
			}
		}

		if (record.FromHook is { } hook)
		{
			details.Add((Strings.TrajectoryFieldHook, hook ? Strings.AskYes : Strings.AskNo, false));
		}

		if (record.Note is { Length: > 0 } note)
		{
			details.Add((Strings.TrajectoryFieldNote, note, false));
		}

		if (record.Prompt is { } promptInfo)
		{
			details.Add((Strings.TrajectoryFieldPrompt,
				Strings.TrajectoryPromptMeta(promptInfo.Text.Length, promptInfo.Tools.Count), true));
		}

		foreach (var (label, value, mono) in details)
		{
			fields.Children(Field(label, value, mono));
		}

		_inspectorBody.Children(fields);

		if (record.Kind == TrajectoryKind.Error)
		{
			// 错误原因比同一条助手消息可能残留的正文更重要：单独一块，复制拿到的是原始报错。
			var message = record.Detail is { Length: > 0 } detail ? detail : record.Summary;
			if (message.Length > 0)
			{
				_inspectorBody.Children(TextSection(Strings.TrajectoryKindError, message));
			}

			return;
		}

		if (record.Prompt is { } prompt)
		{
			ShowPromptInspector(prompt);
			return;
		}

		var input = TrajectoryText.InputOf(record);
		var hasBody = false;
		if (record.Kind == TrajectoryKind.Tool)
		{
			if (input.Length > 0)
			{
				ShowToolInput(record, input);
				hasBody = true;
			}

			if (record.Result?.Details is { } resultDetails &&
				ToolCallDetails.PatchOf(resultDetails) is { Length: > 0 } patch)
			{
				_inspectorBody.Children(TextSection(Strings.ToolDiffLabel, patch,
					truncated: patch.Length > InspectorTextLimit));
				hasBody = true;
			}
		}
		else if (input.Length > 0)
		{
			var label = record.Kind is TrajectoryKind.User or TrajectoryKind.InternalPrompt
				? Strings.TrajectoryFieldUserContent
				: Strings.TrajectoryFieldInput;
			_inspectorBody.Children(TextSection(label, input));
			hasBody = true;
		}

		var liveOutputAdded = false;
		if (record.Live is { } live && record.Kind is TrajectoryKind.Assistant or TrajectoryKind.Thinking)
		{
			// 流式正文不整篇物化：显示只切前缀，复制时才取当前快照的全文。
			var source = record.Kind == TrajectoryKind.Thinking ? live.ThinkingSource : live.BodyText;
			var length = record.Kind == TrajectoryKind.Thinking ? live.ThinkingLength : live.TextLength;
			if (length > 0)
			{
				var preview = source.Slice(0, Math.Min(length, InspectorTextLimit));
				var label = record.Kind == TrajectoryKind.Thinking
					? Strings.TrajectoryFieldThinking
					: Strings.TrajectoryFieldOutput;
				_inspectorBody.Children(TextSection(label, preview, () => source.Slice(0, length), length > InspectorTextLimit));
				hasBody = true;
				liveOutputAdded = true;
			}
		}

		// 用户/内部注入的正文已经在输入区显示，不再抄一遍到输出区。
		var output = !liveOutputAdded && record.Kind is not (TrajectoryKind.User or TrajectoryKind.InternalPrompt)
			? TrajectoryText.OutputOf(record, InspectorTextLimit + 1)
			: string.Empty;
		if (output.Length > 0)
		{
			var label = record.Kind switch
			{
				TrajectoryKind.Thinking => Strings.TrajectoryFieldThinking,
				TrajectoryKind.SystemPrompt => Strings.TrajectoryFieldPrompt,
				TrajectoryKind.Tool => Strings.TrajectoryFieldResult,
				_ => Strings.TrajectoryFieldOutput,
			};
			// 几十 KB 的工具输出/提示词先只解显示需要的前缀，复制时再取全文。
			_inspectorBody.Children(TextSection(label, output,
				() => TrajectoryText.OutputOf(record),
				truncated: output.Length > InspectorTextLimit));
			hasBody = true;
		}
		else if (record.Detail is { Length: > 0 } detail &&
			record.Detail is not ("initial" or "update" or "snapshot"))
		{
			var detailLabel = record.Kind switch
			{
				TrajectoryKind.Compaction or TrajectoryKind.BranchSummary => Strings.TrajectoryFieldSummary,
				TrajectoryKind.ContextEdit => Strings.TrajectoryFieldReplacement,
				_ => Strings.TrajectoryFieldDetail,
			};
			_inspectorBody.Children(TextSection(detailLabel, detail));
			hasBody = true;
		}

		if (!hasBody && record.Kind == TrajectoryKind.Custom &&
			record.Entry is CustomEntry custom && custom.IsLazyData)
		{
			var loaded = custom.LoadData();
			if (loaded?.ToJsonString(PiJson.NodeOptions) is { Length: > 0 } dataText)
			{
				_inspectorBody.Children(TextSection(Strings.TrajectoryFieldDetail, dataText,
					truncated: dataText.Length > InspectorTextLimit));
			}
			else
			{
				_inspectorBody.Children(new TextBlock()
					.Text(Strings.TrajectoryLazyUnreadable)
					.FontSize(AppTheme.FontSizeMicro)
					.SubtleText()
					.TextWrapping(TextWrapping.Wrap)
					.Margin(new Thickness(0, AppTheme.Space2, 0, 0)));
			}

			hasBody = true;
		}

		if (!hasBody && record.Summary.Length > 0)
		{
			// 模型切换 / 思考档位 / 会话信息这类过程记录只有一行摘要：检查器也要能复制到它。
			_inspectorBody.Children(TextSection(Strings.TrajectoryFieldDetail, record.Summary));
		}
	}

	private void ShowPromptInspector(TrajectoryPromptSnapshot prompt)
	{
		if (prompt.Kind != "initial")
		{
			var lines = new List<string>(2);
			var sections = Strings.TrajectoryPromptChange(
				Strings.TrajectoryFieldSections,
				JoinNames(prompt.SectionsAdded),
				JoinNames(prompt.SectionsUpdated),
				JoinNames(prompt.SectionsRemoved));
			if (sections.Length > 0)
			{
				lines.Add(sections);
			}

			var tools = Strings.TrajectoryPromptChange(
				Strings.TrajectoryFieldTools,
				JoinNames(prompt.ToolsAdded),
				string.Empty,
				JoinNames(prompt.ToolsRemoved));
			if (tools.Length > 0)
			{
				lines.Add(tools);
			}

			if (lines.Count > 0)
			{
				_inspectorBody.Children(TextSection(Strings.TrajectoryFieldPromptChanges, string.Join("\n", lines)));
			}
		}

		if (prompt.Tools.Count > 0)
		{
			_inspectorBody.Children(TextSection(Strings.TrajectoryFieldTools, string.Join(", ", prompt.Tools)));
		}

		if (prompt.Truncated)
		{
			_inspectorBody.Children(new TextBlock()
				.Text(Strings.TrajectoryPromptTruncated)
				.FontSize(AppTheme.FontSizeMicro)
				.Role(AppStyles.RoleWarning)
				.TextWrapping(TextWrapping.Wrap)
				.Margin(new Thickness(0, AppTheme.Space2, 0, 0)));
		}

		_inspectorBody.Children(TextSection(Strings.TrajectoryFieldPrompt, prompt.Text,
			truncated: prompt.Text.Length > InspectorTextLimit));
	}

	private void ShowToolInput(TrajectoryRecord record, string input)
	{
		var details = ToolCallDetails.ForTrajectory(record, input);
		var structured = details.Fields.Count > 0 ||
			details.BlockText is { Length: > 0 } ||
			details.Todos.Count > 0 ||
			details.Exchanges.Count > 0;
		if (!structured)
		{
			// 解析失败或嵌套 JSON：直接显示原文，复制拿到的仍是完整原始参数。
			var display = details.Fallback is { Length: > 0 } fallback ? fallback : input;
			_inspectorBody.Children(TextSection(Strings.TrajectoryFieldInput, display,
				() => input, truncated: display.Length > InspectorTextLimit));
			return;
		}

		var fields = new StackPanel().Spacing(1).Margin(new Thickness(0, AppTheme.Space1, 0, 0));
		foreach (var field in details.Fields)
		{
			fields.Children(Field(field.Label, field.Value, mono: true));
		}

		_inspectorBody.Children(new StackPanel()
			.Spacing(2)
			.Margin(new Thickness(0, AppTheme.Space3, 0, 0))
			.Children(SectionHeader(Strings.TrajectoryFieldInput, () => Copy(input)), fields));

		if (details.BlockText is { Length: > 0 } block)
		{
			_inspectorBody.Children(TextSection(details.BlockLabel ?? Strings.ToolContentLabel, block,
				truncated: block.Length > InspectorTextLimit));
		}

		if (details.Todos.Count > 0)
		{
			var lines = details.Todos.Select(static todo => $"[{Strings.ToolTodoStatus(todo.Status)}] {todo.Text}");
			_inspectorBody.Children(TextSection(Strings.ToolPlanLabel, string.Join("\n", lines)));
		}

		if (details.Exchanges.Count > 0)
		{
			var lines = details.Exchanges.Select(static exchange => exchange.Answer is { Length: > 0 } answer
				? $"{exchange.Question}\n→ {answer}"
				: $"{exchange.Question}\n→ {Strings.TrajectoryAnswerUnanswered}");
			_inspectorBody.Children(TextSection(Strings.ToolQuestionLabel, string.Join("\n\n", lines)));
		}

		if (details.Fallback is { Length: > 0 } rawFallback)
		{
			_inspectorBody.Children(TextSection(Strings.ToolArgsLabel, rawFallback,
				() => input, truncated: rawFallback.Length > InspectorTextLimit));
		}
	}

	private static string JoinNames(IReadOnlyList<string> names) =>
		names.Count == 0 ? string.Empty : string.Join(", ", names);

	private static UIElement Field(string label, string value, bool mono)
	{
		var text = new TextBlock()
			.Text(value)
			.FontSize(AppTheme.FontSizeMicro)
			.PrimaryText()
			.TextWrapping(TextWrapping.Wrap);
		if (mono)
		{
			text.FontFamily(AppTheme.MonoFont);
		}

		return new Grid()
			.Columns(GridLength.Pixels(84), GridLength.Stars(1))
			.Margin(new Thickness(0, 1, 0, 1))
			.Children(
				new TextBlock().Text(label).FontSize(AppTheme.FontSizeMicro).SubtleText().Column(0),
				text.Column(1));
	}

	private UIElement SectionHeader(string label, Func<bool?> copy)
	{
		var button = CopyFeedback.Button(Strings.TrajectoryCopy, copy, size: 12);
		button.Width(24).Height(24);
		return new DockPanel().LastChildFill()
			.Children(button.DockRight(),
				new TextBlock()
					.Text(label)
					.FontSize(AppTheme.FontSizeMicro)
					.FontWeight(FontWeight.SemiBold)
					.SubtleText()
					.VerticalAlignment(VerticalAlignment.Center));
	}

	private UIElement TextSection(string label, string text, Func<string>? fullText = null, bool truncated = false)
	{
		// 模型输出/系统提示可能是几百 KB：检查器只渲染前缀，复制按钮仍拿全文。
		// 不截断的话一次 TextBlock 测量就会把面板拖住。
		var display = !truncated && text.Length <= InspectorTextLimit
			? text
			: string.Concat(text.AsSpan(0, Math.Min(text.Length, InspectorTextLimit)), "\n", Strings.TrajectoryTextTruncated);
		var header = SectionHeader(label, () => Copy(fullText?.Invoke() ?? text));
		// 用有界 MultiLineTextBox，不在检查器里再套 ScrollViewer：嵌套的 SmoothScrollViewer
		// 会把滚轮判给外层（检查点页修过同一个问题）。文本框也不装 SmoothScrolling：
		// 它嵌在检查器的平滑视口里，平滑控制器接管滚轮后要经滚动条回写文本偏移，
		// 嵌套场景算不出余量，滚轮会被吞掉。文本控件内建的滚轮处理直接写偏移，
		// 内容超过 200 DIP 才内部滚动。
		var body = MessageText.Create(display, muted: true, mono: true, fontSize: AppTheme.FontSizeMicro,
				smoothScroll: false)
			.MaxHeight(InspectorTextMaxHeight);
		var box = new Border()
			.StyleName(AppStyles.Card)
			.CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space2))
			.Margin(new Thickness(0, 0, 0, AppTheme.Space1))
			.Child(body);
		return new StackPanel()
			.Spacing(2)
			.Margin(new Thickness(0, AppTheme.Space3, 0, 0))
			.Children(header, box);
	}

	private bool Copy(string text) => CopyFeedback.TryCopy(text);

	private static void ScheduleAfterLayout(Action action)
	{
		if (!Application.IsRunning || Application.Current.Dispatcher is not { } dispatcher)
		{
			if (Application.IsRunning)
			{
				action();
			}

			return;
		}

		dispatcher.BeginInvoke(DispatcherPriority.Render, action);
	}

	private static Button LinkButton(string text, Action action) => LinkButton(new TextBlock()
		.Text(text)
		.FontSize(AppTheme.FontSizeMicro)
		.AccentText()
		.VerticalAlignment(VerticalAlignment.Center), action);

	private static Button LinkButton(TextBlock label, Action action) => new Button()
		.StyleName(AppStyles.GhostButton)
		.Height(22)
		.MinHeight(22)
		.Padding(new Thickness(AppTheme.Space1, 0, AppTheme.Space1, 0))
		.VerticalAlignment(VerticalAlignment.Center)
		.Content(label)
		.OnClick(action);

	private static SourceSignature SignatureOf(TrajectorySource source)
	{
		var last = source.Entries.Count > 0 ? source.Entries[^1] : null;
		var live = source.LiveRows.Count > 0 ? source.LiveRows[^1] : null;
		// 流式摘要通常在 2048 个原始字符内就凑满 96 个可见字符，超过后不再因正文增长重建，
		// 很长的单轮会话从每秒重建整轮降到只在落盘或工具结果变化时重建。
		return new SourceSignature(
			source.Entries.Count,
			last?.Id,
			last?.Timestamp,
			source.LiveRows.Count,
			live?.Timestamp,
			live is null ? 0 : Math.Min(live.TextLength, 2048) / 64,
			live is null ? 0 : Math.Min(live.ThinkingLength, 2048) / 64,
			live?.ThinkingStartedAt,
			live?.ThinkingEndedAt,
			live?.IsThinking == true,
			source.Busy,
			source.ThinkingTimingsRevision);
	}

	private readonly record struct SourceSignature(
		int EntryCount,
		string? LastEntryId,
		string? LastEntryTimestamp,
		int LiveRowCount,
		long? LiveTimestamp,
		int LiveTextBuckets,
		int LiveThinkingBuckets,
		long? LiveThinkingStartedAt,
		long? LiveThinkingEndedAt,
		bool LiveIsThinking,
		bool Busy,
		long ThinkingTimingsRevision);

	private static string LaneLabel(TrajectoryLane lane) => lane switch
	{
		TrajectoryLane.Input => Strings.TrajectoryLaneInput,
		TrajectoryLane.Tools => Strings.TrajectoryLaneTools,
		TrajectoryLane.Process => Strings.TrajectoryLaneProcess,
		_ => Strings.TrajectoryLaneModel,
	};
	internal static Color LaneColor(AppPalette palette, TrajectoryLane lane) => lane switch
	{
		// 输入是「纬线」本身：跟随主强调色；模型用信息色，工具是中性灰，过程与思考同属紫色语义。
		TrajectoryLane.Input => palette.Accent,
		TrajectoryLane.Model => palette.Info,
		TrajectoryLane.Tools => palette.TextMuted,
		_ => palette.Thinking,
	};

	private static string KindLabel(TrajectoryRecord record) => record.Kind switch
	{
		TrajectoryKind.User => record.IsInitialPrompt ? Strings.TrajectoryKindInitialPrompt : Strings.TrajectoryKindUser,
		TrajectoryKind.Assistant => Strings.TrajectoryKindAssistant,
		TrajectoryKind.Thinking => Strings.TrajectoryKindThinking,
		TrajectoryKind.Tool => Strings.TrajectoryKindTool,
		TrajectoryKind.Error => Strings.TrajectoryKindError,
		TrajectoryKind.SystemPrompt => record.Detail == "initial"
			? Strings.TrajectoryKindSystemPromptInitial
			: record.Detail == "update"
				? Strings.TrajectoryKindSystemPromptUpdate
				: record.Detail == "snapshot"
					? Strings.TrajectoryKindSystemPromptSnapshot
					: Strings.TrajectoryKindSystemPrompt,
		TrajectoryKind.ModelChange => Strings.TrajectoryKindModelChange,
		TrajectoryKind.ThinkingChange => Strings.TrajectoryKindThinkingChange,
		TrajectoryKind.Compaction => Strings.TrajectoryKindCompaction,
		TrajectoryKind.BranchSummary => Strings.TrajectoryKindBranchSummary,
		TrajectoryKind.Usage => Strings.TrajectoryKindUsage,
		TrajectoryKind.Custom => Strings.TrajectoryKindCustom,
		TrajectoryKind.SessionInfo => Strings.TrajectoryKindSessionInfo,
		TrajectoryKind.ContextEdit => Strings.TrajectoryKindContextEdit,
		TrajectoryKind.InternalPrompt => Strings.TrajectoryKindInternalPrompt,
		TrajectoryKind.Label => Strings.TrajectoryKindLabel,
		_ => Strings.TrajectoryKindUnknown,
	};

	private static string KindRole(TrajectoryRecord record) => record.Kind switch
	{
		TrajectoryKind.Thinking => AppStyles.RoleThinking,
		TrajectoryKind.Error => AppStyles.RoleError,
		TrajectoryKind.Tool => AppStyles.RoleMuted,
		TrajectoryKind.SystemPrompt => AppStyles.RoleInfo,
		TrajectoryKind.Assistant or TrajectoryKind.User => AppStyles.RolePrimary,
		_ => AppStyles.RoleSubtle,
	};

	private static string RowSummary(TrajectoryRecord record)
	{
		if (record.Summary.Length == 0)
		{
			return Strings.TrajectoryUnknownDuration;
		}

		return record.Kind == TrajectoryKind.Tool && record.ToolName is { Length: > 0 } name
			? $"{name} · {record.Summary}"
			: record.Summary;
	}

	private static string TimeLabel(TrajectoryRecord record)
	{
		if (record.InFlight)
		{
			return Strings.TrajectoryInFlight;
		}

		return record.DurationMs is { } measured
			? TrajectoryFormat.Duration(measured)
			: TrajectoryFormat.Clock(record.StartedAt);
	}

	private static string StatusLabel(string status) => status switch
	{
		"running" => Strings.TrajectoryStatusRunning,
		"done" or "stop" => Strings.TrajectoryStatusDone,
		"error" => Strings.TrajectoryStatusError,
		"pending" => Strings.TrajectoryStatusPending,
		"length" => Strings.TrajectoryStatusLength,
		"toolUse" => Strings.TrajectoryStatusToolUse,
		"aborted" => Strings.TrajectoryStatusAborted,
		"deferred" => Strings.TrajectoryStatusDeferred,
		"stopped" => Strings.TrajectoryStatusStopped,
		_ => status,
	};
}

/// 概览泳道：四条 lane 上按时间布刻度，点击刻度选中记录，拖选时间区间、滚轮缩放、双击清除。
/// 与 PiDeck 的轨迹概览同义；只画数据，不建控件，几百条记录也不会变成几百个可命中的按钮。
internal sealed class TrajectoryOverview : FrameworkElement
{
	public const double LaneHeight = 15;

	private const double MinDragDistance = 4;

	private const double MinZoomSpanMs = 40;

	private const double ZoomStep = 0.8;

	private static readonly TrajectoryLane[] LaneOrder =
	[TrajectoryLane.Input, TrajectoryLane.Model, TrajectoryLane.Tools, TrajectoryLane.Process];

	private readonly List<Bucket> _buckets = [];
	private readonly List<TrajectoryRecord>[] _laneRecords = [[], [], [], []];
	private TrajectoryModel? _model;
	private TrajectoryRecord? _selected;
	private long _domainStart;
	private long _domainEnd;
	private string? _selectedId;

	private static readonly Comparison<TrajectoryRecord> StartedComparison =
		static (left, right) => left.StartedAt.CompareTo(right.StartedAt);

	private bool HasRecords => _model is { RecordCount: > 0 };
	private long? _rangeStart;
	private long? _rangeEnd;
	private bool _pressed;
	private bool _dragging;
	private double _dragOriginX;
	private double _dragCurrentX;
	private string? _pendingTickId;

	public TrajectoryOverview()
	{
		Cursor = CursorType.Hand;
		Height = LaneHeight * LaneOrder.Length;
	}

	public event Action<string>? RecordSelected;

	public event Action<TrajectoryTimeRange>? RangeSelected;

	public event Action? RangeCleared;

	internal TrajectoryTimeRange? RangeForTests => CurrentRange();

	public void SetData(TrajectoryModel model, TrajectoryRecord? selected)
	{
		// 尾重建只换最后几轮：lane 里保留复用轮，只摘旧尾、并把新尾并进已排序的 lane。
		var dataChanged = !ReferenceEquals(_model?.Turns, model.Turns);
		if (dataChanged)
		{
			if (_model is not null && model.ReusesPrefixOf(_model))
			{
				UpdateLanesIncremental(model.Turns, model.FirstChangedTurn);
			}
			else
			{
				RebuildLanes(model.Turns);
			}
		}

		var selectedChanged = !ReferenceEquals(_selected, selected) ||
			!string.Equals(_selectedId, selected?.Id, StringComparison.Ordinal);
		var domainChanged = _domainStart != model.DomainStart || _domainEnd != model.DomainEnd;
		_model = model;
		_selected = selected;
		_selectedId = selected?.Id;
		_domainStart = model.DomainStart;
		_domainEnd = model.DomainEnd;
		if (dataChanged || selectedChanged || domainChanged)
		{
			InvalidateVisual();
		}
	}

	private void RebuildLanes(IReadOnlyList<TrajectoryTurn> turns)
	{
		foreach (var lane in _laneRecords)
		{
			lane.Clear();
		}

		AddTurnsToLanes(turns, 0);
		foreach (var lane in _laneRecords)
		{
			lane.Sort(StartedComparison);
		}

		_buckets.Clear();
	}

	private void UpdateLanesIncremental(IReadOnlyList<TrajectoryTurn> turns, int changedFrom)
	{
		// 先把旧尾从四条已排序 lane 里就地滤掉，再把新尾按 lane 补回。
		foreach (var lane in _laneRecords)
		{
			var write = 0;
			for (var read = 0; read < lane.Count; read++)
			{
				var record = lane[read];
				if (record.TurnIndex < changedFrom)
				{
					lane[write++] = record;
				}
			}

			if (write < lane.Count)
			{
				lane.RemoveRange(write, lane.Count - write);
			}
		}

		Span<int> tailStarts = stackalloc int[4];
		for (var index = 0; index < _laneRecords.Length; index++)
		{
			tailStarts[index] = _laneRecords[index].Count;
		}

		AddTurnsToLanes(turns, changedFrom);
		for (var index = 0; index < _laneRecords.Length; index++)
		{
			var lane = _laneRecords[index];
			var from = tailStarts[index];
			if (from >= lane.Count)
			{
				continue;
			}

			// 正常一条新记录按时间追加在末尾；迟到时间戳（思考起止补录）才排尾段，
			// 只有尾段仍跨过前缀边界时才整条重排。
			var sorted = from == 0 || lane[from - 1].StartedAt <= lane[from].StartedAt;
			if (sorted)
			{
				for (var item = from + 1; item < lane.Count; item++)
				{
					if (lane[item - 1].StartedAt > lane[item].StartedAt)
					{
						sorted = false;
						break;
					}
				}
			}

			if (!sorted)
			{
				lane.Sort(StartedComparison);
			}
		}

		_buckets.Clear();
	}

	private void AddTurnsToLanes(IReadOnlyList<TrajectoryTurn> turns, int from)
	{
		for (var index = from; index < turns.Count; index++)
		{
			foreach (var record in turns[index].Records)
			{
				_laneRecords[(int)record.Lane].Add(record);
			}
		}
	}

	public void SetRange(TrajectoryTimeRange? range)
	{
		var start = range?.Start;
		var end = range?.End;
		if (_rangeStart == start && _rangeEnd == end)
		{
			return;
		}

		_rangeStart = start;
		_rangeEnd = end;
		InvalidateVisual();
	}

	protected override Size MeasureContent(Size availableSize) =>
		new(double.IsFinite(availableSize.Width) ? availableSize.Width : 320, LaneHeight * LaneOrder.Length);

	protected override void OnThemeChanged(Theme oldTheme, Theme newTheme) => InvalidateVisual();

	protected override void OnMouseDown(MouseEventArgs args)
	{
		if (!HasRecords || args.Button != MouseButton.Left)
		{
			return;
		}

		var position = args.GetPosition(this);
		if (args.ClickCount >= 2)
		{
			args.Handled = true;
			DoubleClick();
			return;
		}

		PointerDown(position.X, position.Y);
		if (FindVisualRoot() is Window window)
		{
			window.CaptureMouse(this, OnCaptureLost);
		}

		args.Handled = true;
	}

	protected override void OnMouseMove(MouseEventArgs args)
	{
		base.OnMouseMove(args);
		if (!_pressed)
		{
			return;
		}

		PointerMove(args.GetPosition(this).X);
		if (_dragging)
		{
			args.Handled = true;
		}
	}

	protected override void OnMouseUp(MouseEventArgs args)
	{
		base.OnMouseUp(args);
		if (!_pressed)
		{
			return;
		}

		PointerUp(args.GetPosition(this).X);
		if (FindVisualRoot() is Window window)
		{
			window.ReleaseMouseCapture();
		}

		args.Handled = true;
	}

	protected override void OnMouseDoubleClick(MouseEventArgs args)
	{
		base.OnMouseDoubleClick(args);
		if (!HasRecords || args.Button != MouseButton.Left)
		{
			return;
		}

		args.Handled = true;
		DoubleClick();
	}

	protected override void OnMouseWheel(MouseWheelEventArgs args)
	{
		base.OnMouseWheel(args);
		if (!HasRecords || args.Delta.Y == 0)
		{
			return;
		}

		args.Handled = true;
		WheelAt(args.GetPosition(this).X, args.Delta.Y);
	}

	/// 无头测试没有窗口坐标：指针逻辑收在这些局部坐标入口，真实鼠标事件只负责换算。
	internal void PointerDown(double x, double y, int clickCount = 1)
	{
		if (!HasRecords)
		{
			return;
		}

		if (clickCount >= 2)
		{
			DoubleClick();
			return;
		}

		_pressed = true;
		_dragging = false;
		_dragOriginX = x;
		_dragCurrentX = x;
		_pendingTickId = TickNear(x, y);
	}

	internal void PointerMove(double x)
	{
		if (!_pressed)
		{
			return;
		}

		if (!_dragging && Math.Abs(x - _dragOriginX) >= MinDragDistance && _domainEnd > _domainStart)
		{
			_dragging = true;
			_pendingTickId = null;
		}

		if (_dragging)
		{
			_dragCurrentX = x;
			InvalidateVisual();
		}
	}

	internal void PointerUp(double x)
	{
		if (!_pressed)
		{
			return;
		}

		_pressed = false;
		if (_dragging)
		{
			_dragging = false;
			_dragCurrentX = x;
			var range = DraftRange();
			_pendingTickId = null;
			InvalidateVisual();
			if (range is { } selected && selected.End > selected.Start && _domainEnd > _domainStart)
			{
				RangeSelected?.Invoke(selected);
			}

			return;
		}

		var pending = _pendingTickId;
		_pendingTickId = null;
		if (pending is not null)
		{
			RecordSelected?.Invoke(pending);
		}
	}

	internal void DoubleClick()
	{
		_pressed = false;
		_dragging = false;
		_pendingTickId = null;
		if (_rangeStart is null && _rangeEnd is null)
		{
			return;
		}

		_rangeStart = null;
		_rangeEnd = null;
		InvalidateVisual();
		RangeCleared?.Invoke();
	}

	internal void WheelAt(double x, double deltaY)
	{
		if (!HasRecords || deltaY == 0 || _domainEnd <= _domainStart)
		{
			return;
		}

		var domainSpan = _domainEnd - _domainStart;
		var current = CommittedRange();
		var start = current?.Start ?? _domainStart;
		var end = current?.End ?? _domainEnd;
		if (end <= start)
		{
			start = _domainStart;
			end = _domainEnd;
		}

		var currentSpan = Math.Max(1, end - start);
		// MewUI 的滚轮向上为正：向上滚放大（区间变窄），向下滚缩小。
		var factor = Math.Pow(ZoomStep, Math.Clamp(deltaY, -4, 4));
		var newSpan = Math.Clamp(currentSpan * factor, Math.Min(MinZoomSpanMs, (double)domainSpan), domainSpan);
		if (newSpan >= domainSpan - 0.5)
		{
			if (current is null)
			{
				return;
			}

			_rangeStart = null;
			_rangeEnd = null;
			InvalidateVisual();
			RangeCleared?.Invoke();
			return;
		}

		var anchor = Math.Clamp(TimeAt(x), start, end);
		var fraction = (anchor - start) / (double)currentSpan;
		var newStart = Math.Clamp(anchor - newSpan * fraction, _domainStart, _domainEnd - newSpan);
		var startMs = Math.Clamp((long)Math.Round(newStart), _domainStart, _domainEnd - 1);
		var endMs = Math.Clamp((long)Math.Round(newStart + newSpan), startMs + 1, _domainEnd);

		if (startMs == _rangeStart && endMs == _rangeEnd)
		{
			return;
		}

		_rangeStart = startMs;
		_rangeEnd = endMs;
		InvalidateVisual();
		RangeSelected?.Invoke(new TrajectoryTimeRange(startMs, endMs));
	}

	private void OnCaptureLost()
	{
		if (!_pressed && !_dragging)
		{
			return;
		}

		_pressed = false;
		_dragging = false;
		_pendingTickId = null;
		InvalidateVisual();
	}

	internal TrajectoryTimeRange? CurrentRange() => _dragging ? DraftRange() : CommittedRange();

	private TrajectoryTimeRange? CommittedRange() =>
		_rangeStart is { } start && _rangeEnd is { } end ? TrajectoryTimeRange.Between(start, end) : null;

	private TrajectoryTimeRange? DraftRange()
	{
		if (_domainEnd <= _domainStart)
		{
			return null;
		}

		return TrajectoryTimeRange.Between(TimeAt(_dragOriginX), TimeAt(_dragCurrentX));
	}

	private string? TickNear(double x, double y)
	{
		var index = Math.Clamp((int)(y / LaneHeight), 0, LaneOrder.Length - 1);
		var lane = LaneOrder[index];
		var buckets = BuildBuckets(lane);
		Bucket? nearest = null;
		var distance = double.MaxValue;
		foreach (var bucket in buckets)
		{
			var delta = Math.Abs(XOf(bucket.X, Bounds.Width) - x);
			if (delta >= distance)
			{
				continue;
			}

			distance = delta;
			nearest = bucket;
		}

		return nearest is { } hit && distance <= 8 ? hit.RecordId : null;
	}

	private long TimeAt(double x)
	{
		if (_domainEnd <= _domainStart)
		{
			return _domainStart;
		}

		var width = Math.Max(1, Bounds.Width - 16);
		var ratio = Math.Clamp((x - 8) / width, 0, 1);
		return _domainStart + (long)Math.Round(ratio * (_domainEnd - _domainStart));
	}

	protected override void OnRender(IGraphicsContext context)
	{
		var box = Bounds;
		if (box.Width < 16 || box.Height < LaneHeight)
		{
			return;
		}

		var palette = AppTheme.For(Theme);
		var scale = context.DpiScale > 0 ? context.DpiScale : 1;
		var tickWidth = Math.Max(1 / scale, Snap(3, scale));
		var tickHeight = Math.Max(1 / scale, Snap(6, scale));
		var ringPadding = Math.Max(1 / scale, Snap(1, scale));
		context.FillRoundedRectangle(box, AppTheme.RadiusXs, AppTheme.RadiusXs, palette.CardBackgroundAlt.WithAlpha(0x66));
		for (var index = 1; index < LaneOrder.Length; index++)
		{
			var y = Snap(box.Y + index * LaneHeight, scale);
			context.DrawLine(new Point(box.X + 2, y), new Point(box.Right - 2, y), palette.BorderSubtle.WithAlpha(0x66), 1, pixelSnap: true);
		}

		if (CurrentRange() is { } range && _domainEnd > _domainStart)
		{
			var left = Snap(box.X + XOf(RatioOf(range.Start), box.Width), scale);
			var right = Snap(box.X + XOf(RatioOf(range.End), box.Width), scale);
			if (right > left)
			{
				context.FillRectangle(new Rect(left, box.Y + 1, right - left, box.Height - 2), palette.Accent.WithAlpha(0x24));
				context.DrawLine(new Point(left, box.Y + 1), new Point(left, box.Bottom - 1), palette.Accent.WithAlpha(0x99), 1, pixelSnap: true);
				context.DrawLine(new Point(right, box.Y + 1), new Point(right, box.Bottom - 1), palette.Accent.WithAlpha(0x99), 1, pixelSnap: true);
			}
		}

		if (SelectedRecord() is { } selected)
		{
			var x = Snap(box.X + XOf(RatioOf(selected.StartedAt), box.Width), scale);
			context.DrawLine(new Point(x, box.Y + 2), new Point(x, box.Bottom - 2), palette.Accent.WithAlpha(0x40), 1, pixelSnap: true);
		}

		if (!HasRecords)
		{
			return;
		}

		for (var index = 0; index < LaneOrder.Length; index++)
		{
			var lane = LaneOrder[index];
			var center = box.Y + index * LaneHeight + LaneHeight / 2;
			var color = TrajectoryView.LaneColor(palette, lane);
			var buckets = BuildBuckets(lane);
			// 先画普通刻度，再画选中框：选中框不能被同 lane 后画的刻度压掉右边框。
			foreach (var bucket in buckets)
			{
				if (bucket.Selected)
				{
					continue;
				}

				// 小刻度按设备像素对齐并画方角：3×6 DIP 的圆角矩形在 1x/2x 屏上都会被
				// 抗锯齿糊成一团，轨迹概览看起来就“发虚”。
				var left = Snap(box.X + XOf(bucket.X, box.Width), scale);
				var top = Snap(center - tickHeight / 2, scale);
				context.FillRectangle(new Rect(left, top, tickWidth, tickHeight), color);
			}

			foreach (var bucket in buckets)
			{
				if (!bucket.Selected)
				{
					continue;
				}

				// 选中框由「白色外框 + 1 DIP 底色间隔 + 刻度本体」组成：
				// 输入泳道本身是近白色，只有外框没有间隔时右边框会和刻度糊在一起。
				var left = Snap(box.X + XOf(bucket.X, box.Width), scale);
				var top = Snap(center - tickHeight / 2, scale);
				context.FillRectangle(
					new Rect(left - ringPadding * 2, top - ringPadding * 2,
						tickWidth + ringPadding * 4, tickHeight + ringPadding * 4),
					palette.TextPrimary);
				context.FillRectangle(
					new Rect(left - ringPadding, top - ringPadding, tickWidth + ringPadding * 2, tickHeight + ringPadding * 2),
					palette.CardBackgroundAlt);
				context.FillRectangle(new Rect(left, top, tickWidth, tickHeight), color);
			}
		}
	}

	private static double Snap(double value, double scale) =>
		Math.Round(value * scale, MidpointRounding.AwayFromZero) / scale;

	private TrajectoryRecord? SelectedRecord() => _selected;

	private double RatioOf(long at)
	{
		var span = Math.Max(1, _domainEnd - _domainStart);
		return Math.Clamp((at - _domainStart) / (double)span, 0, 1);
	}

	private static double XOf(double ratio, double width) => 8 + ratio * Math.Max(1, width - 16);

	private List<Bucket> BuildBuckets(TrajectoryLane lane)
	{
		_buckets.Clear();
		var width = Math.Max(1, Bounds.Width - 8);
		// 刻度间距至少 5 DIP：方角 3 DIP 的刻度之间留出 2 DIP，1x 屏也不会粘成一片。
		var perLane = Math.Max(1, Math.Min(160, (int)(width / 5)));
		var laneRecords = _laneRecords[(int)lane];
		if (laneRecords.Count == 0)
		{
			return _buckets;
		}

		var count = Math.Min(perLane, laneRecords.Count);
		for (var index = 0; index < count; index++)
		{
			var from = (int)(index * (long)laneRecords.Count / count);
			var to = Math.Max(from + 1, (int)((index + 1) * (long)laneRecords.Count / count));
			to = Math.Min(to, laneRecords.Count);
			var representative = laneRecords[to - 1];
			_buckets.Add(new Bucket(representative.Id, representative.StartedAt, RatioOf(representative.StartedAt),
				to - from, representative.Id == _selectedId));
		}

		// 选中项没有落在任何桶的代表上时补一格：点击概览永远能找到当前记录。
		if (_selected is { } selected && selected.Lane == lane &&
			!_buckets.Exists(bucket => bucket.RecordId == selected.Id))
		{
			_buckets.Add(new Bucket(selected.Id, selected.StartedAt, RatioOf(selected.StartedAt), 1, true));
		}

		return _buckets;
	}

	private readonly record struct Bucket(string RecordId, long StartedAt, double X, int Count, bool Selected);
}
