using PiWeft.Ai;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// pi 1.5 设置项的读取与写回。
public sealed class SettingsParityTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-settingsparity-" + Guid.NewGuid().ToString("N")[..8]);

	public SettingsParityTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	private string AgentDir => Path.Combine(_root, "agent");
	private string Project => Path.Combine(_root, "project");

	private void WriteGlobal(string json)
	{
		Directory.CreateDirectory(AgentDir);
		File.WriteAllText(Path.Combine(AgentDir, "settings.json"), json);
	}

	[Fact]
	public void CacheWarmingDefaultsToIdle()
	{
		WriteGlobal("{}");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);

		Assert.Equal("idle", settings.CacheWarming);
	}

	[Fact]
	public void CompactionModelOverridesApplyPerModel()
	{
		WriteGlobal("""
			{
				"compaction": {
					"reserveTokens": 16384,
					"keepRecentTokens": 20000,
					"modelOverrides": {
						"anthropic/claude-opus-5-5": { "reserveTokens": 400000, "keepRecentTokens": 30000 }
					}
				}
			}
			""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		var model = new Model { Provider = "anthropic", Id = "claude-opus-5-5" };
		var effective = settings.Compaction.ForModel(model);

		Assert.Equal(400000, effective.ReserveTokens);
		Assert.Equal(30000, effective.KeepRecentTokens);
		Assert.Equal(16384, settings.Compaction.ForModel(new Model { Provider = "anthropic", Id = "other" }).ReserveTokens);

		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		CodingAgentSettings.SaveProject(Project, settings);
		var reloaded = CodingAgentSettings.Load(Project, AgentDir, includeProject: true);
		Assert.Equal(400000, reloaded.Compaction.ForModel(model).ReserveTokens);
	}

	[Fact]
	public void NoticesMigrateFromTheLegacyKeyAndWriteUnderTheNewKeys()
	{
		WriteGlobal("""{"showCacheMissNotices":true}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.True(settings.Notices.CacheMisses);
		Assert.True(settings.Notices.CacheWarming);
		Assert.True(settings.Notices.CompactionCosts);
		Assert.True(settings.Notices.ReasoningDrops);

		var file = CodingAgentSettings.ToFile(settings);
		Assert.Null(file.ShowCacheMissNotices);
		Assert.True(file.Notices!.CacheMisses);
		Assert.True(file.Notices.CacheWarming);
		Assert.True(file.Notices.CompactionCosts);
		Assert.True(file.Notices.ReasoningDrops);

		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		CodingAgentSettings.SaveProject(Project, settings);
		var written = System.Text.Json.Nodes.JsonNode.Parse(
			File.ReadAllText(Path.Combine(Project, ".pi", "settings.json")))!;
		Assert.Null(written["showCacheMissNotices"]);
		Assert.True(written["notices"]!["cacheMisses"]!.GetValue<bool>());
		Assert.True(written["notices"]!["cacheWarming"]!.GetValue<bool>());
	}

	[Fact]
	public void NoticesNewKeysWinOverTheLegacyValue()
	{
		WriteGlobal("""{"showCacheMissNotices":true,"notices":{"cacheMisses":false,"reasoningDrops":false}}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.False(settings.Notices.CacheMisses);
		Assert.True(settings.Notices.CacheWarming);
		Assert.True(settings.Notices.CompactionCosts);
		Assert.False(settings.Notices.ReasoningDrops);
	}

	[Fact]
	public void ProjectLegacyNoticeValueOverridesGlobalNotices()
	{
		WriteGlobal("""{"notices":{"cacheMisses":true,"reasoningDrops":true}}""");
		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		File.WriteAllText(
			Path.Combine(Project, ".pi", "settings.json"),
			"""{"showCacheMissNotices":false}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: true);

		Assert.False(settings.Notices.CacheMisses);
		Assert.False(settings.Notices.ReasoningDrops);
	}

	[Fact]
	public void BrowserExecutablePathIsReadWrittenAndMerged()
	{
		WriteGlobal("""{"browser":{"executablePath":"/usr/bin/chromium"}}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.Equal("/usr/bin/chromium", settings.Browser.ExecutablePath);
		Assert.Equal("/usr/bin/chromium", CodingAgentSettings.ToFile(settings).Browser!.ExecutablePath);

		// 空字符串与空白串都当没配：设置页清空输入框就该回到自动探测。
		WriteGlobal("""{"browser":{"executablePath":"   "}}""");
		var blank = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.Null(blank.Browser.ExecutablePath);
		Assert.Null(CodingAgentSettings.ToFile(blank).Browser);

		// 项目层覆盖全局层。
		WriteGlobal("""{"browser":{"executablePath":"/usr/bin/chromium"}}""");
		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		File.WriteAllText(
			Path.Combine(Project, ".pi", "settings.json"),
			"""{"browser":{"executablePath":"/opt/brave/brave"}}""");
		var merged = CodingAgentSettings.Load(Project, AgentDir, includeProject: true);
		Assert.Equal("/opt/brave/brave", merged.Browser.ExecutablePath);

		// 写回时只带这个键，文件里其它内容（含上游未建模的键）保留。
		File.WriteAllText(Path.Combine(Project, ".pi", "settings.json"), """{"$schema":"x"}""");
		CodingAgentSettings.SaveProject(Project, merged);
		var written = System.Text.Json.Nodes.JsonNode.Parse(
			File.ReadAllText(Path.Combine(Project, ".pi", "settings.json")))!;
		Assert.Equal("/opt/brave/brave", written["browser"]!["executablePath"]!.GetValue<string>());
		Assert.Equal("x", written["$schema"]!.GetValue<string>());
	}

	[Fact]
	public void BrowserIsolatedSessionsIsReadWrittenAndMerged()
	{
		WriteGlobal("""{"browser":{"isolatedSessions":true}}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.True(settings.Browser.IsolatedSessions);
		Assert.True(CodingAgentSettings.ToFile(settings).Browser!.IsolatedSessions);

		// 默认是共享：false 不落键，整个 browser 块也不写。
		WriteGlobal("""{"browser":{"isolatedSessions":false}}""");
		var shared = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.False(shared.Browser.IsolatedSessions);
		Assert.Null(CodingAgentSettings.ToFile(shared).Browser);
	}

	[Fact]
	public void BrowserOptionDefaultsMatchTheSettingsDefaults()
	{
		// 两边的默认值各写一份（BrowserOptions 是运行时兜底，BrowserSettings 是设置文件读侧）。
		// 改一处忘了另一处，只有这条会报。
		var options = new PiWeft.BrowserUser.BrowserOptions();
		var compared = 0;
		foreach (var property in typeof(PiWeft.BrowserUser.BrowserOptions).GetProperties())
		{
			var field = typeof(PiWeft.CodingAgent.Settings.BrowserSettings).GetField(
				"Default" + property.Name,
				System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
			if (field is null)
			{
				continue;
			}

			compared++;
			Assert.Equal(field.GetValue(null), property.GetValue(options));
		}

		Assert.True(compared >= 10, $"只核对到 {compared} 个默认值。");
	}

	[Fact]
	public void BrowserLimitsAreReadClampedAndMerged()
	{
		WriteGlobal("""
			{"browser":{"viewportWidth":1000,"viewportHeight":700,"maxSnapshotElements":500,
			"maxSnapshotChars":20000,"maxNameChars":120,"navigateTimeoutMs":15000,
			"actionTimeoutMs":10000,"screenshotQuality":80,"screenshotMaxPngBytes":262144,
			"launchTimeoutMs":12000,"headless":false,"userDataDir":"/tmp/ud"}}
			""");

		var browser = CodingAgentSettings.Load(Project, AgentDir, includeProject: false).Browser;
		Assert.Equal(1000, browser.ViewportWidth);
		Assert.Equal(700, browser.ViewportHeight);
		Assert.Equal(500, browser.MaxSnapshotElements);
		Assert.Equal(20000, browser.MaxSnapshotChars);
		Assert.Equal(120, browser.MaxNameChars);
		Assert.Equal(15000, browser.NavigateTimeoutMs);
		Assert.Equal(10000, browser.ActionTimeoutMs);
		Assert.Equal(80, browser.ScreenshotQuality);
		Assert.Equal(262144, browser.ScreenshotMaxPngBytes);
		Assert.Equal(12000, browser.LaunchTimeoutMs);
		Assert.False(browser.Headless);
		Assert.Equal("/tmp/ud", browser.UserDataDir);

		// 越界夹到边界，非正数当没配。
		WriteGlobal(
			"""{"browser":{"viewportWidth":10,"maxSnapshotChars":5,"screenshotQuality":500,"navigateTimeoutMs":0}}""");
		var clamped = CodingAgentSettings.Load(Project, AgentDir, includeProject: false).Browser;
		Assert.Equal(320, clamped.ViewportWidth);
		Assert.Equal(1000, clamped.MaxSnapshotChars);
		Assert.Equal(100, clamped.ScreenshotQuality);
		Assert.Equal(BrowserSettings.DefaultNavigateTimeoutMs, clamped.NavigateTimeoutMs);

		// 全默认不写进文件：设置页把值改回默认，那份配置就该消失。
		WriteGlobal("{}");
		var fresh = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.Null(CodingAgentSettings.ToFile(fresh).Browser);

		// 项目层逐键覆盖全局层，没覆盖的键继续取全局。
		WriteGlobal("""{"browser":{"viewportWidth":1000,"viewportHeight":700}}""");
		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		File.WriteAllText(
			Path.Combine(Project, ".pi", "settings.json"),
			"""{"browser":{"viewportWidth":1400}}""");
		var merged = CodingAgentSettings.Load(Project, AgentDir, includeProject: true);
		Assert.Equal(1400, merged.Browser.ViewportWidth);
		Assert.Equal(700, merged.Browser.ViewportHeight);

		// 写回只带偏离默认的键，未建模的键与顶层其它内容保留。
		File.WriteAllText(
			Path.Combine(Project, ".pi", "settings.json"),
			"""{"$schema":"x","browser":{"custom":"keep"}}""");
		CodingAgentSettings.SaveProject(Project, merged);
		var written = System.Text.Json.Nodes.JsonNode.Parse(
			File.ReadAllText(Path.Combine(Project, ".pi", "settings.json")))!;
		Assert.Equal(1400, written["browser"]!["viewportWidth"]!.GetValue<int>());
		Assert.Equal(700, written["browser"]!["viewportHeight"]!.GetValue<int>());
		Assert.Equal("keep", written["browser"]!["custom"]!.GetValue<string>());
		Assert.Equal("x", written["$schema"]!.GetValue<string>());
	}

	[Fact]
	public void ComputerLimitsAreReadClampedAndMerged()
	{
		WriteGlobal("""
			{"computer":{"maxLongEdge":1280,"settleMs":200,"screenshotMaxPngBytes":262144,
			"screenshotQuality":80,"actionTimeoutMs":30000,
			"treeMaxNodes":500,"treeMaxDepth":10,"treePerAppNodes":120,
			"treeMaxChars":40000,"treeBudgetMs":8000}}
			""");

		var computer = CodingAgentSettings.Load(Project, AgentDir, includeProject: false).Computer;
		Assert.Equal(1280, computer.MaxLongEdge);
		Assert.Equal(200, computer.SettleMs);
		Assert.Equal(262144, computer.ScreenshotMaxPngBytes);
		Assert.Equal(80, computer.ScreenshotQuality);
		Assert.Equal(30000, computer.ActionTimeoutMs);
		Assert.Equal(500, computer.TreeMaxNodes);
		Assert.Equal(10, computer.TreeMaxDepth);
		Assert.Equal(120, computer.TreePerAppNodes);
		Assert.Equal(40000, computer.TreeMaxChars);
		Assert.Equal(8000, computer.TreeBudgetMs);

		// 越界夹到边界，非正数当没配。
		WriteGlobal(
			"""
			{"computer":{"maxLongEdge":10,"settleMs":90000,"screenshotMaxPngBytes":1,
			"screenshotQuality":500,"treeMaxDepth":0,"treeBudgetMs":1}}
			""");
		var clamped = CodingAgentSettings.Load(Project, AgentDir, includeProject: false).Computer;
		Assert.Equal(ComputerSettings.MinMaxLongEdge, clamped.MaxLongEdge);
		Assert.Equal(ComputerSettings.MaxSettleMs, clamped.SettleMs);
		Assert.Equal(ComputerSettings.MinScreenshotMaxPngBytes, clamped.ScreenshotMaxPngBytes);
		Assert.Equal(ComputerSettings.MaxScreenshotQuality, clamped.ScreenshotQuality);
		Assert.Equal(ComputerSettings.DefaultTreeMaxDepth, clamped.TreeMaxDepth);
		Assert.Equal(ComputerSettings.MinTreeBudgetMs, clamped.TreeBudgetMs);

		// 全默认不写进文件。
		WriteGlobal("{}");
		var fresh = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.Null(CodingAgentSettings.ToFile(fresh).Computer);

		// 项目层逐键覆盖全局层。
		WriteGlobal("""{"computer":{"maxLongEdge":1280,"settleMs":200}}""");
		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		File.WriteAllText(
			Path.Combine(Project, ".pi", "settings.json"),
			"""{"computer":{"maxLongEdge":900}}""");
		var merged = CodingAgentSettings.Load(Project, AgentDir, includeProject: true);
		Assert.Equal(900, merged.Computer.MaxLongEdge);
		Assert.Equal(200, merged.Computer.SettleMs);

		// 写回只带偏离默认的键，未建模的键保留。
		File.WriteAllText(
			Path.Combine(Project, ".pi", "settings.json"),
			"""{"computer":{"custom":"keep"}}""");
		CodingAgentSettings.SaveProject(Project, merged);
		var written = System.Text.Json.Nodes.JsonNode.Parse(
			File.ReadAllText(Path.Combine(Project, ".pi", "settings.json")))!;
		Assert.Equal(900, written["computer"]!["maxLongEdge"]!.GetValue<int>());
		Assert.Equal(200, written["computer"]!["settleMs"]!.GetValue<int>());
		Assert.Equal("keep", written["computer"]!["custom"]!.GetValue<string>());
	}

	[Fact]
	public void ImagesAutoResizeIsReadWrittenAndMerged()
	{
		WriteGlobal("""{"images":{"autoResize":false,"blockImages":true,"maxRequestBytes":2097152}}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.False(settings.Images.AutoResize);
		Assert.True(settings.Images.BlockImages);
		Assert.Equal(2_097_152, settings.Images.MaxRequestBytes);

		var file = CodingAgentSettings.ToFile(settings);
		Assert.False(file.Images!.AutoResize);
		Assert.True(file.Images.BlockImages);
		Assert.Equal(2_097_152, file.Images.MaxRequestBytes);

		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		CodingAgentSettings.SaveProject(Project, settings);
		var written = System.Text.Json.Nodes.JsonNode.Parse(
			File.ReadAllText(Path.Combine(Project, ".pi", "settings.json")))!;
		Assert.False(written["images"]!["autoResize"]!.GetValue<bool>());
		Assert.True(written["images"]!["blockImages"]!.GetValue<bool>());
		Assert.Equal(2_097_152, written["images"]!["maxRequestBytes"]!.GetValue<int>());

		// 项目覆盖优先；默认档（自动缩放开、不拦图、预算用默认）不写 images。
		File.WriteAllText(Path.Combine(Project, ".pi", "settings.json"), """{"images":{"autoResize":true}}""");
		var merged = CodingAgentSettings.Load(Project, AgentDir, includeProject: true);
		Assert.True(merged.Images.AutoResize);
		Assert.True(merged.Images.BlockImages);
		Assert.Null(CodingAgentSettings.ToFile(merged with { Images = new ImagesSettings() }).Images);
	}

	[Fact]
	public void ImageRequestBudgetIsClampedToItsRange()
	{
		WriteGlobal("""{"images":{"maxRequestBytes":1}}""");
		Assert.Equal(
			ImagesSettings.MinMaxRequestBytes,
			CodingAgentSettings.Load(Project, AgentDir, includeProject: false).Images.MaxRequestBytes);

		WriteGlobal("""{"images":{"maxRequestBytes":300000000}}""");
		Assert.Equal(
			ImagesSettings.MaxMaxRequestBytes,
			CodingAgentSettings.Load(Project, AgentDir, includeProject: false).Images.MaxRequestBytes);
	}

	[Fact]
	public void ContextFoldSettingsAreReadMergedAndPreserved()
	{
		WriteGlobal("""
			{"contextFold":{"preserveRecentMessages":5,"minCompressRange":8000,"protectedTools":["skill"],"growthFloor":40000,"leanPrompts":true}}
			""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.Equal(5, settings.ContextFold.PreserveRecentMessages);
		Assert.Equal(8000, settings.ContextFold.MinCompressRange);
		Assert.Equal(["skill"], settings.ContextFold.ProtectedTools);
		Assert.Equal(40000, settings.ContextFold.GrowthFloor);
		Assert.True(settings.ContextFold.LeanPrompts);
		// 没写的键沿用默认值。
		Assert.Equal(5000, settings.ContextFold.PreserveRecentTokens);
		Assert.True(settings.ContextFold.TiersEnabled);

		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		File.WriteAllText(Path.Combine(Project, ".pi", "settings.json"), """{"contextFold":{"minCompressRange":6000,"leanPrompts":false}}""");
		var merged = CodingAgentSettings.Load(Project, AgentDir, includeProject: true);
		Assert.Equal(6000, merged.ContextFold.MinCompressRange);
		Assert.Equal(5, merged.ContextFold.PreserveRecentMessages);
		Assert.False(merged.ContextFold.LeanPrompts);

		// 设置页保存不会抹掉手写的 contextFold 块。
		CodingAgentSettings.SaveProject(Project, merged);
		var written = System.Text.Json.Nodes.JsonNode.Parse(
			File.ReadAllText(Path.Combine(Project, ".pi", "settings.json")))!;
		Assert.Equal(6000, written["contextFold"]!["minCompressRange"]!.GetValue<int>());
	}

	[Fact]
	public void ContextFoldNewKeysAndModelOverridesMergePerLayer()
	{
		WriteGlobal("""
			{"contextFold":{"neverPreserveRecentTools":["skill"],"preserveRecentTools":["read"],"deterministicFoldEnabled":true,"deterministicFoldMinToolTokens":1234,"tier2GrowthMultiplier":2.5,"modelOverrides":{"p/m":{"preserveRecentMessages":8,"ccrEnabled":true,"deterministicFoldEnabled":false,"deterministicFoldMinToolTokens":999,"tier2GrowthMultiplier":3,"protectedTools":["skill"]}}}}
			""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.Equal(["skill"], settings.ContextFold.NeverPreserveRecentTools);
		Assert.Equal(["read"], settings.ContextFold.PreserveRecentTools);
		Assert.True(settings.ContextFold.DeterministicFoldEnabled);
		Assert.Equal(1234, settings.ContextFold.DeterministicFoldMinToolTokens);
		Assert.Equal(2.5, settings.ContextFold.Tier2GrowthMultiplier);
		var model = new Model { Provider = "p", Id = "m" };
		var effective = settings.ContextFold.ForModel(model);
		Assert.Equal(8, effective.PreserveRecentMessages);
		Assert.True(effective.CcrEnabled);
		Assert.False(effective.DeterministicFoldEnabled);
		Assert.Equal(999, effective.DeterministicFoldMinToolTokens);
		Assert.Equal(3, effective.Tier2GrowthMultiplier);
		Assert.Equal(["skill"], effective.ProtectedTools);
		var otherModel = settings.ContextFold.ForModel(new Model { Provider = "p", Id = "other" });
		Assert.Equal(3, otherModel.PreserveRecentMessages);
		Assert.True(otherModel.DeterministicFoldEnabled);
		Assert.Equal(1234, otherModel.DeterministicFoldMinToolTokens);
		Assert.Equal(2.5, otherModel.Tier2GrowthMultiplier);

		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		File.WriteAllText(Path.Combine(Project, ".pi", "settings.json"), """{"contextFold":{"preserveRecentTools":["bash"],"modelOverrides":{"p/m":{"preserveRecentMessages":5}}}}""");
		var merged = CodingAgentSettings.Load(Project, AgentDir, includeProject: true);
		Assert.Equal(["skill"], merged.ContextFold.NeverPreserveRecentTools);
		Assert.Equal(["bash"], merged.ContextFold.PreserveRecentTools);
		var mergedModel = merged.ContextFold.ForModel(model);
		Assert.Equal(5, mergedModel.PreserveRecentMessages);
		Assert.True(mergedModel.CcrEnabled);
		Assert.False(mergedModel.DeterministicFoldEnabled);
		Assert.Equal(999, mergedModel.DeterministicFoldMinToolTokens);
		Assert.Equal(3, mergedModel.Tier2GrowthMultiplier);
	}

	[Fact]
	public void ShellKillContainerOnExitIsOffByDefaultAndMergesPerLayer()
	{
		WriteGlobal("{}");
		var fresh = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.False(fresh.ShellKillContainerOnExit);
		// 默认关等于默认行为：写回时不往配置文件里加这个键。null 表示不改键，
		// 所以 SaveProject 改不掉项目文件里已有的 true；项目层显式值由设置页直接写。
		Assert.Null(CodingAgentSettings.ToFile(fresh).ShellKillContainerOnExit);

		WriteGlobal("""{"shellKillContainerOnExit":true}""");
		Assert.True(CodingAgentSettings.Load(Project, AgentDir, includeProject: false).ShellKillContainerOnExit);

		// 项目层覆盖全局层。
		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		File.WriteAllText(
			Path.Combine(Project, ".pi", "settings.json"),
			"""{"shellKillContainerOnExit":false}""");
		Assert.False(CodingAgentSettings.Load(Project, AgentDir, includeProject: true).ShellKillContainerOnExit);

		// 开着写回时只加这一个键，旁边 shellPath 这类手写键保留。
		File.WriteAllText(Path.Combine(Project, ".pi", "settings.json"), """{"shellPath":"/bin/bash"}""");
		CodingAgentSettings.SaveProject(Project, CodingAgentSettings.Load(Project, AgentDir, includeProject: true) with
		{
			ShellKillContainerOnExit = true,
		});
		var written = System.Text.Json.Nodes.JsonNode.Parse(
			File.ReadAllText(Path.Combine(Project, ".pi", "settings.json")))!;
		Assert.True(written["shellKillContainerOnExit"]!.GetValue<bool>());
		Assert.Equal("/bin/bash", written["shellPath"]!.GetValue<string>());
	}

	[Fact]
	public void ThinkingBudgetsAndImageBlockAreReadAndWritten()
	{
		WriteGlobal("""{"thinkingBudgets":{"low":1234,"high":4321},"images":{"blockImages":true}}""");

		var settings = CodingAgentSettings.Load(Project, AgentDir, includeProject: false);
		Assert.Equal(1234, settings.ThinkingBudgets["low"]);
		Assert.True(settings.Images.BlockImages);

		var file = CodingAgentSettings.ToFile(settings);
		Assert.Equal(4321, file.ThinkingBudgets!["high"]);
		Assert.True(file.Images!.BlockImages);

		Directory.CreateDirectory(Path.Combine(Project, ".pi"));
		CodingAgentSettings.SaveProject(Project, settings);
		var written = File.ReadAllText(Path.Combine(Project, ".pi", "settings.json"));
		Assert.Contains("thinkingBudgets", written, StringComparison.Ordinal);
		Assert.Contains("blockImages", written, StringComparison.Ordinal);
	}
}
