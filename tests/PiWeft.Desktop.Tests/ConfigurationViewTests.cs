using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.Ai.Auth;
using PiWeft.CodingAgent;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ConfigurationViewTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-config-view-" + Guid.NewGuid().ToString("N"));
	private string AgentDir => Path.Combine(_root, "agent");
	private string Cwd => Path.Combine(_root, "project");
	private ConfigurationStore Store => new(AgentDir, Cwd);

	[Fact]
	public void ProviderAndModelFormsSaveUsableConfiguration()
	{
		var changes = new List<ConfigFile>();
		var view = new ConfigurationView(AgentDir, Cwd, changes.Add);
		view.EditProvider(null);
		var fields = Find<TextBox>(view.View).ToArray();
		fields[0].Text = "local";
		fields[1].Text = "http://localhost:8080/v1";
		Find<PasswordBox>(view.View).Single().Password = "test-key";
		Assert.True(view.IsDirty);
		view.ApplyTheme();
		Assert.Same(fields[0], Find<TextBox>(view.View).First());
		view.SaveDraft();
		Assert.False(view.IsDirty);
		view.EditModel("local", null);
		fields = Find<TextBox>(view.View).ToArray();
		fields[0].Text = "model";
		fields[1].Text = "Local Model";
		fields[2].Text = "32768";
		fields[3].Text = "4096";
		Find<ComboBox>(view.View)
			.First(combo => AutomationProperties.GetName(combo) == Strings.ConfigModelApi)
			.SelectedIndex = 3;
		view.SaveDraft();
		var root = Store.Read(ConfigFile.Models).Parse();
		Assert.Equal("test-key", root["providers"]!["local"]!["apiKey"]!.GetValue<string>());
		Assert.Equal("model", root["providers"]!["local"]!["models"]![0]!["id"]!.GetValue<string>());
		Assert.Equal("openai-responses", root["providers"]!["local"]!["models"]![0]!["api"]!.GetValue<string>());
		Assert.Equal(new[] { ConfigFile.Models, ConfigFile.Models }, changes);
	}

	[Fact]
	public void ProviderFormSavesUserAgentAndCompat()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		view.EditProvider(null);
		var fields = Find<TextBox>(view.View).ToArray();
		fields[0].Text = "local";
		fields[1].Text = "http://localhost:8080/v1";
		Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigUserAgent)
			.Text = "CustomUA/1.0";
		var combos = Find<ComboBox>(view.View)
			.ToDictionary(combo => AutomationProperties.GetName(combo));
		combos[Strings.ConfigCompatDeveloperRole].SelectedIndex = 2;
		combos[Strings.ConfigCompatStore].SelectedIndex = 1;
		view.SaveDraft();

		var provider = Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!.AsObject();
		Assert.Equal("CustomUA/1.0", provider["headers"]!["User-Agent"]!.GetValue<string>());
		var compat = provider["compat"]!.AsObject();
		Assert.False(compat["supportsDeveloperRole"]!.GetValue<bool>());
		Assert.True(compat["supportsStore"]!.GetValue<bool>());
		Assert.Equal(2, compat.Count);

		// 再打开表单时三态回显，未设置的项保持「跟随」。
		view.EditProvider("local");
		var reopened = Find<ComboBox>(view.View)
			.ToDictionary(combo => AutomationProperties.GetName(combo));
		Assert.Equal(2, reopened[Strings.ConfigCompatDeveloperRole].SelectedIndex);
		Assert.Equal(1, reopened[Strings.ConfigCompatStore].SelectedIndex);
		Assert.Equal(0, reopened[Strings.ConfigCompatStrictMode].SelectedIndex);
		Assert.Equal("CustomUA/1.0", Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigUserAgent).Text);
	}

	[Fact]
	public async Task ModelFormSavesUserAgentAndCompat()
	{
		Store.Save(Store.Read(ConfigFile.Models),
			"""{"providers":{"local":{"baseUrl":"https://example.com/v1","api":"openai-completions","models":[{"id":"m","name":"M","contextWindow":1000,"maxTokens":100,"compat":{"customFlag":"keep"}}]}}}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		view.EditModel("local", 0);
		Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigUserAgent)
			.Text = "ModelUA/2.0";
		var combos = Find<ComboBox>(view.View)
			.ToDictionary(combo => AutomationProperties.GetName(combo));
		combos[Strings.ConfigCompatTemperature].SelectedIndex = 2;
		combos[Strings.ConfigCompatStrictMode].SelectedIndex = 1;
		view.SaveDraft();

		var provider = Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!.AsObject();
		Assert.Equal("ModelUA/2.0", provider["modelOverrides"]!["m"]!["headers"]!["User-Agent"]!.GetValue<string>());
		var compat = provider["models"]![0]!["compat"]!.AsObject();
		Assert.False(compat["supportsTemperature"]!.GetValue<bool>());
		Assert.True(compat["supportsStrictMode"]!.GetValue<bool>());
		Assert.Equal("keep", compat["customFlag"]!.GetValue<string>());

		// 清空模型级 User-Agent 后，只剩它一个的覆盖对象也应当被清掉。
		view.EditModel("local", 0);
		Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigUserAgent)
			.Text = string.Empty;
		view.SaveDraft();
		Assert.False(Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!.AsObject().ContainsKey("modelOverrides"));
	}

	[Fact]
	public void CompatFieldDefinitionsMatchCompatKeys()
	{
		var field = typeof(ConfigurationView).GetField("CompatFieldDefs", BindingFlags.NonPublic | BindingFlags.Static)!;
		var defs = ((string Key, string Title, string Hint)[])field.GetValue(null)!;
		Assert.Equal(ConfigurationModels.CompatKeys, defs.Select(def => def.Key).ToArray());
	}

	[Fact]
	public async Task ProviderFormPrefillsInlineKeyForReveal()
	{
		Store.Save(Store.Read(ConfigFile.Models),
			"""{"providers":{"local":{"baseUrl":"http://localhost:8080/v1","api":"openai-completions","apiKey":"sk-saved","models":[{"id":"m"}]}}}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		view.EditProvider("local");
		var password = Find<PasswordBox>(view.View).Single();
		Assert.Equal("sk-saved", password.Password);

		ImagePreviewTests.Click(Find<Button>(view.View)
			.Single(button => HoverHints.Text(button) == Strings.ConfigKeyShow));
		var plain = Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigKey && box.IsVisible);
		Assert.Equal("sk-saved", plain.Text);
		view.SaveDraft();
		Assert.Equal("sk-saved", Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!["apiKey"]!.GetValue<string>());
	}

	[Fact]
	public async Task ProviderFormTestModelDropdownListsConfiguredModels()
	{
		Store.Save(Store.Read(ConfigFile.Models),
			"""{"providers":{"local":{"baseUrl":"http://localhost:8080/v1","api":"openai-completions","models":[{"id":"alpha"},{"id":"beta"}]}}}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		view.EditProvider("local");
		var picker = Find<ComboBox>(view.View)
			.Single(combo => AutomationProperties.GetName(combo) == Strings.ConfigTestModel);
		Assert.Equal(2, picker.ItemsSource.Count);
		Assert.Equal(0, picker.SelectedIndex);
		Assert.Equal("alpha", picker.SelectedText);
		picker.SelectedIndex = 1;
		Assert.Equal("beta", picker.SelectedText);

		// 新供应商还没有模型可选项，保留手动输入模型 ID。
		view.EditProvider(null);
		Assert.DoesNotContain(Find<ComboBox>(view.View),
			combo => AutomationProperties.GetName(combo) == Strings.ConfigTestModel);
		var input = Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigTestModel);
		Assert.Equal(Strings.ConfigTestModelPlaceholder, input.Placeholder);
	}

	[Fact]
	public void ProviderFormSecretToggleRevealsTypedKey()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		view.EditProvider(null);
		var password = Find<PasswordBox>(view.View).Single();
		password.Password = "sk-secret";
		var plain = Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigKey && !box.IsVisible);
		Assert.Equal("sk-secret", plain.Text);

		ImagePreviewTests.Click(Find<Button>(view.View)
			.Single(button => HoverHints.Text(button) == Strings.ConfigKeyShow));
		Assert.True(plain.IsVisible);
		Assert.False(password.IsVisible);
		Assert.Equal("sk-secret", plain.Text);
		Assert.Single(Find<Button>(view.View), button => HoverHints.Text(button) == Strings.ConfigKeyHide);

		plain.Text = "sk-updated";
		var fields = Find<TextBox>(view.View).ToArray();
		fields[0].Text = "local";
		fields[1].Text = "http://localhost:8080/v1";
		view.SaveDraft();
		Assert.Equal("sk-updated", Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!["apiKey"]!.GetValue<string>());
	}

	[Fact]
	public async Task ModelToolbarBatchSelectionUpdatesCountsAndSelection()
	{
		Store.Save(Store.Read(ConfigFile.Models),
			"""{"providers":{"local":{"baseUrl":"https://example.com/v1","api":"openai-completions","models":[{"id":"a"},{"id":"b"}]}}}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		ImagePreviewTests.Click(Find<Button>(view.View)
			.Single(button => AutomationProperties.GetName(button) == Strings.ConfigBatchDelete));

		var checks = Find<CheckBox>(view.View).ToArray();
		Assert.Equal(2, checks.Length);
		checks[0].IsChecked = true;
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.ConfigBatchSelected(1, 2));
		var deleteSelected = Find<Button>(view.View)
			.Single(button => AutomationProperties.GetName(button) == Strings.ConfigBatchDeleteSelected(1));
		Assert.True(deleteSelected.IsEnabled);

		ImagePreviewTests.Click(Find<Button>(view.View)
			.Single(button => AutomationProperties.GetName(button) == Strings.ConfigBatchSelectAll));
		Assert.Equal(2, Find<CheckBox>(view.View).Count(check => check.IsChecked == true));
		Assert.Contains(Find<TextBlock>(view.View), text => text.Text == Strings.ConfigBatchSelected(2, 2));

		ImagePreviewTests.Click(Find<Button>(view.View)
			.Single(button => AutomationProperties.GetName(button) == Strings.ConfigBatchCancel));
		Assert.Empty(Find<CheckBox>(view.View));
	}

	[Fact]
	public async Task ModelRowButtonsReorderAndDuplicate()
	{
		Store.Save(Store.Read(ConfigFile.Models),
			"""{"providers":{"local":{"baseUrl":"https://example.com/v1","api":"openai-completions","models":[{"id":"a","name":"a"},{"id":"b","name":"B"}]}}}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);

		ImagePreviewTests.Click(Find<Button>(view.View)
			.First(button => AutomationProperties.GetName(button) == Strings.ConfigMoveDown));
		view.SaveDraft();
		Assert.Equal(["b", "a"], StoreModelIds());

		ImagePreviewTests.Click(Find<Button>(view.View)
			.First(button => AutomationProperties.GetName(button) == Strings.ConfigDuplicateModel));
		view.SaveDraft();
		Assert.Equal(["b", "b-copy", "a"], StoreModelIds());
	}

	private string[] StoreModelIds() =>
		[.. Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!["models"]!.AsArray()
			.Select(model => model!["id"]!.GetValue<string>())];

	[Fact]
	public async Task ModelFormEditsThinkingLevels()
	{
		Store.Save(Store.Read(ConfigFile.Models),
			"""{"providers":{"local":{"baseUrl":"https://example.com/v1","api":"openai-completions","models":[{"id":"m","name":"M","contextWindow":1000,"maxTokens":100,"reasoning":true,"thinkingLevelMap":{"high":"32768"}}]}}}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		view.EditModel("local", 0);

		var toggles = Find<ToggleSwitch>(view.View).ToDictionary(toggle => AutomationProperties.GetName(toggle));
		Assert.True(toggles[$"{Strings.ThinkingLevelName("off")} · off"].IsChecked is true);
		Assert.True(toggles[$"{Strings.ThinkingLevelName("high")} · high"].IsChecked is true);
		Assert.False(toggles[$"{Strings.ThinkingLevelName("xhigh")} · xhigh"].IsChecked is true);
		toggles[$"{Strings.ThinkingLevelName("xhigh")} · xhigh"].IsChecked = true;
		toggles[$"{Strings.ThinkingLevelName("low")} · low"].IsChecked = false;
		view.SaveDraft();

		var map = Store.Read(ConfigFile.Models).Parse()
			["providers"]!["local"]!["models"]![0]!["thinkingLevelMap"]!.AsObject();
		Assert.Equal("xhigh", map["xhigh"]!.GetValue<string>());
		Assert.True(map.ContainsKey("low"));
		Assert.Null(map["low"]);
		Assert.Equal("32768", map["high"]!.GetValue<string>());
	}

	[Fact]
	public async Task SourceDraftSurvivesThemeRefreshAndWritesOnlyAfterSave()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings, source: true);
		Assert.Empty(Find<MultiLineTextBox>(view.View));
		Assert.False(view.CanSave);
		Find<ToggleSwitch>(view.View).Single(toggle =>
			AutomationProperties.GetName(toggle) == Strings.ConfigShowSource).IsChecked = true;
		var editor = Find<MultiLineTextBox>(view.View).Single();
		Assert.True(view.CanSave);
		editor.Text = "{\"unknown\":42}";
		view.ApplyTheme();
		Assert.Same(editor, Find<MultiLineTextBox>(view.View).Single());
		Assert.True(view.IsDirty);
		Assert.False(File.Exists(Store.Read(ConfigFile.Settings).Path));
		view.SaveDraft();
		Assert.False(view.IsDirty);
		Assert.Equal(42, Store.Read(ConfigFile.Settings).Parse()["unknown"]!.GetValue<int>());
	}

	[Fact]
	public async Task SourceRevealCannotBeHiddenWhileDirty()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings, source: true);
		var reveal = Find<ToggleSwitch>(view.View)
			.Single(toggle => AutomationProperties.GetName(toggle) == Strings.ConfigShowSource);
		reveal.IsChecked = true;
		reveal = Find<ToggleSwitch>(view.View)
			.Single(toggle => AutomationProperties.GetName(toggle) == Strings.ConfigShowSource);
		var editor = Find<MultiLineTextBox>(view.View).Single();
		editor.Text = "{\"x\":1}";
		Assert.True(view.IsDirty);
		Assert.False(reveal.IsEnabled);

		view.SaveDraft();

		var savedReveal = Find<ToggleSwitch>(view.View)
			.Single(toggle => AutomationProperties.GetName(toggle) == Strings.ConfigShowSource);
		Assert.True(savedReveal.IsEnabled);
		Assert.NotEmpty(Find<MultiLineTextBox>(view.View));
	}

	[Fact]
	public async Task SavingProjectSettingsDoesNotTurnInheritedOptionsIntoOverrides()
	{
		Store.Save(Store.Read(ConfigFile.Settings), "{\"compaction\":{\"enabled\":false},\"retry\":{\"enabled\":false}}");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		Find<ComboBox>(view.View).First().SelectedIndex = 1;
		// 「无头运行」与「按模型上限缩放转码」默认是开的，其它开关默认关；
		// 这里只关心没有被继承值带成勾选。
		var defaultOn = new[] { Strings.SettingsBrowserHeadless, Strings.SettingsImagesAutoResize };
		Assert.All(Find<ToggleSwitch>(view.View)
				.Where(toggle => !defaultOn.Contains(AutomationProperties.GetName(toggle))),
			toggle => Assert.False(toggle.IsChecked));
		Find<TextBox>(view.View).First().Text = "local";
		view.SaveDraft();
		var saved = Store.Read(ConfigFile.Settings, project: true).Parse();
		Assert.Equal("local", saved["defaultProvider"]!.GetValue<string>());
		Assert.False(saved.ContainsKey("compaction"));
		Assert.False(saved.ContainsKey("retry"));
		Assert.False(saved.ContainsKey("defaultThinkingLevel"));
	}

	[Fact]
	public async Task AgentToolsAndCodemodeFormRoundTripsThroughSettingsJson()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		// 默认工具：「全部禁用」写成显式空数组（pi 语义），不退回默认集。
		ClickText(view.View, Strings.ConfigToolsDisableAll);
		Assert.True(view.IsDirty);
		view.SaveDraft();
		Assert.Empty(Store.Read(ConfigFile.Settings).Parse()["defaultTools"]!.AsArray());

		// Codemode 模式：继承 → only。
		var combos = Find<ComboBox>(view.View).ToArray();
		Assert.Equal(3, combos.Length);
		combos[2].SelectedIndex = 2;
		view.SaveDraft();
		Assert.Equal("only", Store.Read(ConfigFile.Settings).Parse()["codemode"]!["mode"]!.GetValue<string>());

		// 声明预算：0 是有效值（只列命名空间）。运行卡新增了重试次数/基础延迟两个输入，
		// TextBox 顺序是 provider、model、retryMax、retryDelay、codemode 预算。
		Find<TextBox>(view.View).ToArray()[4].Text = "0";
		view.SaveDraft();
		Assert.Equal(0, Store.Read(ConfigFile.Settings).Parse()["codemode"]!["inlineBudget"]!.GetValue<int>());

		// 回到继承：模式选「继承」、预算留空，codemode 键整体移除。
		Find<ComboBox>(view.View).ToArray()[2].SelectedIndex = 0;
		Find<TextBox>(view.View).ToArray()[4].Text = string.Empty;
		view.SaveDraft();
		Assert.False(Store.Read(ConfigFile.Settings).Parse().ContainsKey("codemode"));
	}

	[Fact]
	public async Task ProjectToolsFormInheritsGlobalAndWritesOnlyTheDelta()
	{
		Store.Save(Store.Read(ConfigFile.Settings), """{"defaultTools":["read","bash"]}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		Find<ComboBox>(view.View).First().SelectedIndex = 1;
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		// chips 反映继承到的全局集合；项目层本身不写 defaultTools。
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == "read");
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == "bash");
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigInheritGlobal);

		// 用 chip 的 × 关掉 bash：项目层只落增量，全局文件不动。
		ImagePreviewTests.Click(Find<Button>(view.View)
			.First(button => HoverHints.Text(button) == Strings.ConfigRemoveTool("bash")));
		view.SaveDraft();
		Assert.Equal(new[] { "-bash" }, Store.Read(ConfigFile.Settings, project: true).Parse()["defaultTools"]!
			.AsArray().Select(node => node!.GetValue<string>()));
		Assert.Equal(new[] { "read", "bash" }, Store.Read(ConfigFile.Settings).Parse()["defaultTools"]!
			.AsArray().Select(node => node!.GetValue<string>()));
	}

	[Fact]
	public async Task ToolsBlockedByExtensionSwitchesAreShownAsDisabled()
	{
		Store.Save(
			Store.Read(ConfigFile.Settings),
			"""{"defaultTools":["read","tool_search","codemode"],"extensions":["-builtin:tool-search","-builtin:codemode"]}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		var texts = Find<TextBlock>(view.View).Select(static block => block.Text ?? string.Empty).ToArray();
		// 计数只算真会加载的工具；被挡下的两项另起一行说明原因。
		Assert.Contains(Strings.ConfigToolsEnabledCount(1), texts);
		Assert.Contains(Strings.ConfigToolsBlockedNote("tool_search、codemode"), texts);
		Assert.Equal(2, Find<TextBlock>(view.View).Count(static block => block.Text is "tool_search" or "codemode"));
	}

	[Fact]
	public async Task ToolSearchIsListedAsADefaultToolAndCanBeTurnedOff()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == "tool_search");

		// 和别的默认工具一样用 chip 的 × 关掉，只写增量。
		ImagePreviewTests.Click(Find<Button>(view.View)
			.First(button => HoverHints.Text(button) == Strings.ConfigRemoveTool("tool_search")));
		view.SaveDraft();
		Assert.Equal(new[] { "-tool_search" }, Store.Read(ConfigFile.Settings).Parse()["defaultTools"]!
			.AsArray().Select(node => node!.GetValue<string>()));
	}

	[Fact]
	public async Task SubagentLimitsFormRoundTripsThroughSettingsJson()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		// 文本框顺序：provider、model、retryMax、retryDelay、codemode 预算、
		// 子代理六项，最后是目标轮次上限。
		var fields = Find<TextBox>(view.View).ToArray();
		Assert.Equal(Strings.ConfigSubagentsMaxActive, Find<TextBlock>(view.View)
			.First(block => block.Text == Strings.ConfigSubagentsMaxActive).Text);
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigGoalMaxRounds);
		fields[5].Text = "8";
		fields[6].Text = "64";
		fields[7].Text = "1";
		fields[8].Text = "45";
		fields[9].Text = "250000";
		fields[10].Text = "120";
		fields[11].Text = "64";
		fields[12].Text = "500000";
		// 启动默认不建标签：勾上才回到「每个子代理一个后台标签」。
		var openTabs = Find<ToggleSwitch>(view.View)
			.Single(toggle => AutomationProperties.GetName(toggle) == Strings.ConfigSubagentsOpenTabs);
		openTabs.IsChecked = true;
		var team = Find<ToggleSwitch>(view.View)
			.Single(toggle => AutomationProperties.GetName(toggle) == Strings.ConfigSubagentsTeam);
		team.IsChecked = true;
		Assert.True(view.IsDirty);
		view.SaveDraft();

		var saved = Store.Read(ConfigFile.Settings).Parse()["subagents"]!.AsObject();
		Assert.Equal(8, saved["maxActive"]!.GetValue<int>());
		Assert.Equal(64, saved["maxSpawns"]!.GetValue<int>());
		Assert.Equal(1, saved["maxWriters"]!.GetValue<int>());
		Assert.Equal(45, saved["runTimeoutMinutes"]!.GetValue<int>());
		Assert.Equal(250_000, saved["maxTokens"]!.GetValue<int>());
		Assert.Equal(120, saved["verifyTimeoutSeconds"]!.GetValue<int>());
		Assert.True(saved["openTabs"]!.GetValue<bool>());
		Assert.True(saved["team"]!.GetValue<bool>());
		var goal = Store.Read(ConfigFile.Settings).Parse()["goal"]!;
		Assert.Equal(64, goal["maxRounds"]!.GetValue<int>());
		Assert.Equal(500_000, goal["maxTokens"]!.GetValue<int>());

		// 其它键不能因为写了 subagents 就被带走。
		Assert.Contains(Find<TextBox>(view.View), block => block.Text == "8");
	}

	[Fact]
	public async Task BrowserLimitsFormRoundTripsThroughSettingsJson()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		// 浏览器卡片在桌面操作卡片之前：可执行文件、profile 目录，然后十个数字框。
		// 末尾是桌面操作卡片（10 框）与图片卡片（1 框），所以从倒数第 23 个取起。
		var browserFields = Find<TextBox>(view.View).ToArray()[^23..^11];
		browserFields[0].Text = "/usr/bin/chromium";
		browserFields[1].Text = "/tmp/piweft-profile";
		browserFields[2].Text = "1440";
		browserFields[3].Text = "900";
		browserFields[4].Text = "1500";
		browserFields[5].Text = "60000";
		browserFields[6].Text = "160";
		browserFields[7].Text = "75";
		browserFields[8].Text = "1024";
		browserFields[9].Text = "45";
		browserFields[10].Text = "25";
		browserFields[11].Text = "30";
		var headless = Find<ToggleSwitch>(view.View)
			.Single(toggle => AutomationProperties.GetName(toggle) == Strings.SettingsBrowserHeadless);
		headless.IsChecked = false;
		var isolated = Find<ToggleSwitch>(view.View)
			.Single(toggle => AutomationProperties.GetName(toggle) == Strings.SettingsBrowserIsolated);
		isolated.IsChecked = true;
		Assert.True(view.IsDirty);
		view.SaveDraft();

		var browser = Store.Read(ConfigFile.Settings).Parse()["browser"]!.AsObject();
		Assert.Equal("/usr/bin/chromium", browser["executablePath"]!.GetValue<string>());
		Assert.Equal("/tmp/piweft-profile", browser["userDataDir"]!.GetValue<string>());
		Assert.Equal(1440, browser["viewportWidth"]!.GetValue<int>());
		Assert.Equal(900, browser["viewportHeight"]!.GetValue<int>());
		Assert.Equal(1500, browser["maxSnapshotElements"]!.GetValue<int>());
		Assert.Equal(60_000, browser["maxSnapshotChars"]!.GetValue<int>());
		Assert.Equal(160, browser["maxNameChars"]!.GetValue<int>());
		Assert.Equal(75, browser["screenshotQuality"]!.GetValue<int>());
		// 界面按 KB 与秒填，落盘换成字节与毫秒。
		Assert.Equal(1024 * 1024, browser["screenshotMaxPngBytes"]!.GetValue<int>());
		Assert.Equal(45_000, browser["navigateTimeoutMs"]!.GetValue<int>());
		Assert.Equal(25_000, browser["actionTimeoutMs"]!.GetValue<int>());
		Assert.Equal(30_000, browser["launchTimeoutMs"]!.GetValue<int>());
		Assert.False(browser["headless"]!.GetValue<bool>());
		// 新开关默认关，打开时只多写这一个键。
		Assert.True(browser["isolatedSessions"]!.GetValue<bool>());
	}

	[Fact]
	public async Task ShellContainerSwitchWritesKillOnExitOnlyWhenEnabled()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		var toggle = Find<ToggleSwitch>(view.View)
			.Single(candidate => AutomationProperties.GetName(candidate) == Strings.ConfigShellKillContainer);
		Assert.False(toggle.IsChecked);
		toggle.IsChecked = true;
		Assert.True(view.IsDirty);
		view.SaveDraft();

		var root = Store.Read(ConfigFile.Settings).Parse();
		Assert.True(root["shellKillContainerOnExit"]!.GetValue<bool>());

		// SaveDraft 会重建表单，控件得重新取。
		toggle = Find<ToggleSwitch>(view.View)
			.Single(candidate => AutomationProperties.GetName(candidate) == Strings.ConfigShellKillContainer);
		Assert.True(toggle.IsChecked);

		// 关掉等于删掉这个键，配置文件里不留 false。
		toggle.IsChecked = false;
		Assert.True(view.IsDirty);
		view.SaveDraft();
		Assert.Null(Store.Read(ConfigFile.Settings).Parse()["shellKillContainerOnExit"]);
	}

	[Fact]
	public async Task ShellContainerSwitchWritesExplicitFalseInProjectLayer()
	{
		// 全局开着、项目层没写：开关显示继承来的 true。
		Store.Save(Store.Read(ConfigFile.Settings), """{"shellKillContainerOnExit":true}""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);
		Find<ComboBox>(view.View).First().SelectedIndex = 1;

		var toggle = Find<ToggleSwitch>(view.View)
			.Single(candidate => AutomationProperties.GetName(candidate) == Strings.ConfigShellKillContainer);
		Assert.True(toggle.IsChecked);
		toggle.IsChecked = false;
		view.SaveDraft();

		// 项目层删键会回落到全局 true，开关会自己弹回来：这里必须写明确的 false。
		Assert.False(Store.Read(ConfigFile.Settings, project: true).Parse()["shellKillContainerOnExit"]!.GetValue<bool>());
		Assert.True(Store.Read(ConfigFile.Settings).Parse()["shellKillContainerOnExit"]!.GetValue<bool>());
	}

	[Fact]
	public async Task ImageBudgetFormRoundTripsThroughSettingsJson()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		// 图片卡片排在最后：一个数字框，按 KB 填。
		Find<TextBox>(view.View).ToArray()[^1].Text = "4096";
		Assert.True(view.IsDirty);
		view.SaveDraft();

		var images = Store.Read(ConfigFile.Settings).Parse()["images"]!.AsObject();
		Assert.Equal(4096 * 1024, images["maxRequestBytes"]!.GetValue<int>());
	}

	[Fact]
	public async Task ComputerLimitsFormRoundTripsThroughSettingsJson()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		// 桌面操作卡片紧挨着图片卡片：十个数字框，顺序跟界面一致。
		var fields = Find<TextBox>(view.View).ToArray()[^11..^1];
		fields[0].Text = "1280";
		fields[1].Text = "200";
		fields[2].Text = "30";
		fields[3].Text = "256";
		fields[4].Text = "80";
		fields[5].Text = "500";
		fields[6].Text = "120";
		fields[7].Text = "10";
		fields[8].Text = "40000";
		fields[9].Text = "8";
		Assert.True(view.IsDirty);
		view.SaveDraft();

		var computer = Store.Read(ConfigFile.Settings).Parse()["computer"]!.AsObject();
		Assert.Equal(1280, computer["maxLongEdge"]!.GetValue<int>());
		Assert.Equal(200, computer["settleMs"]!.GetValue<int>());
		// 界面按秒与 KB 填，落盘换成毫秒与字节。
		Assert.Equal(30_000, computer["actionTimeoutMs"]!.GetValue<int>());
		Assert.Equal(256 * 1024, computer["screenshotMaxPngBytes"]!.GetValue<int>());
		Assert.Equal(80, computer["screenshotQuality"]!.GetValue<int>());
		Assert.Equal(500, computer["treeMaxNodes"]!.GetValue<int>());
		Assert.Equal(120, computer["treePerAppNodes"]!.GetValue<int>());
		Assert.Equal(10, computer["treeMaxDepth"]!.GetValue<int>());
		Assert.Equal(40_000, computer["treeMaxChars"]!.GetValue<int>());
		Assert.Equal(8_000, computer["treeBudgetMs"]!.GetValue<int>());
	}

	[Fact]
	public void FreshViewHidesDirtyLabel()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });

		var field = typeof(ConfigurationView).GetField("_dirtyLabel", BindingFlags.Instance | BindingFlags.NonPublic)!;
		var label = Assert.IsType<TextBlock>(field.GetValue(view));
		Assert.False(label.IsVisible);
	}

	[Fact]
	public async Task EditingShowsDirtyLabel()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);

		Find<TextBox>(view.View).First().Text = "local";

		var field = typeof(ConfigurationView).GetField("_dirtyLabel", BindingFlags.Instance | BindingFlags.NonPublic)!;
		var label = Assert.IsType<TextBlock>(field.GetValue(view));
		Assert.True(label.IsVisible);
		Assert.Equal(Strings.ConfigDirty, label.Text);
	}

	[Fact]
	public async Task AgentPageModelPickerFillsProviderAndModel()
	{
		var models = new[] { new Model { Provider = "local-openai", Id = "local-code", Type = ModelType.Chat } };
		var view = new ConfigurationView(AgentDir, Cwd, _ => { }, () => models);
		await view.OpenAsync(ConfigFile.Settings);

		var picker = Find<ComboBox>(view.View).First(combo =>
			Enumerable.Range(0, combo.ItemsSource.Count)
				.Any(index => combo.ItemsSource.GetText(index) == "local-openai/local-code"));
		picker.SelectedIndex = 1;

		Assert.Contains(Find<TextBox>(view.View), box => box.Text == "local-openai");
		Assert.Contains(Find<TextBox>(view.View), box => box.Text == "local-code");
		Assert.True(view.IsDirty);

		picker.SelectedIndex = 0;
		Assert.DoesNotContain(Find<TextBox>(view.View), box => box.Text == "local-openai");
	}

	[Fact]
	public async Task AgentPageDisablesRetryFieldsWhenAutoRetryIsOff()
	{
		Store.Save(Store.Read(ConfigFile.Settings), "{\"retry\":{\"enabled\":false}}");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);

		// 按顺序取：只认默认文本会跟浏览器卡片里同值的输入框撞车（例如 maxSnapshotElements 也是 2000）。
		var fields = Find<TextBox>(view.View).ToArray();
		var retries = fields[2];
		var delay = fields[3];
		Assert.Equal("3", retries.Text);
		Assert.Equal("2000", delay.Text);
		Assert.False(retries.IsEnabled);
		Assert.False(delay.IsEnabled);
	}

	[Fact]
	public async Task DisablingAutoRetryIgnoresInvalidRetryValues()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		var retries = Find<TextBox>(view.View).Single(box => box.Text == "3");
		var autoRetry = Find<ToggleSwitch>(view.View)
			.Single(toggle => AutomationProperties.GetName(toggle) == Strings.ConfigAutoRetry);

		retries.Text = "abc";
		autoRetry.IsChecked = false;
		view.SaveDraft();

		var retry = Store.Read(ConfigFile.Settings).Parse()["retry"]!.AsObject();
		Assert.False(retry["enabled"]!.GetValue<bool>());
	}

	[Fact]
	public async Task ReloadFromDiskRefreshesCleanAgentSettings()
	{
		Store.Save(Store.Read(ConfigFile.Settings), "{\"defaultProvider\":\"a\",\"defaultModel\":\"b\"}");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Settings);
		Assert.Contains(Find<TextBox>(view.View), box => box.Text == "a");

		Store.Save(Store.Read(ConfigFile.Settings), "{\"defaultProvider\":\"c\",\"defaultModel\":\"d\"}");
		view.ReloadFromDisk();

		Assert.Contains(Find<TextBox>(view.View), box => box.Text == "c");
	}

	[Fact]
	public void SaveAvailabilityTracksTheDraftAndRaisesStateChanges()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		Assert.True(view.CanSave);
		var states = 0;
		view.StateChanged += () => states++;
		view.EditProvider(null);
		Find<TextBox>(view.View).First().Text = "local";
		Assert.True(view.IsDirty);
		Assert.True(states > 0);
		view.Discard();
		Assert.False(view.IsDirty);
		Assert.True(view.CanSave);
	}

	[Fact]
	public async Task RebuildingTheAuthPageDoesNotAppendASecondCopy()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Auth);
		typeof(ConfigurationView).GetMethod("BuildAuth", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(view, null);
		Assert.Equal(1, Find<TextBlock>(view.View).Count(block => block.Text == Strings.AuthSubscriptionTitle));
	}

	[Fact]
	public async Task AuthPageListsBuiltInProvidersAndFiltersBySearch()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Auth);

		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == "Anthropic" && IsEffectivelyVisible(block));
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == "Google Vertex AI" && IsEffectivelyVisible(block));
		// 每个支持 API Key 的内置供应商都应有一个「设置 API Key」入口；Codex 只有 OAuth。
		Assert.Equal(
			ProviderAuthCatalog.BuiltIns.Count(provider => provider.ApiKey is not null),
			CountButtonsLabeled(view, Strings.AuthKeySet));

		var search = Find<TextBox>(view.View).Single();
		search.Text = "vertex";
		// 行控件复用，过滤只切 IsVisible；仍在视觉树里但不可见。
		Assert.DoesNotContain(Find<TextBlock>(view.View), block => block.Text == "Anthropic" && IsEffectivelyVisible(block));
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == "Google Vertex AI" && IsEffectivelyVisible(block));
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.AuthKeyCount(1));

		search.Text = "no-such-provider";
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.AuthKeyNoMatch && IsEffectivelyVisible(block));
		Assert.DoesNotContain(Find<TextBlock>(view.View), block => block.Text == "Google Vertex AI" && IsEffectivelyVisible(block));
	}

	[Fact]
	public async Task FetchedModelsAreSelectedBeforeSaving()
	{
		Store.Save(Store.Read(ConfigFile.Models), """
			{"providers":{"local":{"baseUrl":"https://api.example.com","api":"openai-completions","models":[{"id":"existing","name":"Existing","contextWindow":1000,"maxTokens":100}]}}}
			""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		view.ShowRemoteModelsForSmoke("local",
		[
			new RemoteModelInfo { Id = "existing", Name = "Existing" },
			new RemoteModelInfo
			{
				Id = "fresh",
				Name = "Fresh",
				ContextWindow = 200000,
				MaxTokens = 32768,
				Reasoning = true,
				Input = ["text", "image"],
			},
			new RemoteModelInfo { Id = "other", Name = "Other" },
		], suggestedBaseUrl: "https://api.example.com/v1");

		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigFetchSelectionSummary(0, 3));
		var chips = Find<Button>(view.View)
			.Where(button => AutomationProperties.GetName(button) is "existing" or "fresh" or "other")
			.ToDictionary(AutomationProperties.GetName);
		Assert.Equal(3, chips.Count);
		Assert.False(chips["existing"].IsEnabled);
		Assert.True(chips["fresh"].IsEnabled);

		ImagePreviewTests.Click(chips["fresh"]);
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigFetchSelectionSummary(1, 3));

		var save = Find<Button>(view.View).Single(button => AutomationProperties.GetName(button) == Strings.ConfigFetchSaveSelected);
		Assert.True(save.IsEnabled);
		ImagePreviewTests.Click(save);

		var provider = Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!;
		Assert.Equal("https://api.example.com/v1", provider["baseUrl"]!.GetValue<string>());
		var models = provider["models"]!.AsArray();
		Assert.Equal(2, models.Count);
		Assert.Equal("existing", models[0]!["id"]!.GetValue<string>());
		Assert.Equal(100, models[0]!["maxTokens"]!.GetValue<int>());
		Assert.Equal("fresh", models[1]!["id"]!.GetValue<string>());
		Assert.Equal(200000, models[1]!["contextWindow"]!.GetValue<int>());
		Assert.Equal(32768, models[1]!["maxTokens"]!.GetValue<int>());
		Assert.True(models[1]!["reasoning"]!.GetValue<bool>());
		Assert.Equal("image", models[1]!["input"]![1]!.GetValue<string>());
	}

	[Fact]
	public async Task BuiltInModelsAreNotOfferedForFetchMerge()
	{
		Store.Save(Store.Read(ConfigFile.Models), """
			{"providers":{"local":{"baseUrl":"https://api.example.com","api":"openai-completions","models":[]}}}
			""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { }, () =>
		[
			new Model
			{
				Id = "builtin",
				Provider = "local",
				Api = "openai-completions",
				BaseUrl = "https://api.example.com",
			},
		]);
		await view.OpenAsync(ConfigFile.Models);
		view.ShowRemoteModelsForSmoke("local",
		[
			new RemoteModelInfo { Id = "builtin" },
			new RemoteModelInfo { Id = "new" },
		]);

		var chips = Find<Button>(view.View)
			.Where(button => AutomationProperties.GetName(button) is "builtin" or "new")
			.ToDictionary(AutomationProperties.GetName);
		Assert.False(chips["builtin"].IsEnabled);
		Assert.True(chips["new"].IsEnabled);
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigFetchSelectionSummary(0, 2));

		ImagePreviewTests.Click(chips["new"]);
		ImagePreviewTests.Click(Find<Button>(view.View).Single(button =>
			AutomationProperties.GetName(button) == Strings.ConfigFetchSaveSelected));

		var models = Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!["models"]!.AsArray();
		Assert.Equal("new", Assert.Single(models)!["id"]!.GetValue<string>());
	}

	[Fact]
	public async Task FetchedModelsOfferImageInputSuggestionForConfiguredEntries()
	{
		Store.Save(Store.Read(ConfigFile.Models), """
			{"providers":{"local":{"baseUrl":"https://api.example.com","api":"openai-completions","models":[
				{"id":"minimax-m4","name":"MiniMax M4","contextWindow":1000000,"maxTokens":32000,"input":["text"]}
			]}}}
			""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { }, () =>
		[
			// 内置目录知道这条能读图，端点 /models 只报了 text。
			new Model { Id = "minimax-m4", Provider = "upstream", Input = ["text", "image"] },
		]);
		await view.OpenAsync(ConfigFile.Models);
		view.ShowRemoteModelsForSmoke("local",
			[new RemoteModelInfo { Id = "minimax-m4", Name = "MiniMax M4", Input = ["text"] }]);

		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigFetchSuggestionTitle(1));
		var save = Find<Button>(view.View).Single(button => AutomationProperties.GetName(button) == Strings.ConfigFetchSaveSelected);
		// 已配置的条目不能勾 chip，只有能力建议能让保存变可用。
		Assert.False(Find<Button>(view.View).Single(button => AutomationProperties.GetName(button) == "minimax-m4").IsEnabled);
		Assert.False(save.IsEnabled);

		Find<ToggleSwitch>(view.View).Single(toggle => AutomationProperties.GetName(toggle) == "minimax-m4").IsChecked = true;
		Assert.True(save.IsEnabled);
		ImagePreviewTests.Click(save);

		var model = Assert.Single(Store.Read(ConfigFile.Models).Parse()["providers"]!["local"]!["models"]!.AsArray());
		Assert.Equal(["text", "image"], model!["input"]!.AsArray().Select(item => item!.GetValue<string>()));
		// 建议只补模态，已配置的容量不被重拉覆盖。
		Assert.Equal(1000000, model["contextWindow"]!.GetValue<int>());
		Assert.Equal(32000, model["maxTokens"]!.GetValue<int>());
		// 写回后配置与目录一致，建议区跟着消失。
		Assert.DoesNotContain(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigFetchSuggestionTitle(1));
	}

	[Fact]
	public async Task FetchedModelSelectAllOnlyCoversVisibleUnconfiguredModels()
	{
		Store.Save(Store.Read(ConfigFile.Models), """
			{"providers":{"local":{"baseUrl":"https://api.example.com","api":"openai-completions","models":[{"id":"existing"}]}}}
			""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		view.ShowRemoteModelsForSmoke("local",
		[
			new RemoteModelInfo { Id = "existing" },
			new RemoteModelInfo { Id = "alpha" },
			new RemoteModelInfo { Id = "beta" },
			new RemoteModelInfo { Id = "gamma" },
		]);

		var search = Find<TextBox>(view.View).Single(box => AutomationProperties.GetName(box) == Strings.ConfigFetchSearch);
		search.Text = "a";
		ImagePreviewTests.Click(Find<Button>(view.View).Single(button => AutomationProperties.GetName(button) == Strings.ConfigFetchSelectAll));
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigFetchSelectionSummary(3, 4));

		// 换关键字不丢已勾选；过滤为空时只显示空态。
		search.Text = "zzz";
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigFetchNoMatch);
		Assert.True(Find<Button>(view.View).Single(button => AutomationProperties.GetName(button) == Strings.ConfigFetchSaveSelected).IsEnabled);
	}

	[Fact]
	public async Task FileBarCopyButtonSitsInTheRightToolRow()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		ConversationPerformanceTests.Layout(view.View, 960, 720);

		Button FindButton(string tip) =>
			Find<Button>(view.View).Single(button => HoverHints.Text(button) == tip);
		var copy = FindButton(Strings.SettingsCopyValue);
		var reload = FindButton(Strings.ConfigReload);
		var open = FindButton(Strings.ConfigOpenFile);

		// 复制键属于右侧工具组：和刷新/打开同一水平中心，不再单独悬在路径行里错开半行。
		var copyCenter = CenterY(BoundsInRoot(copy));
		Assert.InRange(Math.Abs(copyCenter - CenterY(BoundsInRoot(reload))), 0, 0.5);
		Assert.InRange(Math.Abs(copyCenter - CenterY(BoundsInRoot(open))), 0, 0.5);
		Assert.True(BoundsInRoot(copy).Left > BoundsInRoot(open).Left,
			"复制键应排在刷新/打开之后的工具组末尾");
		Assert.InRange(copy.Bounds.Width, 28, 36);
		Assert.InRange(copy.Bounds.Height, 28, 36);
	}

	private static Rect BoundsInRoot(UIElement element) =>
		(Rect)typeof(UIElement).GetMethod("GetBoundsInRoot", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, null)!;

	private static double CenterY(Rect bounds) => bounds.Y + bounds.Height / 2;

	[Fact]
	public async Task NestedConfigFormsKeepTheBackActionAtTheTopOfTheScrollArea()
	{
		Store.Save(Store.Read(ConfigFile.Models), """
			{"providers":{"local":{"baseUrl":"https://api.example.com","api":"openai-completions","models":[{"id":"m"}]}}}
			""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		Button? BackButton() => Find<Button>(view.View)
			.Where(button => AutomationProperties.GetName(button) == Strings.ConfigBack)
			.SingleOrDefault(button => IsEffectivelyVisible(button));
		Assert.Null(BackButton());

		foreach (var open in new Action[]
			{
				() => view.EditProvider("local"),
				() => view.EditModel("local", 0),
				() => view.OpenFormForSmoke("mcp"),
			})
		{
			open();
			ConversationPerformanceTests.Layout(view.View, 640, 720);
			var back = BackButton();
			Assert.NotNull(back);
			var backBounds = BoundsInRoot(back);
			var scrollTop = BoundsInRoot(Find<ScrollViewer>(view.View).First()).Y;
			// 返回键固定在滚动区上方的顶部栏，内容再长也不用滚到底。
			Assert.True(backBounds.Bottom <= scrollTop + 1,
				$"返回键底边 {backBounds.Bottom} 应在滚动区顶 {scrollTop} 上方");
			Assert.True(backBounds.Top < scrollTop);
			// 表单页不显示文件条（范围下拉与刷新键不在表单里切换）。
			Assert.DoesNotContain(Find<Button>(view.View), button => IsEffectivelyVisible(button)
				&& HoverHints.Text(button) == Strings.ConfigReload);

			ImagePreviewTests.Click(back);
			Assert.Null(BackButton());
			Assert.Contains(Find<Button>(view.View), button => IsEffectivelyVisible(button)
				&& HoverHints.Text(button) == Strings.ConfigReload);
		}
	}

	[Fact]
	public async Task ConfigFormsPutBackButtonAboveTheListAndSaveReturnsToIt()
	{
		Store.Save(Store.Read(ConfigFile.Models), """
			{"providers":{"local":{"baseUrl":"https://api.example.com","api":"openai-completions","models":[{"id":"m"}]}}}
			""");
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		view.EditProvider("local");
		ConversationPerformanceTests.Layout(view.View, 640, 720);
		ImagePreviewTests.Click(Find<Button>(view.View)
			.Single(button => IsEffectivelyVisible(button) && AutomationProperties.GetName(button) == Strings.ConfigBack));
		ConversationPerformanceTests.Layout(view.View, 640, 720);

		// 回到列表后文件条与供应商卡片都回来，表单内容消失。
		Assert.DoesNotContain(Find<Button>(view.View), button => IsEffectivelyVisible(button)
			&& AutomationProperties.GetName(button) == Strings.ConfigBack);
		Assert.Contains(Find<Button>(view.View), button => IsEffectivelyVisible(button)
			&& HoverHints.Text(button) == Strings.ConfigReload);
		Assert.Contains(Find<TextBlock>(view.View), block => block.Text == Strings.ConfigProviderCount(1));
	}

	private static bool IsEffectivelyVisible(Element element)
	{
		for (var current = element; current is not null; current = current.Parent)
		{
			if (current is UIElement { IsVisible: false }) return false;
		}

		return true;
	}

	private static void ClickText(UIElement root, string text) =>
		ImagePreviewTests.Click(Find<Button>(root).First(button => Find<TextBlock>(button).Any(block => block.Text == text)));

	public void Dispose()
	{
		if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
	}

	/// MCP 授权入口的渲染规则：HTTP 服务器才有授权行（stdio 没有 OAuth，放个按钮只会误导人），
	/// 状态文案要跟磁盘上的凭据一致，「清除凭据」只在真有待清除的东西时出现。
	private static List<Button> ButtonsLabeled(ConfigurationView view, string label) =>
		[.. Find<Button>(view.View).Where(button =>
			button.Content is StackPanel panel && Find<TextBlock>(panel).Any(block => block.Text == label))];

	private static int CountButtonsLabeled(ConfigurationView view, string label) => ButtonsLabeled(view, label).Count;

	[Fact]
	public async Task McpFormShowsOnlyTheFieldsForTheSelectedTransport()
	{
		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Mcp);
		view.OpenFormForSmoke("mcp");

		var transport = Find<ComboBox>(view.View)
			.Single(combo => AutomationProperties.GetName(combo) == Strings.ConfigTransport);
		var command = Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigCommand);
		var url = Find<TextBox>(view.View)
			.Single(box => AutomationProperties.GetName(box) == Strings.ConfigBaseUrl);

		Assert.True(IsEffectivelyVisible(command));
		Assert.False(IsEffectivelyVisible(url));

		transport.SelectedIndex = 1;

		Assert.False(IsEffectivelyVisible(command));
		Assert.True(IsEffectivelyVisible(url));
	}

	[Fact]
	public async Task AuthorizingAnMcpServerReconnectsAndLogoutReconnectsToo()
	{
		Directory.CreateDirectory(AgentDir);
		File.WriteAllText(Path.Combine(AgentDir, "mcp.json"),
			"""{"mcpServers":{"remote":{"url":"https://mcp.example/mcp","enabled":true}}}""");
		var reconnects = 0;
		var view = new ConfigurationView(AgentDir, Cwd, _ => { },
			reconnectMcp: () =>
			{
				reconnects++;
				return Task.CompletedTask;
			});
		Toasts.ClearRecent();
		// 授权成功：旧连接还拿着授权前的 401 令牌，必须触发重连并给出成功提示。
		view.LoginForTests = (_, _) => Task.FromResult(new PiWeft.Mcp.McpLogin.Outcome(true, "ok", false));
		await view.OpenAsync(ConfigFile.Mcp);

		ImagePreviewTests.Click(ButtonsLabeled(view, Strings.McpAuthorize).Single());
		await WaitForAsync(() => reconnects == 1);
		Assert.Equal(1, reconnects);
		Assert.Contains(Toasts.Recent, item => item.Message == Strings.McpAuthorizedDone("remote") && item.Kind == ToastKind.Success);

		// 授权失败不改动现有连接。
		view.LoginForTests = (_, _) => Task.FromResult(PiWeft.Mcp.McpLogin.Outcome.Failure("denied"));
		Toasts.ClearRecent();
		ImagePreviewTests.Click(ButtonsLabeled(view, Strings.McpAuthorize).Single());
		await WaitForAsync(() => Toasts.Recent.Any(item => item.Message.Contains("denied", StringComparison.Ordinal)));
		Assert.Equal(1, reconnects);

		// 清除凭据后也要重连：旧连接不该继续带着刚删掉的令牌跑。
		PiWeft.Mcp.McpOAuthStore.Save("remote", "https://mcp.example/mcp", new PiWeft.Mcp.McpOAuthToken
		{
			Access = "live",
			ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
		}, AgentDir);
		view.Discard();
		ImagePreviewTests.Click(ButtonsLabeled(view, Strings.McpSignout).Single());
		await WaitForAsync(() => reconnects == 2);
		Assert.Equal(2, reconnects);
		Assert.Contains(Toasts.Recent, item => item.Message == Strings.McpSignedOut("remote") && item.Kind == ToastKind.Success);
	}

	private static async Task WaitForAsync(Func<bool> condition)
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		while (!condition()) await Task.Delay(20, timeout.Token);
	}

	[Fact]
	public async Task McpRowShowsAuthorizationStatusOnlyForHttpServers()
	{
		Directory.CreateDirectory(AgentDir);
		File.WriteAllText(Path.Combine(AgentDir, "mcp.json"),
			"""{"mcpServers":{"local":{"command":"srv","args":[],"enabled":true},"remote":{"url":"https://mcp.example/mcp","enabled":true}}}""");

		var view = new ConfigurationView(AgentDir, Cwd, _ => { });
		await view.OpenAsync(ConfigFile.Mcp);

		var texts = Find<TextBlock>(view.View).Select(static block => block.Text).ToHashSet(StringComparer.Ordinal);
		Assert.Contains(Strings.McpNotAuthorized, texts);
		Assert.Contains(Strings.McpAuthorize, texts);
		// 只有一个服务器需要授权（另一个是 stdio），所以授权按钮也只该有一个。
		// TextButton 的标签在内容里、不在 HoverTip 里，按内容找。
		Assert.Equal(1, CountButtonsLabeled(view, Strings.McpAuthorize));
		// 没凭据可清除时「清除凭据」保持不可见：留一个能点的空按钮只会让人点了没反应。
		Assert.False(ButtonsLabeled(view, Strings.McpSignout).Single().IsVisible);

		// 授权按钮必须真的能占到位：之前出现过它在树里、却因为被塞进一个零宽容器而在界面上看不见。
		var authorize = ButtonsLabeled(view, Strings.McpAuthorize).Single();
		Element? row = authorize.Parent;
		while (row is not DockPanel)
		{
			row = row?.Parent;
		}

		Assert.NotNull(row);
		row!.Measure(new Size(620, 60));
		row.Arrange(new Rect(0, 0, 620, 60));
		Assert.True(authorize.Bounds.Width > 24, $"授权按钮宽度 {authorize.Bounds.Width}：看不见等同于没有这个入口");
		Assert.InRange(authorize.Bounds.Right, 0, 621);

		// 存好凭据后状态与按钮文案都要跟上（界面上「未授权」会让人反复去点登录）。
		PiWeft.Mcp.McpOAuthStore.Save("https://mcp.example/mcp", new PiWeft.Mcp.McpOAuthToken
		{
			Access = "live",
			ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
		}, AgentDir);

		view.Discard(); // 重新读盘：磁盘上的凭据变了，状态行不能停留在旧值
		texts = Find<TextBlock>(view.View).Select(static block => block.Text).ToHashSet(StringComparer.Ordinal);
		Assert.Contains(Strings.McpAuthorized, texts);
		Assert.Contains(Strings.McpReauthorize, texts);
		Assert.True(ButtonsLabeled(view, Strings.McpSignout).Single().IsVisible);

		// 令牌过期要报「已过期」，不报笼统的「已授权」：两者的处理动作不同。
		PiWeft.Mcp.McpOAuthStore.Save("https://mcp.example/mcp", new PiWeft.Mcp.McpOAuthToken
		{
			Access = "stale",
			ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(),
		}, AgentDir);
		view.Discard(); // 重新读盘：磁盘上的凭据变了，状态行不能停留在旧值
		Assert.Contains(Strings.McpTokenExpired, Find<TextBlock>(view.View).Select(static block => block.Text));
	}
}
