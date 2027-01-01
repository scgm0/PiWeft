using System.Text.Json.Nodes;
using Aprillz.MewUI;
using PiWeft.Desktop;
using Xunit;

namespace PiWeft.Desktop.Tests;

public class DesktopPreferenceTests : IDisposable
{
	private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "piweft-desktop-pref-" + Guid.NewGuid().ToString("N")[..8]);

	public DesktopPreferenceTests() => Directory.CreateDirectory(_agentDir);

	public void Dispose()
	{
		if (Directory.Exists(_agentDir))
		{
			Directory.Delete(_agentDir, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void DefaultsToDarkWhenNoFileExists()
	{
		var preference = DesktopPreference.Load(_agentDir);

		Assert.Equal(DesktopPreference.DarkTheme, preference.Theme);
		Assert.False(preference.IsLight);
		Assert.False(File.Exists(DesktopPreference.Path(_agentDir)));
	}

	[Fact]
	public void DiagnosticsFlagRoundTripsAndIsDroppedWhenTurnedOff()
	{
		// 默认关闭：不改偏好文件也不该因为一次开关留下 true 之外的垃圾键。
		Assert.False(DesktopPreference.Load(_agentDir).Diagnostics);

		(DesktopPreference.Load(_agentDir) with { Diagnostics = true }).Save(_agentDir);
		Assert.True(DesktopPreference.Load(_agentDir).Diagnostics);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.True(raw["diagnostics"]!.GetValue<bool>());

		(DesktopPreference.Load(_agentDir) with { Diagnostics = false }).Save(_agentDir);
		Assert.False(DesktopPreference.Load(_agentDir).Diagnostics);
		raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw.ContainsKey("diagnostics"));
	}

	[Fact]
	public void ViewedCompareFilesRoundTripAndPrune()
	{
		DesktopPreference.Load(_agentDir)
			.WithGitViewed("repo|a|b", ["x", "y"])
			.WithGitViewed("repo|a|c", ["z"])
			.Save(_agentDir);

		var loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal(["x", "y"], loaded.GitViewed["repo|a|b"]);
		Assert.Equal(["z"], loaded.GitViewed["repo|a|c"]);

		loaded.WithGitViewed("repo|a|b", []).Save(_agentDir);
		Assert.False(DesktopPreference.Load(_agentDir).GitViewed.ContainsKey("repo|a|b"));

		// 最多留 24 对比较，最旧的先掉。
		var many = DesktopPreference.Load(_agentDir);
		for (var index = 0; index < 30; index++)
		{
			many = many.WithGitViewed($"k{index}", ["p"]);
		}

		Assert.Equal(24, many.GitViewed.Count);
		Assert.False(many.GitViewed.ContainsKey("k0"));
		Assert.True(many.GitViewed.ContainsKey("k29"));
	}

	[Fact]
	public void ReviewLensRoundTripsPerRepository()
	{
		DesktopPreference.Load(_agentDir)
			.WithGitReviewLens("/repo/a", "tests")
			.WithGitReviewLens("/repo/b", "interface")
			.Save(_agentDir);

		var loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal("tests", loaded.GitReviewLens[Path.GetFullPath("/repo/a")]);
		Assert.Equal("interface", loaded.GitReviewLens[Path.GetFullPath("/repo/b")]);

		loaded.WithGitReviewLens("/repo/a", string.Empty).Save(_agentDir);
		Assert.False(DesktopPreference.Load(_agentDir).GitReviewLens.ContainsKey(Path.GetFullPath("/repo/a")));
	}

	[Fact]
	public void SaveReplacesTheFileAtomically()
	{
		(DesktopPreference.Load(_agentDir) with { Theme = DesktopPreference.LightTheme }).Save(_agentDir);

		Assert.True(File.Exists(DesktopPreference.Path(_agentDir)));
		Assert.False(File.Exists(DesktopPreference.Path(_agentDir) + ".tmp"));
		Assert.Equal(DesktopPreference.LightTheme, DesktopPreference.Load(_agentDir).Theme);
	}

	[Fact]
	public void CloseToTrayDefaultsOnAndOnlyTheOffStateIsStored()
	{
		// 默认开：旧偏好文件没有这个键时也驻留；写盘只在关掉时留一个 false。
		Assert.True(DesktopPreference.Load(_agentDir).CloseToTray);

		(DesktopPreference.Load(_agentDir) with { CloseToTray = false }).Save(_agentDir);
		Assert.False(DesktopPreference.Load(_agentDir).CloseToTray);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw["closeToTray"]!.GetValue<bool>());

		(DesktopPreference.Load(_agentDir) with { CloseToTray = true }).Save(_agentDir);
		Assert.True(DesktopPreference.Load(_agentDir).CloseToTray);
		raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw.ContainsKey("closeToTray"));
	}

	[Fact]
	public void CloseToTrayTreatsAMissingOrMalformedKeyAsOn()
	{
		File.WriteAllText(DesktopPreference.Path(_agentDir), """{ "closeToTray": "off" }""");
		Assert.True(DesktopPreference.Load(_agentDir).CloseToTray);

		File.WriteAllText(DesktopPreference.Path(_agentDir), """{ "theme": "dark" }""");
		Assert.True(DesktopPreference.Load(_agentDir).CloseToTray);
	}

	[Fact]
	public void ModelCatalogAutoUpdateDefaultsOnAndRoundTripsCheckedAt()
	{
		Assert.True(DesktopPreference.Load(_agentDir).ModelCatalogAutoUpdate);

		var checkedAt = DateTimeOffset.UtcNow;
		(DesktopPreference.Load(_agentDir) with
		{
			ModelCatalogAutoUpdate = false,
			ModelCatalogCheckedAt = checkedAt,
		}).Save(_agentDir);

		var loaded = DesktopPreference.Load(_agentDir);
		Assert.False(loaded.ModelCatalogAutoUpdate);
		Assert.Equal(checkedAt.ToUniversalTime(), loaded.ModelCatalogCheckedAt!.Value.ToUniversalTime());

		(loaded with { ModelCatalogAutoUpdate = true, ModelCatalogCheckedAt = null }).Save(_agentDir);
		loaded = DesktopPreference.Load(_agentDir);
		Assert.True(loaded.ModelCatalogAutoUpdate);
		Assert.Null(loaded.ModelCatalogCheckedAt);
	}

	[Fact]
	public void RespondingTipsDefaultOnAndOnlyTheOffStateIsWritten()
	{
		// 默认显示：等待期那行提示是新用户唯一的入口曝光，读不到键时不该关掉。
		Assert.True(DesktopPreference.Load(_agentDir).RespondingTips);

		(DesktopPreference.Load(_agentDir) with { RespondingTips = false }).Save(_agentDir);
		Assert.False(DesktopPreference.Load(_agentDir).RespondingTips);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw["respondingTips"]!.GetValue<bool>());

		// 改回默认值时把键删干净，不留下一个无意义的 true。
		(DesktopPreference.Load(_agentDir) with { RespondingTips = true }).Save(_agentDir);
		raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw.ContainsKey("respondingTips"));
		Assert.True(DesktopPreference.Load(_agentDir).RespondingTips);
	}

	[Fact]
	public void CycleGoesDarkLightSystemAndRoundTripsThroughTheFile()
	{
		var light = DesktopPreference.Load(_agentDir).Cycle();
		light.Save(_agentDir);
		Assert.True(light.IsLight);
		Assert.Equal(ThemeVariant.Light, light.Variant);
		Assert.True(DesktopPreference.Load(_agentDir).IsLight);

		var system = DesktopPreference.Load(_agentDir).Cycle();
		system.Save(_agentDir);
		Assert.True(system.IsSystem);
		Assert.Equal(ThemeVariant.System, system.Variant);
		Assert.True(DesktopPreference.Load(_agentDir).IsSystem);

		var dark = DesktopPreference.Load(_agentDir).Cycle();
		dark.Save(_agentDir);
		Assert.False(DesktopPreference.Load(_agentDir).IsLight);
		Assert.Equal(ThemeVariant.Dark, DesktopPreference.Load(_agentDir).Variant);
	}

	[Fact]
	public void SaveKeepsOtherFieldsInTheFile()
	{
		var path = DesktopPreference.Path(_agentDir);
		File.WriteAllText(path, """{"theme":"light","windowWidth":1280}""");

		DesktopPreference.Load(_agentDir).Cycle().Save(_agentDir);

		var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();

		// 轮换一次：light → system，其它字段原样保留。
		Assert.Equal(DesktopPreference.SystemTheme, root["theme"]!.GetValue<string>());
		Assert.Equal(1280, root["windowWidth"]!.GetValue<int>());
	}

	[Fact]
	public void PinnedSessionsRoundTripAndToggle()
	{
		var preference = DesktopPreference.Load(_agentDir).TogglePinned("session-a").TogglePinned("session-b");
		Assert.Equal(["session-b", "session-a"], preference.Pinned);
		preference.Save(_agentDir);

		var loaded = DesktopPreference.Load(_agentDir);
		Assert.True(loaded.IsPinned("session-a"));
		Assert.True(loaded.IsPinned("session-b"));

		loaded.TogglePinned("session-a").Save(_agentDir);
		var after = DesktopPreference.Load(_agentDir);
		Assert.False(after.IsPinned("session-a"));
		Assert.True(after.IsPinned("session-b"));

		// 全部取消后不再写出空数组。
		after.TogglePinned("session-b").Save(_agentDir);
		Assert.DoesNotContain("pinned", File.ReadAllText(DesktopPreference.Path(_agentDir)));
	}

	[Fact]
	public void WindowStateRoundTrips()
	{
		DesktopPreference.Load(_agentDir).WithWindow(1440, 900, 80, 40).Save(_agentDir);

		var loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal(1440, loaded.WindowWidth);
		Assert.Equal(900, loaded.WindowHeight);
		Assert.Equal(80, loaded.WindowLeft);
		Assert.Equal(40, loaded.WindowTop);

		// 非法尺寸被忽略，不写进文件。
		DesktopPreference.Load(_agentDir).WithWindow(0, -1, 0, 0).Save(_agentDir);
		Assert.Null(DesktopPreference.Load(_agentDir).WindowWidth);
	}

	[Fact]
	public void RecentProjectsAndModelsAreBoundedDeduplicatedAndRoundTrip()
	{
		var preference = new DesktopPreference();
		for (var index = 0; index < 12; index++)
		{
			preference = preference.RememberProject(Path.Combine(_agentDir, $"project-{index}"))
				.RememberModel("provider", $"model-{index}");
		}

		preference = preference.RememberProject(Path.Combine(_agentDir, "project-8"))
			.RememberModel("provider", "model-8");
		preference.Save(_agentDir);
		var loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal(8, loaded.RecentProjects.Count);
		Assert.Equal(8, loaded.RecentModels.Count);
		Assert.EndsWith("project-8", loaded.RecentProjects[0]);
		Assert.Equal("provider/model-8", loaded.RecentModels[0]);
		Assert.Equal(8, loaded.RecentModels.Distinct().Count());
		Assert.Equal(preference.RecentProjects, loaded.RecentProjects);
	}

	[Theory]
	[InlineData("{\"theme\":42}")]
	[InlineData("{\"theme\":[]}")]
	public void InvalidThemeTypeDoesNotCrashStartup(string raw)
	{
		File.WriteAllText(DesktopPreference.Path(_agentDir), raw);
		Assert.Equal(DesktopPreference.DarkTheme, DesktopPreference.Load(_agentDir).Theme);
	}

	[Theory]
	[InlineData(0, 0)]
	[InlineData(-1920, -200)]
	public void WindowPositionsIncludeZeroAndNegativeCoordinates(double left, double top)
	{
		new DesktopPreference().WithWindow(1280, 820, left, top).Save(_agentDir);
		var loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal(left, loaded.WindowLeft);
		Assert.Equal(top, loaded.WindowTop);
	}

	[Fact]
	public void SidebarIsExpandedByDefault()
	{
		// 默认展开；显式收起后启动不扫会话摘要。
		Assert.False(new DesktopPreference().SidebarCollapsed);
		Assert.False(DesktopPreference.Load(_agentDir).SidebarCollapsed);
	}

	[Fact]
	public void SidebarStateRoundTripsAndInvalidWidthIsClamped()
	{
		new DesktopPreference { SidebarCollapsed = true, SidebarWidth = 336 }.Save(_agentDir);
		var preference = DesktopPreference.Load(_agentDir);
		Assert.True(preference.SidebarCollapsed);
		Assert.Equal(336, preference.SidebarWidth);
		// 非布尔的脏值按「没写」处理，回落到默认的展开状态。
		File.WriteAllText(DesktopPreference.Path(_agentDir), "{\"sidebarWidth\":99999,\"sidebarCollapsed\":42}");
		preference = DesktopPreference.Load(_agentDir);
		Assert.False(preference.SidebarCollapsed);
		Assert.Equal(480, preference.SidebarWidth);
	}

	[Fact]
	public void PinnedProjectsRoundTripAndCompareTheSameDirectory()
	{
		var project = Path.Combine(Path.GetTempPath(), "piweft-pinned-project");
		var preference = new DesktopPreference().TogglePinnedProject(project);
		preference.Save(_agentDir);

		var loaded = DesktopPreference.Load(_agentDir);
		Assert.True(loaded.IsProjectPinned(project));
		Assert.True(loaded.IsProjectPinned(project + Path.DirectorySeparatorChar));

		// 再点一次取消置顶：列表清空后连键一起删掉，文件里不留空数组。
		loaded = loaded.TogglePinnedProject(project + Path.DirectorySeparatorChar);
		loaded.Save(_agentDir);
		Assert.False(DesktopPreference.Load(_agentDir).IsProjectPinned(project));
		Assert.DoesNotContain("pinnedProjects", File.ReadAllText(DesktopPreference.Path(_agentDir)), StringComparison.Ordinal);
	}

	[Fact]
	public void RemovingAProjectAlsoDropsItsPin()
	{
		var project = Path.Combine(Path.GetTempPath(), "piweft-removed-pinned");

		var preference = new DesktopPreference()
			.WithProject(project)
			.TogglePinnedProject(project)
			.WithoutProject(project);

		Assert.False(preference.IsProjectPinned(project));
		Assert.DoesNotContain(project, preference.PinnedProjects);
	}

	[Fact]
	public void RightPanelWidthRoundTripsAndClamps()
	{
		new DesktopPreference { RightPanelWidth = 520 }.Save(_agentDir);
		Assert.Equal(520, DesktopPreference.Load(_agentDir).RightPanelWidth);

		// 面板属于会话、默认收起：折叠状态与分段不再落盘，旧版本留下的键也要清掉。
		var text = File.ReadAllText(DesktopPreference.Path(_agentDir));
		Assert.DoesNotContain("rightPanelCollapsed", text);
		Assert.DoesNotContain("rightPanelTab", text);

		File.WriteAllText(DesktopPreference.Path(_agentDir), "{\"rightPanelWidth\":9999}");
		Assert.Equal(AppTheme.RightPanelMaxWidth, DesktopPreference.Load(_agentDir).RightPanelWidth);

		File.WriteAllText(DesktopPreference.Path(_agentDir), "{\"rightPanelWidth\":10}");
		Assert.Equal(AppTheme.RightPanelMinWidth, DesktopPreference.Load(_agentDir).RightPanelWidth);
	}

	[Fact]
	public void GitCommitSummaryPreferencesRoundTripAndFollowSessionClearsKeys()
	{
		DesktopPreference.Load(_agentDir)
			.WithGitCommitModel("openai/gpt-5")
			.WithGitCommitThinking("high")
			.Save(_agentDir);

		var loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal("openai/gpt-5", loaded.GitCommitModel);
		Assert.Equal("high", loaded.GitCommitThinking);

		// 清空表示跟随当前会话：不写出空字符串键。
		DesktopPreference.Load(_agentDir)
			.WithGitCommitModel("")
			.WithGitCommitThinking("")
			.Save(_agentDir);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw.ContainsKey("gitCommitModel"));
		Assert.False(raw.ContainsKey("gitCommitThinking"));
		Assert.Equal(string.Empty, DesktopPreference.Load(_agentDir).GitCommitModel);
	}

	[Fact]
	public void ReadingPreferencesRoundTripAndRejectInvalidNumbers()
	{
		new DesktopPreference { ChatFontSize = 20, ReadingWidth = 1360 }.Save(_agentDir);
		var loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal(20, loaded.ChatFontSize);
		Assert.Equal(1360, loaded.ReadingWidth);
		File.WriteAllText(DesktopPreference.Path(_agentDir), "{\"chatFontSize\":99,\"readingWidth\":1}");
		loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal(22, loaded.ChatFontSize);
		Assert.Equal(760, loaded.ReadingWidth);
	}

	[Fact]
	public void ChatWorkspaceDefaultsToAgentDirAndSidebarTabRoundTrips()
	{
		var defaultWorkspace = DesktopPreference.DefaultChatWorkspace(_agentDir);
		Assert.Equal(Path.Combine(_agentDir, "chat-workspace"), defaultWorkspace);
		Assert.Equal(defaultWorkspace, DesktopPreference.Load(_agentDir).ResolveChatWorkspace(_agentDir));

		var preference = DesktopPreference.Load(_agentDir) with
		{
			SidebarProjects = true,
			ChatWorkspace = "~/piweft-chats",
		};
		preference.Save(_agentDir);

		var loaded = DesktopPreference.Load(_agentDir);
		Assert.True(loaded.SidebarProjects);
		Assert.Equal("~/piweft-chats", loaded.ChatWorkspace);
		Assert.Equal(
			Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "piweft-chats")),
			loaded.ResolveChatWorkspace(_agentDir));
	}

	[Fact]
	public void InvalidChatWorkspaceFallsBackToTheDefaultDirectory()
	{
		File.WriteAllText(DesktopPreference.Path(_agentDir), "{\"chatWorkspace\":42}");
		var preference = DesktopPreference.Load(_agentDir);
		Assert.Equal(string.Empty, preference.ChatWorkspace);
		Assert.Equal(DesktopPreference.DefaultChatWorkspace(_agentDir), preference.ResolveChatWorkspace(_agentDir));

		// 自定义路径无法解析时也不应抛异常打断启动。
		var broken = preference with { ChatWorkspace = "\0invalid" };
		Assert.Equal(DesktopPreference.DefaultChatWorkspace(_agentDir), broken.ResolveChatWorkspace(_agentDir));
	}

	[Fact]
	public void CorruptOrUnknownValuesFallBackToDark()
	{
		var path = DesktopPreference.Path(_agentDir);

		File.WriteAllText(path, "{ not json");
		Assert.False(DesktopPreference.Load(_agentDir).IsLight);

		File.WriteAllText(path, """{"theme":"solarized"}""");
		Assert.False(DesktopPreference.Load(_agentDir).IsLight);
	}
}

public class DefaultModelSettingTests : IDisposable
{
	private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "piweft-desktop-default-" + Guid.NewGuid().ToString("N")[..8]);

	public DefaultModelSettingTests() => Directory.CreateDirectory(_agentDir);

	public void Dispose()
	{
		if (Directory.Exists(_agentDir))
		{
			Directory.Delete(_agentDir, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void WritingKeepsUnknownKeysAndIsReadableBack()
	{
		var path = Path.Combine(_agentDir, "settings.json");
		File.WriteAllText(path, """
			{
			  "defaultModel": "old-model",
			  "timeoutMs": 1234,
			  "someFutureKey": { "nested": true },
			  "compaction": { "enabled": false, "keepRecentTokens": 4321 }
			}
			""");

		PiWeft.CodingAgent.Settings.CodingAgentSettings.SetDefaultModel("anthropic", "claude-sonnet-4-5", _agentDir);

		var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
		Assert.Equal("anthropic", root["defaultProvider"]!.GetValue<string>());
		Assert.Equal("claude-sonnet-4-5", root["defaultModel"]!.GetValue<string>());

		// 未建模的键与已有设置都还在。
		Assert.True(root["someFutureKey"]!["nested"]!.GetValue<bool>());
		Assert.Equal(1234, root["timeoutMs"]!.GetValue<int>());
		Assert.False(root["compaction"]!["enabled"]!.GetValue<bool>());

		// 重新加载时生效。
		var settings = PiWeft.CodingAgent.Settings.CodingAgentSettings.Load("/tmp", _agentDir);
		Assert.Equal("anthropic", settings.DefaultProvider);
		Assert.Equal("claude-sonnet-4-5", settings.DefaultModel);
	}

	[Fact]
	public void WritingCreatesTheFileWhenMissing()
	{
		PiWeft.CodingAgent.Settings.CodingAgentSettings.SetDefaultModel("openai", "gpt-5", _agentDir);

		var settings = PiWeft.CodingAgent.Settings.CodingAgentSettings.Load("/tmp", _agentDir);
		Assert.Equal("openai", settings.DefaultProvider);
		Assert.Equal("gpt-5", settings.DefaultModel);
	}
}

public class ShortcutMapTests
{
	[Theory]
	[InlineData("Ctrl+P", "Ctrl+P")]
	[InlineData("ctrl+shift+p", "Ctrl+Shift+P")]
	[InlineData("F1", "F1")]
	[InlineData("Ctrl+1", "Ctrl+1")]
	[InlineData("Ctrl+0", "Ctrl+0")]
	[InlineData("Alt+Enter", "Alt+Enter")]
	[InlineData("Cmd+Q", "Cmd+Q")]
	[InlineData("meta+shift+p", "Shift+Cmd+P")]
	public void ParsesAndFormatsRoundTrip(string text, string expected)
	{
		var binding = ShortcutBinding.TryParse(text);
		Assert.NotNull(binding);
		Assert.Equal(expected, binding!.ToString());
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("Ctrl+")]
	[InlineData("Kp")]
	[InlineData("Ctrl+P+Q")]
	public void RejectsInvalidInput(string text) => Assert.Null(ShortcutBinding.TryParse(text));

	[Fact]
	public void MetaBindingsMatchCommandKeysOnMacOS()
	{
		var binding = ShortcutBinding.TryParse("Cmd+Q");
		Assert.NotNull(binding);
		Assert.True(binding!.Matches(new KeyEventArgs(Key.Q, 0, ModifierKeys.Meta)));
		Assert.False(binding.Matches(new KeyEventArgs(Key.Q, 0, ModifierKeys.Meta | ModifierKeys.Shift)));
		Assert.False(binding.Matches(new KeyEventArgs(Key.Q, 0, ModifierKeys.Control)));

		// 旧绑定不受 Meta 影响：Ctrl+P 不能把 Cmd+P 也算进去。
		var ctrl = ShortcutBinding.TryParse("Ctrl+P");
		Assert.True(ctrl!.Matches(new KeyEventArgs(Key.P, 0, ModifierKeys.Control)));
		Assert.False(ctrl.Matches(new KeyEventArgs(Key.P, 0, ModifierKeys.Control | ModifierKeys.Meta)));
	}

	[Fact]
	public void DefaultsComeFromTheTableAndOverridesWin()
	{
		var defaults = new ShortcutMap();
		Assert.Equal("Ctrl+P", defaults.Describe(ShortcutActions.Palette));
		Assert.Empty(defaults.Overrides);

		var custom = new ShortcutMap(new Dictionary<string, string> { [ShortcutActions.Palette] = "Ctrl+Shift+K" });
		Assert.Equal("Ctrl+Shift+K", custom.Describe(ShortcutActions.Palette));
		Assert.Equal("Ctrl+Shift+K", custom.Overrides[ShortcutActions.Palette]);

		// 别的动作不受影响。
		Assert.Equal("Ctrl+T", custom.Describe(ShortcutActions.NewSession));
	}

	[Fact]
	public void BadOverridesFallBackToTheDefaultInsteadOfBreakingEverything()
	{
		var map = new ShortcutMap(new Dictionary<string, string>
		{
			[ShortcutActions.Palette] = "not a key",
			["noSuchAction"] = "Ctrl+J",
		});

		Assert.Equal("Ctrl+P", map.Describe(ShortcutActions.Palette));
		Assert.Contains(ShortcutActions.Palette, map.Ignored);
		Assert.Contains("noSuchAction", map.Ignored);
		Assert.Empty(map.Overrides);
	}

	[Fact]
	public void DetectsBindingsThatCollide()
	{
		var map = new ShortcutMap(new Dictionary<string, string> { [ShortcutActions.Git] = "Ctrl+P" });
		var conflict = Assert.Single(map.Conflicts());

		Assert.Equal(ShortcutActions.Git, conflict.Id);
		Assert.Equal(ShortcutActions.Palette, conflict.OtherId);
		Assert.Equal("Ctrl+P", conflict.Binding);
	}

	[Fact]
	public void RebindAndResetChangeOnlyThatAction()
	{
		var map = new ShortcutMap();
		Assert.True(map.Rebind(ShortcutActions.Git, "Ctrl+G"));
		Assert.Equal("Ctrl+G", map.Describe(ShortcutActions.Git));
		Assert.False(map.Rebind(ShortcutActions.Git, "nonsense"));
		Assert.Equal("Ctrl+G", map.Describe(ShortcutActions.Git));

		map.Reset(ShortcutActions.Git);
		Assert.Equal("Ctrl+O", map.Describe(ShortcutActions.Git));
		Assert.Empty(map.Overrides);
	}
}

/// 侧栏项目的展开状态：默认全折叠，只有用户展开过的项目才记录；
/// 坏数据不能把整份偏好弄坏。
public sealed class ExpandedProjectsPreferenceTests : IDisposable
{
	private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "piweft-expanded-" + Guid.NewGuid().ToString("N")[..8]);

	public ExpandedProjectsPreferenceTests() => Directory.CreateDirectory(_agentDir);

	public void Dispose()
	{
		if (Directory.Exists(_agentDir))
		{
			Directory.Delete(_agentDir, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void ProjectsAreCollapsedByDefaultAndNothingIsWritten()
	{
		var preference = DesktopPreference.Load(_agentDir);
		Assert.Empty(preference.ExpandedProjects);

		preference.Save(_agentDir);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		// 折叠是默认状态：不落盘一个空数组。
		Assert.False(raw.ContainsKey("expandedProjects"));
	}

	[Fact]
	public void ExpandedProjectsRoundTrip()
	{
		var alpha = Path.Combine(Path.GetTempPath(), "piweft-expanded-alpha");
		var beta = Path.Combine(Path.GetTempPath(), "piweft-expanded-beta");
		(DesktopPreference.Load(_agentDir) with { ExpandedProjects = [alpha, beta] }).Save(_agentDir);
		var loaded = DesktopPreference.Load(_agentDir);
		Assert.Equal([alpha, beta], loaded.ExpandedProjects);

		(loaded with { ExpandedProjects = [] }).Save(_agentDir);
		Assert.Empty(DesktopPreference.Load(_agentDir).ExpandedProjects);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw.ContainsKey("expandedProjects"));
	}

	[Fact]
	public void MalformedEntriesAreSkippedInsteadOfBreakingTheWholeFile()
	{
		var okay = Path.Combine(Path.GetTempPath(), "piweft-expanded-ok");
		var root = new JsonObject
		{
			["theme"] = "light",
			["expandedProjects"] = new JsonArray(
				JsonValue.Create(okay), JsonValue.Create(42), null, JsonValue.Create(string.Empty), new JsonObject { ["a"] = 1 }),
		};
		File.WriteAllText(DesktopPreference.Path(_agentDir), root.ToJsonString());
		var preference = DesktopPreference.Load(_agentDir);
		Assert.Equal([okay], preference.ExpandedProjects);
		// 同一份文件里的其它字段照常生效。
		Assert.Equal(DesktopPreference.LightTheme, preference.Theme);

		File.WriteAllText(DesktopPreference.Path(_agentDir), """{"expandedProjects":"not-an-array"}""");
		Assert.Empty(DesktopPreference.Load(_agentDir).ExpandedProjects);
	}

	[Fact]
	public void GitCommitPromptIsClearedWhenItMatchesTheDefaultTemplate()
	{
		DesktopPreference.Load(_agentDir).WithGitCommitPrompt("自定义 {diff}").Save(_agentDir);
		Assert.Equal("自定义 {diff}", DesktopPreference.Load(_agentDir).GitCommitPrompt);

		// 与内置默认逐字相同（或留空）= 跟随默认：不写进文件，默认模板升级时自动生效。
		DesktopPreference.Load(_agentDir).WithGitCommitPrompt(GitCommitMessage.DefaultPromptTemplate).Save(_agentDir);
		Assert.Equal(string.Empty, DesktopPreference.Load(_agentDir).GitCommitPrompt);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw.ContainsKey("gitCommitPrompt"));
	}

	[Fact]
	public void QuickMessagesDefaultToTheShippedListAndAnExplicitEmptyListStaysEmpty()
	{
		// 没写过偏好：用出厂清单，而不是空。
		Assert.Equal(QuickMessages.Defaults, DesktopPreference.Load(_agentDir).QuickMessageList);

		// 显式清空必须写成一个空数组：不能删键，否则重启后出厂条目会复活。
		(DesktopPreference.Load(_agentDir) with { QuickMessageItems = [] }).Save(_agentDir);
		Assert.Empty(DesktopPreference.Load(_agentDir).QuickMessageList);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.Empty(raw["quickMessages"]!.AsArray());
	}

	[Fact]
	public void WithQuickMessagesNormalizesAndDropsTheKeyWhenItMatchesDefaults()
	{
		var custom = DesktopPreference.Load(_agentDir).WithQuickMessages([" 继续 ", "", "提交", "继续"]);
		Assert.Equal(["继续", "提交"], custom.QuickMessageItems);
		custom.Save(_agentDir);
		Assert.Equal(["继续", "提交"], DesktopPreference.Load(_agentDir).QuickMessageList);

		// 与出厂清单一致：不写进文件，也不在重启后漂成一份快照。
		var defaults = DesktopPreference.Load(_agentDir).WithQuickMessages(QuickMessages.Defaults);
		Assert.Null(defaults.QuickMessageItems);
		defaults.Save(_agentDir);
		var raw = JsonNode.Parse(File.ReadAllText(DesktopPreference.Path(_agentDir)))!.AsObject();
		Assert.False(raw.ContainsKey("quickMessages"));
		Assert.Equal(QuickMessages.Defaults, DesktopPreference.Load(_agentDir).QuickMessageList);
	}

	[Fact]
	public void LastUsedModelIsRememberedSeparatelyFromRecentModels()
	{
		DesktopPreference.Load(_agentDir).RememberUsedModel("test", "a").Save(_agentDir);

		var preference = DesktopPreference.Load(_agentDir);
		Assert.Equal("test/a", preference.LastUsedModel);
		// 最近模型（选择器排序）不被这次记录污染。
		Assert.Empty(preference.RecentModels);
		// 空值不清掉已有记录。
		Assert.Equal("test/a", preference.RememberUsedModel("", "").LastUsedModel);
	}
}

public class ProjectExpansionRuleTests
{
	[Fact]
	public void OnlyRememberedOrSelectedProjectsStartExpanded()
	{
		string[] remembered = ["/work/alpha"];

		Assert.True(MainWindow.ShouldExpandProject("/work/alpha", containsSelected: false, remembered));
		// 没记录过但有选中会话：必须展开，否则高亮项被折在看不见的地方。
		Assert.True(MainWindow.ShouldExpandProject("/work/beta", containsSelected: true, remembered));
		// 都没命中：折叠。
		Assert.False(MainWindow.ShouldExpandProject("/work/beta", containsSelected: false, remembered));
		// 没有工作目录的「?」分组不参与记忆。
		Assert.False(MainWindow.ShouldExpandProject(null, containsSelected: false, remembered));
		Assert.False(MainWindow.ShouldExpandProject(string.Empty, containsSelected: false, remembered));
	}
}

/// 「添加项目 / 移除项目」落盘的清单。侧栏项目的主来源是会话分组，
/// 这份清单让还没有会话的目录也能占一行，并把移除过的目录挡在列表外。
public sealed class ProjectListPreferenceTests : IDisposable
{
	private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "piweft-projects-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string _project = Path.Combine(Path.GetTempPath(), "piweft-project-" + Guid.NewGuid().ToString("N")[..8]);

	public ProjectListPreferenceTests() => Directory.CreateDirectory(_agentDir);

	public void Dispose()
	{
		if (Directory.Exists(_agentDir))
		{
			Directory.Delete(_agentDir, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void AddedProjectIsPersistedAndTrailingSeparatorsCollapse()
	{
		DesktopPreference.Load(_agentDir)
			.WithProject(_project)
			.WithProject(_project + Path.DirectorySeparatorChar)
			.Save(_agentDir);

		var preference = DesktopPreference.Load(_agentDir);
		Assert.Equal([_project], preference.Projects);
		Assert.Empty(preference.DismissedProjects);
	}

	[Fact]
	public void RemovingAProjectHidesItUntilItIsAddedAgain()
	{
		DesktopPreference.Load(_agentDir).WithProject(_project).WithoutProject(_project).Save(_agentDir);

		var preference = DesktopPreference.Load(_agentDir);
		Assert.Empty(preference.Projects);
		Assert.Equal([_project], preference.DismissedProjects);

		// 再次添加同一个目录（换了结尾分隔符的写法）要取消隐藏，而不是留下两条互相矛盾的记录。
		preference.WithProject(_project + Path.DirectorySeparatorChar).Save(_agentDir);
		preference = DesktopPreference.Load(_agentDir);
		Assert.Equal([_project], preference.Projects);
		Assert.Empty(preference.DismissedProjects);
	}

	[Fact]
	public void SaveLeavesAnUnreadablePreferenceFileAlone()
	{
		var path = DesktopPreference.Path(_agentDir);
		var broken = """{"pinned":["keep-me"],""";
		File.WriteAllText(path, broken);

		// 读失败时 Load 回默认值；Save 不能拿这份默认值把旧文件整份覆盖。
		DesktopPreference.Load(_agentDir).TogglePinned("new").Save(_agentDir);

		Assert.Equal(broken, File.ReadAllText(path));
	}

	[Fact]
	public void LegacyDuplicatesAndBadEntriesAreCleanedOnLoad()
	{
		var other = Path.Combine(Path.GetTempPath(), "piweft-project-other");
		File.WriteAllText(DesktopPreference.Path(_agentDir),
			$$"""{"projects":[{{JsonValue.Create(_project)!.ToJsonString()}},{{JsonValue.Create(_project + Path.DirectorySeparatorChar)!.ToJsonString()}},42,null,"",{"a":1}],"recentProjects":[{{JsonValue.Create(other + Path.DirectorySeparatorChar)!.ToJsonString()}}]}""");

		var preference = DesktopPreference.Load(_agentDir);
		Assert.Equal([_project], preference.Projects);
		Assert.Equal([other], preference.RecentProjects);
	}
}
