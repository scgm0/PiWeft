using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.CodingAgent.Settings;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ContextFoldSectionTests : IDisposable
{
	private readonly string _root = Path.Combine(
		Path.GetTempPath(), "piweft-context-fold-section-" + Guid.NewGuid().ToString("N")[..8]);

	private string AgentDir => Path.Combine(_root, "agent");

	public ContextFoldSectionTests()
	{
		Directory.CreateDirectory(AgentDir);
		File.WriteAllText(
			PiWeft.CodingAgent.Settings.CodingAgentSettings.GlobalPath(AgentDir),
			"""{"contextFold":{"modelOverrides":{"p/m":{"ccrEnabled":true,"preserveRecentMessages":8}}}}""");
	}

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	[Fact]
	public void SectionShowsBuiltInRecentExceptionsAndCurrentModelOverrides()
	{
		var section = new ContextFoldSection(
			() => AgentDir,
			static () => { },
			static (_, _) => { },
			() => new Model { Provider = "p", Id = "m" });

		Assert.Contains(
			Find<TextBox>(section.View),
			box => box.Text == "decompress, search_context, read, bash, powershell");
		var editor = Assert.Single(Find<MultiLineTextBox>(section.View));
		Assert.Contains("\"p/m\"", editor.Text, StringComparison.Ordinal);
		Assert.Contains("\"ccrEnabled\":true", editor.Text, StringComparison.Ordinal);
		Assert.Contains("\"preserveRecentMessages\":8", editor.Text, StringComparison.Ordinal);
		Assert.Contains(
			Find<TextBlock>(section.View),
			block => block.Text.Contains("当前模型：p/m", StringComparison.Ordinal) &&
				block.Text.Contains("\"ccrEnabled\":true", StringComparison.Ordinal));
	}

	[Fact]
	public void CrossFieldValidationRejectsInconsistentOrdering()
	{
		var settings = new ContextFoldSettings();
		Assert.Null(ContextFoldSection.ValidateNumericChange(settings, "minSummaryLength", 100));
		Assert.Equal(Strings.SettingsContextFoldInvalidRange, ContextFoldSection.ValidateNumericChange(settings, "maxSummaryLength", 10));
		Assert.Equal(Strings.SettingsContextFoldInvalidThreshold, ContextFoldSection.ValidateNumericChange(settings, "minContextLimitPct", 0.80));
		Assert.Equal(Strings.SettingsContextFoldInvalidEmergency, ContextFoldSection.ValidateNumericChange(settings, "maxContextLimitPct", 0.92));
		Assert.Equal(Strings.SettingsContextFoldInvalidTruncate, ContextFoldSection.ValidateNumericChange(settings, "emergencyThresholdPct", 0.98));
		Assert.Equal(Strings.SettingsContextFoldInvalidTruncate, ContextFoldSection.ValidateNumericChange(settings, "truncateThreshold", 0.85));
		Assert.Equal(Strings.SettingsContextFoldInvalidGrowth, ContextFoldSection.ValidateNumericChange(settings, "growthFloor", 60_000));
		Assert.Equal(Strings.SettingsContextFoldInvalidMinGrowth, ContextFoldSection.ValidateNumericChange(settings, "minGrowthFloor", 60_000));
		Assert.Equal(Strings.SettingsContextFoldInvalidTiers, ContextFoldSection.ValidateNumericChange(settings, "tier2Trigger", 3_000));
		Assert.Equal(Strings.SettingsContextFoldInvalidTiers, ContextFoldSection.ValidateNumericChange(settings, "tier3Trigger", 500));
		Assert.Equal(Strings.SettingsContextFoldInvalidRange, ContextFoldSection.ValidateNumericChange(settings, "minContextLimitPct", double.NaN));
		Assert.Equal(Strings.SettingsContextFoldInvalidRange, ContextFoldSection.ValidateNumericChange(settings, "growthFloor", double.PositiveInfinity));
		Assert.Equal(Strings.SettingsContextFoldInvalidRange, ContextFoldSection.ValidateNumericChange(settings, "growthFloor", double.NegativeInfinity));
		Assert.Equal(Strings.SettingsContextFoldInvalidRange, ContextFoldSection.ValidateNumericChange(settings, "minSummaryLength", -1));
	}
}
