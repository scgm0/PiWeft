using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PiWeft.Ai;

namespace PiWeft.CodingAgent.Stats;

public sealed record StatsTotals
{
	public long Input { get; init; }

	public long Output { get; init; }

	public long CacheRead { get; init; }

	public long CacheWrite { get; init; }

	/// <summary>思考 token；多数供应商把它并进 <see cref="Output"/>，这里只存单独回报的部分。</summary>
	public long Reasoning { get; init; }

	public long Messages { get; init; }

	/// <summary>有过用量的会话数。同日多个模型不重复计；子代理会话单独算。</summary>
	public long Sessions { get; init; }

	/// <summary>用户亲手发出的消息数。</summary>
	public long Turns { get; init; }

	/// <summary>会话里写的 cost 加上按价格表估算的部分。</summary>
	public double Cost { get; init; }

	/// <summary>会话自己记下的 cost。</summary>
	public double RecordedCost { get; init; }

	/// <summary>没记 cost 的 token 按价格表估算的钱。</summary>
	public double EstimatedCost { get; init; }

	/// <summary>缓存读按输入价计会多花的钱，用来回答「缓存到底省了多少」。</summary>
	public double CacheSaving { get; init; }

	/// <summary>供应商回报的总 token 数；为 0 时回退到四个桶之和。</summary>
	public long ReportedTokens { get; init; }

	public long Tokens => ReportedTokens > 0 ? ReportedTokens : Input + Output + CacheRead + CacheWrite;

	/// <summary>缓存读取占全部输入侧 token 的比例；没有输入时为空。</summary>
	public double? CacheHitPercent => Input + CacheRead + CacheWrite > 0
		? 100.0 * CacheRead / (Input + CacheRead + CacheWrite)
		: null;

	/// <summary>费用里有估算成分。界面上要和实记费用区分开。</summary>
	public bool CostEstimated => EstimatedCost > 0;

	public static StatsTotals operator +(StatsTotals left, StatsTotals right) => new()
	{
		Input = left.Input + right.Input,
		Output = left.Output + right.Output,
		CacheRead = left.CacheRead + right.CacheRead,
		CacheWrite = left.CacheWrite + right.CacheWrite,
		Reasoning = left.Reasoning + right.Reasoning,
		Messages = left.Messages + right.Messages,
		Sessions = left.Sessions + right.Sessions,
		Turns = left.Turns + right.Turns,
		Cost = left.Cost + right.Cost,
		RecordedCost = left.RecordedCost + right.RecordedCost,
		EstimatedCost = left.EstimatedCost + right.EstimatedCost,
		CacheSaving = left.CacheSaving + right.CacheSaving,
		ReportedTokens = left.ReportedTokens + right.ReportedTokens,
	};
}

public sealed record DailyStats(string Date, StatsTotals Totals);

public sealed record DailyModelStats(string Date, IReadOnlyList<ModelStats> Models);

public sealed record DailyProjectStats(string Date, IReadOnlyList<ProjectStats> Projects);

public sealed record ModelStats(string Provider, string Model, StatsTotals Totals)
{
	/// <summary>模型展示名；没有模型名时退回「未知模型」。</summary>
	public string DisplayName => Model.Length > 0 ? Model : Provider.Length > 0 ? Provider : string.Empty;
}

public sealed record ProjectStats(string Directory, StatsTotals Totals);

public sealed record ProviderStats(string Provider, StatsTotals Totals);

/// <summary>一个会话有过用量的日期集合；区间会话数靠它与区间求交去重。</summary>
public sealed record SessionDays(IReadOnlyList<string> Dates);

/// <summary>某一天的模型与项目拆解，供热力图下钻。</summary>
public sealed record DailyUsage(
	string Date,
	StatsTotals Totals,
	IReadOnlyList<ModelStats> Models,
	IReadOnlyList<ProjectStats> Projects);

/// <summary>一段连续日期内的用量切片。</summary>
public sealed record UsageStatsSlice(
	IReadOnlyList<DailyStats> Days,
	IReadOnlyList<DailyModelStats> DailyModels,
	IReadOnlyList<ModelStats> Models,
	StatsTotals Totals,
	long PeakDayTokens,
	string? PeakDay,
	int ActiveDays,
	int CurrentStreakDays,
	int LongestStreakDays)
{
	/// <summary>区间首日与末日（yyyy-MM-dd）。全部历史时为实际数据首尾。</summary>
	public string Start { get; init; } = string.Empty;

	public string End { get; init; } = string.Empty;

	/// <summary>区间内的会话数；同一天多个模型不重复计。</summary>
	public long Sessions { get; init; }

	/// <summary>区间内用户亲手发出的消息数。</summary>
	public long Turns { get; init; }

	public IReadOnlyList<ProviderStats> Providers { get; init; } = [];

	public IReadOnlyList<ProjectStats> Projects { get; init; } = [];

	/// <summary>切片里的子代理总量，已包含在 <see cref="Totals"/> 里。</summary>
	public StatsTotals SubagentTotals { get; init; } = new();
}

public sealed record UsageStatsReport(
	IReadOnlyList<DailyStats> Days,
	IReadOnlyList<ModelStats> Models,
	IReadOnlyList<ProjectStats> Projects,
	StatsTotals Totals)
{
	public static UsageStatsReport Empty { get; } = new([], [], [], new StatsTotals());

	/// <summary>按日期拆开的模型用量；区间切片和趋势图只从这里取。</summary>
	public IReadOnlyList<DailyModelStats> DailyModels { get; init; } = [];

	/// <summary>扫描到的会话文件数。</summary>
	public int Sessions { get; init; }

	/// <summary>用户亲手发出的消息数；注入上下文不计。</summary>
	public int Turns { get; init; }

	/// <summary>按供应商汇总的用量。</summary>
	public IReadOnlyList<ProviderStats> Providers { get; init; } = [];

	/// <summary>按日期拆开的项目用量；热力图下钻只从这里取。</summary>
	public IReadOnlyList<DailyProjectStats> DailyProjects { get; init; } = [];

	/// <summary>子代理会话的用量，已经包含在 <see cref="Totals"/> 里。</summary>
	public StatsTotals SubagentTotals { get; init; } = new();

	/// <summary>子代理会话数，已经包含在 <see cref="Sessions"/> 里。</summary>
	public int SubagentSessions { get; init; }

	/// <summary>每个会话有量的日期；区间会话数从这里去重，跨天会话不会重复计数。</summary>
	public IReadOnlyList<SessionDays> SessionDays { get; init; } = [];

	/// <summary>子代理按日拆开的用量；区间里的子代理占比从这里算。</summary>
	public IReadOnlyList<DailyStats> SubagentDays { get; init; } = [];

	/// <summary>单个会话内助手回复时长之和的最大值（毫秒）；没有时长记录时退回首末时间跨度。</summary>
	public double LongestSessionMs { get; init; }

	/// <summary>是否只扫描了部分会话，或某份文件读失败时保留了旧数据。</summary>
	public bool Truncated { get; init; }
}

public sealed record UsageHeatCell(string Date, long Tokens, int Level);

public sealed record UsageStatsOptions
{
	public int MaxFiles { get; init; } = 2000;

	public int MaxFilesPerProject { get; init; } = 2000;

	/// <summary>单行字节上限；0 表示不限制。超长行整行跳过。</summary>
	public int MaxLineBytes { get; init; } = 256 * 1024;

	public DateTimeOffset? Since { get; init; }

	public string? Project { get; init; }

	/// <summary>按哪个时区把时间戳归到自然日；缺省用本机时区。</summary>
	public TimeZoneInfo? TimeZone { get; init; }

	public Func<string, string, ModelCostRates?>? Rates { get; init; }
}

/// 跨会话用量统计。只读会话 JSONL，逐行解析，文件数与行长都有上限。
/// 单次调用不缓存；要反复刷新时传入 ScanState，按文件增量重读。
public static partial class UsageStats
{
	private static ReadOnlySpan<byte> UsageMarker => "\"usage\""u8;

	private static ReadOnlySpan<byte> TimestampMarker => "\"timestamp\""u8;

	private static ReadOnlySpan<byte> SessionMarker => "\"session\""u8;

	private static ReadOnlySpan<byte> MessageMarker => "\"message\""u8;

	private static ReadOnlySpan<byte> RoleMarker => "\"role\""u8;

	/// 顶层字段全在行首：几 MB 的工具结果正文没必要为了找 "message"/"timestamp" 整行扫一遍。
	private const int HeadScanBytes = 512;

	private static ReadOnlySpan<byte> Head(ReadOnlySpan<byte> line) =>
		line.Length > HeadScanBytes ? line[..HeadScanBytes] : line;

	private static ReadOnlySpan<byte> AssistantValue => "assistant"u8;

	private static ReadOnlySpan<byte> UserValue => "user"u8;

	private static ReadOnlySpan<byte> CustomTypeMarker => "\"customType\""u8;

	public static string DefaultRoot()
	{
		var configured = Environment.GetEnvironmentVariable(Session.SessionPaths.EnvSessionDir);
		return !string.IsNullOrEmpty(configured) ? configured : Path.Combine(Session.SessionPaths.GetAgentDir(), "sessions");
	}

	public static UsageStatsReport Scan(string sessionsRoot, UsageStatsOptions? options = null, CancellationToken cancellationToken = default)
		=> Scan(sessionsRoot, state: null, options, cancellationToken);

	/// <summary>
	/// 在 <paramref name="state"/> 上做增量扫描：未改动的文件直接复用上次的聚合，
	/// 只重读新增或变更的文件。重读与解析随变更量增长；报告构建仍随文件数与天数增长。
	/// </summary>
	public static UsageStatsReport Scan(
		string sessionsRoot,
		ScanState? state,
		UsageStatsOptions? options = null,
		CancellationToken cancellationToken = default)
	{
		options ??= new UsageStatsOptions();
		var timeZone = options.TimeZone ?? TimeZoneInfo.Local;
		state?.Prepare(sessionsRoot, timeZone, options);
		state?.EnsureLoaded();
		state?.BeginScan();

		var scanned = new List<FileScan>();
		var turns = 0;
		var longestSessionMs = 0.0;
		var truncated = false;
		var rootExists = Directory.Exists(sessionsRoot);
		HashSet<string>? seen = state is null ? null : new HashSet<string>(StringComparer.Ordinal);
		var candidates = new List<FileCandidate>();

		if (rootExists)
		{
			var remaining = Math.Max(0, options.MaxFiles);
			foreach (var directory in EnumerateDirectories(sessionsRoot, options.Project))
			{
				if (remaining == 0 || cancellationToken.IsCancellationRequested)
				{
					truncated = true;
					break;
				}

				var projectFiles = 0;
				foreach (var file in EnumerateSessionFiles(directory))
				{
					if (remaining == 0 || projectFiles >= options.MaxFilesPerProject)
					{
						truncated = true;
						break;
					}

					if (cancellationToken.IsCancellationRequested)
					{
						break;
					}

					projectFiles++;
					remaining--;
					seen?.Add(file);

					FileScan? cached = null;
					if (state is not null)
					{
						state.TryGetFile(file, out var found);
						cached = found;
					}

					var (length, writeTicks) = Snapshot(file);
					candidates.Add(new FileCandidate(file, directory, cached, length, writeTicks));
				}
			}
		}

		var scans = new FileScan?[candidates.Count];
		var pending = new List<int>();
		for (var index = 0; index < candidates.Count; index++)
		{
			var candidate = candidates[index];
			if (candidate.Cached is { } cached && candidate.Length >= 0 &&
				cached.Length == candidate.Length && cached.LastWriteTicks == candidate.WriteTicks)
			{
				scans[index] = cached;
				continue;
			}

			pending.Add(index);
		}

		if (state is not null)
		{
			state.ReparsedFiles = pending.Count;
		}

		// 按文件并行：每个文件的聚合互相独立，合并顺序不影响结果。全量首扫 2.4–2.7 s → 0.5 s，
		// 页缓存热 0.85 s → 0.3–0.4 s。增量场景常常只有一两个文件，串行省掉调度开销。
		if (pending.Count <= 2)
		{
			foreach (var index in pending)
			{
				var candidate = candidates[index];
				scans[index] = ScanFile(candidate.File, candidate.Directory, candidate.Cached,
					candidate.Length, candidate.WriteTicks, options, timeZone, cancellationToken);
			}
		}
		else
		{
			// 大文件先开始：末尾只剩一个 47 MiB 文件时，其它线程已经在等它收尾。
			var order = pending.ToArray();
			Array.Sort(order, (left, right) => candidates[right].Length.CompareTo(candidates[left].Length));
			Parallel.For(
				0,
				order.Length,
				new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) },
				slot =>
				{
					var index = order[slot];
					var candidate = candidates[index];
					scans[index] = ScanFile(candidate.File, candidate.Directory, candidate.Cached,
						candidate.Length, candidate.WriteTicks, options, timeZone, cancellationToken);
				});
		}

		var sessions = candidates.Count;
		for (var index = 0; index < candidates.Count; index++)
		{
			var candidate = candidates[index];
			var scan = scans[index];
			if (scan is null)
			{
				// 取消或读失败时保留上一份数据，别让页面上的总量缩水；
				// 但这份数据已经旧了，报告要标成不完整。
				scan = candidate.Cached;
				if (scan is not null)
				{
					truncated = true;
				}
			}
			else if (state is not null && !ReferenceEquals(scan, candidate.Cached))
			{
				state.SetFile(candidate.File, scan);
				if (scan.Resumed)
				{
					state.ResumedFiles++;
				}
			}

			// 文件在 sessions 目录里就算一次会话；头部损坏但仍有 usage 的文件不能显示成 0 会话。
			if (scan is null)
			{
				continue;
			}

			scanned.Add(scan);
			turns += scan.Turns;
			var wallClock = scan.Start is { } start && scan.End is { } end && end > start
				? (end - start).TotalMilliseconds
				: 0;
			// 有回复时长但缺消息时间戳时不能退回首末跨度，否则和 SessionStatistics 的活跃时长口径不一致。
			longestSessionMs = Math.Max(longestSessionMs, scan.HasDurations ? scan.ActiveMs : wallClock);
		}

		if (cancellationToken.IsCancellationRequested)
		{
			truncated = true;
		}

		// 根目录不存在时看到的不是“文件都删了”，跳过裁剪，免得临时不可用清掉整份缓存。
		// 只按取消判断：MaxFiles 截断是稳定配置，按它保留缓存会让内存里堆着永远扫不到的文件；
		// 取消则相反，seen 只是已枚举的前缀，裁剪会把没来得及枚举的全删掉。
		if (rootExists)
		{
			state?.Trim(seen, options.Project, cancellationToken.IsCancellationRequested);
		}

		state?.PersistIfDirty();

		var report = BuildReport(scanned, options, sessions, turns, longestSessionMs, truncated);
		state?.EndScan(rootExists, sessions, truncated);
		return report;
	}

	private readonly record struct FileCandidate(
		string File,
		string Directory,
		FileScan? Cached,
		long Length,
		long WriteTicks);

	private static UsageStatsReport BuildReport(
		List<FileScan> scans,
		UsageStatsOptions options,
		int sessions,
		int turns,
		double longestSessionMs,
		bool truncated)
	{
		var days = new Dictionary<DateOnly, Bucket>();
		var models = new Dictionary<ModelKey, Bucket>();
		var providers = new Dictionary<string, Bucket>(StringComparer.Ordinal);
		var projects = new Dictionary<string, Bucket>(StringComparer.Ordinal);
		var dailyModels = new Dictionary<DateOnly, Dictionary<ModelKey, Bucket>>();
		var dailyProjects = new Dictionary<DateOnly, Dictionary<string, Bucket>>();
		var subagentDays = new Dictionary<DateOnly, Bucket>();
		var dailySessions = new Dictionary<DateOnly, int>();
		var dailyTurns = new Dictionary<DateOnly, int>();
		List<SessionDays> sessionDays = [with(capacity: scans.Count)];
		var undated = new Bucket();
		var subagent = new Bucket();
		var subagentSessions = 0;
		var rates = options.Rates;

		// 文件缓存里保留未定价的 token 桶，价格只在这里应用一次；rates 变化不必重扫文件。
		foreach (var scan in scans)
		{
			var dailyProject = default(Dictionary<string, Bucket>);
			foreach (var (date, byModel) in scan.Days)
			{
				if (!days.TryGetValue(date, out var day))
				{
					day = new Bucket();
					days[date] = day;
				}

				if (!dailyModels.TryGetValue(date, out var daily))
				{
					daily = new Dictionary<ModelKey, Bucket>();
					dailyModels[date] = daily;
				}

				dailyProject ??= GetOrAddProjectDay(date);
				foreach (var (key, bucket) in byModel)
				{
					var cost = bucket.Price(rates, key.Provider, key.Model);
					day.AddCosted(bucket, cost);
					AddCosted(daily, key, bucket, cost);
					AddCosted(models, key, bucket, cost);
					AddCosted(providers, key.Provider, bucket, cost);
					AddCosted(projects, scan.Project, bucket, cost);
					AddCosted(dailyProject, scan.Project, bucket, cost);
					if (scan.IsSubagent)
					{
						subagent.AddCosted(bucket, cost);
						if (!subagentDays.TryGetValue(date, out var subagentDay))
						{
							subagentDay = new Bucket();
							subagentDays[date] = subagentDay;
						}

						subagentDay.AddCosted(bucket, cost);
					}
				}
			}

			foreach (var (key, bucket) in scan.Undated)
			{
				var cost = bucket.Price(rates, key.Provider, key.Model);
				undated.AddCosted(bucket, cost);
				AddCosted(models, key, bucket, cost);
				AddCosted(providers, key.Provider, bucket, cost);
				AddCosted(projects, scan.Project, bucket, cost);
				if (scan.IsSubagent)
				{
					subagent.AddCosted(bucket, cost);
				}
			}

			if (scan.SessionDates.Count > 0)
			{
				sessionDays.Add(new SessionDays([.. scan.SessionDates.Order().Select(FormatDate)]));
			}

			foreach (var date in scan.SessionDates)
			{
				dailySessions[date] = dailySessions.GetValueOrDefault(date) + 1;
			}

			foreach (var (date, count) in scan.TurnsByDay)
			{
				dailyTurns[date] = dailyTurns.GetValueOrDefault(date) + count;
			}

			if (scan.IsSubagent && scan.SessionDates.Count > 0)
			{
				subagentSessions++;
			}

			Dictionary<string, Bucket> GetOrAddProjectDay(DateOnly date)
			{
				if (!dailyProjects.TryGetValue(date, out var map))
				{
					map = new Dictionary<string, Bucket>(StringComparer.Ordinal);
					dailyProjects[date] = map;
				}

				return map;
			}
		}

		var total = Sum(days.Values, undated, dailySessions.Values.Sum(), dailyTurns.Values.Sum());
		return new UsageStatsReport(
			[.. days.OrderBy(static pair => pair.Key).Select(pair => new DailyStats(
				FormatDate(pair.Key),
				pair.Value.ToTotals() with
				{
					Sessions = dailySessions.GetValueOrDefault(pair.Key),
					Turns = dailyTurns.GetValueOrDefault(pair.Key),
				}))],
			[.. models.OrderByDescending(static pair => pair.Value.Tokens).ThenByDescending(static pair => pair.Value.Cost)
				.Select(static pair => new ModelStats(pair.Key.Provider, pair.Key.Model, pair.Value.ToTotals()))],
			[.. projects.OrderByDescending(static pair => pair.Value.Tokens)
				.Select(static pair => new ProjectStats(pair.Key, pair.Value.ToTotals()))],
			total)
		{
			DailyModels =
			[
				.. dailyModels.OrderBy(static pair => pair.Key).Select(static pair => new DailyModelStats(
					FormatDate(pair.Key),
					[.. pair.Value.OrderByDescending(static bucket => bucket.Value.Tokens)
						.ThenByDescending(static bucket => bucket.Value.Cost)
						.Select(static bucket => new ModelStats(bucket.Key.Provider, bucket.Key.Model, bucket.Value.ToTotals()))]))
			],
			DailyProjects =
			[
				.. dailyProjects.OrderBy(static pair => pair.Key).Select(static pair => new DailyProjectStats(
					FormatDate(pair.Key),
					[.. pair.Value.OrderByDescending(static bucket => bucket.Value.Tokens)
						.Select(static bucket => new ProjectStats(bucket.Key, bucket.Value.ToTotals()))]))
			],
			Providers =
			[
				.. providers.OrderByDescending(static pair => pair.Value.Tokens)
					.Select(static pair => new ProviderStats(pair.Key, pair.Value.ToTotals()))
			],
			SessionDays = sessionDays,
			SubagentDays =
			[
				.. subagentDays.OrderBy(static pair => pair.Key)
					.Select(static pair => new DailyStats(FormatDate(pair.Key), pair.Value.ToTotals()))
			],
			Sessions = sessions,
			Turns = turns,
			SubagentTotals = subagent.ToTotals(),
			SubagentSessions = subagentSessions,
			LongestSessionMs = longestSessionMs,
			Truncated = truncated,
		};
	}

	private static void AddCosted<TKey>(Dictionary<TKey, Bucket> map, TKey key, Bucket source, PricedCost cost)
		where TKey : notnull
	{
		ref var target = ref CollectionsMarshal.GetValueRefOrAddDefault(map, key, out _);
		target ??= new Bucket();
		target.AddCosted(source, cost);
	}

	/// <summary>
	/// 取最近 <paramref name="days"/> 个自然日的切片；<paramref name="days"/> 为 0 时返回全部历史。
	/// 返回的日序列连续补齐，图表不必再处理空档。
	/// </summary>
	public static UsageStatsSlice Slice(UsageStatsReport report, int days, DateOnly today)
	{
		DateOnly? start = null;
		if (days > 0)
		{
			start = today.AddDays(1 - days);
		}
		else if (report.Days.Count > 0 &&
			DateOnly.TryParseExact(report.Days[0].Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first))
		{
			start = first;
		}

		return SliceRange(report, start ?? today, today);
	}

	/// <summary>
	/// 取 <paramref name="start"/> 到 <paramref name="end"/> 的闭区间切片。
	/// 会话数按会话与区间求交去重；连续天数是「区间末尾往回数」，月末/周末都被算作当下。
	/// </summary>
	public static UsageStatsSlice SliceRange(UsageStatsReport report, DateOnly start, DateOnly end)
	{
		if (end < start)
		{
			(end, start) = (start, end);
		}

		var byDate = new Dictionary<DateOnly, StatsTotals>();
		foreach (var day in report.Days)
		{
			if (DateOnly.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
			{
				byDate[date] = day.Totals;
			}
		}

		List<DailyStats> series = [with(capacity: Math.Max(0, end.DayNumber - start.DayNumber + 1))];
		for (var date = start; date <= end; date = date.AddDays(1))
		{
			series.Add(new DailyStats(FormatDate(date), byDate.TryGetValue(date, out var dayTotals)
				? dayTotals
				: new StatsTotals()));
		}

		var startText = FormatDate(start);
		var endText = FormatDate(end);
		var dailyModels = new List<DailyModelStats>();
		var modelBuckets = new Dictionary<ModelKey, Bucket>();
		var providerBuckets = new Dictionary<string, Bucket>(StringComparer.Ordinal);
		foreach (var day in report.DailyModels)
		{
			if (day.Date.Length == 0 ||
				!DateOnly.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
				date < start || date > end)
			{
				continue;
			}

			var kept = new List<ModelStats>(day.Models.Count);
			foreach (var model in day.Models)
			{
				kept.Add(model);
				var key = new ModelKey(model.Provider, model.Model);
				if (!modelBuckets.TryGetValue(key, out var bucket))
				{
					bucket = new Bucket();
					modelBuckets[key] = bucket;
				}

				bucket.Add(model.Totals);
				if (!providerBuckets.TryGetValue(model.Provider, out var provider))
				{
					provider = new Bucket();
					providerBuckets[model.Provider] = provider;
				}

				provider.Add(model.Totals);
			}

			if (kept.Count > 0)
			{
				dailyModels.Add(new DailyModelStats(day.Date, kept));
			}
		}

		var dailyProjects = new List<DailyProjectStats>();
		var projectBuckets = new Dictionary<string, Bucket>(StringComparer.Ordinal);
		foreach (var day in report.DailyProjects)
		{
			if (day.Date.Length == 0 || string.CompareOrdinal(day.Date, startText) < 0 ||
				string.CompareOrdinal(day.Date, endText) > 0)
			{
				continue;
			}

			dailyProjects.Add(day);
			foreach (var project in day.Projects)
			{
				if (!projectBuckets.TryGetValue(project.Directory, out var bucket))
				{
					bucket = new Bucket();
					projectBuckets[project.Directory] = bucket;
				}

				bucket.Add(project.Totals);
			}
		}

		// 旧报告没有日模型数据时，至少让「全部」区间能显示模型排行。
		var models = modelBuckets
			.OrderByDescending(static pair => pair.Value.Tokens).ThenByDescending(static pair => pair.Value.Cost)
			.Select(static pair => new ModelStats(pair.Key.Provider, pair.Key.Model, pair.Value.ToTotals()))
			.ToList();
		if (models.Count == 0 && report.DailyModels.Count == 0)
		{
			models = [.. report.Models];
		}

		var projects = projectBuckets
			.OrderByDescending(static pair => pair.Value.Tokens)
			.Select(static pair => new ProjectStats(pair.Key, pair.Value.ToTotals()))
			.ToList();
		if (projects.Count == 0 && report.DailyProjects.Count == 0)
		{
			projects = [.. report.Projects];
		}

		var providers = providerBuckets
			.OrderByDescending(static pair => pair.Value.Tokens)
			.Select(static pair => new ProviderStats(pair.Key, pair.Value.ToTotals()))
			.ToList();
		if (providers.Count == 0 && report.Providers.Count == 0)
		{
			// 老报告没有供应商桶：从模型行现推，别让「供应商用量」整卡消失。
			foreach (var model in models)
			{
				if (!providerBuckets.TryGetValue(model.Provider, out var bucket))
				{
					bucket = new Bucket();
					providerBuckets[model.Provider] = bucket;
				}

				bucket.Add(model.Totals);
			}

			providers = [.. providerBuckets.OrderByDescending(static pair => pair.Value.Tokens)
				.Select(static pair => new ProviderStats(pair.Key, pair.Value.ToTotals()))];
		}

		long peak = 0;
		string? peakDay = null;
		var activeDays = 0;
		var longestStreak = 0;
		var run = 0;
		var totals = new Bucket();
		foreach (var day in series)
		{
			totals.Add(day.Totals);
			var tokens = day.Totals.Tokens;
			if (tokens > 0)
			{
				activeDays++;
				run++;
				if (run > longestStreak)
				{
					longestStreak = run;
				}
			}
			else
			{
				run = 0;
			}

			if (tokens > peak)
			{
				peak = tokens;
				peakDay = day.Date;
			}
		}

		// 序列连续且以区间末日结尾，当前连续天数从尾部倒数即可，不再建集合重复解析日期。
		var currentStreak = 0;
		var index = series.Count - 1;
		if (index >= 0 && series[index].Totals.Tokens == 0)
		{
			index--;
		}

		while (index >= 0 && series[index].Totals.Tokens > 0)
		{
			currentStreak++;
			index--;
		}

		var totalsValue = totals.ToTotals();
		return new UsageStatsSlice(
			series,
			dailyModels,
			models,
			totalsValue,
			peak,
			peakDay,
			activeDays,
			currentStreak,
			longestStreak)
		{
			Start = startText,
			End = endText,
			Sessions = CountSessions(report, startText, endText),
			Turns = totalsValue.Turns,
			Providers = providers,
			Projects = projects,
			SubagentTotals = SumSubagent(report, startText, endText),
		};
	}

	/// <summary>会话与区间有交集的算一个；同一天多个模型不重复计。</summary>
	private static long CountSessions(UsageStatsReport report, string start, string end)
	{
		long count = 0;
		foreach (var session in report.SessionDays)
		{
			var dates = session.Dates;
			// 日期串是 yyyy-MM-dd 且按升序放好，字典序即时间序，找到第一个不小于 start 的即可。
			var low = 0;
			var high = dates.Count;
			while (low < high)
			{
				var middle = (low + high) / 2;
				if (string.CompareOrdinal(dates[middle], start) < 0)
				{
					low = middle + 1;
				}
				else
				{
					high = middle;
				}
			}

			if (low < dates.Count && string.CompareOrdinal(dates[low], end) <= 0)
			{
				count++;
			}
		}

		return count;
	}

	private static StatsTotals SumSubagent(UsageStatsReport report, string start, string end)
	{
		var sum = new Bucket();
		foreach (var day in report.SubagentDays)
		{
			if (day.Date.Length == 0 || string.CompareOrdinal(day.Date, start) < 0 ||
				string.CompareOrdinal(day.Date, end) > 0)
			{
				continue;
			}

			sum.Add(day.Totals);
		}

		return sum.ToTotals();
	}

	/// <summary>某一天的模型与项目拆解；那天没有任何用量时返回 null。</summary>
	public static DailyUsage? DayUsage(UsageStatsReport report, string date)
	{
		DailyStats? day = null;
		foreach (var candidate in report.Days)
		{
			if (string.Equals(candidate.Date, date, StringComparison.Ordinal))
			{
				day = candidate;
				break;
			}
		}

		if (day is null)
		{
			return null;
		}

		IReadOnlyList<ModelStats> models = [];
		foreach (var candidate in report.DailyModels)
		{
			if (string.Equals(candidate.Date, date, StringComparison.Ordinal))
			{
				models = candidate.Models;
				break;
			}
		}

		IReadOnlyList<ProjectStats> projects = [];
		foreach (var candidate in report.DailyProjects)
		{
			if (string.Equals(candidate.Date, date, StringComparison.Ordinal))
			{
				projects = candidate.Projects;
				break;
			}
		}

		return new DailyUsage(date, day.Totals, models, projects);
	}

	public static IReadOnlyList<UsageHeatCell> Heatmap(UsageStatsReport report, int weeks = 26, DateOnly? today = null)
	{
		weeks = Math.Clamp(weeks, 1, 104);
		var byDate = new Dictionary<string, long>(StringComparer.Ordinal);
		foreach (var day in report.Days)
		{
			byDate[day.Date] = day.Totals.Tokens;
		}

		var last = today ?? DateOnly.FromDateTime(DateTime.Now);
		// 对齐到本周周一，让列是整周。
		var end = last.AddDays(-(((int)last.DayOfWeek + 6) % 7));
		var start = end.AddDays(-7 * (weeks - 1));
		var max = byDate.Count == 0 ? 0 : byDate.Values.Max();

		var cells = new List<UsageHeatCell>(weeks * 7);
		for (var date = start; date <= end.AddDays(6); date = date.AddDays(1))
		{
			var key = FormatDate(date);
			var tokens = date <= last && byDate.TryGetValue(key, out var value) ? value : 0;
			cells.Add(new UsageHeatCell(key, tokens, Level(tokens, max)));
		}

		return cells;
	}

	private static int Level(long tokens, long max)
	{
		if (tokens <= 0 || max <= 0)
		{
			return 0;
		}

		var ratio = (double)tokens / max;
		return ratio switch
		{
			<= 0.25 => 1,
			<= 0.5 => 2,
			<= 0.75 => 3,
			_ => 4,
		};
	}

	private static IEnumerable<string> EnumerateDirectories(string root, string? project)
	{
		if (project is { Length: > 0 })
		{
			var direct = Path.Combine(root, project);
			if (Directory.Exists(direct))
			{
				yield return direct;
				yield break;
			}
		}

		string[] directories;
		try
		{
			directories = Directory.GetDirectories(root);
		}
		catch (IOException)
		{
			yield break;
		}
		catch (UnauthorizedAccessException)
		{
			yield break;
		}

		foreach (var directory in directories)
		{
			yield return directory;
		}
	}

	private static IEnumerable<string> EnumerateSessionFiles(string directory)
	{
		string[] files;
		try
		{
			files = Directory.GetFiles(directory, "*" + Session.SessionFormat.Extension);
		}
		catch (IOException)
		{
			yield break;
		}
		catch (UnauthorizedAccessException)
		{
			yield break;
		}

		// 排序比较器不要每次比较都 Path.GetFileName：O(n log n) 次截取分配。
		if (files.Length > 1)
		{
			var names = new string[files.Length];
			for (var index = 0; index < files.Length; index++)
			{
				names[index] = Path.GetFileName(files[index]);
			}

			Array.Sort(names, files, StringComparer.Ordinal);
			Array.Reverse(files);
		}

		foreach (var file in files)
		{
			yield return file;
		}
	}

	internal readonly record struct ModelKey(string Provider, string Model);

	private static FileScan? ScanFile(
		string file,
		string directory,
		FileScan? cached,
		long length,
		long writeTicks,
		UsageStatsOptions options,
		TimeZoneInfo timeZone,
		CancellationToken cancellationToken)
	{
		// 只有上次读到了换行收尾的 EOF 且首尾字节都对得上，才能从断点续读；否则整份重扫。
		var resume = cached is { Boundary: > 0 } && cached.Boundary == cached.Length && length > cached.Boundary &&
			BoundaryMatches(file, cached.Boundary, cached.BoundaryHash, cached.HeadHash);
		var scan = resume ? cached!.Clone() : new FileScan { Project = Path.GetFileName(directory) };
		scan.Resumed = resume;
		var firstLine = !resume;
		var lineCount = 0;
		var cancelled = false;
		var bytesRead = -1L;

		try
		{
			using var reader = new Session.Utf8LineReader(file, resume ? cached!.Boundary : 0, options.MaxLineBytes);
			while (reader.TryReadLine(out var line))
			{
				if ((++lineCount & 0xFF) == 0 && cancellationToken.IsCancellationRequested)
				{
					cancelled = true;
					break;
				}

				// 超长行由 reader 丢弃，返回空行；这里再核一次长度覆盖 reader 未启用上限的情况。
				if (line.Length == 0 || (options.MaxLineBytes > 0 && line.Length > options.MaxLineBytes))
				{
					continue;
				}

				var hasTimestamp = TryReadTimestamp(line, out var timestamp);
				if (hasTimestamp)
				{
					if (scan.Start is null || timestamp < scan.Start)
					{
						scan.Start = timestamp;
					}

					if (scan.End is null || timestamp > scan.End)
					{
						scan.End = timestamp;
					}
				}

				// 第一行按会话头解析；第三方写出的 JSON 可能带空格，不能只靠前缀匹配。
				if (firstLine)
				{
					firstLine = false;
					if (TryReadHeader(reader.CurrentLineMemory, out var headerCwd, out var headerOrigin))
					{
						if (headerCwd is { Length: > 0 })
						{
							scan.Project = headerCwd;
						}

						scan.IsSubagent = string.Equals(headerOrigin, "subagent", StringComparison.Ordinal);
						continue;
					}
				}

				// 只看 message 条目：先取角色，工具结果/用户/系统正文都不必再扫一遍找 usage。
				if (Head(line).IndexOf(MessageMarker) >= 0)
				{
					var role = ReadRole(line);
					if (role.Length > 0 && !role.SequenceEqual(AssistantValue))
					{
						if (role.SequenceEqual(UserValue) && line.IndexOf(CustomTypeMarker) < 0)
						{
							scan.Turns++;
							if (hasTimestamp)
							{
								var day = DateOf(timestamp, timeZone);
								scan.TurnsByDay[day] = scan.TurnsByDay.GetValueOrDefault(day) + 1;
							}
						}

						continue;
					}
				}

				if (line.IndexOf(UsageMarker) < 0 || (!hasTimestamp && Head(line).IndexOf(TimestampMarker) < 0))
				{
					continue;
				}

				if (options.Since is { } cutoff && hasTimestamp && timestamp < cutoff)
				{
					continue;
				}

				var date = hasTimestamp ? DateOf(timestamp, timeZone) : (DateOnly?)null;
				var sample = ScanLine(reader.CurrentLineMemory, date, scan);
				if (sample.DurationMs > 0)
				{
					scan.HasDurations = true;
					// 消息行缺 message.timestamp 时用行时间戳兜底：很多写入方只在行上记时间，
					// 拿不到起点会让「最长聊天时长」整段丢掉。
					var start = sample.Timestamp > 0
						? sample.Timestamp
						: hasTimestamp ? timestamp.ToUnixTimeMilliseconds() : 0;
					if (start > 0)
					{
						scan.Active.Add(start, start + sample.DurationMs);
					}
				}
			}

			bytesRead = reader.BytesRead;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			// 单个文件读失败不影响整体统计；不保存半截状态，下次按长度/时间变化重试。
			return null;
		}

		if (cancelled || cancellationToken.IsCancellationRequested)
		{
			return null;
		}

		// 只在整份文件读完且以换行收尾时记边界：下次追加可从边界续读，不用重扫全文。
		scan.Boundary = 0;
		if (length > 0 && bytesRead == length && TryCaptureBoundary(file, length, out var boundaryHash, out var headHash))
		{
			scan.Boundary = length;
			scan.BoundaryHash = boundaryHash;
			scan.HeadHash = headHash;
		}

		scan.Length = length;
		scan.LastWriteTicks = writeTicks;
		return scan;
	}

	private static (double DurationMs, long Timestamp) ScanLine(ReadOnlyMemory<byte> line, DateOnly? date, FileScan scan)
	{
		if (!TryReadUsageLine(line, out var sample))
		{
			return default;
		}

		// 供应商总量通常等于四个桶之和；总量更大时保留它（思考等额外口径），
		// 总量更小时用桶之和，避免明细比合计还大。总量缺失则用桶之和。
		var bucketTokens = sample.Input + sample.Output + sample.CacheRead + sample.CacheWrite;
		var totalTokens = sample.ReportedTokens > bucketTokens ? sample.ReportedTokens : bucketTokens;
		scan.Add(date, new ModelKey(sample.Provider, sample.Model), sample.Input, sample.Output,
			sample.CacheRead, sample.CacheWrite, sample.Reasoning, totalTokens, sample.Messages, sample.Cost);
		return (sample.DurationMs, sample.Timestamp);
	}

	private static DateOnly DateOf(DateTimeOffset timestamp, TimeZoneInfo timeZone) =>
		DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, timeZone).DateTime);

	private static bool TryReadHeader(ReadOnlyMemory<byte> line, out string? cwd, out string? origin)
	{
		cwd = null;
		origin = null;
		if (line.Span.IndexOf(SessionMarker) < 0)
		{
			return false;
		}

		using var document = TryParse(line);
		if (document is null)
		{
			return false;
		}

		var root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object || ReadString(root, "type") != "session")
		{
			return false;
		}

		cwd = ReadString(root, "cwd");
		origin = ReadString(root, "origin");
		return true;
	}

	private static ReadOnlySpan<byte> ReadRole(ReadOnlySpan<byte> line)
	{
		var index = Head(line).IndexOf(RoleMarker);
		if (index < 0)
		{
			return default;
		}

		var rest = line[(index + RoleMarker.Length)..];
		while (rest.Length > 0 && (rest[0] == (byte)':' || rest[0] == (byte)' ' || rest[0] == (byte)'\t'))
		{
			rest = rest[1..];
		}

		if (rest.Length == 0 || rest[0] != (byte)'"')
		{
			return default;
		}

		rest = rest[1..];
		var end = rest.IndexOf((byte)'"');
		return end < 0 ? default : rest[..end];
	}

	private static bool TryReadTimestamp(ReadOnlySpan<byte> line, out DateTimeOffset timestamp)
	{
		timestamp = default;
		var index = Head(line).IndexOf(TimestampMarker);
		if (index < 0)
		{
			return false;
		}

		index += TimestampMarker.Length;
		while (index < line.Length && (line[index] == (byte)':' || line[index] == (byte)' ' || line[index] == (byte)'\t'))
		{
			index++;
		}

		if (index >= line.Length || line[index] != (byte)'"')
		{
			return false;
		}

		index++;
		var end = line[index..].IndexOf((byte)'"');
		if (end <= 0)
		{
			return false;
		}

		var value = line.Slice(index, end);
		// 会话文件里每行都有时间戳，几百万行乘以 DateTimeOffset.TryParse 的托管解析是很实的一笔。
		// ISO 8601 的固定形态先走手写快速路径，形态不符再交给通用解析器。
		if (TryParseIsoTimestamp(value, out timestamp))
		{
			return true;
		}

		Span<char> buffer = stackalloc char[64];
		if (value.Length > buffer.Length)
		{
			return false;
		}

		var length = Encoding.UTF8.GetChars(value, buffer);
		return DateTimeOffset.TryParse(buffer[..length], CultureInfo.InvariantCulture,
			DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out timestamp);
	}

	/// 解析 `yyyy-MM-ddTHH:mm:ss[.fffffff][Z|±hh:mm]`；形态不符返回 false 交给回退路径。
	private static bool TryParseIsoTimestamp(ReadOnlySpan<byte> value, out DateTimeOffset timestamp)
	{
		timestamp = default;
		if (value.Length < 19 ||
			value[4] != (byte)'-' || value[7] != (byte)'-' ||
			(value[10] != (byte)'T' && value[10] != (byte)'t' && value[10] != (byte)' ') ||
			value[13] != (byte)':' || value[16] != (byte)':')
		{
			return false;
		}

		if (!TryDigits(value, 0, 4, out var year) || !TryDigits(value, 5, 2, out var month) ||
			!TryDigits(value, 8, 2, out var day) || !TryDigits(value, 11, 2, out var hour) ||
			!TryDigits(value, 14, 2, out var minute) || !TryDigits(value, 17, 2, out var second))
		{
			return false;
		}

		var index = 19;
		long fraction = 0;
		if (index < value.Length && value[index] == (byte)'.')
		{
			index++;
			var digits = 0;
			while (index < value.Length && digits < 7 && IsDigit(value[index]))
			{
				fraction = (fraction * 10) + (value[index] - (byte)'0');
				digits++;
				index++;
			}

			// 七位以后的精度丢掉：DateTimeOffset 的 tick 只到 100ns。
			while (index < value.Length && IsDigit(value[index]))
			{
				index++;
			}

			while (digits < 7)
			{
				fraction *= 10;
				digits++;
			}
		}

		var offset = TimeSpan.Zero;
		if (index < value.Length && value[index] is (byte)'Z' or (byte)'z')
		{
			index++;
		}
		else if (index < value.Length && value[index] is (byte)'+' or (byte)'-')
		{
			var negative = value[index] == (byte)'-';
			index++;
			if (index + 5 > value.Length ||
				!TryDigits(value, index, 2, out var offsetHours) ||
				value[index + 2] != (byte)':' ||
				!TryDigits(value, index + 3, 2, out var offsetMinutes))
			{
				return false;
			}

			var span = new TimeSpan(offsetHours, offsetMinutes, 0);
			offset = negative ? span.Negate() : span;
			index += 5;
		}

		// 多种写法混着来时（无时区、尾随字符）交给通用解析器，别在这里猜。
		if (index != value.Length)
		{
			return false;
		}

		if (year < 1 || year > 9999 || month < 1 || month > 12 || day < 1 || day > 31 ||
			hour > 23 || minute > 59 || second > 59 || offset.Duration() > TimeSpan.FromHours(14))
		{
			return false;
		}

		try
		{
			timestamp = new DateTimeOffset(year, month, day, hour, minute, second, offset).AddTicks(fraction);
			return true;
		}
		catch (ArgumentOutOfRangeException)
		{
			return false;
		}
	}

	private static bool IsDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';

	private static bool TryDigits(ReadOnlySpan<byte> value, int start, int count, out int result)
	{
		result = 0;
		if (start < 0 || start + count > value.Length)
		{
			return false;
		}

		for (var index = 0; index < count; index++)
		{
			var digit = value[start + index];
			if (!IsDigit(digit))
			{
				return false;
			}

			result = (result * 10) + (digit - (byte)'0');
		}

		return true;
	}

	private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

	private static JsonDocument? TryParse(ReadOnlyMemory<byte> line)
	{
		try
		{
			return JsonDocument.Parse(line);
		}
		catch (JsonException)
		{
			// 单行损坏只丢这一行，不能让同一文件后面的用量全消失。
			return null;
		}
	}

	private static string? ReadString(JsonElement element, string property) =>
		element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	private static StatsTotals Sum(IEnumerable<Bucket> buckets, Bucket extra, long sessions, long turns)
	{
		var sum = new Bucket();
		foreach (var bucket in buckets)
		{
			sum.Add(bucket);
		}

		sum.Add(extra);
		return sum.ToTotals() with { Sessions = sessions, Turns = turns };
	}

	/// <summary>一个桶按价格表算出来的钱。<paramref name="CacheSaving"/> 是缓存读相对输入价省下的部分。</summary>
	internal readonly record struct PricedCost(double Recorded, double Estimated, double CacheSaving)
	{
		public double Total => Recorded + Estimated;
	}

	/// <summary>中间态里的桶快照。字段顺序由类型固定，读写两端不再各自排一遍。</summary>
	internal readonly record struct BucketState(
		long Input,
		long Output,
		long CacheRead,
		long CacheWrite,
		long Reasoning,
		long Turns,
		long ReportedTokens,
		long Messages,
		double Cost,
		double RecordedCost,
		double EstimatedCost,
		double CacheSaving,
		long UnpricedInput,
		long UnpricedOutput,
		long UnpricedCacheRead,
		long UnpricedCacheWrite);

	internal sealed class Bucket
	{
		public long Input { get; private set; }

		public long Output { get; private set; }

		public long CacheRead { get; private set; }

		public long CacheWrite { get; private set; }

		public long Reasoning { get; private set; }

		/// <summary>用户轮次；只出现在日/区间这类由 DailyStats 合成的桶里。</summary>
		public long Turns { get; private set; }

		public long ReportedTokens { get; private set; }

		public long Messages { get; private set; }

		/// <summary>已写进会话的 cost 加上按价格表估算的部分；拆分另记在两个明细字段里。</summary>
		public double Cost { get; private set; }

		public double RecordedCost { get; private set; }

		public double EstimatedCost { get; private set; }

		public double CacheSaving { get; private set; }

		public long UnpricedInput { get; private set; }

		public long UnpricedOutput { get; private set; }

		public long UnpricedCacheRead { get; private set; }

		public long UnpricedCacheWrite { get; private set; }

		public long Tokens => ReportedTokens > 0 ? ReportedTokens : Input + Output + CacheRead + CacheWrite;

		public void Add(long input, long output, long cacheRead, long cacheWrite, long reasoning,
			long reportedTokens, long messages, double cost)
		{
			Input += input;
			Output += output;
			CacheRead += cacheRead;
			CacheWrite += cacheWrite;
			Reasoning += reasoning;
			ReportedTokens += reportedTokens;
			Messages += messages;
			if (cost > 0)
			{
				Cost += cost;
				RecordedCost += cost;
				return;
			}

			UnpricedInput += input;
			UnpricedOutput += output;
			UnpricedCacheRead += cacheRead;
			UnpricedCacheWrite += cacheWrite;
		}

		/// <summary>把已经定过价的桶并进来；token 原样带过，钱按 <paramref name="cost"/> 累加。</summary>
		public void AddCosted(Bucket source, PricedCost cost)
		{
			Input += source.Input;
			Output += source.Output;
			CacheRead += source.CacheRead;
			CacheWrite += source.CacheWrite;
			Reasoning += source.Reasoning;
			ReportedTokens += source.Tokens;
			Messages += source.Messages;
			Cost += cost.Total;
			RecordedCost += cost.Recorded;
			EstimatedCost += cost.Estimated;
			CacheSaving += cost.CacheSaving;
		}

		/// <summary>没记 cost 的 token 按价格表估算；缓存节省按输入价与缓存读价之差算在同一份桶上。</summary>
		public PricedCost Price(Func<string, string, ModelCostRates?>? rates, string provider, string model)
		{
			if (rates is null || rates(provider, model) is not { } value)
			{
				return new PricedCost(Cost, 0, 0);
			}

			var estimated = 0.0;
			if (UnpricedInput + UnpricedOutput + UnpricedCacheRead + UnpricedCacheWrite > 0)
			{
				estimated = value.Input / 1_000_000.0 * UnpricedInput + value.Output / 1_000_000.0 * UnpricedOutput +
					value.CacheRead / 1_000_000.0 * UnpricedCacheRead + value.CacheWrite / 1_000_000.0 * UnpricedCacheWrite;
			}

			// 缓存读单价高于输入价时没有节省，别把负值画成收益。
			var saving = Math.Max(0, value.Input - value.CacheRead) / 1_000_000.0 * CacheRead;
			return new PricedCost(Cost, estimated, saving);
		}

		public Bucket Clone() => new()
		{
			Input = Input,
			Output = Output,
			CacheRead = CacheRead,
			CacheWrite = CacheWrite,
			Reasoning = Reasoning,
			Turns = Turns,
			ReportedTokens = ReportedTokens,
			Messages = Messages,
			Cost = Cost,
			RecordedCost = RecordedCost,
			EstimatedCost = EstimatedCost,
			CacheSaving = CacheSaving,
			UnpricedInput = UnpricedInput,
			UnpricedOutput = UnpricedOutput,
			UnpricedCacheRead = UnpricedCacheRead,
			UnpricedCacheWrite = UnpricedCacheWrite,
		};

		/// <summary>从中间态读回的桶直接落位；未定价的四个桶必须一起还原，否则重算价格时会漏掉未定价的部分。</summary>
		internal void Restore(BucketState state)
		{
			Input = state.Input;
			Output = state.Output;
			CacheRead = state.CacheRead;
			CacheWrite = state.CacheWrite;
			Reasoning = state.Reasoning;
			ReportedTokens = state.ReportedTokens;
			Messages = state.Messages;
			Turns = state.Turns;
			Cost = state.Cost;
			RecordedCost = state.RecordedCost;
			EstimatedCost = state.EstimatedCost;
			CacheSaving = state.CacheSaving;
			UnpricedInput = state.UnpricedInput;
			UnpricedOutput = state.UnpricedOutput;
			UnpricedCacheRead = state.UnpricedCacheRead;
			UnpricedCacheWrite = state.UnpricedCacheWrite;
		}

		/// <summary>合并已经定过价的总量；用于日期序列与区间累加，不再套第二遍价格。</summary>
		public void Add(StatsTotals totals)
		{
			Input += totals.Input;
			Output += totals.Output;
			CacheRead += totals.CacheRead;
			CacheWrite += totals.CacheWrite;
			Reasoning += totals.Reasoning;
			Turns += totals.Turns;
			ReportedTokens += totals.Tokens;
			Messages += totals.Messages;
			Cost += totals.Cost;
			RecordedCost += totals.RecordedCost;
			EstimatedCost += totals.EstimatedCost;
			CacheSaving += totals.CacheSaving;
		}

		public void Add(Bucket other) => Add(other.ToTotals());

		public StatsTotals ToTotals() => new()
		{
			Input = Input,
			Output = Output,
			CacheRead = CacheRead,
			CacheWrite = CacheWrite,
			Reasoning = Reasoning,
			Turns = Turns,
			ReportedTokens = ReportedTokens,
			Messages = Messages,
			Cost = Cost,
			RecordedCost = RecordedCost,
			EstimatedCost = EstimatedCost,
			CacheSaving = CacheSaving,
		};
	}
}
