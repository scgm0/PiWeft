using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using PiWeft.CodingAgent.Stats;

namespace PiWeft.Desktop;

internal sealed record UsageTrendSegment(long Tokens, int ColorIndex, string Label);

internal sealed record UsageTrendBucket(
	string Label,
	string Tooltip,
	long Tokens,
	string Cost,
	IReadOnlyList<UsageTrendSegment> Segments);

internal sealed record UsageDonutSlice(string Label, long Tokens, long Replies, int ColorIndex, string Hint);

/// 使用统计的两张图。柱状图用真实控件拼出来，留出可悬停的命中层；
/// 环形图自绘，因为 MewUI 没有扇形路径控件。
internal static class UsageStatsCharts
{
	public const double TrendHeight = 146;

	/// <summary>柱宽随区间长度变化：7 天宽一点，44 天窄到 12。</summary>
	public static double BarWidth(int buckets) => buckets switch
	{
		<= 2 => 40,
		<= 7 => 28,
		<= 14 => 22,
		<= 31 => 14,
		_ => 12,
	};

	/// <summary>模型配色按名字散列：环形图、堆叠柱和列表用同一个颜色，换区间也不变色。</summary>
	public static int ColorIndexFor(string provider, string model)
	{
		var hash = 2166136261u;
		foreach (var value in provider)
		{
			hash = (hash ^ value) * 16777619u;
		}

		hash = (hash ^ (byte)'/') * 16777619u;
		foreach (var value in model)
		{
			hash = (hash ^ value) * 16777619u;
		}

		return (int)(hash % 6);
	}

	public static IReadOnlyList<UsageTrendBucket> Trend(UsageStatsSlice slice, out bool monthly)
	{
		var daily = new Dictionary<string, IReadOnlyList<ModelStats>>(StringComparer.Ordinal);
		foreach (var day in slice.DailyModels)
		{
			daily[day.Date] = day.Models;
		}

		monthly = slice.Days.Count > 92;
		if (!monthly)
		{
			List<UsageTrendBucket> buckets = [with(capacity: slice.Days.Count)];
			foreach (var day in slice.Days)
			{
				daily.TryGetValue(day.Date, out var models);
				buckets.Add(new UsageTrendBucket(
					UsageStatsFormat.DayLabel(day.Date),
					Strings.UsageStatsTrendCell(day.Date, UsageStatsFormat.Tokens(day.Totals.Tokens),
						UsageStatsFormat.Cost(day.Totals.Cost, day.Totals.Cost > 0)),
					day.Totals.Tokens,
					UsageStatsFormat.Cost(day.Totals.Cost, day.Totals.Cost > 0),
					Segments(models ?? [], day.Totals.Tokens)));
			}

			return buckets;
		}

		var months = new List<UsageTrendBucket>();
		var index = 0;
		while (index < slice.Days.Count)
		{
			var month = slice.Days[index].Date[..Math.Min(7, slice.Days[index].Date.Length)];
			long tokens = 0;
			long replies = 0;
			double cost = 0;
			var byModel = new Dictionary<(string Provider, string Model), long>();
			while (index < slice.Days.Count && slice.Days[index].Date.StartsWith(month, StringComparison.Ordinal))
			{
				var day = slice.Days[index];
				tokens += day.Totals.Tokens;
				replies += day.Totals.Messages;
				cost += day.Totals.Cost;
				if (daily.TryGetValue(day.Date, out var models))
				{
					foreach (var model in models)
					{
						var key = (model.Provider, model.Model);
						byModel[key] = byModel.GetValueOrDefault(key) + model.Totals.Tokens;
					}
				}

				index++;
			}

			months.Add(new UsageTrendBucket(
				UsageStatsFormat.MonthLabel(month),
				Strings.UsageStatsTrendMonthCell(month, UsageStatsFormat.Tokens(tokens), replies,
					UsageStatsFormat.Cost(cost, cost > 0)),
				tokens,
				UsageStatsFormat.Cost(cost, cost > 0),
				Segments(byModel, tokens)));
		}

		return months;
	}

	/// <summary>取前 5 个模型，其余并成「其他」；颜色按名字散列，和模型列表一致。</summary>
	private static IReadOnlyList<UsageTrendSegment> Segments(IReadOnlyList<ModelStats> models, long totalTokens)
	{
		var ordered = models.Where(static model => model.Totals.Tokens > 0)
			.OrderByDescending(static model => model.Totals.Tokens)
			.ToList();
		var map = new Dictionary<(string Provider, string Model), long>();
		foreach (var model in ordered)
		{
			map[(model.Provider, model.Model)] = model.Totals.Tokens;
		}

		return Segments(map, totalTokens);
	}

	private static IReadOnlyList<UsageTrendSegment> Segments(Dictionary<(string Provider, string Model), long> tokens, long totalTokens)
	{
		var slices = new List<UsageTrendSegment>();
		if (totalTokens <= 0 || tokens.Count == 0)
		{
			return slices;
		}

		var ordered = tokens.OrderByDescending(static pair => pair.Value).ToList();
		long shown = 0;
		long other = 0;
		for (var index = 0; index < ordered.Count; index++)
		{
			var ((provider, model), value) = ordered[index];
			if (index < 5)
			{
				shown += value;
				slices.Add(new UsageTrendSegment(value, ColorIndexFor(provider, model),
					model.Length > 0 ? model : provider));
			}
			else
			{
				other += value;
			}
		}

		if (other > 0 || shown < totalTokens)
		{
			slices.Add(new UsageTrendSegment(Math.Max(other, totalTokens - shown), 6, Strings.UsageStatsOtherModels));
		}

		return slices;
	}

	public static Element TrendChart(IReadOnlyList<UsageTrendBucket> buckets)
	{
		var count = Math.Max(1, buckets.Count);
		var columns = Columns(count);
		var max = buckets.Count == 0 ? 0 : buckets.Max(static bucket => bucket.Tokens);
		var width = BarWidth(buckets.Count);
		// 柱子、基线与日期放在同一个 Grid 的三行里：列宽只有一套，标签不会和柱子错位。
		var grid = new Grid().Columns(columns).Rows($"{TrendHeight},1,auto");
		for (var index = 0; index < buckets.Count; index++)
		{
			var bucket = buckets[index];
			var height = max <= 0 || bucket.Tokens <= 0
				? 0
				: Math.Max(2, TrendHeight * bucket.Tokens / max);

			// 段从下往上堆：最底下的模型对应列表第一条，和环形图同一套颜色。
			var stack = new StackPanel().Orientation(Orientation.Vertical)
				.VerticalAlignment(VerticalAlignment.Bottom)
				.HorizontalAlignment(HorizontalAlignment.Center)
				.Width(width);
			var filled = 0.0;
			for (var segment = bucket.Segments.Count - 1; segment >= 0; segment--)
			{
				var slice = bucket.Segments[segment];
				var share = bucket.Tokens <= 0 ? 0 : height * slice.Tokens / bucket.Tokens;
				// 最后补足余量，舍入误差不会让柱顶缺一条缝。
				var segmentHeight = segment == 0
					? Math.Max(0, height - filled)
					: Math.Round(share, 1);
				filled += segmentHeight;
				var color = slice.ColorIndex;
				stack.Children(new Border()
					.Height(segmentHeight)
					.Width(width)
					.WithTheme((theme, border) => border.Background = SliceColor(AppTheme.For(theme), color)));
			}

			var hit = new Border()
				.Background(AppTheme.Transparent)
				.HoverTip(bucket.Tooltip);
			grid.Children(stack.Row(0).Column(index), hit.Row(0).Column(index));
		}

		grid.Children(new Border().Height(1).Row(1).ColumnSpan(count)
			.WithTheme(static (theme, border) => border.Background = AppTheme.For(theme).BorderSubtle));

		var step = buckets.Count <= 8 ? 1 : buckets.Count <= 30 ? 7 : Math.Max(1, buckets.Count / 6);
		for (var index = 0; index < buckets.Count; index++)
		{
			// 末尾标签与上一个太近时让给上一个，30 天的坐标轴不会叠字。
			var show = index % step == 0 ||
				(index == buckets.Count - 1 && (buckets.Count - 1) % step >= step / 2);
			if (!show)
			{
				continue;
			}

			// 一列只有十几像素，文本放不下：标签跨 step 列，宽度够了才写完整日期。
			// 跨列时贴组首左边缘（柱心与文字起点差半个列宽），单列时居中压住柱子。
			var span = Math.Min(step, buckets.Count - index);
			grid.Children(new TextBlock()
				.Text(buckets[index].Label)
				.FontFamily(AppTheme.MonoFont)
				.FontSize(11)
				.SubtleText()
				.TextWrapping(TextWrapping.NoWrap)
				.Margin(new Thickness(0, 4, 0, 0))
				.HorizontalAlignment(span > 1 ? HorizontalAlignment.Left : HorizontalAlignment.Center)
				.Row(2).Column(index).ColumnSpan(span));
		}

		return grid;
	}

	public static IReadOnlyList<UsageDonutSlice> Slices(IReadOnlyList<ModelStats> models, long totalTokens)
	{
		var slices = new List<UsageDonutSlice>();
		if (totalTokens <= 0)
		{
			return slices;
		}

		var shown = models.Take(6).ToList();
		// 同名模型来自不同供应商时只写模型名会并成两行一样的字；只给重名的那些补供应商。
		var duplicated = shown
			.GroupBy(UsageStatsFormat.ModelName, StringComparer.Ordinal)
			.Where(static group => group.Count() > 1)
			.Select(static group => group.Key)
			.ToHashSet(StringComparer.Ordinal);
		foreach (var model in shown)
		{
			var name = UsageStatsFormat.ModelName(model);
			var full = model.Provider.Length > 0 && model.Model.Length > 0 ? $"{model.Provider}/{name}" : name;
			var label = model.Model.Length > 0 && duplicated.Contains(name) ? full : name;
			slices.Add(new UsageDonutSlice(label, model.Totals.Tokens, model.Totals.Messages,
				ColorIndexFor(model.Provider, model.Model), full));
		}

		var shownTokens = shown.Sum(static model => model.Totals.Tokens);
		if (shownTokens < totalTokens)
		{
			var shownReplies = shown.Sum(static model => model.Totals.Messages);
			slices.Add(new UsageDonutSlice(Strings.UsageStatsOtherModels, totalTokens - shownTokens,
				Math.Max(0, models.Sum(static model => model.Totals.Messages) - shownReplies), 6, Strings.UsageStatsOtherModels));
		}

		return slices;
	}

	public static UsageDonutChart Donut(IReadOnlyList<UsageDonutSlice> slices)
	{
		var chart = new UsageDonutChart();
		chart.SetSlices(slices);
		return chart;
	}

	public static Color SliceColor(AppPalette palette, int index) =>
		palette.TextPrimary.WithAlpha(SliceAlphas[Math.Clamp(index, 0, SliceAlphas.Length - 1)]);

	public static string Columns(int count) => string.Join(',', Enumerable.Repeat("*", Math.Max(1, count)));

	private static readonly byte[] SliceAlphas = [0xF0, 0xCC, 0xA8, 0x88, 0x70, 0x5A, 0x46];
}

/// 模型占比环形图。颜色只用主文字色的透明度阶梯，深浅主题都落在同一套墨色里。
internal sealed class UsageDonutChart : FrameworkElement
{
	private IReadOnlyList<UsageDonutSlice> _slices = [];
	private long _total;

	public UsageDonutChart()
	{
		Width = 168;
		Height = 168;
		IsHitTestVisible = false;
	}

	public void SetSlices(IReadOnlyList<UsageDonutSlice> slices)
	{
		_slices = slices;
		_total = 0;
		foreach (var slice in slices)
		{
			_total += Math.Max(0, slice.Tokens);
		}

		InvalidateVisual();
	}

	protected override Size MeasureContent(Size availableSize) => new(Width, Height);

	protected override void OnThemeChanged(Theme oldTheme, Theme newTheme) => InvalidateVisual();

	protected override void OnRender(IGraphicsContext context)
	{
		var box = Bounds;
		var radius = Math.Min(box.Width, box.Height) / 2 - 2;
		if (radius <= 2 || _total <= 0)
		{
			return;
		}

		var palette = AppTheme.For(Theme);
		var centerX = box.X + box.Width / 2;
		var centerY = box.Y + box.Height / 2;
		var inner = radius * 0.62;
		if (_slices.Count == 1)
		{
			context.FillEllipse(new Rect(centerX - radius, centerY - radius, radius * 2, radius * 2),
				UsageStatsCharts.SliceColor(palette, _slices[0].ColorIndex));
			context.FillEllipse(new Rect(centerX - inner, centerY - inner, inner * 2, inner * 2), palette.CardBackground);
			return;
		}

		var angle = -Math.PI / 2;
		foreach (var slice in _slices)
		{
			var sweep = Math.Tau * slice.Tokens / _total;
			if (sweep <= 0)
			{
				continue;
			}

			// 段间留一道缝，缝宽跟段本身成比例，小段不会被吃掉。
			var gap = Math.Min(0.03, sweep * 0.12);
			var start = angle + gap / 2;
			var end = angle + sweep - gap / 2;
			angle += sweep;
			if (end <= start)
			{
				continue;
			}

			var path = new PathGeometry();
			path.MoveTo(centerX + radius * Math.Cos(start), centerY + radius * Math.Sin(start));
			path.Arc(centerX, centerY, radius, radius, start, end);
			path.LineTo(centerX + inner * Math.Cos(end), centerY + inner * Math.Sin(end));
			path.Arc(centerX, centerY, inner, inner, end, start, counterClockwise: true);
			path.Close();
			context.FillPath(path, UsageStatsCharts.SliceColor(palette, slice.ColorIndex));
		}
	}
}
