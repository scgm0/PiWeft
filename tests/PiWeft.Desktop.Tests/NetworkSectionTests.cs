using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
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
	private readonly List<(string? Proxy, string? Bypass)> _applied = [];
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

	private void WriteSettings(string json) =>
		File.WriteAllText(CodingAgentSettingsPath, json);

	private string CodingAgentSettingsPath => PiWeft.CodingAgent.Settings.CodingAgentSettings.GlobalPath(_agentDir);

	private NetworkSection Create(Func<string?, string?, CancellationToken, Task<HttpProxyProbeResult>>? probe = null)
	{
		var section = new NetworkSection(
			() => _agentDir,
			() => _saved++,
			(message, kind) => _toasts.Add((message, kind)),
			probe,
			(proxy, bypass) =>
			{
				_applied.Add((proxy, bypass));
				return null;
			});
		ConversationPerformanceTests.Layout(section.View, 760, 900);
		return section;
	}

	private static TextBox Input(NetworkSection section, string name) =>
		Find<TextBox>(section.View).Single(box => AutomationProperties.GetName(box) == name);

	private static Button ActionButton(NetworkSection section, string name) =>
		Find<Button>(section.View).Single(button => AutomationProperties.GetName(button) == name);

	[Fact]
	public void SavesNormalizedProxyAndBypassPreservingOtherSettings()
	{
		WriteSettings("""{"defaultModel":"keep-me","defaultProvider":"keep-provider"}""");
		var section = Create();
		var proxy = Input(section, Strings.SettingsNetworkProxyUrl);
		var bypass = Input(section, Strings.SettingsNetworkProxyBypass);
		Assert.Equal(string.Empty, proxy.Text);
		Assert.Equal(string.Empty, bypass.Text);

		proxy.Text = "127.0.0.1:7890";
		bypass.Text = " example.com , .corp , example.com ";
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxySave));

		Assert.Equal(1, _saved);
		var applied = Assert.Single(_applied);
		Assert.Equal("http://127.0.0.1:7890", applied.Proxy);
		Assert.Equal("example.com,.corp", applied.Bypass);
		Assert.Equal("http://127.0.0.1:7890", proxy.Text);
		Assert.Equal("example.com,.corp", bypass.Text);
		var root = PiWeft.CodingAgent.Settings.CodingAgentSettings.GlobalPath(_agentDir);
		var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(root))!;
		Assert.Equal("http://127.0.0.1:7890", saved["httpProxy"]!.GetValue<string>());
		Assert.Equal("example.com,.corp", saved["httpProxyBypass"]!.GetValue<string>());
		Assert.Equal("keep-me", saved["defaultModel"]!.GetValue<string>());
		Assert.Equal("keep-provider", saved["defaultProvider"]!.GetValue<string>());
		Assert.Contains(_toasts, toast => toast.Message == Strings.SettingsNetworkProxySaved && toast.Kind == ToastKind.Success);
		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible && block.Text == Strings.SettingsNetworkProxySaved);
	}

	[Fact]
	public void ReloadReadsExistingGlobalProxySettings()
	{
		WriteSettings("""{"httpProxy":"http://old.local:8080","httpProxyBypass":"corp.local"}""");
		var section = Create();
		Assert.Equal("http://old.local:8080", Input(section, Strings.SettingsNetworkProxyUrl).Text);
		Assert.Equal("corp.local", Input(section, Strings.SettingsNetworkProxyBypass).Text);
	}

	[Fact]
	public void RejectsInvalidProxyWithoutTouchingFileOrApplying()
	{
		WriteSettings("""{"defaultModel":"keep-me"}""");
		var before = File.ReadAllText(CodingAgentSettingsPath);
		var section = Create();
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
	public void ClearRemovesOnlyProxyKeys()
	{
		WriteSettings("""{"defaultModel":"keep-me","httpProxy":"http://old.local:8080","httpProxyBypass":"corp.local"}""");
		var section = Create();
		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxyClear));

		Assert.Equal(1, _saved);
		var applied = Assert.Single(_applied);
		Assert.Null(applied.Proxy);
		Assert.Null(applied.Bypass);
		Assert.Equal(string.Empty, Input(section, Strings.SettingsNetworkProxyUrl).Text);
		Assert.Equal(string.Empty, Input(section, Strings.SettingsNetworkProxyBypass).Text);
		var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(CodingAgentSettingsPath))!;
		Assert.Null(saved["httpProxy"]);
		Assert.Null(saved["httpProxyBypass"]);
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
		Input(section, Strings.SettingsNetworkProxyUrl).Text = "127.0.0.1:7890";
		Input(section, Strings.SettingsNetworkProxyBypass).Text = "example.com";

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
		Input(section, Strings.SettingsNetworkProxyUrl).Text = "http://127.0.0.1:1";

		ImagePreviewTests.Click(ActionButton(section, Strings.SettingsNetworkProxyTest));
		await section.WorkForTest;

		Assert.Contains(Find<TextBlock>(section.View), block => block.IsVisible &&
			block.Text == Strings.SettingsNetworkProxyProbeRefused);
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
	}
}
