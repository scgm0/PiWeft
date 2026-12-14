using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.CodingAgent.Stats;

namespace PiWeft.Desktop;

/// 使用统计面板：汇总条、活动热力图、周期趋势、模型占比与明细。
/// 扫描通过共享 UsageStatsCache 在后台线程执行；换周期只重算切片，不重扫会话。
internal sealed class UsageStatsPanel
{
	private enum Period
	{
		Day,
		Week,
		Month,
		All,
	}

	private readonly Func<string> _sessionsRoot;
	private readonly Func<string, string, ModelCostRates?> _rates;
	private readonly UsageStatsCache _cache;
	private readonly StackPanel _root = new();
	private readonly StackPanel _staticBody = new();
	private readonly StackPanel _rangeBody = new();
	// 日详情单独一格容器：点热力格只换这块，不重建 364 个格子与汇总条。
	private readonly StackPanel _dayBody = new();
	private readonly Dictionary<string, Border> _heatCells = [with(StringComparer.Ordinal)];
	private UsageStatsSlice? _previous;
	private readonly TextBlock _source = new();
	private readonly TextBlock _lastRefresh = new();
	private readonly Button _refresh;
	private readonly Button _copy;
	private readonly TextBlock _copyLabel = new();
	private readonly DispatcherTimer? _poll;
	private UsageStatsReport? _report;
	private UsageStatsSlice? _lifetime;
	private UsageStatsSlice? _slice;
	private string? _selectedDay;
	private string? _error;
	private Period _period = Period.Week;
	private DateOnly _anchor = DateOnly.FromDateTime(DateTime.Now);
	private CancellationTokenSource? _abort;
	private int _generation;
	private bool _busy;
	private bool _open = true;
	private DateOnly _sliceDay = DateOnly.FromDateTime(DateTime.Now);
	private DateTimeOffset? _refreshedAt;
	private bool _positioned;
	private int _copyGeneration;

	public UsageStatsPanel(Func<string> sessionsRoot, Func<string, string, ModelCostRates?>? rates = null, UsageStatsCache? cache = null)
	{
		_sessionsRoot = sessionsRoot;
		_rates = rates ?? ((_, _) => null);
		_cache = cache ?? new UsageStatsCache();
		_refresh = AppIcons.TextButton("refresh-cw", Strings.UsageStatsRefresh, () => _ = RefreshAsync());
		_copyLabel.Text(Strings.UsageStatsCopy).FontSize(AppTheme.FontSizeControl).PrimaryText()
			.VerticalAlignment(VerticalAlignment.Center);
		_copy = new Button().Ghost().OnClick(Copy).HoverTip(Strings.UsageStatsCopyHint)
			.Content(new StackPanel().Orientation(Orientation.Horizontal)
				.VerticalAlignment(VerticalAlignment.Center).Spacing(6)
				.Children(AppIcons.Icon("copy", AppStyles.RolePrimary, 14), _copyLabel));
		_source.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap)
			.HoverTip(Strings.UsageStatsTooltip);
		_lastRefresh.FontSize(AppTheme.FontSizeMicro).FaintText().VerticalAlignment(VerticalAlignment.Center);
		_staticBody.Spacing(AppTheme.Space3);
		_rangeBody.Spacing(AppTheme.Space3);
		_root.Spacing(AppTheme.Space3).MaxWidth(960)
			.Children(_source, _staticBody, _rangeBody, Footer());
		// 面板停在设置页时数字不冻结：增量扫描无变化时只要 2 ms，60 秒一次比等用户手动刷新更省事。
		if (Application.IsRunning)
		{
			_poll = new DispatcherTimer(TimeSpan.FromSeconds(60));
			_poll.Tick += () => _ = RefreshIfStaleAsync();
		}

		Render();
	}

	public UIElement View => _root;

	public void ApplyTheme() => AppStyles.ApplyTextColors(_root);

	/// <summary>取消在途扫描，但保留已渲染的数据；重新进入分区时再刷新。</summary>
	public void Cancel()
	{
		_generation++;
		var abort = _abort;
		_abort = null;
		Cancellation.CancelQuietly(abort);
		abort?.Dispose();
		_busy = false;
		_poll?.Stop();
		UpdateFooter();
	}

	public void Close()
	{
		_open = false;
		Cancel();
	}

	/// <summary>进入页面时让共享缓存核对一遍文件；没变就不重读内容。</summary>
	public Task RefreshIfStaleAsync()
	{
		if (_busy)
		{
			return Task.CompletedTask;
		}

		return RefreshCoreAsync(force: false);
	}

	/// <summary>手动刷新绕过缓存，强制重扫。</summary>
	public Task RefreshAsync() => RefreshCoreAsync(force: true);

	private async Task RefreshCoreAsync(bool force)
	{
		if (!_open)
		{
			return;
		}

		var generation = ++_generation;
		Cancellation.CancelQuietly(_abort);
		_abort?.Dispose();
		var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		_abort = cancellation;
		_busy = true;
		var hadError = _error is not null;
		_error = null;
		UpdateFooter();
		if (_report is null || hadError)
		{
			Render();
		}

		UsageStatsCacheResult? result = null;
		string? error = null;
		try
		{
			var root = _sessionsRoot();
			result = await _cache.GetAsync(root, _rates, force, cancellation.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			error = Strings.UsageStatsTimeout;
		}
		catch (Exception ex)
		{
			error = ex.Message;
		}

		void Complete()
		{
			cancellation.Dispose();
			if (!_open || generation != _generation)
			{
				return;
			}

			_abort = null;
			_busy = false;
			if (result is { } loaded)
			{
				ApplyReport(loaded.Report, loaded.RefreshedAt);
				_poll?.Start();
				return;
			}

			_error = error ?? Strings.UsageStatsUnavailable;
			Render();
		}

		var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
		if (dispatcher is null || dispatcher.IsOnUIThread)
		{
			Complete();
		}
		else
		{
			dispatcher.BeginInvoke(Complete);
		}
	}

	private void ApplyReport(UsageStatsReport report, DateTimeOffset refreshedAt)
	{
		if (ReferenceEquals(report, _report) && _refreshedAt == refreshedAt)
		{
			var previousDay = _sliceDay;
			var today = Today();
			if (today != previousDay)
			{
				// 缓存命中但跨过了午夜：连续天数、峰值与区间边界都得按新的今天重算。
				InvalidateSlices();
				Render();
			}
			else
			{
				UpdateFooter();
			}

			return;
		}

		InvalidateSlices();
		_report = report;
		_error = null;
		_refreshedAt = refreshedAt;
		if (!_positioned)
		{
			_positioned = true;
			PositionToLatestUsage();
		}

		// 缓存的报告可能已经不含选中的那一天；留着只会显示一张空卡。
		if (_selectedDay is { Length: > 0 } day && UsageStats.DayUsage(report, day) is null)
		{
			_selectedDay = null;
		}

		Render();
	}

	/// <summary>
	/// 首次载入时把锚点挪到最近有数据的周期：今天没用过不该让设置页看起来是空的。
	/// 只在第一份报告上做一次，之后翻页是用户的意图，不抢回来。
	/// </summary>
	private void PositionToLatestUsage()
	{
		if (_report is not { Days.Count: > 0 } report || _period == Period.All)
		{
			return;
		}

		InvalidateSlices();
		if (SliceForPeriod().Totals.Tokens > 0)
		{
			return;
		}

		if (DateOnly.TryParseExact(report.Days[^1].Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
			System.Globalization.DateTimeStyles.None, out var latest))
		{
			_anchor = latest;
			InvalidateSlices();
		}
	}

	/// <summary>仅供测试：直接套用一份失败状态，不启动扫描。</summary>
	internal void Fail(string error)
	{
		InvalidateSlices();
		_report = null;
		_error = error;
		_busy = false;
		Render();
	}

	/// <summary>仅供测试：直接套用一份报告，不启动扫描。</summary>
	internal void Apply(UsageStatsReport report, DateTimeOffset refreshedAt)
	{
		InvalidateSlices();
		_report = report;
		_error = null;
		_refreshedAt = refreshedAt;
		if (!_positioned)
		{
			_positioned = true;
			PositionToLatestUsage();
		}

		_busy = false;
		Render();
	}

	/// <summary>仅供测试：选择某一天，等同于点击热力格。</summary>
	internal void SelectDayForTest(string? day) => SelectDay(day);

	private Element Footer()
	{
		return new DockPanel().LastChildFill()
			.Margin(new Thickness(0, AppTheme.Space2, 0, 0))
			.Children(_refresh.DockRight(), _copy.DockRight(), _lastRefresh);
	}

	private void UpdateFooter()
	{
		_lastRefresh.Text(_busy
			? Strings.UsageStatsLoading
			: _refreshedAt is { } refreshedAt ? Strings.UsageStatsLastRefresh(UsageStatsFormat.RefreshTime(refreshedAt)) : string.Empty);
		_refresh.IsEnabled = !_busy;
		_copy.IsEnabled = _report is not null;
	}

	private void UpdateSource()
	{
		var source = Strings.UsageStatsSourceHint;
		if (_report is { } report)
		{
			source += " " + Strings.UsageStatsSessionSummary(report.Sessions, report.Turns);
			if (report.Truncated)
			{
				source += " " + Strings.UsageStatsTruncatedHint;
			}
		}

		_source.Text(source);
	}

	private void Render()
	{
		RenderStatic();
		RenderRange();
		UpdateSource();
		UpdateFooter();
	}

	// 汇总条与热力图只跟扫描结果走；换周期只重建下半页，364 个热力格不必每次释放重排。
	private void RenderStatic()
	{
		Clear(_staticBody);
		_heatCells.Clear();
		var today = Today();
		var lifetime = Lifetime(today);
		_staticBody.Children(SummaryStrip(lifetime, _report?.LongestSessionMs ?? 0));
		if (_report is { } report && lifetime is { Totals.Tokens: > 0 })
		{
			_staticBody.Children(HeatmapCard(report, today));
			_staticBody.Children(_dayBody);
			RenderDayDetail();
		}
	}

	/// <summary>只重建当天明细卡；选中态由热力格自己的边框表现。</summary>
	private void RenderDayDetail()
	{
		Clear(_dayBody);
		if (_report is { } report && _selectedDay is { Length: > 0 } day &&
			UsageStats.DayUsage(report, day) is { } detail)
		{
			_dayBody.Children(DayDetailCard(detail));
		}
	}

	private void RenderRange()
	{
		Clear(_rangeBody);
		_rangeBody.Children(PeriodHeader());
		if (_error is { Length: > 0 } error)
		{
			_rangeBody.Children(ErrorNotice(error));
		}

		if (_report is null)
		{
			_rangeBody.Children(_busy
				? EmptyState(Strings.UsageStatsLoadingTitle, Strings.UsageStatsLoadingDescription)
				: EmptyState(Strings.UsageStatsEmptyTitle, Strings.UsageStatsEmptyDescription));
			return;
		}

		var slice = SliceForPeriod();
		if (slice.Totals.Tokens == 0)
		{
			// 一份数据都没有时别让用户以为只是翻错了周期。
			var empty = _report.Days.Count == 0 || _period == Period.All;
			_rangeBody.Children(EmptyState(
				empty ? Strings.UsageStatsEmptyTitle : Strings.UsageStatsEmptyPeriodTitle,
				empty ? Strings.UsageStatsEmptyDescription : Strings.UsageStatsEmptyPeriodDescription));
			return;
		}

		_rangeBody.Children(TrendCard(slice));
		_rangeBody.Children(ModelCard(slice));
		_rangeBody.Children(DetailsCard(slice));
		if (slice.Projects.Count > 0)
		{
			_rangeBody.Children(ProjectsCard(slice));
		}

		if (slice.Providers.Count > 1)
		{
			_rangeBody.Children(ProvidersCard(slice));
		}
	}

	private static void Clear(StackPanel panel)
	{
		foreach (var child in panel.Children.ToArray())
		{
			UiLifetime.Release(child);
		}

		panel.Clear();
	}

	private UsageStatsSlice? Lifetime(DateOnly today)
	{
		if (_report is null)
		{
			return null;
		}

		return _lifetime ??= UsageStats.Slice(_report, 0, today);
	}

	private UsageStatsSlice SliceForPeriod()
	{
		if (_slice is not null)
		{
			return _slice;
		}

		var today = Today();
		if (_period == Period.All)
		{
			_slice = UsageStats.Slice(_report!, 0, today);
			return _slice;
		}

		var (start, end) = BoundsFor(_period, _anchor);
		_slice = UsageStats.SliceRange(_report!, start, end);
		return _slice;
	}

	private DateOnly Today()
	{
		var today = DateOnly.FromDateTime(DateTime.Now);
		if (today != _sliceDay)
		{
			// 面板跨过午夜时，连续天数与周期边界要按新的今天重算；锚点还停在昨天就跟着走。
			if (_anchor == _sliceDay)
			{
				_anchor = today;
			}

			_sliceDay = today;
			InvalidateSlices();
		}

		return today;
	}

	private void InvalidateSlices()
	{
		_slice = null;
		_lifetime = null;
		_previous = null;
	}

	private static (DateOnly Start, DateOnly End) BoundsFor(Period period, DateOnly anchor)
	{
		switch (period)
		{
			case Period.Day:
				return (anchor, anchor);
			case Period.Week:
			{
				var monday = anchor.AddDays(-(((int)anchor.DayOfWeek + 6) % 7));
				return (monday, monday.AddDays(6));
			}
			case Period.Month:
			{
				var first = new DateOnly(anchor.Year, anchor.Month, 1);
				return (first, first.AddMonths(1).AddDays(-1));
			}
			default:
				return (anchor, anchor);
		}
	}

	private bool IsCurrentPeriod
	{
		get
		{
			if (_period == Period.All)
			{
				return true;
			}

			var today = Today();
			return BoundsFor(_period, _anchor) == BoundsFor(_period, today);
		}
	}

	private static Element SummaryStrip(UsageStatsSlice? lifetime, double longestSessionMs)
	{
		var cost = lifetime is null ? null : lifetime.Totals;
		var cells = new[]
		{
			(lifetime is null ? "--" : UsageStatsFormat.Tokens(lifetime.Totals.Tokens), Strings.UsageStatsLifetimeTotal, Strings.UsageStatsTotalHint),
			(cost is null ? "--" : UsageStatsFormat.Cost(cost.Cost, cost.Cost > 0, cost.CostEstimated), Strings.UsageStatsLifetimeCost,
				cost is null || !cost.CostEstimated ? Strings.UsageStatsCostHint : Strings.UsageStatsCostEstimatedHint),
			(lifetime is null ? "--" : UsageStatsFormat.Tokens(lifetime.PeakDayTokens), Strings.UsageStatsLifetimePeak, Strings.UsageStatsPeakHint),
			(lifetime is null ? "--" : UsageStatsFormat.Duration(longestSessionMs), Strings.UsageStatsLongestChat, Strings.UsageStatsLongestChatHint),
			(lifetime is null ? "--" : UsageStatsFormat.Days(lifetime.CurrentStreakDays), Strings.UsageStatsCurrentStreak, Strings.UsageStatsStreakHint),
			(lifetime is null ? "--" : UsageStatsFormat.Days(lifetime.LongestStreakDays), Strings.UsageStatsLongestStreak, Strings.UsageStatsStreakHint),
		};

		var first = SummaryRow(cells.AsSpan(0, 3));
		var second = SummaryRow(cells.AsSpan(3, 3));
		var divider = new Border().Height(1)
			.WithTheme(static (theme, line) => line.Background = AppTheme.For(theme).BorderSubtle);
		return new Border().StyleName(AppStyles.Card).CornerRadius(AppTheme.RadiusMd)
			.Padding(new Thickness(AppTheme.Space4, AppTheme.Space3, AppTheme.Space4, AppTheme.Space3))
			.Child(new StackPanel().Spacing(AppTheme.Space3).Children(first, divider, second));
	}

	private static Element SummaryRow(ReadOnlySpan<(string Value, string Label, string Hint)> cells)
	{
		var grid = new Grid().Columns("*,auto,*,auto,*");
		for (var index = 0; index < cells.Length; index++)
		{
			var (value, label, hint) = cells[index];
			var cell = new StackPanel().Spacing(2).VerticalAlignment(VerticalAlignment.Center)
				.HoverTip(hint)
				.Children(
					new TextBlock().Text(value)
						.FontFamily(AppTheme.MonoFont).FontSize(17).FontWeight(FontWeight.SemiBold)
						.PrimaryText().TextAlignment(TextAlignment.Center)
						.TextTrimming(TextTrimming.CharacterEllipsis),
					new TextBlock().Text(label)
						.FontSize(AppTheme.FontSizeMicro).SubtleText().TextAlignment(TextAlignment.Center)
						.TextTrimming(TextTrimming.CharacterEllipsis));
			if (index > 0)
			{
				grid.Children(new Border().Width(1).Height(28)
					.VerticalAlignment(VerticalAlignment.Center)
					.WithTheme(static (theme, line) => line.Background = AppTheme.For(theme).BorderSubtle)
					.Column((index * 2) - 1));
			}

			grid.Children(cell.Column(index * 2));
		}

		return grid;
	}

	private Element HeatmapCard(UsageStatsReport report, DateOnly today)
	{
		const int weeks = 52;
		var cells = UsageStats.Heatmap(report, weeks, today);
		var months = new StackPanel().Orientation(Orientation.Horizontal);
		// 月份刻度按「该列第一天所在的月」切段：每段一个容器，宽度正好铺到下一段，文字贴住月首列。
		var starts = new List<int>();
		for (var week = 0; week < weeks; week++)
		{
			var month = cells[week * 7].Date.AsSpan(0, 7);
			if (starts.Count == 0 || !cells[starts[^1] * 7].Date.AsSpan(0, 7).SequenceEqual(month))
			{
				starts.Add(week);
			}
		}

		for (var index = 0; index < starts.Count; index++)
		{
			var start = starts[index];
			var end = index + 1 < starts.Count ? starts[index + 1] : weeks;
			// 首段太窄时不写字，否则会压在下一个刻度上。
			var label = end - start >= 2 ? UsageStatsFormat.MonthTick(cells[start * 7].Date) : string.Empty;
			months.Children(new TextBlock().Text(label)
				.FontSize(10).FaintText()
				// 段宽取整列宽：累计偏移必须和方块列严丝合缝，否则越往右错得越多。
				.Width((end - start) * 13)
				.Margin(new Thickness(1, 0, 0, 2)));
		}

		var rows = new StackPanel().Spacing(2).Children(months);
		for (var weekday = 0; weekday < 7; weekday++)
		{
			var row = new StackPanel().Orientation(Orientation.Horizontal).Spacing(2);
			for (var week = 0; week < weeks; week++)
			{
				var cell = cells[(week * 7) + weekday];
				var selected = string.Equals(cell.Date, _selectedDay, StringComparison.Ordinal);
				var square = new Border()
					.Width(11).Height(11).CornerRadius(2)
					.WithTheme((theme, border) =>
					{
						var palette = AppTheme.For(theme);
						border.Background = HeatColor(palette, cell.Level);
						if (selected)
						{
							border.BorderThickness = 1;
							border.BorderBrush = palette.Accent;
						}
					})
					.HoverTip(Strings.UsageStatsHeatmapCell(cell.Date, UsageStatsFormat.Tokens(cell.Tokens)))
					.OnMouseDown(args =>
					{
						// 空白天没有明细可看，点了只会让下面的卡片消失，干脆不响应。
						if (cell.Tokens <= 0)
						{
							return;
						}

						args.Handled = true;
						SelectDay(selected ? null : cell.Date);
					});
				_heatCells[cell.Date] = square;
				row.Children(square);
			}

			rows.Children(row);
		}

		var legend = new StackPanel().Orientation(Orientation.Horizontal)
			.Spacing(3).VerticalAlignment(VerticalAlignment.Center);
		legend.Children(new TextBlock().Text(Strings.UsageStatsHeatmapLow).FontSize(11).FaintText()
			.VerticalAlignment(VerticalAlignment.Center));
		for (var level = 0; level <= 4; level++)
		{
			var value = level;
			legend.Children(new Border().Width(10).Height(10).CornerRadius(2)
				.VerticalAlignment(VerticalAlignment.Center)
				.WithTheme((theme, border) => border.Background = HeatColor(AppTheme.For(theme), value)));
		}

		legend.Children(new TextBlock().Text(Strings.UsageStatsHeatmapHigh).FontSize(11).FaintText()
			.VerticalAlignment(VerticalAlignment.Center));

		// 热力图按自然宽高缩放：宽窗口填满卡片，窄窗口整体缩小也不被裁掉。
		var heatmap = new Viewbox
		{
			Child = rows,
			Stretch = Stretch.Uniform,
			StretchDirection = StretchDirection.Both,
		};
		return Card(Strings.UsageStatsHeatmap, new StackPanel().Spacing(AppTheme.Space2).Children(
			heatmap,
			new TextBlock().Text(Strings.UsageStatsHeatmapHint)
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap)), legend);
	}

	private void SelectDay(string? day)
	{
		if (string.Equals(_selectedDay, day, StringComparison.Ordinal))
		{
			return;
		}

		PaintSelected(_selectedDay, false);
		_selectedDay = day;
		PaintSelected(day, true);
		RenderDayDetail();
		if (day is not null)
		{
			// 详情卡插在热力图下方，视口常常卡在热力图底部，滚一点让卡片标题露出来。
			for (var parent = _root.Parent; parent is not null; parent = parent.Parent)
			{
				if (parent is ScrollViewer viewer)
				{
					viewer.ScrollBy(2.2);
					break;
				}
			}
		}
	}

	/// <summary>只改边框，不动布局：重建整张热力图要 7–14 ms，点一下等一帧不值得。</summary>
	private void PaintSelected(string? day, bool selected)
	{
		if (day is null || !_heatCells.TryGetValue(day, out var square))
		{
			return;
		}

		if (!selected)
		{
			square.BorderThickness = 0;
			return;
		}

		square.BorderThickness = 1;
		if (Application.IsRunning)
		{
			square.BorderBrush = AppTheme.For(Application.Current.Theme).Accent;
		}
	}

	private static Color HeatColor(AppPalette palette, int level)
	{
		return level switch
		{
			1 => palette.Accent.WithAlpha(0x28),
			2 => palette.Accent.WithAlpha(0x50),
			3 => palette.Accent.WithAlpha(0x84),
			4 => palette.Accent.WithAlpha(0xBE),
			_ => palette.CardBackgroundAlt,
		};
	}

	private Element PeriodHeader()
	{
		var track = new Border().StyleName(AppStyles.SegmentTrack).Padding(new Thickness(3));
		var grid = new Grid().Columns("*,*,*,*").Spacing(4);
		var entries = new (Period Period, string Label, string Hint)[]
		{
			(Period.Day, Strings.UsageStatsRangeDay, Strings.UsageStatsRangeDayHint),
			(Period.Week, Strings.UsageStatsRangeWeek, Strings.UsageStatsRangeWeekHint),
			(Period.Month, Strings.UsageStatsRangeMonth, Strings.UsageStatsRangeMonthHint),
			(Period.All, Strings.UsageStatsRangeAll, Strings.UsageStatsRangeAllHint),
		};
		for (var index = 0; index < entries.Length; index++)
		{
			var (period, label, hint) = entries[index];
			var active = _period == period;
			var text = new TextBlock().Text(label).FontSize(AppTheme.FontSizeCaption)
				.HorizontalAlignment(HorizontalAlignment.Center);
			if (active)
			{
				text.PrimaryText().FontWeight(FontWeight.SemiBold);
			}
			else
			{
				text.MutedText();
			}

			var button = new Button()
				.Content(text)
				.OnClick(() => SetPeriod(period))
				.HoverTip(hint)
				.StyleName(active ? AppStyles.SegmentButtonActive : AppStyles.SegmentButton)
				.Height(AppTheme.ControlHeightSm + 2)
				.HorizontalAlignment(HorizontalAlignment.Stretch)
				.Column(index);
			grid.Children(button);
		}

		track.Child(grid);
		var header = new DockPanel().LastChildFill()
			.Children(track.Width(240).DockRight(),
				new TextBlock().Text(Strings.UsageStatsRangeTitle)
					.FontSize(AppTheme.FontSizeCaption).FontWeight(FontWeight.Medium).PrimaryText()
					.VerticalAlignment(VerticalAlignment.Center));
		if (_period == Period.All)
		{
			return header;
		}

		return new StackPanel().Spacing(AppTheme.Space2).Children(header, PeriodNavigator());
	}

	private Element PeriodNavigator()
	{
		var (start, end) = BoundsFor(_period, _anchor);
		var label = new TextBlock()
			.Text(PeriodLabel(start, end))
			.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeCaption).PrimaryText()
			.HorizontalAlignment(HorizontalAlignment.Center)
			.VerticalAlignment(VerticalAlignment.Center);
		var previous = AppIcons.Button("arrow-left", Strings.UsageStatsPeriodPrevious, () => ShiftPeriod(-1));
		var next = AppIcons.Button("arrow-right", Strings.UsageStatsPeriodNext, () => ShiftPeriod(1))
			.IsEnabled(!IsCurrentPeriod);
		var onCurrent = IsCurrentPeriod;
		var today = AppIcons.TextButton("rotate-ccw", Strings.UsageStatsPeriodToday, ResetPeriod)
			.IsVisible(!onCurrent)
			.HoverTip(Strings.UsageStatsPeriodTodayHint);
		return new DockPanel().LastChildFill()
			.Children(previous.DockLeft(), today.DockRight(), next.DockRight(), label);
	}

	private string PeriodLabel(DateOnly start, DateOnly end)
	{
		var today = Today();
		return _period switch
		{
			Period.Day => start == today ? Strings.UsageStatsPeriodToday : UsageStatsFormat.FullDate(start),
			Period.Week => Strings.UsageStatsPeriodWeek(UsageStatsFormat.PeriodDate(start), UsageStatsFormat.PeriodDate(end)),
			Period.Month => Strings.UsageStatsPeriodMonth(start.Year, start.Month),
			_ => Strings.UsageStatsAllTime,
		};
	}

	private void SetPeriod(Period period)
	{
		if (_period == period)
		{
			return;
		}

		_period = period;
		InvalidateSlices();
		// 从「全部」切回来时锚点可能停在很久以前，先拉回当前周期，别让用户看到空页。
		if (period != Period.All && IsPeriodBeyondCurrent(period, _anchor))
		{
			_anchor = Today();
		}

		RenderRange();
	}

	private static bool IsPeriodBeyondCurrent(Period period, DateOnly anchor)
	{
		var today = DateOnly.FromDateTime(DateTime.Now);
		return period switch
		{
			Period.Day => anchor > today,
			Period.Week => BoundsFor(period, anchor).Start > BoundsFor(period, today).Start,
			Period.Month => BoundsFor(period, anchor).Start > BoundsFor(period, today).Start,
			_ => false,
		};
	}

	private void ShiftPeriod(int direction)
	{
		var today = Today();
		_anchor = _period switch
		{
			Period.Day => _anchor.AddDays(direction),
			Period.Week => _anchor.AddDays(7 * direction),
			Period.Month => _anchor.AddMonths(direction),
			_ => _anchor,
		};

		if (_anchor > today)
		{
			_anchor = today;
		}

		InvalidateSlices();
		RenderRange();
	}

	private void ResetPeriod()
	{
		if (IsCurrentPeriod)
		{
			return;
		}

		_anchor = Today();
		InvalidateSlices();
		RenderRange();
	}

	private Element TrendCard(UsageStatsSlice slice)
	{
		var buckets = UsageStatsCharts.Trend(slice, out var monthly);
		var title = monthly ? Strings.UsageStatsMonthlyChart : Strings.UsageStatsDailyChart;
		var hint = monthly
			? Strings.UsageStatsMonthlyChartHint(buckets.Count)
			: Strings.UsageStatsDailyChartHint(buckets.Count);
		var peak = new TextBlock()
			.Text(Strings.UsageStatsPeakValue(UsageStatsFormat.Tokens(slice.PeakDayTokens),
				slice.PeakDay is { Length: > 0 } day ? UsageStatsFormat.ShortDate(day) : null))
			.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeMicro).SubtleText()
			.HoverTip(Strings.UsageStatsPeakHint);
		var legend = TrendLegend(slice.Models);
		return Card(title, new StackPanel().Spacing(AppTheme.Space2).Children(
			UsageStatsCharts.TrendChart(buckets),
			new TextBlock().Text(hint).FontSize(AppTheme.FontSizeMicro)
				.FaintText().TextWrapping(TextWrapping.Wrap),
			legend), peak);
	}

	/// <summary>堆叠柱的图例：只列前 4 个模型，其余并进「其他」，和柱子分段同一套颜色。</summary>
	private static Element TrendLegend(IReadOnlyList<ModelStats> models)
	{
		var legend = new WrapPanel().Spacing(AppTheme.Space3);
		var shown = models.Where(static model => model.Totals.Tokens > 0).Take(4).ToList();
		foreach (var model in shown)
		{
			var index = UsageStatsCharts.ColorIndexFor(model.Provider, model.Model);
			legend.Children(LegendItem(UsageStatsFormat.ModelName(model), index));
		}

		if (models.Count(static model => model.Totals.Tokens > 0) > shown.Count)
		{
			legend.Children(LegendItem(Strings.UsageStatsOtherModels, 6));
		}

		return legend;
	}

	/// <summary>模型色点。最暗的两档在深色背景上几乎消失，靠一圈细边把轮廓兜住。</summary>
	private static Border ColorDot(int colorIndex, double size = 9)
	{
		return new Border().Width(size).Height(size).CornerRadius(2)
			.VerticalAlignment(VerticalAlignment.Center)
			.WithTheme((theme, border) =>
			{
				var palette = AppTheme.For(theme);
				border.Background = UsageStatsCharts.SliceColor(palette, colorIndex);
				border.BorderThickness = 1;
				border.BorderBrush = palette.BorderSubtle;
			});
	}

	private static Element LegendItem(string label, int colorIndex)
	{
		var swatch = ColorDot(colorIndex);
		return new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space1).Children(
			swatch,
			new TextBlock().Text(label)
				.FontSize(11).FaintText().VerticalAlignment(VerticalAlignment.Center)
				.TextTrimming(TextTrimming.CharacterEllipsis));
	}

	private static Element ModelCard(UsageStatsSlice slice)
	{
		var slices = UsageStatsCharts.Slices(slice.Models, slice.Totals.Tokens);
		var donut = UsageStatsCharts.Donut(slices);
		var center = new StackPanel().Spacing(1)
			.HorizontalAlignment(HorizontalAlignment.Center)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(
				new TextBlock().Text(UsageStatsFormat.Tokens(slice.Totals.Tokens))
					.FontFamily(AppTheme.MonoFont).FontSize(16).FontWeight(FontWeight.SemiBold).PrimaryText()
					.TextAlignment(TextAlignment.Center),
				new TextBlock().Text(Strings.UsageStatsTokenUnit)
					.FontSize(11).FaintText().TextAlignment(TextAlignment.Center));
		var visual = new Grid().Width(180).Height(180).Children(donut, center);

		var list = new StackPanel().Spacing(0);
		if (slices.Count == 0)
		{
			list.Children(new TextBlock().Text(Strings.UsageStatsNoModels)
				.FontSize(AppTheme.FontSizeCaption).MutedText());
		}

		foreach (var model in slice.Models)
		{
			if (model.Totals.Tokens <= 0)
			{
				continue;
			}

			var colorIndex = UsageStatsCharts.ColorIndexFor(model.Provider, model.Model);
			var swatch = ColorDot(colorIndex);
			var name = new TextBlock().Text(UsageStatsFormat.ModelName(model))
				.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeCaption).PrimaryText()
				.TextTrimming(TextTrimming.CharacterEllipsis)
				.HoverTip(ModelHint(model));
			var detail = new TextBlock()
				.Text(Strings.UsageStatsModelUsage(UsageStatsFormat.Tokens(model.Totals.Tokens), model.Totals.Messages))
				.FontSize(11).FaintText().TextTrimming(TextTrimming.CharacterEllipsis);
			var share = new TextBlock()
				.Text(UsageStatsFormat.Percent(slice.Totals.Tokens > 0 ? 100.0 * model.Totals.Tokens / slice.Totals.Tokens : null))
				.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeCaption).SubtleText()
				.HorizontalAlignment(HorizontalAlignment.Right)
				.TextAlignment(TextAlignment.Right);
			var cost = new TextBlock()
				.Text(UsageStatsFormat.Cost(model.Totals.Cost, model.Totals.Cost > 0, model.Totals.CostEstimated))
				.FontFamily(AppTheme.MonoFont).FontSize(11).FaintText()
				.HorizontalAlignment(HorizontalAlignment.Right)
				.TextAlignment(TextAlignment.Right);
			var right = new StackPanel().Spacing(2).DockRight()
				.Margin(new Thickness(AppTheme.Space3, 0, 0, 0))
				.Children(share, cost);
			var text = new StackPanel().Spacing(2).Children(name, detail);
			var row = new DockPanel().LastChildFill()
				.Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2))
				.HoverTip(ModelHint(model))
				.Children(swatch.DockLeft().Margin(new Thickness(0, 2, AppTheme.Space2, 0)), right, text);
			list.Children(row);
		}

		return Card(Strings.UsageStatsModelChart,
			new Grid().Columns("auto,*").Spacing(AppTheme.Space4).Children(
				visual.Column(0).VerticalAlignment(VerticalAlignment.Center),
				new Border().Padding(new Thickness(AppTheme.Space3, 0, 0, 0)).Child(list).Column(1)));
	}

	private static string ModelHint(ModelStats model)
	{
		var name = model.Provider.Length > 0 && model.Model.Length > 0
			? $"{model.Provider}/{model.Model}"
			: UsageStatsFormat.ModelName(model);
		return name + " · " + UsageStatsFormat.Tokens(model.Totals.Tokens) + " tokens";
	}

	private Element DetailsCard(UsageStatsSlice slice)
	{
		var totals = slice.Totals;
		var body = new StackPanel().Spacing(0);
		body.Children(GroupLabel(Strings.UsageStatsDetailUsage));
		body.Children(MetricRow(Strings.UsageStatsTotal, UsageStatsFormat.Tokens(totals.Tokens), Strings.UsageStatsRangeTotalHint));
		if (PreviousSlice() is { } previous)
		{
			body.Children(MetricRow(Strings.UsageStatsComparedToPrevious,
				UsageStatsFormat.Delta(totals.Tokens, previous.Totals.Tokens),
				Strings.UsageStatsComparedToPreviousHint));
		}
		body.Children(MetricRow(Strings.UsageStatsInput, UsageStatsFormat.Tokens(totals.Input), null));
		body.Children(MetricRow(Strings.UsageStatsOutput, UsageStatsFormat.Tokens(totals.Output), null));
		if (totals.Reasoning > 0)
		{
			body.Children(MetricRow(Strings.UsageStatsReasoning, UsageStatsFormat.Tokens(totals.Reasoning),
				Strings.UsageStatsReasoningHint));
		}

		body.Children(MetricRow(Strings.UsageStatsCacheRead, UsageStatsFormat.Tokens(totals.CacheRead), null));
		body.Children(MetricRow(Strings.UsageStatsCacheWrite, UsageStatsFormat.Tokens(totals.CacheWrite), null));
		body.Children(MetricRow(Strings.UsageStatsCacheHit, UsageStatsFormat.Percent(totals.CacheHitPercent), Strings.UsageStatsCacheHitHint));
		body.Children(GroupLabel(Strings.UsageStatsDetailActivity));
		body.Children(MetricRow(Strings.UsageStatsReplies, totals.Messages.ToString(System.Globalization.CultureInfo.InvariantCulture), null));
		body.Children(MetricRow(Strings.UsageStatsTurns, totals.Turns.ToString(System.Globalization.CultureInfo.InvariantCulture), null));
		body.Children(MetricRow(Strings.UsageStatsSessions,
			UsageStatsFormat.Sessions(slice.Sessions, slice.SubagentTotals.Sessions), Strings.UsageStatsSessionsHint));
		body.Children(MetricRow(Strings.UsageStatsActiveDays, UsageStatsFormat.Days(slice.ActiveDays), null));
		body.Children(GroupLabel(Strings.UsageStatsDetailCost));
		body.Children(MetricRow(Strings.UsageStatsCost,
			UsageStatsFormat.Cost(totals.Cost, totals.Cost > 0, totals.CostEstimated), CostHint(totals)));
		if (totals.CostEstimated)
		{
			body.Children(MetricRow(Strings.UsageStatsCostEstimated,
				UsageStatsFormat.Cost(totals.EstimatedCost, true), Strings.UsageStatsCostEstimatedHint));
		}

		if (totals.CacheSaving > 0)
		{
			body.Children(MetricRow(Strings.UsageStatsCacheSaving,
				UsageStatsFormat.Cost(totals.CacheSaving, true), Strings.UsageStatsCacheSavingHint));
		}

		if (slice.SubagentTotals is { Tokens: > 0 } subagent)
		{
			body.Children(MetricRow(Strings.UsageStatsSubagent, UsageStatsFormat.Tokens(subagent.Tokens),
				Strings.UsageStatsSubagentHint));
		}

		return Card(Strings.UsageStatsDetails, body);
	}

	private static string CostHint(StatsTotals totals)
	{
		if (!totals.CostEstimated)
		{
			return Strings.UsageStatsCostHint;
		}

		return Strings.UsageStatsCostBreakdown(
			UsageStatsFormat.Cost(totals.RecordedCost, true),
			UsageStatsFormat.Cost(totals.EstimatedCost, true));
	}

	private static Element GroupLabel(string label, double top = AppTheme.Space2)
	{
		return new TextBlock().Text(label)
			.FontSize(11).FontWeight(FontWeight.SemiBold).FaintText()
			.Margin(new Thickness(0, top, 0, 2));
	}

	private static Element MetricRow(string label, string value, string? hint)
	{
		var row = new DockPanel().LastChildFill()
			.Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2))
			.Children(
				new TextBlock().Text(value)
					.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeCaption).PrimaryText()
					.DockRight().Margin(new Thickness(AppTheme.Space3, 0, 0, 0)),
				new TextBlock().Text(label)
					.FontSize(AppTheme.FontSizeCaption).SubtleText()
					.TextTrimming(TextTrimming.CharacterEllipsis));
		if (hint is not null)
		{
			row.HoverTip(hint);
		}

		return row;
	}

	private Element ProjectsCard(UsageStatsSlice slice)
	{
		var body = new StackPanel().Spacing(0);
		foreach (var project in slice.Projects.Take(8))
		{
			var name = new TextBlock().Text(project.Directory)
				.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeCaption).PrimaryText()
				.TextTrimming(TextTrimming.CharacterEllipsis)
				.HoverTip(project.Directory);
			var value = new TextBlock()
				.Text(UsageStatsFormat.ProjectValue(UsageStatsFormat.Tokens(project.Totals.Tokens),
					UsageStatsFormat.Cost(project.Totals.Cost, project.Totals.Cost > 0, project.Totals.CostEstimated)))
				.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeCaption).SubtleText()
				.DockRight().Margin(new Thickness(AppTheme.Space3, 0, 0, 0))
				.HoverTip(Strings.UsageStatsCostHint);
			body.Children(new DockPanel().LastChildFill()
				.Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2))
				.Children(value, name));
		}

		return Card(Strings.UsageStatsProjects, body,
			new TextBlock().Text(ProjectsScope(slice)).FontSize(11).FaintText());
	}

	private static Element ProvidersCard(UsageStatsSlice slice)
	{
		var body = new StackPanel().Spacing(0);
		foreach (var provider in slice.Providers.Take(6))
		{
			var name = new TextBlock().Text(provider.Provider.Length > 0 ? provider.Provider : Strings.UsageStatsUnknownModel)
				.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeCaption).PrimaryText()
				.TextTrimming(TextTrimming.CharacterEllipsis);
			var value = new TextBlock()
				.Text(UsageStatsFormat.ProjectValue(UsageStatsFormat.Tokens(provider.Totals.Tokens),
					UsageStatsFormat.Cost(provider.Totals.Cost, provider.Totals.Cost > 0, provider.Totals.CostEstimated)))
				.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeCaption).SubtleText()
				.DockRight().Margin(new Thickness(AppTheme.Space3, 0, 0, 0));
			body.Children(new DockPanel().LastChildFill()
				.Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2))
				.Children(value, name));
		}

		return Card(Strings.UsageStatsProviders, body);
	}

	private string ProjectsScope(UsageStatsSlice slice)
	{
		if (_period == Period.All)
		{
			return Strings.UsageStatsAllTime;
		}

		if (!DateOnly.TryParseExact(slice.Start, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
			System.Globalization.DateTimeStyles.None, out var start) ||
			!DateOnly.TryParseExact(slice.End, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
				System.Globalization.DateTimeStyles.None, out var end))
		{
			return string.Empty;
		}

		return start == end
			? UsageStatsFormat.FullDate(start)
			: Strings.UsageStatsPeriodWeek(UsageStatsFormat.PeriodDate(start), UsageStatsFormat.PeriodDate(end));
	}

	private Element DayDetailCard(DailyUsage detail)
	{
		var close = AppIcons.Button("x", Strings.UsageStatsDayDetailClose, () => SelectDay(null));
		var header = new DockPanel().LastChildFill()
			.Children(close.DockRight(),
				new TextBlock().Text(Strings.UsageStatsDayDetailTitle(UsageStatsFormat.ShortDate(detail.Date)))
					.FontSize(AppTheme.FontSizeCaption).FontWeight(FontWeight.SemiBold).PrimaryText()
					.VerticalAlignment(VerticalAlignment.Center));
		var totals = detail.Totals;
		var stats = new Grid().Columns("*,auto,*,auto,*,auto,*").Children(
			DayStat(Strings.UsageStatsTotal, UsageStatsFormat.Tokens(totals.Tokens)).Column(0),
			DayStat(Strings.UsageStatsCost, UsageStatsFormat.Cost(totals.Cost, totals.Cost > 0, totals.CostEstimated)).Column(2),
			DayStat(Strings.UsageStatsDayDetailSessions, totals.Sessions.ToString(System.Globalization.CultureInfo.InvariantCulture)).Column(4),
			DayStat(Strings.UsageStatsTurns, totals.Turns.ToString(System.Globalization.CultureInfo.InvariantCulture)).Column(6));
		var body = new StackPanel().Spacing(AppTheme.Space3).Children(header, stats);
		if (detail.Models.Count > 0)
		{
			body.Children(GroupLabel(Strings.UsageStatsDayDetailModels, AppTheme.Space1));
			body.Children(DayBreakdown(
			[
				.. detail.Models.Select(static model => (
					UsageStatsFormat.ModelName(model),
					UsageStatsFormat.Tokens(model.Totals.Tokens),
					model.Totals.Cost,
					UsageStatsCharts.ColorIndexFor(model.Provider, model.Model))),
			]));
		}

		if (detail.Projects.Count > 0)
		{
			body.Children(GroupLabel(Strings.UsageStatsDayDetailProjects, AppTheme.Space1));
			body.Children(DayBreakdown(
			[
				.. detail.Projects.Select(static project => (
					project.Directory,
					UsageStatsFormat.Tokens(project.Totals.Tokens),
					project.Totals.Cost,
					-1)),
			]));
		}

		if (detail.Models.Count == 0 && detail.Projects.Count == 0)
		{
			body.Children(new TextBlock().Text(Strings.UsageStatsDayDetailEmpty)
				.FontSize(AppTheme.FontSizeCaption).MutedText());
		}

		return new Border().StyleName(AppStyles.CardMuted).CornerRadius(AppTheme.RadiusMd)
			.Padding(new Thickness(AppTheme.Space4))
			.Child(body);
	}

	private static Element DayStat(string label, string value)
	{
		return new StackPanel().Spacing(2).Children(
			new TextBlock().Text(value)
				.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeControl).FontWeight(FontWeight.SemiBold)
				.PrimaryText().TextTrimming(TextTrimming.CharacterEllipsis),
			new TextBlock().Text(label).FontSize(11).FaintText()
				.TextTrimming(TextTrimming.CharacterEllipsis));
	}

	private static Element DayBreakdown(IReadOnlyList<(string Name, string Tokens, double Cost, int Color)> rows)
	{
		var list = new StackPanel().Spacing(0);
		foreach (var (name, tokens, cost, color) in rows.Take(5))
		{
			var row = new DockPanel().LastChildFill()
				.Padding(new Thickness(0, AppTheme.Space1, 0, AppTheme.Space1));
			row.Children(
				new TextBlock().Text(UsageStatsFormat.ProjectValue(tokens, UsageStatsFormat.Cost(cost, cost > 0)))
					.FontFamily(AppTheme.MonoFont).FontSize(11).SubtleText()
					.DockRight().Margin(new Thickness(AppTheme.Space3, 0, 0, 0)));
			// 模型行带色点，和环形图、堆叠柱同一套颜色；项目没有颜色概念。
			if (color >= 0)
			{
				row.Children(ColorDot(color, 7).DockLeft().Margin(new Thickness(0, 0, AppTheme.Space2, 0)));
			}

			row.Children(new TextBlock().Text(name)
				.FontFamily(AppTheme.MonoFont).FontSize(11).MutedText()
				.TextTrimming(TextTrimming.CharacterEllipsis));
			list.Children(row);
		}

		return list;
	}

	private static Element ErrorNotice(string error)
	{
		var weft = new Border().Width(2).Height(18).CornerRadius(1)
			.Margin(new Thickness(0, 0, AppTheme.Space2, 0))
			.WithTheme(static (theme, line) => line.Background = AppTheme.For(theme).Error);
		var message = new StackPanel().Orientation(Orientation.Horizontal)
			.Spacing(AppTheme.Space2).VerticalAlignment(VerticalAlignment.Center)
			.Children(
				AppIcons.Icon("triangle-alert", AppStyles.RoleError, 14),
				new TextBlock().Text(Strings.UsageStatsError)
					.FontSize(AppTheme.FontSizeCaption)
					.TextWrapping(TextWrapping.Wrap)
					.WithTheme(static (theme, block) => block.Foreground = AppTheme.For(theme).Error)
					.VerticalAlignment(VerticalAlignment.Center));
		return new Border()
			.CornerRadius(AppTheme.RadiusXs)
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.WithTheme(static (theme, border) => border.Background = AppTheme.For(theme).Error.WithAlpha(0x14))
			.Child(new DockPanel().LastChildFill().Children(weft.DockLeft(), message))
			.HoverTip(error);
	}

	/// <summary>同长度的前一段；「全部」没有前一段。切片会遍历全部会话，渲染时只算一次。</summary>
	private UsageStatsSlice? PreviousSlice()
	{
		if (_report is null || _period == Period.All)
		{
			return null;
		}

		if (_previous is not null)
		{
			return _previous;
		}

		var (start, end) = BoundsFor(_period, _anchor);
		var length = end.DayNumber - start.DayNumber + 1;
		_previous = UsageStats.SliceRange(_report, start.AddDays(-length), start.AddDays(-1));
		return _previous;
	}

	private Element EmptyState(string title, string description)
	{
		var body = new StackPanel().Spacing(AppTheme.Space1)
			.HorizontalAlignment(HorizontalAlignment.Center)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(
				new TextBlock().Text(title)
					.FontSize(AppTheme.FontSizeControl).FontWeight(FontWeight.Medium).PrimaryText()
					.TextAlignment(TextAlignment.Center),
				new TextBlock().Text(description)
					.FontSize(AppTheme.FontSizeMicro).SubtleText()
					.TextAlignment(TextAlignment.Center).TextWrapping(TextWrapping.Wrap));
		// 从「全部」切回当前周期、而今天这一段又没用量时，空页要给出路。
		if (_report is { Days.Count: > 0 } && _period != Period.All)
		{
			body.Children(AppIcons.TextButton("arrow-right", Strings.UsageStatsEmptyJump, JumpToLatest)
				.HoverTip(Strings.UsageStatsEmptyJumpHint)
				.HorizontalAlignment(HorizontalAlignment.Center)
				.Margin(new Thickness(0, AppTheme.Space2, 0, 0)));
		}

		return new Border()
			.StyleName(AppStyles.CardMuted)
			.CornerRadius(AppTheme.RadiusMd)
			.Padding(new Thickness(AppTheme.Space6))
			.Child(body);
	}

	private void JumpToLatest()
	{
		if (_report is not { Days.Count: > 0 } report ||
			!DateOnly.TryParseExact(report.Days[^1].Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
				System.Globalization.DateTimeStyles.None, out var latest))
		{
			return;
		}

		_anchor = latest;
		InvalidateSlices();
		RenderRange();
	}

	private static Element Card(string title, Element body, Element? right = null)
	{
		var header = new DockPanel().LastChildFill();
		if (right is not null)
		{
			header.Children(right.DockRight());
		}

		header.Children(new TextBlock().Text(title)
			.FontSize(AppTheme.FontSizeCaption).FontWeight(FontWeight.SemiBold).PrimaryText()
			.VerticalAlignment(VerticalAlignment.Center));
		return new Border().StyleName(AppStyles.Card).CornerRadius(AppTheme.RadiusMd)
			.Padding(new Thickness(AppTheme.Space4))
			.Child(new StackPanel().Spacing(AppTheme.Space3).Children(header, body));
	}

	private void Copy()
	{
		if (_report is null)
		{
			return;
		}

		var slice = SliceForPeriod();
		var bounds = BoundsFor(_period, _anchor);
		var period = _period == Period.All
			? Strings.UsageStatsAllTime
			: PeriodLabel(bounds.Start, bounds.End);
		var lines = new List<string>
		{
			Strings.UsageStatsCopyHeader(
				period,
				UsageStatsFormat.Tokens(slice.Totals.Tokens),
				UsageStatsFormat.Cost(slice.Totals.Cost, slice.Totals.Cost > 0, slice.Totals.CostEstimated),
				slice.Sessions,
				slice.Turns),
		};
		foreach (var model in slice.Models.Where(static model => model.Totals.Tokens > 0).Take(10))
		{
			lines.Add(Strings.UsageStatsCopyModel(
				UsageStatsFormat.ModelName(model),
				UsageStatsFormat.Tokens(model.Totals.Tokens),
				UsageStatsFormat.Cost(model.Totals.Cost, model.Totals.Cost > 0, model.Totals.CostEstimated)));
		}

		// 先给反馈再写剪贴板：无图形会话时 Clipboard 为空，也要让用户看到点了有反应。
		var generation = ++_copyGeneration;
		_copyLabel.Text(Strings.UsageStatsCopied);
		_copyLabel.InvalidateVisual();
		_ = RestoreCopyAsync(generation);

		var clipboard = Application.IsRunning ? Application.Current.PlatformServices.Clipboard : null;
		if (clipboard?.TrySetText(string.Join('\n', lines)) != true)
		{
			_copyLabel.Text(Strings.UsageStatsCopyFailed);
			_copyLabel.InvalidateVisual();
		}
	}

	private async Task RestoreCopyAsync(int generation)
	{
		await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
		void Restore()
		{
			if (generation != _copyGeneration)
			{
				return;
			}

			_copyLabel.Text(Strings.UsageStatsCopy);
		}

		if (dispatcher is null || dispatcher.IsOnUIThread)
		{
			Restore();
		}
		else
		{
			dispatcher.BeginInvoke(Restore);
		}
	}
}
