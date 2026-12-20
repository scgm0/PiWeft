using System.Text.Json.Nodes;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.Desktop.Tests;

/// contextFold 设置页只写全局 settings.json，不碰项目层与其它键。
public sealed class ContextFoldSettingsWriterTests : IDisposable
{
	private readonly string _root = Path.Combine(
		Path.GetTempPath(), "piweft-context-fold-settings-" + Guid.NewGuid().ToString("N")[..8]);

	private string AgentDir => Path.Combine(_root, "agent");
	private string SettingsPath => CodingAgentSettings.GlobalPath(AgentDir);

	public ContextFoldSettingsWriterTests()
	{
		Directory.CreateDirectory(AgentDir);
		File.WriteAllText(SettingsPath, """{"theme":"dark","contextFold":{"tiersEnabled":true}}""");
	}

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void TrySetWritesOnlyContextFoldAndKeepsOtherKeys()
	{
		Assert.True(ContextFoldSettingsWriter.TrySet(
			AgentDir, "blockOpsEnabled", JsonValue.Create(true), out var error), error);
		Assert.True(ContextFoldSettingsWriter.TrySet(
			AgentDir, "growthFloor", JsonValue.Create(123456L), out error), error);

		var root = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
		Assert.Equal("dark", root["theme"]!.GetValue<string>());
		var folder = root["contextFold"]!.AsObject();
		Assert.True(folder["blockOpsEnabled"]!.GetValue<bool>());
		Assert.Equal(123456L, folder["growthFloor"]!.GetValue<long>());
		Assert.True(folder["tiersEnabled"]!.GetValue<bool>());
	}

	[Fact]
	public void Tier2GrowthMultiplierAndModelOverridesRoundTrip()
	{
		Assert.True(ContextFoldSettingsWriter.TrySet(
			AgentDir, "tier2GrowthMultiplier", JsonValue.Create(2.5), out var error), error);
		Assert.True(ContextFoldSettingsWriter.TrySet(
			AgentDir,
			"modelOverrides",
			JsonNode.Parse("{\"p/m\":{\"tier2GrowthMultiplier\":3,\"preserveRecentMessages\":8}}"),
			out error), error);

		var loaded = ContextFoldSettingsWriter.Load(AgentDir);
		Assert.Equal(2.5, loaded.Tier2GrowthMultiplier);
		var model = loaded.ForModel(new PiWeft.Ai.Model { Provider = "p", Id = "m" });
		Assert.Equal(3, model.Tier2GrowthMultiplier);
		Assert.Equal(8, model.PreserveRecentMessages);
	}

	[Fact]
	public void LoadIgnoresProjectOverride()
	{
		var projectDir = Path.Combine(_root, "project");
		Directory.CreateDirectory(Path.Combine(projectDir, ".pi"));
		File.WriteAllText(
			Path.Combine(projectDir, ".pi", "settings.json"),
			"""{"contextFold":{"blockOpsEnabled":true}}""");

		Assert.True(ContextFoldSettingsWriter.TrySet(
			AgentDir, "blockOpsEnabled", JsonValue.Create(false), out var error), error);

		Assert.False(ContextFoldSettingsWriter.Load(AgentDir).BlockOpsEnabled);
	}

	[Fact]
	public void TryResetRemovesSectionButKeepsOtherKeys()
	{
		Assert.True(ContextFoldSettingsWriter.TryReset(AgentDir, out var error), error);

		var root = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
		Assert.Null(root["contextFold"]);
		Assert.Equal("dark", root["theme"]!.GetValue<string>());
	}
}
