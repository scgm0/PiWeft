using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.CodingAgent.Settings;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class NetworkSectionTests : IDisposable
{
	private readonly string _root = Path.Combine(
		Path.GetTempPath(), "piweft-network-section-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string _agentDir;
	private readonly List<(string Message, ToastKind Kind)> _toasts = [];
	private readonly List<(string? Proxy, string? Bypass, bool Direct)> _applied = [];
	private int _saved;

	public NetworkSectionTests()
	{
		_agentDir = Path.Combine(_root, "agent");
		Directory.CreateDirectory(_agentDir);
	}

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	private string CodingAgentSettingsPath => CodingAgentSettings.GlobalPath(_agentDir);

	private void WriteSettings(string json) =>
		File.WriteAllText(CodingAgentSettingsPath, json);

	private NetworkSection Create(Func<string?, string?, CancellationToken, Task<HttpProxyProbeResult>>? probe = null)
	{
		var section = new NetworkSection(
			() => _agentDir,
			() => _saved++,
			(message, kind) => _toasts.Add((message, kind)),
			probe,
			(proxy, bypass, direct) =>
			{
				_applied.Add((proxy, bypass, direct));
				return null;
			});
		ConversationPerformanceTests.Layout(section.View, 760, 900);
		return section;
	}

	private static TextBox Input(NetworkSection section, string name) =>
		Find<TextBox>(section.View).Single(box => AutomationProperties.GetName(box) == name);

	private static Button ActionButton(NetworkSection section, string name) =>
		Find<Button>(section.View).Single(button => AutomationProperties.GetName(button) == name);

	private static ComboBox ModePicker(NetworkSection section) =>
		Find<ComboBox>(section.View).Single(picker =>
			AutomationProperties.GetName(picker) == Strings.SettingsNetworkProxyMode);

	private static void SelectMode(NetworkSection section, int index) =>
		ModePicker(section).SelectedIndex = index;

	private static void SetProxyForm(NetworkSection section, string proxy, string bypass = "")
	{
		SelectMode(section, 1);
		Input(section, Strings.SettingsNetworkProxyUrl).Text = proxy;
		Input(section, Strings.SettingsNetworkProxyBypass).Text = bypass;
	}

	[Fact]
	public void SavesNormalizedProxyAndBypassPreservingOtherSettings()
	{
		WriteSettings("""{"defaultModel":"keep-me","defaultProvider":"keep-provider"}""");
		var section = Create();
		var proxy = Input(section, Strings.SettingsNetworkProxyUrl);
		var bypass = Input(section, Strings.SettingsNetworkProxyBypass);
		var test = ActionButton(section, Strings.SettingsNetworkProxyTest);
		Assert.Equal(NetworkSection.NetworkProxyMode.System, section.ModeForTest);
		Assert.Equal(0, ModePicker(section).SelectedIndex);
		Assert.False(proxy.IsEnabled);
		Assert.False(bypass.IsEnabled);
		Assert.False(test.IsEnabled);
		Assert.Equal(string.Empty, proxy.Text);
		Assert.Equal(string.Empty, bypass.Text);

		SetProxyForm(section, "127.0.0.1:7890", " example.com , .corp , example.com ");
		Assert.True(proxy.IsEnabled);
		Assert.True(bypass.IsEnabled);
		Assert.True(test.IsEnabled);
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));

		Assert.Equal(1, _saved);
		var applied = Assert.Single(_applied);
		Assert.Equal("http://127.0.0.1:7890", applied.Proxy);
		Assert.Equal("example.com,.corp", applied.Bypass);
		Assert.False(applied.Direct);
		Assert.Equal("http://127.0.0.1:7890", proxy.Text);
		Assert.Equal("example.com,.corp", bypass.Text);
		var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(CodingAgentSettingsPath))!;
		Assert.Equal("http://127.0.0.1:7890", saved["httpProxy"]!.GetValue<string>());
		Assert.Equal("example.com,.corp", saved["httpProxyBypass"]!.GetValue<string>());
		Assert.Null(saved["httpProxyDirect"]);
		Assert.Equal("keep-me", saved["defaultModel"]!.GetValue<string>());
		Assert.Equal("keep-provider", saved["defaultProvider"]!.GetValue<string>());
		Assert.Contains(_toasts, toast => toast.Message == Strings.SettingsNetworkProxySaved && toast.Kind == ToastKind.Success);
		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible && block.Text == Strings.SettingsNetworkProxySaved);
	}

	[Fact]
	public void ReloadReadsExistingLegacyProxySettingsAsCustomMode()
	{
		WriteSettings("""{"httpProxy":"http://old.local:8080","httpProxyBypass":"corp.local"}""");
		var section = Create();
		Assert.Equal(NetworkSection.NetworkProxyMode.Custom, section.ModeForTest);
		Assert.Equal(1, ModePicker(section).SelectedIndex);
		Assert.Equal("http://old.local:8080", Input(section, Strings.SettingsNetworkProxyUrl).Text);
		Assert.Equal("corp.local", Input(section, Strings.SettingsNetworkProxyBypass).Text);
	}

	[Fact]
	public void ReloadReadsDirectModeAndAllowsSwitchingBackToCustom()
	{
		WriteSettings("""{"httpProxy":"http://old.local:8080","httpProxyBypass":"corp.local","httpProxyDirect":true}""");
		var section = Create();
		var proxy = Input(section, Strings.SettingsNetworkProxyUrl);
		var bypass = Input(section, Strings.SettingsNetworkProxyBypass);
		Assert.Equal(NetworkSection.NetworkProxyMode.Direct, section.ModeForTest);
		Assert.Equal(2, ModePicker(section).SelectedIndex);
		Assert.Equal("http://old.local:8080", proxy.Text);
		Assert.Equal("corp.local", bypass.Text);
		Assert.False(proxy.IsEnabled);
		Assert.False(bypass.IsEnabled);
		Assert.False(ActionButton(section, Strings.SettingsNetworkProxyTest).IsEnabled);

		SelectMode(section, 1);
		Assert.True(proxy.IsEnabled);
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));
		var applied = Assert.Single(_applied);
		Assert.Equal("http://old.local:8080", applied.Proxy);
		Assert.Equal("corp.local", applied.Bypass);
		Assert.False(applied.Direct);
		var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(CodingAgentSettingsPath))!;
		Assert.Null(saved["httpProxyDirect"]);
	}

	[Fact]
	public void RejectsInvalidOrMissingProxyWithoutTouchingFileOrApplying()
	{
		WriteSettings("""{"defaultModel":"keep-me"}""");
		var before = File.ReadAllText(CodingAgentSettingsPath);
		var section = Create();
		SelectMode(section, 1);

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));
		Assert.Equal(0, _saved);
		Assert.Empty(_applied);
		Assert.Equal(before, File.ReadAllText(CodingAgentSettingsPath));
		Assert.Contains(_toasts, toast => toast.Kind == ToastKind.Error &&
			toast.Message == Strings.SettingsNetworkProxyUrlRequired);
		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible &&
			block.Text == Strings.SettingsNetworkProxyUrlRequired);

		Input(section, Strings.SettingsNetworkProxyUrl).Text = "socks5://user:secret@127.0.0.1:1080";
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));
		Assert.Equal(0, _saved);
		Assert.Empty(_applied);
		Assert.Equal(before, File.ReadAllText(CodingAgentSettingsPath));
		Assert.Contains(_toasts, toast => toast.Kind == ToastKind.Error &&
			toast.Message.Contains("SOCKS/PAC", StringComparison.Ordinal));
		Assert.DoesNotContain(_toasts, toast => toast.Message.Contains("secret", StringComparison.OrdinalIgnoreCase));
		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible &&
			block.Text.Contains("SOCKS/PAC", StringComparison.Ordinal));

		Input(section, Strings.SettingsNetworkProxyUrl).Text = "http://";
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));
		Assert.Equal(0, _saved);
		Assert.Equal(before, File.ReadAllText(CodingAgentSettingsPath));
		Assert.Contains(_toasts, toast => toast.Kind == ToastKind.Error &&
			toast.Message.Contains("代理地址无效", StringComparison.Ordinal));
	}

	[Fact]
	public void DirectModeSavesFlagPreservesAddressAndDisablesCustomControls()
	{
		WriteSettings("""{"defaultModel":"keep-me","httpProxy":"http://old.local:8080","httpProxyBypass":"corp.local"}""");
		var section = Create();
		SelectMode(section, 2);
		var proxy = Input(section, Strings.SettingsNetworkProxyUrl);
		var bypass = Input(section, Strings.SettingsNetworkProxyBypass);
		Assert.Equal(NetworkSection.NetworkProxyMode.Direct, section.ModeForTest);
		Assert.False(proxy.IsEnabled);
		Assert.False(bypass.IsEnabled);
		Assert.False(ActionButton(section, Strings.SettingsNetworkProxyTest).IsEnabled);
		Assert.Equal("http://old.local:8080", proxy.Text);

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));

		Assert.Equal(1, _saved);
		var applied = Assert.Single(_applied);
		Assert.Null(applied.Proxy);
		Assert.Null(applied.Bypass);
		Assert.True(applied.Direct);
		var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(CodingAgentSettingsPath))!;
		Assert.True(saved["httpProxyDirect"]!.GetValue<bool>());
		Assert.Equal("http://old.local:8080", saved["httpProxy"]!.GetValue<string>());
		Assert.Equal("corp.local", saved["httpProxyBypass"]!.GetValue<string>());
		Assert.Equal("keep-me", saved["defaultModel"]!.GetValue<string>());
		Assert.Contains(_toasts, toast => toast.Message == Strings.SettingsNetworkProxyDirectSaved && toast.Kind == ToastKind.Success);
		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible &&
			block.Text == Strings.SettingsNetworkProxyDirectSaved);
	}

	[Fact]
	public void SystemModeSavesAndRemovesConfiguredProxyKeys()
	{
		WriteSettings("""{"defaultModel":"keep-me","httpProxy":"http://old.local:8080","httpProxyBypass":"corp.local"}""");
		var section = Create();
		SelectMode(section, 0);
		var proxy = Input(section, Strings.SettingsNetworkProxyUrl);
		var bypass = Input(section, Strings.SettingsNetworkProxyBypass);
		// 切模式不丢草稿，保存后才按跟随系统环境清理。
		Assert.Equal("http://old.local:8080", proxy.Text);
		Assert.Equal("corp.local", bypass.Text);
		Assert.False(proxy.IsEnabled);
		Assert.False(bypass.IsEnabled);

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));
		Assert.Equal(string.Empty, proxy.Text);
		Assert.Equal(string.Empty, bypass.Text);

		Assert.Equal(1, _saved);
		var applied = Assert.Single(_applied);
		Assert.Null(applied.Proxy);
		Assert.Null(applied.Bypass);
		Assert.False(applied.Direct);
		var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(CodingAgentSettingsPath))!;
		Assert.Null(saved["httpProxy"]);
		Assert.Null(saved["httpProxyBypass"]);
		Assert.Null(saved["httpProxyDirect"]);
		Assert.Equal("keep-me", saved["defaultModel"]!.GetValue<string>());
		Assert.Contains(_toasts, toast => toast.Message == Strings.SettingsNetworkProxySystemSaved && toast.Kind == ToastKind.Success);
	}

	[Fact]
	public void ClearRemovesOnlyProxyKeysAndReturnsToSystemMode()
	{
		WriteSettings("""{"defaultModel":"keep-me","httpProxy":"http://old.local:8080","httpProxyBypass":"corp.local","httpProxyDirect":true}""");
		var section = Create();
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxyClear));

		Assert.Equal(1, _saved);
		var applied = Assert.Single(_applied);
		Assert.Null(applied.Proxy);
		Assert.Null(applied.Bypass);
		Assert.False(applied.Direct);
		Assert.Equal(NetworkSection.NetworkProxyMode.System, section.ModeForTest);
		Assert.Equal(0, ModePicker(section).SelectedIndex);
		Assert.Equal(string.Empty, Input(section, Strings.SettingsNetworkProxyUrl).Text);
		Assert.Equal(string.Empty, Input(section, Strings.SettingsNetworkProxyBypass).Text);
		Assert.False(ActionButton(section, Strings.SettingsNetworkProxyTest).IsEnabled);
		var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(CodingAgentSettingsPath))!;
		Assert.Null(saved["httpProxy"]);
		Assert.Null(saved["httpProxyBypass"]);
		Assert.Null(saved["httpProxyDirect"]);
		Assert.Equal("keep-me", saved["defaultModel"]!.GetValue<string>());
		Assert.Contains(_toasts, toast => toast.Message == Strings.SettingsNetworkProxyCleared);
		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible && block.Text == Strings.SettingsNetworkProxyCleared);
	}

	[Fact]
	public async Task TestButtonUsesUnsavedInputsAndReportsSuccess()
	{
		string? testedProxy = null;
		string? testedBypass = null;
		var section = Create((proxy, bypass, _) =>
		{
			testedProxy = proxy;
			testedBypass = bypass;
			return Task.FromResult(new HttpProxyProbeResult(
				true, false, 200, TimeSpan.FromMilliseconds(120), HttpProxyProbeFailure.None));
		});
		SetProxyForm(section, "127.0.0.1:7890", "example.com");

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxyTest));
		await section.WorkForTest;

		Assert.Equal("127.0.0.1:7890", testedProxy);
		Assert.Equal("example.com", testedBypass);
		Assert.Equal(0, _saved);
		Assert.Empty(_applied);
		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible &&
			block.Text.Contains("连接成功", StringComparison.Ordinal) &&
			block.Text.Contains("HTTP 200", StringComparison.Ordinal));
	}

	[Fact]
	public async Task TestButtonReportsProbeFailure()
	{
		var section = Create((_, _, _) => Task.FromResult(new HttpProxyProbeResult(
			false, false, null, TimeSpan.FromMilliseconds(20), HttpProxyProbeFailure.ConnectionRefused)));
		SetProxyForm(section, "http://127.0.0.1:1");

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxyTest));
		await section.WorkForTest;

		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible &&
			block.Text == Strings.SettingsNetworkProxyProbeRefused);
		Assert.True(ActionButton(section, Strings.SettingsNetworkProxyTest).IsEnabled);
	}

	[Fact]
	public void DirectModeDropsInvalidDraftProxyWhenSaving()
	{
		WriteSettings("""{"defaultModel":"keep-me"}""");
		var section = Create();
		SetProxyForm(section, "socks5://user:secret@127.0.0.1:1080");
		SelectMode(section, 2);

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));

		var applied = Assert.Single(_applied);
		Assert.True(applied.Direct);
		var text = File.ReadAllText(CodingAgentSettingsPath);
		Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
		var saved = System.Text.Json.Nodes.JsonNode.Parse(text)!;
		Assert.True(saved["httpProxyDirect"]!.GetValue<bool>());
		Assert.Null(saved["httpProxy"]);
		Assert.Null(saved["httpProxyBypass"]);
		Assert.Equal("keep-me", saved["defaultModel"]!.GetValue<string>());
		Assert.Equal(string.Empty, Input(section, Strings.SettingsNetworkProxyUrl).Text);
		Assert.Contains(_toasts, toast => toast.Message == Strings.SettingsNetworkProxyDirectSaved);
	}

	[Fact]
	public async Task CancelingProbeThatObservesTokenRestoresButtonAndKeepsSavedStatus()
	{
		var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var section = Create(async (_, _, token) =>
		{
			started.TrySetResult(true);
			try
			{
				await Task.Delay(Timeout.Infinite, token);
			}
			catch (OperationCanceledException)
			{
				canceled.TrySetResult(true);
				throw;
			}

			return new HttpProxyProbeResult(true, false, 200, TimeSpan.Zero, HttpProxyProbeFailure.None);
		});
		SetProxyForm(section, "127.0.0.1:7890");

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxyTest));
		await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));
		await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
		await section.WorkForTest;

		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible && block.Text == Strings.SettingsNetworkProxySaved);
		Assert.True(ActionButton(section, Strings.SettingsNetworkProxyTest).IsEnabled);
		Assert.Equal(1, _saved);
	}

	[Fact]
	public async Task SaveCancelsInFlightProbeAndKeepsSavedStatus()
	{
		var completion = new TaskCompletionSource<HttpProxyProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
		var section = Create((_, _, _) => completion.Task);
		SetProxyForm(section, "127.0.0.1:7890");

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxyTest));
		Assert.False(ActionButton(section, Strings.SettingsNetworkProxyTest).IsEnabled);
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));
		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible && block.Text == Strings.SettingsNetworkProxySaved);

		completion.SetResult(new HttpProxyProbeResult(
			true, false, 200, TimeSpan.FromMilliseconds(1), HttpProxyProbeFailure.None));
		await section.WorkForTest;

		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible && block.Text == Strings.SettingsNetworkProxySaved);
		Assert.True(ActionButton(section, Strings.SettingsNetworkProxyTest).IsEnabled);
	}

	[Fact]
	public void SectionIsSearchableAndRegisteredInRuntimeGroup()
	{
		var section = SettingsSections.Find("network");
		Assert.NotNull(section);
		Assert.False(section!.Config);
		Assert.Equal(Strings.SettingsNetworkProxy, section.Title);
		Assert.Contains(SettingsSections.Groups.SelectMany(group => group.Sections), item => item.Id == "network");
		Assert.Contains(SettingsSearch.Match("代理"), hit => hit.Entry.Id == "section:network");
		Assert.Contains(SettingsSearch.Match("no_proxy"), hit => hit.Entry.Id == "network.bypass");
		Assert.Contains(SettingsSearch.Match("直连"), hit => hit.Entry.Id == "network.mode");
		Assert.Contains(SettingsSearch.Match("direct"), hit => hit.Entry.Id == "network.mode");
	}
}
