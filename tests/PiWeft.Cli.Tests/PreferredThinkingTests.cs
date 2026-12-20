using PiWeft.Ai;
using PiWeft.Cli;
using Xunit;

namespace PiWeft.Cli.Tests;

public sealed class PreferredThinkingTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-preferred-thinking-" + Guid.NewGuid().ToString("N"));

	public PreferredThinkingTests()
	{
		Directory.CreateDirectory(Path.Combine(_root, ".pi"));
		File.WriteAllText(Path.Combine(_root, ".pi", "models.json"), """
			{"providers":{
			  "fixture-thinking":{"api":"anthropic-messages","baseUrl":"https://example.test","apiKey":"key-a","models":[{"id":"model-a","reasoning":true}]}
			}}
			""");
	}

	private CliEnvironment CreateEnvironment()
	{
		var arguments = CliArguments.Parse(
		[
			"--model", "fixture-thinking/model-a",
			"--api-key", "test-key",
			"--no-skills",
			"--no-prompt-templates",
			"--no-context-files",
			"--no-session",
		]).Arguments!;
		var (environment, error) = CliEnvironment.Create(arguments, _root, new FakeAnthropicHandler());
		Assert.Null(error);
		return Assert.IsType<CliEnvironment>(environment);
	}

	[Fact]
	public void PreferredThinkingAppliesToNewSessionButExplicitChoiceWins()
	{
		var environment = CreateEnvironment();
		using var inherited = environment.CreateSession(
			new CliArguments { NoSession = true },
			_root,
			preferredThinkingLevel: ThinkingLevels.High);
		Assert.Equal(ThinkingLevels.High, inherited.ThinkingLevel);

		using var explicitChoice = environment.CreateSession(
			new CliArguments { ThinkingLevel = ThinkingLevels.Low, NoSession = true },
			_root,
			preferredThinkingLevel: ThinkingLevels.High);
		Assert.Equal(ThinkingLevels.Low, explicitChoice.ThinkingLevel);
	}

	public void Dispose()
	{
		if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
		GC.SuppressFinalize(this);
	}
}
