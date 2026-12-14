using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Stats;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public class UsageStatsTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-stats-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string _sessions;

	public UsageStatsTests()
	{
		_sessions = Path.Combine(_root, "sessions");
		Directory.CreateDirectory(_sessions);
	}

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private void Session(string project, string fileName, params string[] lines)
	{
		var directory = Path.Combine(_sessions, project);
		Directory.CreateDirectory(directory);
		File.WriteAllLines(Path.Combine(directory, fileName), lines);
	}

	private static string Header(string timestamp, string cwd) =>
		$$"""{"type":"session","version":3,"id":"s1","timestamp":"{{timestamp}}","cwd":"{{cwd}}"}""";

	private static string User(string timestamp) =>
		"{\"type\":\"message\",\"id\":\"u-" + timestamp + "\",\"timestamp\":\"" + timestamp +
		"\",\"message\":{\"role\":\"user\",\"content\":\"hi\"}}";

	private static string Assistant(string timestamp, string provider, string model, long input, long output, long cacheRead = 0, long cacheWrite = 0, double? cost = null, double? durationMs = null, long? totalTokens = null, long reasoning = 0)
	{
		var usage = $"{{\"input\":{input},\"output\":{output},\"cacheRead\":{cacheRead},\"cacheWrite\":{cacheWrite}" +
			(reasoning > 0 ? $",\"reasoning\":{reasoning}" : string.Empty) +
			(cost is { } value ? $",\"cost\":{{\"total\":{value.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}" : string.Empty) +
			(totalTokens is { } total ? $",\"totalTokens\":{total}" : string.Empty) + "}";
		var duration = durationMs is { } ms
			? $",\"durationMs\":{ms.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
			: string.Empty;
		var messageTimestamp = DateTimeOffset.TryParse(timestamp,
			System.Globalization.CultureInfo.InvariantCulture,
			System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
			? parsed.ToUnixTimeMilliseconds()
			: 0;
		return $"{{\"type\":\"message\",\"id\":\"m1\",\"parentId\":null,\"timestamp\":\"{timestamp}\",\"message\":{{\"role\":\"assistant\",\"provider\":\"{provider}\",\"model\":\"{model}\",\"usage\":{usage}{duration},\"timestamp\":{messageTimestamp}}}}}";
	}

	[Fact]
	public void ScanAggregatesDaysModelsAndProjects()
	{
		Session("--a--", "2026-01-01T10-00-00-000Z_s1.jsonl",
			Header("2026-01-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-01-01T10:00:01.000Z", "openai", "gpt-a", 100, 10, cost: 0.5),
			Assistant("2026-01-02T09:00:00.000Z", "openai", "gpt-a", 200, 20, cost: 1.5),
			// 工具结果里也含 "usage" 字样，但角色不是 assistant，不应计入。
			"""{"type":"message","id":"t1","timestamp":"2026-01-02T09:00:02.000Z","message":{"role":"toolResult","content":[{"type":"text","text":"usage"}]}}""");

		Session("--b--", "2026-01-02T11-00-00-000Z_s2.jsonl",
			Header("2026-01-02T11:00:00.000Z", "/work/beta"),
			Assistant("2026-01-02T11:00:01.000Z", "anthropic", "claude", 300, 30, cacheRead: 40, cost: 2.0));

		var report = UsageStats.Scan(_sessions);

		Assert.Equal(600, report.Totals.Input);
		Assert.Equal(60, report.Totals.Output);
		Assert.Equal(40, report.Totals.CacheRead);
		Assert.Equal(3, report.Totals.Messages);
		Assert.Equal(4.0, report.Totals.Cost, 6);

		// 日期升序，且两天的令牌数正确。
		Assert.Equal(["2026-01-01", "2026-01-02"], report.Days.Select(static day => day.Date));
		Assert.Equal(110, report.Days[0].Totals.Tokens);
		Assert.Equal(590, report.Days[1].Totals.Tokens);

		// 模型分两行：gpt-a 两条消息，claude 一条且带缓存读。
		Assert.Equal(2, report.Models.Count);
		Assert.Contains(report.Models, static model => model is { Provider: "openai", Model: "gpt-a" } && model.Totals.Messages == 2);
		Assert.Contains(report.Models, static model => model is { Provider: "anthropic", Model: "claude" } && model.Totals.CacheRead == 40);

		// 项目名取会话头里的 cwd。
		Assert.Equal(["/work/alpha", "/work/beta"], report.Projects.Select(static project => project.Directory).Order(StringComparer.Ordinal));
	}

	[Fact]
	public void ScanSkipsToolOutputAndCountsUsageEntriesWithoutMessages()
	{
		Session("--a--", "2026-02-01T00-00-00-000Z_s1.jsonl",
			Header("2026-02-01T00:00:00.000Z", "/work/alpha"),
			// 缓存保温：用量条目，令牌计入但不算助手回复。
			"""{"type":"usage","id":"u1","timestamp":"2026-02-01T00:00:05.000Z","kind":"cache_warm","provider":"openai","model":"gpt-a","usage":{"input":7,"output":0,"cacheRead":3,"cacheWrite":0}}""",
			Assistant("2026-02-01T00:00:06.000Z", "openai", "gpt-a", 10, 1));

		var report = UsageStats.Scan(_sessions);

		Assert.Equal(17, report.Totals.Input);
		Assert.Equal(3, report.Totals.CacheRead);
		Assert.Equal(1, report.Totals.Messages);
	}

	[Fact]
	public void ScanHonoursSinceProjectFiltersAndFileLimits()
	{
		Session("--a--", "2026-03-01T00-00-00-000Z_s1.jsonl",
			Header("2026-03-01T00:00:00.000Z", "/work/alpha"),
			Assistant("2026-03-01T00:00:01.000Z", "openai", "gpt-a", 10, 1));
		Session("--b--", "2026-03-02T00-00-00-000Z_s2.jsonl",
			Header("2026-03-02T00:00:00.000Z", "/work/beta"),
			Assistant("2026-03-02T00:00:01.000Z", "openai", "gpt-a", 100, 10));

		// Since 只保留 3 月 2 日之后。
		var recent = UsageStats.Scan(_sessions, new UsageStatsOptions { Since = new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero) });
		Assert.Equal(100, recent.Totals.Input);

		// Project 过滤到单个项目目录。
		var onlyBeta = UsageStats.Scan(_sessions, new UsageStatsOptions { Project = "--b--" });
		Assert.Equal(100, onlyBeta.Totals.Input);
		Assert.Single(onlyBeta.Projects);

		// 文件上限为 1 时只读最近的一个。
		var latest = UsageStats.Scan(_sessions, new UsageStatsOptions { MaxFiles = 1 });
		Assert.Equal(1, latest.Totals.Messages);
	}

	[Fact]
	public void ScanComputesCostFromRatesWhenSessionsLackCost()
	{
		Session("--a--", "2026-04-01T00-00-00-000Z_s1.jsonl",
			Header("2026-04-01T00:00:00.000Z", "/work/alpha"),
			Assistant("2026-04-01T00:00:01.000Z", "openai", "gpt-a", 1_000_000, 1_000_000, cacheRead: 1_000_000, cacheWrite: 1_000_000));

		var rates = new ModelCostRates { Input = 1, Output = 2, CacheRead = 0.1, CacheWrite = 0.5 };
		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { Rates = (_, _) => rates });

		Assert.Equal(1 + 2 + 0.1 + 0.5, report.Totals.Cost, 6);
	}

	[Fact]
	public void ScanIgnoresOversizedLinesAndMissingRoots()
	{
		Session("--a--", "2026-05-01T00-00-00-000Z_s1.jsonl",
			Header("2026-05-01T00:00:00.000Z", "/work/alpha"),
			Assistant("2026-05-01T00:00:01.000Z", "openai", "gpt-a", 10, 1),
			// 超长行直接跳过，不让它撑爆一次刷新。
			$$"""{"type":"message","timestamp":"2026-05-01T00:00:02.000Z","message":{"role":"assistant","provider":"openai","model":"gpt-a","usage":{"input":999,"output":999},"pad":"{{new string('x', 5000)}}"}, "junk":"usage"}""");

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { MaxLineBytes = 1024 });
		Assert.Equal(10, report.Totals.Input);

		// 不存在的根目录返回空报告，不抛异常。
		Assert.Empty(UsageStats.Scan(Path.Combine(_root, "missing")).Days);
		Assert.Equal(0, UsageStats.Scan(Path.Combine(_root, "missing")).Totals.Tokens);
	}

	[Fact]
	public void ScanTracksDailyModelsSessionsTurnsAndLongestSession()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			"""{"type":"message","id":"u1","timestamp":"2026-06-01T10:00:01.000Z","message":{"role":"user","content":"hi"}}""",
			Assistant("2026-06-01T10:04:00.000Z", "openai", "gpt-a", 100, 10, cost: 0.5),
			Assistant("2026-06-01T10:20:00.000Z", "anthropic", "claude", 200, 20, cacheRead: 30, cost: 0.25),
			// 注入上下文也是 user 角色，但带 customType，不算用户轮次。
			"""{"type":"message","id":"u2","timestamp":"2026-06-01T10:21:00.000Z","message":{"role":"user","customType":"injected","content":"context"}}""");

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(1, report.Sessions);
		Assert.Equal(1, report.Turns);
		Assert.Equal(21 * 60 * 1000, report.LongestSessionMs, 0);
		var day = Assert.Single(report.DailyModels);
		Assert.Equal("2026-06-01", day.Date);
		Assert.Equal(["claude", "gpt-a"], day.Models.Select(static model => model.Model));
		Assert.Equal(30, day.Models[0].Totals.CacheRead);
	}

	[Fact]
	public void ScanFlagsTruncatedFileLimits()
	{
		Session("--a--", "2026-06-03T10-00-00-000Z_s3.jsonl",
			Header("2026-06-03T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-03T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		Session("--a--", "2026-06-02T10-00-00-000Z_s2.jsonl",
			Header("2026-06-02T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-02T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		Session("--b--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/beta"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));

		var limited = UsageStats.Scan(_sessions, new UsageStatsOptions { MaxFiles = 2, TimeZone = TimeZoneInfo.Utc });
		Assert.True(limited.Truncated);
		Assert.Equal(2, limited.Sessions);

		var perProject = UsageStats.Scan(_sessions, new UsageStatsOptions { MaxFilesPerProject = 1, TimeZone = TimeZoneInfo.Utc });
		Assert.True(perProject.Truncated);
		Assert.Equal(2, perProject.Sessions);

		var complete = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });
		Assert.False(complete.Truncated);
		Assert.Equal(3, complete.Sessions);
	}

	[Fact]
	public void ScanPrefersReplyDurationsOverWallClockSpan()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:10:00.000Z", "openai", "gpt-a", 10, 1, durationMs: 60_000),
			Assistant("2026-06-01T11:00:00.000Z", "openai", "gpt-a", 10, 1, durationMs: 120_000));

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		// 墙钟跨度 60 分钟，但真实回复时长只有 3 分钟；空闲间隔不能算聊天时长。
		Assert.Equal(180_000, report.LongestSessionMs, 0);
	}

	[Fact]
	public void ScanAcceptsUtf8BomInSessionFiles()
	{
		var directory = Path.Combine(_sessions, "--a--");
		Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, "2026-06-01T10-00-00-000Z_s1.jsonl");
		var lines = string.Join('\n',
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		File.WriteAllBytes(path, [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(lines)]);

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(1, report.Sessions);
		Assert.Equal(10, report.Totals.Input);
	}

	[Fact]
	public void ScanAcceptsSpacedJsonFromImportedSessions()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			"""{ "type": "session", "version": 3, "id": "s1", "timestamp": "2026-06-01T10:00:00.000Z", "cwd": "/work/alpha" }""",
			"""{ "type": "message", "id": "u1", "timestamp": "2026-06-01T10:00:00.000Z", "message": { "role": "user", "content": "hi" } }""",
			"""{ "type": "message", "id": "a1", "timestamp": "2026-06-01T10:04:00.000Z", "message": { "role": "assistant", "provider": "openai", "model": "gpt-a", "usage": { "input": 10, "output": 1 } } }""");

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(1, report.Sessions);
		Assert.Equal(1, report.Turns);
		Assert.Equal("/work/alpha", Assert.Single(report.Projects).Directory);
		Assert.Equal(4 * 60 * 1000, report.LongestSessionMs, 0);
	}

	[Fact]
	public void ScanBucketsDaysInTheRequestedTimeZone()
	{
		Session("--a--", "2026-06-01T20-00-00-000Z_s1.jsonl",
			Header("2026-06-01T20:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T20:00:01.000Z", "openai", "gpt-a", 10, 1));

		var zone = TimeZoneInfo.CreateCustomTimeZone("Test+08", TimeSpan.FromHours(8), "Test+08", "Test+08");
		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = zone });

		Assert.Equal("2026-06-02", Assert.Single(report.Days).Date);
	}

	[Fact]
	public void SliceFillsMissingDaysAndComputesPeakAndStreak()
	{
		var days = new[]
		{
			new DailyStats("2026-06-01", new StatsTotals { Input = 100 }),
			new DailyStats("2026-06-03", new StatsTotals { Input = 300 }),
			new DailyStats("2026-06-05", new StatsTotals { Input = 50 }),
		};
		var dailyModels = new[]
		{
			new DailyModelStats("2026-06-03", [new ModelStats("openai", "gpt-a", new StatsTotals { Input = 300, Messages = 1 })]),
			new DailyModelStats("2026-06-01", [new ModelStats("openai", "gpt-a", new StatsTotals { Input = 100, Messages = 1 })]),
		};
		var report = new UsageStatsReport(days, [], [], new StatsTotals { Input = 450 })
		{
			DailyModels = dailyModels,
		};

		var recent = UsageStats.Slice(report, 5, new DateOnly(2026, 6, 5));
		Assert.Equal(5, recent.Days.Count);
		Assert.Equal(450, recent.Totals.Input);
		Assert.Equal(300, recent.PeakDayTokens);
		Assert.Equal("2026-06-03", recent.PeakDay);
		Assert.Equal(3, recent.ActiveDays);
		Assert.Equal(1, recent.CurrentStreakDays);
		Assert.Equal(1, recent.LongestStreakDays);
		Assert.Equal(400, Assert.Single(recent.Models).Totals.Input);

		var all = UsageStats.Slice(report, 0, new DateOnly(2026, 6, 5));
		Assert.Equal("2026-06-01", all.Days[0].Date);
		Assert.Equal(5, all.Days.Count);
	}

	[Fact]
	public void ScanMatchesSessionStatisticsForTheSameSession()
	{
		var directory = Path.Combine(_sessions, "--a--");
		Directory.CreateDirectory(directory);
		var start = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
		var path = Path.Combine(directory, "2026-06-01T10-00-00-000Z_s1.jsonl");
		var header = new SessionHeader { Id = "s1", Timestamp = Iso(start), Cwd = "/work/alpha" };
		var user = new SessionMessageEntry
		{
			Id = "u1",
			Timestamp = Iso(start.AddSeconds(1)),
			Message = new UserMessage { Timestamp = start.AddSeconds(1).ToUnixTimeMilliseconds(), Content = "hi" },
		};
		var reply = new SessionMessageEntry
		{
			Id = "a1",
			Timestamp = Iso(start.AddSeconds(2)),
			Message = new AssistantMessage
			{
				Timestamp = start.AddSeconds(2).ToUnixTimeMilliseconds(),
				Provider = "openai",
				Model = "gpt-a",
				Content = [new TextContent { Text = new string('x', 5000) }],
				Usage = UsageOf(100, 10, 20, 5, 135, 0.5),
				DurationMs = 60_000,
			},
		};
		var cacheWarm = new UsageEntry
		{
			Id = "warm",
			Timestamp = Iso(start.AddSeconds(70)),
			Kind = "cache_warm",
			Provider = "openai",
			Model = "gpt-a",
			Usage = UsageOf(7, 0, 3, 0, 10, 0.01),
		};
		var tool = new SessionMessageEntry
		{
			Id = "tool",
			Timestamp = Iso(start.AddSeconds(80)),
			Message = new ToolResultMessage
			{
				ToolCallId = "call",
				ToolName = "read",
				Content = [new TextContent { Text = "tool output" }],
				IsError = false,
				DurationMs = 20,
				// 工具结果上的 usage 不算模型回复；两边都应忽略。
				Usage = UsageOf(999, 0, 0, 0, 999, 9),
			},
		};
		var compaction = new CompactionEntry
		{
			Id = "compact",
			Timestamp = Iso(start.AddSeconds(90)),
			Summary = "summary",
			FirstKeptEntryId = "u1",
			// 压缩/分支摘要用量在 SessionStatistics 里也不计；保持两边同口径。
			Usage = UsageOf(500, 50, 0, 0, 550, 5),
		};
		var branch = new BranchSummaryEntry
		{
			Id = "branch",
			Timestamp = Iso(start.AddSeconds(100)),
			FromId = "u1",
			Summary = "branch",
			Usage = UsageOf(600, 60, 0, 0, 660, 6),
		};
		var reply2 = new SessionMessageEntry
		{
			Id = "a2",
			Timestamp = Iso(start.AddSeconds(120)),
			Message = new AssistantMessage
			{
				Timestamp = start.AddSeconds(120).ToUnixTimeMilliseconds(),
				Provider = "openai",
				Model = "gpt-a",
				Content = [new TextContent { Text = new string('y', 3000) }],
				Usage = UsageOf(200, 20, 30, 0, 250, 0.25),
				DurationMs = 30_000,
			},
		};

		File.WriteAllLines(path,
		[
			SessionJson.Serialize(header), SessionJson.Serialize(user), SessionJson.Serialize(reply),
			SessionJson.Serialize(cacheWarm), SessionJson.Serialize(tool), SessionJson.Serialize(compaction),
			SessionJson.Serialize(branch), SessionJson.Serialize(reply2),
		]);

		var manager = SessionManager.Open(path);
		var expected = new SessionStatisticsCache().Get(manager);
		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(expected.Input, report.Totals.Input);
		Assert.Equal(expected.Output, report.Totals.Output);
		Assert.Equal(expected.CacheRead, report.Totals.CacheRead);
		Assert.Equal(expected.CacheWrite, report.Totals.CacheWrite);
		Assert.Equal(expected.Tokens, report.Totals.Tokens);
		Assert.Equal(expected.Cost, report.Totals.Cost, 6);
		Assert.Equal(expected.AssistantMessages, report.Totals.Messages);
		Assert.Equal(expected.UserMessages, report.Turns);
		Assert.Equal(1, report.Sessions);
		Assert.Equal(90_000, report.LongestSessionMs, 0);
	}

	private static string Iso(DateTimeOffset time) =>
		time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

	private static Usage UsageOf(long input, long output, long cacheRead, long cacheWrite, long total, double cost) => new()
	{
		Input = input,
		Output = output,
		CacheRead = cacheRead,
		CacheWrite = cacheWrite,
		TotalTokens = total,
		Cost = new UsageCost { Total = cost },
	};

	[Fact]
	public void PersistentSessionAppendWritesToTheFile()
	{
		var manager = SessionManager.Create("/work", Path.Combine(_root, "sessions"));
		var path = manager.SessionFile!;
		var before = new FileInfo(path).Length;
		manager.AppendMessage(new UserMessage { Content = "hi" });

		// 使用统计靠文件长度/写入时间发现变化，追加必须真的落到文件上。
		Assert.True(new FileInfo(path).Length > before);
	}

	[Fact]
	public void ScanCountsAFileWithoutAHeaderAsASession()
	{
		var directory = Path.Combine(_sessions, "--a--");
		Directory.CreateDirectory(directory);
		File.WriteAllLines(Path.Combine(directory, "2026-06-01T10-00-00-000Z_s1.jsonl"),
		[
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1),
		]);

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(1, report.Sessions);
		Assert.Equal(10, report.Totals.Input);
	}

	[Fact]
	public void ScanSkipsAMalformedLineWithoutLosingTheRestOfTheFile()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1),
			// 带 usage/timestamp 标记但 JSON 不完整；只跳过这一行。
			"""{"type":"message","timestamp":"2026-06-01T10:00:02.000Z","message":{"role":"assistant","usage":""",
			Assistant("2026-06-01T10:01:00.000Z", "openai", "gpt-a", 20, 2));

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(30, report.Totals.Input);
		Assert.Equal(2, report.Totals.Messages);
	}

	[Fact]
	public void ScanMergesOverlappingReplyDurations()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1, durationMs: 60_000),
			Assistant("2026-06-01T10:00:31.000Z", "openai", "gpt-a", 10, 1, durationMs: 60_000),
			Assistant("2026-06-01T10:05:00.000Z", "openai", "gpt-a", 10, 1, durationMs: 30_000));

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		// 前两段重叠 30 秒，并集 90 秒；再加 30 秒独立回复，总活跃 120 秒，而不是 150 秒。
		Assert.Equal(120_000, report.LongestSessionMs, 0);
	}

	[Fact]
	public void ScanUsesProviderTotalWhenItExceedsTheBucketSum()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			// 供应商总量大于四桶之和（例如思考令牌），保留供应商总量。
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 100, 10, cacheRead: 5, totalTokens: 500),
			// 供应商总量小于四桶之和时退回桶之和，不能让明细大于合计。
			Assistant("2026-06-01T10:01:01.000Z", "openai", "gpt-a", 100, 10, cacheRead: 5, totalTokens: 50));

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(200, report.Totals.Input);
		Assert.Equal(20, report.Totals.Output);
		Assert.Equal(10, report.Totals.CacheRead);
		Assert.Equal(615, report.Totals.Tokens);
		Assert.Equal(615, Assert.Single(report.Days).Totals.Tokens);
		Assert.Equal(615, Assert.Single(report.Models).Totals.Tokens);
	}

	[Fact]
	public void CacheHitPercentUsesAllPromptSideBuckets()
	{
		var totals = new StatsTotals { Input = 100, CacheRead = 300, CacheWrite = 100 };
		Assert.Equal(60, totals.CacheHitPercent);
		Assert.Null(new StatsTotals().CacheHitPercent);
	}

	[Fact]
	public void HeatmapBucketsTheLastWeeksIntoFourLevels()
	{
		var days = new[]
		{
			new DailyStats("2026-06-01", new StatsTotals { Input = 0 }),
			new DailyStats("2026-06-02", new StatsTotals { Input = 25 }),
			new DailyStats("2026-06-03", new StatsTotals { Input = 50 }),
			new DailyStats("2026-06-04", new StatsTotals { Input = 75 }),
			new DailyStats("2026-06-05", new StatsTotals { Input = 100 }),
		};

		var report = new UsageStatsReport(days, [], [], new StatsTotals());
		var cells = UsageStats.Heatmap(report, weeks: 2, today: new DateOnly(2026, 6, 7));

		Assert.Equal(14, cells.Count);
		Assert.Equal("2026-05-25", cells[0].Date);
		Assert.Equal("2026-06-07", cells[^1].Date);
		Assert.Equal(4, cells.Single(cell => cell.Date == "2026-06-05").Level);
		Assert.Equal(3, cells.Single(cell => cell.Date == "2026-06-04").Level);
		Assert.Equal(2, cells.Single(cell => cell.Date == "2026-06-03").Level);
		Assert.Equal(1, cells.Single(cell => cell.Date == "2026-06-02").Level);
		Assert.Equal(0, cells.Single(cell => cell.Date == "2026-06-01").Level);
		// 报告里没有的日期保持 0，不会凭空画用量。
		Assert.Equal(0, cells.Single(cell => cell.Date == "2026-06-06").Level);
	}

	[Fact]
	public void IncrementalScanReusesUnchangedFilesAndReadsOnlyAppendedBytes()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1, durationMs: 60_000),
			Assistant("2026-06-01T10:01:01.000Z", "openai", "gpt-a", 20, 2, durationMs: 30_000));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc };

		var first = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(1, state.ReparsedFiles);
		Assert.Equal(0, state.ResumedFiles);
		Assert.Equal(30, first.Totals.Input);
		Assert.Equal(2, first.Totals.Messages);
		Assert.Equal(90_000, first.LongestSessionMs, 0);

		// 内容没变时不重读文件，结果保持一致。
		var second = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(0, state.ReparsedFiles);
		Assert.Equal(0, state.ResumedFiles);
		Assert.Equal(30, second.Totals.Input);
		Assert.Equal(2, second.Totals.Messages);
		Assert.Equal(90_000, second.LongestSessionMs, 0);

		// 追加后只重读变化文件，续读不能把已计过的行再加一遍。
		var path = Path.Combine(_sessions, "--a--", "2026-06-01T10-00-00-000Z_s1.jsonl");
		File.AppendAllText(path, Assistant("2026-06-01T10:02:03.000Z", "openai", "gpt-a", 40, 4, durationMs: 30_000) + "\n");
		var third = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(1, state.ReparsedFiles);
		Assert.Equal(1, state.ResumedFiles);
		Assert.Equal(70, third.Totals.Input);
		Assert.Equal(3, third.Totals.Messages);
		Assert.Equal(3, Assert.Single(third.Days).Totals.Messages);
		// 续读后活跃区间要接着旧区间合并，不能丢掉第一轮回复的 60 秒。
		Assert.Equal(120_000, third.LongestSessionMs, 0);
		Assert.True(state.TryGetFile(path, out var cachedFile));
		Assert.Equal(new FileInfo(path).Length, cachedFile.Boundary);
	}

	[Fact]
	public void IncrementalScanRescansRewrittenFilesWithoutDoubleCounting()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc };
		Assert.Equal(10, UsageStats.Scan(_sessions, state, options).Totals.Input);

		// 整份重写（会话补头、压缩都会走这个路径）：长度和内容都变了，必须从头重算。
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/beta"),
			Assistant("2026-06-01T10:00:01.000Z", "anthropic", "claude", 300, 30, durationMs: 60_000));

		var report = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(1, state.ReparsedFiles);
		Assert.Equal(300, report.Totals.Input);
		Assert.Equal("anthropic", Assert.Single(report.Models).Provider);
		Assert.Equal("/work/beta", Assert.Single(report.Projects).Directory);
		Assert.Equal(60_000, report.LongestSessionMs, 0);
	}

	[Fact]
	public void IncrementalScanRescansAFileWithoutATrailingNewline()
	{
		var directory = Path.Combine(_sessions, "--a--");
		Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, "2026-06-01T10-00-00-000Z_s1.jsonl");
		File.WriteAllText(path,
			Header("2026-06-01T10:00:00.000Z", "/work/alpha") + "\n" +
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc };
		Assert.Equal(10, UsageStats.Scan(_sessions, state, options).Totals.Input);

		// 未以换行收尾的 EOF 不能当续读边界，追加后整份重扫，结果不能重复或缺失。
		File.AppendAllText(path, "\n" + Assistant("2026-06-01T10:00:02.000Z", "openai", "gpt-a", 20, 2));
		var report = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(1, state.ReparsedFiles);
		Assert.Equal(30, report.Totals.Input);
		Assert.Equal(2, report.Totals.Messages);
	}

	[Fact]
	public void IncrementalScanDropsDeletedFiles()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		Session("--b--", "2026-06-02T10-00-00-000Z_s2.jsonl",
			Header("2026-06-02T10:00:00.000Z", "/work/beta"),
			Assistant("2026-06-02T10:00:01.000Z", "openai", "gpt-a", 100, 10));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc };
		Assert.Equal(110, UsageStats.Scan(_sessions, state, options).Totals.Input);

		File.Delete(Path.Combine(_sessions, "--b--", "2026-06-02T10-00-00-000Z_s2.jsonl"));
		var report = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(10, report.Totals.Input);
		Assert.Equal(1, report.Sessions);
		Assert.Equal(0, state.ReparsedFiles);
	}

	[Fact]
	public void IncrementalScanRescansEqualLengthRewriteWhenWriteTimeChanges()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc };
		Assert.Equal(10, UsageStats.Scan(_sessions, state, options).Totals.Input);

		// 等长改写只有写入时间能发现；显式推进一秒，不依赖文件系统的时间戳精度。
		var path = Path.Combine(_sessions, "--a--", "2026-06-01T10-00-00-000Z_s1.jsonl");
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-b", 10, 1));
		File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(1));

		var report = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(1, state.ReparsedFiles);
		Assert.Equal(0, state.ResumedFiles);
		Assert.Equal("gpt-b", Assert.Single(report.Models).Model);
		Assert.Equal(10, report.Totals.Input);
	}

	[Fact]
	public void IncrementalScanAppliesNewRatesWithoutRereadingFiles()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 1_000_000, 0));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc, Rates = (_, _) => new ModelCostRates { Input = 1 } };
		Assert.Equal(1.0, UsageStats.Scan(_sessions, state, options).Totals.Cost, 6);
		Assert.Equal(1, state.ReparsedFiles);

		// 换价格只重建报告，不重读文件。
		var report = UsageStats.Scan(_sessions, state, new UsageStatsOptions
		{
			TimeZone = TimeZoneInfo.Utc,
			Rates = (_, _) => new ModelCostRates { Input = 2 },
		});
		Assert.Equal(2.0, report.Totals.Cost, 6);
		Assert.Equal(1_000_000, report.Totals.Input);
		Assert.Equal(0, state.ReparsedFiles);
		Assert.Equal(0, state.ResumedFiles);
	}

	[Fact]
	public void ScanStateClearsCachedDatesWhenTimeZoneOrSinceChanges()
	{
		Session("--a--", "2026-06-01T20-00-00-000Z_s1.jsonl",
			Header("2026-06-01T20:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T20:00:01.000Z", "openai", "gpt-a", 10, 1));
		var state = new UsageStats.ScanState();
		var first = UsageStats.Scan(_sessions, state, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });
		Assert.Equal("2026-06-01", Assert.Single(first.Days).Date);
		Assert.Equal(1, state.ReparsedFiles);

		// 换时区必须重分桶，不能沿用旧日期。
		var plusEight = TimeZoneInfo.CreateCustomTimeZone("+08", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
		var shifted = UsageStats.Scan(_sessions, state, new UsageStatsOptions { TimeZone = plusEight });
		Assert.Equal("2026-06-02", Assert.Single(shifted.Days).Date);
		Assert.Equal(10, shifted.Totals.Input);
		Assert.Equal(1, state.ReparsedFiles);

		// Since 变化也要清空，否则会保留过滤前的行。
		var filtered = UsageStats.Scan(_sessions, state, new UsageStatsOptions
		{
			TimeZone = plusEight,
			Since = new DateTimeOffset(2026, 6, 1, 20, 0, 2, TimeSpan.Zero),
		});
		Assert.Equal(0, filtered.Totals.Input);
		Assert.Equal(1, state.ReparsedFiles);
	}

	[Fact]
	public void ScanWithZeroMaxLineBytesDoesNotSkipEveryLine()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc, MaxLineBytes = 0 });

		Assert.Equal(10, report.Totals.Input);
		Assert.Equal(1, report.Totals.Messages);
	}

	[Fact]
	public void IncrementalScanKeepsPreviousTotalsWhenAFileCannotBeRead()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc };
		Assert.Equal(10, UsageStats.Scan(_sessions, state, options).Totals.Input);

		// 悬空符号链接仍出现在目录里，但读不出来：回退到旧缓存，页面总量不能缩水。
		var path = Path.Combine(_sessions, "--a--", "2026-06-01T10-00-00-000Z_s1.jsonl");
		File.Delete(path);
		File.CreateSymbolicLink(path, Path.Combine(_root, "missing.jsonl"));

		var report = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(10, report.Totals.Input);
		Assert.Equal(1, report.Sessions);
		Assert.Equal(1, state.ReparsedFiles);
		// 旧数据还在，但这一轮不是完整结果。
		Assert.True(report.Truncated);
	}

	[Fact]
	public void IncrementalScanRescansWhenTheHeaderChangesButTailStaysPut()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc };
		Assert.Equal(10, UsageStats.Scan(_sessions, state, options).Totals.Input);

		// 等长改写会话头（cwd）后再追加一行：尾部 64 字节仍是旧内容，只有首部哈希能发现。
		var path = Path.Combine(_sessions, "--a--", "2026-06-01T10-00-00-000Z_s1.jsonl");
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alphb"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		File.AppendAllText(path, Assistant("2026-06-01T10:02:03.000Z", "openai", "gpt-a", 20, 2) + "\n");

		var report = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(1, state.ReparsedFiles);
		Assert.Equal(0, state.ResumedFiles);
		Assert.Equal("/work/alphb", Assert.Single(report.Projects).Directory);
		Assert.Equal(30, report.Totals.Input);
	}

	[Fact]
	public void IncrementalScanTrimsFilesOutsideTheLimit()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "gpt-a", 10, 1));
		Session("--a--", "2026-06-02T10-00-00-000Z_s2.jsonl",
			Header("2026-06-02T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-02T10:00:01.000Z", "openai", "gpt-a", 100, 10));
		var state = new UsageStats.ScanState();
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc };
		Assert.Equal(110, UsageStats.Scan(_sessions, state, options).Totals.Input);
		Assert.Equal(2, state.ReparsedFiles);

		// 上限只枚举最近一份；缓存裁剪后，再全量扫描会重读被裁掉的那份。
		var limited = UsageStats.Scan(_sessions, state, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc, MaxFiles = 1 });
		Assert.Equal(100, limited.Totals.Input);
		var complete = UsageStats.Scan(_sessions, state, options);
		Assert.Equal(1, state.ReparsedFiles);
		Assert.Equal(110, complete.Totals.Input);
	}

	[Fact]
	public void DailySessionsAndTurnsAreSplitByDay()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			User("2026-06-01T10:00:01.000Z"),
			Assistant("2026-06-01T10:00:05.000Z", "openai", "gpt-a", 100, 10),
			User("2026-06-01T11:00:00.000Z"),
			Assistant("2026-06-01T11:00:05.000Z", "openai", "gpt-a", 100, 10),
			User("2026-06-02T09:00:00.000Z"),
			Assistant("2026-06-02T09:00:05.000Z", "openai", "gpt-a", 100, 10));

		var report = UsageStats.Scan(_sessions, options: new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		// 同一天两条回复仍然只算一个会话；跨天各算一个「会话日」。
		Assert.Equal(1, report.Days[0].Totals.Sessions);
		Assert.Equal(1, report.Days[1].Totals.Sessions);
		Assert.Equal(2, report.Days[0].Totals.Turns);
		Assert.Equal(1, report.Days[1].Totals.Turns);

		// 区间会话数按会话去重：跨两天也只算一个。
		var slice = UsageStats.SliceRange(report, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2));
		Assert.Equal(1, slice.Sessions);
		Assert.Equal(3, slice.Turns);
		Assert.Equal("2026-06-01", slice.Start);
		Assert.Equal("2026-06-02", slice.End);
	}

	[Fact]
	public void SubagentSessionsAreCountedSeparately()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:05.000Z", "openai", "gpt-a", 100, 10));
		Session("--a--", "2026-06-01T10-05-00-000Z_s2.jsonl",
			"""{ "type": "session", "version": 3, "id": "s2", "timestamp": "2026-06-01T10:05:00.000Z", "cwd": "/work/alpha", "origin": "subagent" }""",
			Assistant("2026-06-01T10:05:05.000Z", "openai", "gpt-a", 400, 40));

		var report = UsageStats.Scan(_sessions, options: new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(500, report.Totals.Input);
		Assert.Equal(400, report.SubagentTotals.Input);
		Assert.Equal(1, report.SubagentSessions);
		// 日报的会话数含子代理；两路是否分开由 SubagentSessions 决定。
		Assert.Equal(2, report.Days[0].Totals.Sessions);

		var slice = UsageStats.SliceRange(report, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 1));
		Assert.Equal(400, slice.SubagentTotals.Input);
		Assert.Equal(2, slice.Sessions);
	}

	[Fact]
	public void CostIsSplitIntoRecordedAndEstimatedAndCacheSaving()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:05.000Z", "openai", "priced", 1_000_000, 1_000_000, cacheRead: 1_000_000, cost: 2.0),
			Assistant("2026-06-01T10:00:09.000Z", "openai", "priced", 1_000_000, 1_000_000, cacheRead: 1_000_000),
			Assistant("2026-06-01T10:00:11.000Z", "openai", "unknown", 1_000_000, 0));

		var rates = new ModelCostRates { Input = 3, Output = 15, CacheRead = 0.3, CacheWrite = 3.75 };
		var report = UsageStats.Scan(_sessions, options: new UsageStatsOptions
		{
			TimeZone = TimeZoneInfo.Utc,
			Rates = (provider, model) => model == "priced" ? rates : null,
		});

		// 已记 cost 的不再估算；没记的按价格表算；没有价格的模型只留 0。
		Assert.Equal(2.0, report.Totals.RecordedCost, 6);
		Assert.Equal(3 + 15 + 0.3, report.Totals.EstimatedCost, 6);
		Assert.Equal(report.Totals.RecordedCost + report.Totals.EstimatedCost, report.Totals.Cost, 6);
		Assert.True(report.Totals.CostEstimated);

		// 缓存读 2M token，输入价 3 与缓存价 0.3 的差价省下 5.4。
		Assert.Equal(2 * (3 - 0.3), report.Totals.CacheSaving, 6);
	}

	[Fact]
	public void ReasoningTokensAreReadFromUsage()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:05.000Z", "openai", "gpt-a", 100, 10, reasoning: 70));

		var report = UsageStats.Scan(_sessions, options: new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });
		Assert.Equal(70, report.Totals.Reasoning);
		Assert.Equal(70, Assert.Single(report.Models).Totals.Reasoning);
	}

	[Fact]
	public void ProvidersAreAggregatedAcrossModels()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:05.000Z", "openai", "gpt-a", 100, 10),
			Assistant("2026-06-01T10:00:07.000Z", "openai", "gpt-b", 200, 20),
			Assistant("2026-06-01T10:00:09.000Z", "anthropic", "claude", 300, 30));

		var report = UsageStats.Scan(_sessions, options: new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(["anthropic", "openai"], report.Providers.Select(static provider => provider.Provider).Order(StringComparer.Ordinal));
		Assert.Equal(300, report.Providers.Single(static provider => provider.Provider == "openai").Totals.Input);
	}

	[Fact]
	public void TimestampVariantsLandOnTheSameInstant()
	{
		// UTC+8：UTC 20:00 与 +08:00 的次日 04:00 是同一时刻，必须归到同一天。
		var zone = TimeZoneInfo.CreateCustomTimeZone("bench-t8", TimeSpan.FromHours(8), "bench-t8", "bench-t8");
		Session("p", "a.jsonl",
			Header("2026-06-01T00:00:00Z", "/w/a"),
			User("2026-06-01T20:00:00.123Z"),
			Assistant("2026-06-01T20:30:00.1234567Z", "p", "m", 10, 1),
			Assistant("2026-06-02T04:40:00+08:00", "p", "m", 10, 1),
			Assistant("2026-06-02T05:00:00", "p", "m", 10, 1));

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions { TimeZone = zone }, default);
		var days = report.Days.Select(static day => day.Date).ToList();

		Assert.Contains("2026-06-02", days);
		Assert.DoesNotContain("2026-06-01", days);
		Assert.Equal(1, report.Turns);
		Assert.Equal(3, report.Totals.Messages);
	}

	[Fact]
	public void ImpossibleTimestampsAreDropped()
	{
		Session("p", "a.jsonl",
			Header("2026-06-01T00:00:00Z", "/w/a"),
			User("2026-13-01T10:00:00Z"),
			Assistant("2026-06-31T10:00:00Z", "p", "m", 10, 1),
			Assistant("2026-06-02T10:00:00Z", "p", "m", 20, 1));

		var report = UsageStats.Scan(_sessions, new UsageStatsOptions(), default);

		// 轮次按消息计、与时间戳无关；脏时间戳的行不进按日聚合，只落在「无日期」里。
		Assert.Equal(1, report.Turns);
		var day = Assert.Single(report.Days);
		Assert.Equal(20, day.Totals.Input);
	}

	[Fact]
	public void LongestSessionFallsBackToTheLineTimestamp()
	{
		// 写入方只在行上记时间：缺 message.timestamp 时不能整段丢掉回复时长。
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			"""{"type":"message","id":"m1","parentId":null,"timestamp":"2026-06-01T10:00:00.000Z","message":{"role":"assistant","provider":"openai","model":"gpt-a","usage":{"input":10,"output":1},"durationMs":120000}}""");

		var report = UsageStats.Scan(_sessions, options: new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });
		Assert.Equal(120_000, report.LongestSessionMs, 3);
	}

	[Fact]
	public void DayUsageReturnsModelsAndProjectsForOneDay()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:05.000Z", "openai", "gpt-a", 100, 10));
		Session("--b--", "2026-06-01T11-00-00-000Z_s2.jsonl",
			Header("2026-06-01T11:00:00.000Z", "/work/beta"),
			Assistant("2026-06-01T11:00:05.000Z", "anthropic", "claude", 200, 20));

		var report = UsageStats.Scan(_sessions, options: new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });
		var day = UsageStats.DayUsage(report, "2026-06-01");

		Assert.NotNull(day);
		Assert.Equal(300, day.Totals.Input);
		Assert.Equal(2, day.Totals.Sessions);
		Assert.Equal(["anthropic", "openai"], day.Models.Select(static model => model.Provider).Order(StringComparer.Ordinal));
		Assert.Equal(["/work/alpha", "/work/beta"], day.Projects.Select(static project => project.Directory).Order(StringComparer.Ordinal));
		Assert.Null(UsageStats.DayUsage(report, "2026-06-02"));
	}

	[Fact]
	public void PersistedStateSkipsRescanningUnchangedSessions()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			User("2026-06-01T10:00:00.500Z"),
			Assistant("2026-06-01T10:00:01.000Z", "openai", "priced", 1_000_000, 1_000_000, cacheRead: 1_000_000, cost: 2.0, durationMs: 60_000),
			Assistant("2026-06-01T10:01:01.000Z", "openai", "priced", 1_000_000, 1_000_000, durationMs: 30_000));
		var rates = new ModelCostRates { Input = 3, Output = 15, CacheRead = 0.3, CacheWrite = 3.75 };
		var options = new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc, Rates = (_, _) => rates };
		var path = Path.Combine(_root, "state.bin");

		var first = UsageStats.Scan(_sessions, new UsageStats.ScanState { StatePath = path }, options);
		Assert.True(File.Exists(path));

		// 新进程：只剩 stat，不该重读一行。
		var restarted = new UsageStats.ScanState { StatePath = path };
		var second = UsageStats.Scan(_sessions, restarted, options);

		Assert.Equal(0, restarted.ReparsedFiles);
		Assert.Equal(first.Totals.Input, second.Totals.Input);
		Assert.Equal(first.Totals.CacheRead, second.Totals.CacheRead);
		Assert.Equal(first.Totals.Messages, second.Totals.Messages);
		Assert.Equal(first.Totals.Turns, second.Totals.Turns);
		Assert.Equal(first.Totals.Sessions, second.Totals.Sessions);
		Assert.Equal(first.Totals.RecordedCost, second.Totals.RecordedCost, 9);
		// 估算与缓存节省靠未定价的桶重算，读回时漏掉就会变成 0。
		Assert.Equal(first.Totals.EstimatedCost, second.Totals.EstimatedCost, 9);
		Assert.Equal(first.Totals.CacheSaving, second.Totals.CacheSaving, 9);
		Assert.Equal(first.LongestSessionMs, second.LongestSessionMs, 6);
		Assert.Equal(first.Days.Count, second.Days.Count);
	}

	[Fact]
	public void PersistedStateIsIgnoredWhenScanParametersDiffer()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:05.000Z", "openai", "gpt-a", 10, 1));
		var path = Path.Combine(_root, "state.bin");
		UsageStats.Scan(_sessions, new UsageStats.ScanState { StatePath = path },
			new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		// 换了时区口径，旧聚合不能混进来。
		var other = new UsageStats.ScanState { StatePath = path };
		UsageStats.Scan(_sessions, other, new UsageStatsOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai") });
		Assert.Equal(1, other.ReparsedFiles);
	}

	[Fact]
	public void CorruptStateFileFallsBackToFullScan()
	{
		Session("--a--", "2026-06-01T10-00-00-000Z_s1.jsonl",
			Header("2026-06-01T10:00:00.000Z", "/work/alpha"),
			Assistant("2026-06-01T10:00:05.000Z", "openai", "gpt-a", 10, 1));
		var path = Path.Combine(_root, "state.bin");
		File.WriteAllBytes(path, [0x50, 0x57, 0x55]);

		var state = new UsageStats.ScanState { StatePath = path };
		var report = UsageStats.Scan(_sessions, state, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });

		Assert.Equal(1, state.ReparsedFiles);
		Assert.Equal(10, report.Totals.Input);
		// 坏文件被整体替换成新的，下次仍能命中。
		var again = new UsageStats.ScanState { StatePath = path };
		UsageStats.Scan(_sessions, again, new UsageStatsOptions { TimeZone = TimeZoneInfo.Utc });
		Assert.Equal(0, again.ReparsedFiles);
	}

}
