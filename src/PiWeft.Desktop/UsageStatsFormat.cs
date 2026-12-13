using System.Globalization;
using PiWeft.CodingAgent.Stats;

namespace PiWeft.Desktop;

/// 使用统计的读数格式。token 缩写、聊天时长与日期标签集中在这里，
/// 面板与测试用同一套口径，避免「1.2M」和「1.2 M」两种写法。
internal static class UsageStatsFormat
{
	public static string Tokens(long tokens) => tokens switch
	{
		>= 1_000_000_000 => (tokens / 1_000_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "B",
		>= 1_000_000 => (tokens / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M",
		>= 1_000 => (tokens / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K",
		_ => tokens.ToString(CultureInfo.InvariantCulture),
	};

	public static string Duration(double milliseconds)
	{
		if (!double.IsFinite(milliseconds) || milliseconds <= 0)
		{
			return "--";
		}

		if (milliseconds < 60_000)
		{
			return "<1 分";
		}

		var minutes = (long)(milliseconds / 60_000);

		var days = minutes / (24 * 60);
		var hours = minutes % (24 * 60) / 60;
		var rest = minutes % 60;
		if (days > 0)
		{
			return hours > 0 ? $"{days} 天 {hours} 小时" : $"{days} 天";
		}

		if (hours > 0)
		{
			return rest > 0 ? $"{hours} 小时 {rest} 分" : $"{hours} 小时";
		}

		return $"{rest} 分";
	}

	public static string Days(int days) => $"{days} 天";

	/// <summary>百分比。99.96 不显示成 100：四舍五入到整数会在「差一点满」时骗人。</summary>
	public static string Percent(double? value)
	{
		if (value is not { } number || !double.IsFinite(number))
		{
			return "--";
		}

		var rounded = Math.Round(number, 1);
		if (number < 100 && rounded >= 100)
		{
			rounded = 99.9;
		}

		return rounded.ToString("0.#", CultureInfo.InvariantCulture) + "%";
	}

	/// <summary>费用。小于一分钱显示 &lt;0.01，没定价显示 --。</summary>
	public static string Cost(double cost, bool known = true)
	{
		if (!known || !double.IsFinite(cost) || cost <= 0)
		{
			return "--";
		}

		return cost < 0.005
			? "<$0.01"
			: "$" + cost.ToString(cost >= 100 ? "0" : "0.##", CultureInfo.InvariantCulture);
	}

	/// <summary>估算费用后面加 *，和实记的区分开。</summary>
	public static string Cost(double cost, bool known, bool estimated)
	{
		var text = Cost(cost, known);
		return estimated && text != "--" ? text + "*" : text;
	}

	public static string ModelName(ModelStats model) =>
		model.DisplayName.Length > 0 ? model.DisplayName : Strings.UsageStatsUnknownModel;

	public static string DayLabel(string date) =>
		DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
			? parsed.ToString("M/d", CultureInfo.InvariantCulture)
			: date;

	public static string MonthLabel(string month) =>
		DateTime.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
			? parsed.ToString("yy/M", CultureInfo.InvariantCulture)
			: month;

	/// <summary>会话数；有子代理时在括号里注明其中多少个。</summary>
	public static string Sessions(long sessions, long subagentSessions)
	{
		var text = sessions.ToString(System.Globalization.CultureInfo.InvariantCulture);
		var subagent = Math.Min(sessions, Math.Max(0, subagentSessions));
		return subagent > 0 ? $"{text}（其中子代理 {subagent}）" : text;
	}

	/// <summary>排行行的「tokens · 费用」。</summary>
	public static string ProjectValue(string tokens, string cost) => $"{tokens} · {cost}";

	/// <summary>周期区间里的短日期，省掉年份。</summary>
	public static string PeriodDate(DateOnly date) =>
		date.ToString("M/d", CultureInfo.InvariantCulture);

	/// <summary>完整日期，用在当天明细与提示里。</summary>
	public static string FullDate(DateOnly date) =>
		date.ToString("yyyy/M/d", CultureInfo.InvariantCulture);

	/// <summary>与上一段比：有增有减带符号，上一段空时写「新增」。</summary>
	public static string Delta(long current, long previous)
	{
		if (previous <= 0)
		{
			return current > 0 ? Strings.UsageStatsDeltaNew : "--";
		}

		var percent = (current - previous) * 100.0 / previous;
		var rounded = (long)Math.Round(percent, MidpointRounding.AwayFromZero);
		return rounded switch
		{
			0 => "0%",
			> 0 => "+" + rounded + "%",
			_ => rounded + "%",
		};
	}

	/// <summary>热力图刻度用的「M月」，入参是 yyyy-MM-dd。</summary>
	public static string MonthTick(string date) =>
		DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
			? $"{parsed.Month}月"
			: string.Empty;

	public static string ShortDate(string date) =>
		DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
			? parsed.ToString("yyyy/M/d", CultureInfo.InvariantCulture)
			: date;

	public static string RefreshTime(DateTimeOffset time) =>
		time.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
}
