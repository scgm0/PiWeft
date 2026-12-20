using PiWeft.Agent;
using PiWeft.Cli;
using Xunit;

namespace PiWeft.Cli.Tests;

public sealed class ToolSearchExplicitDisableTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-tool-search-" + Guid.NewGuid().ToString("N"));

	public ToolSearchExplicitDisableTests()
	{
		Directory.CreateDirectory(Path.Combine(_root, ".pi"));
		File.WriteAllText(Path.Combine(_root, ".pi", "models.json"), """
			{"providers":{
			  "fixture-search":{"api":"anthropic-messages","baseUrl":"https://example.test","apiKey":"key-a","models":[{"id":"model-a"}]}
			}}
			""");
	}

	private CliEnvironment CreateEnvironment(params string[] extra)
	{
		var arguments = CliArguments.Parse(
		[
			"--model", "fixture-search/model-a",
			"--api-key", "test-key",
			"--no-skills",
			"--no-prompt-templates",
			"--no-context-files",
			"--no-session",
			.. extra,
		]).Arguments!;
		var (environment, error) = CliEnvironment.Create(arguments, _root, new FakeAnthropicHandler());
		Assert.Null(error);
		return Assert.IsType<CliEnvironment>(environment);
	}

	private static AgentTool DeferredTool() => new()
	{
		Name = "mcp__demo__lookup",
		Label = "lookup",
		Description = "Look something up.",
		Exposure = ToolExposure.Deferred,
		Execute = static _ => Task.FromResult(AgentToolResult.Text("ok")),
	};

	[Fact]
	public void DefaultAndExplicitEnableAllowDeferredAutoActivation()
	{
		var defaultEnv = CreateEnvironment();
		Assert.False(defaultEnv.ToolSearchExplicitlyDisabled);
		using var defaultSession = defaultEnv.CreateSession(
			new CliArguments { NoSession = true },
			_root,
			extraTools: [DeferredTool()]);
		Assert.Contains(defaultSession.Tools, static tool => tool.Name == "tool_search");

		var enabledEnv = CreateEnvironment("--tools", "+tool_search");
		Assert.False(enabledEnv.ToolSearchExplicitlyDisabled);
	}

	[Theory]
	[InlineData("--tools", "-tool_search")]
	[InlineData("--tools", "read,bash")]
	[InlineData("--exclude-tools", "tool_search")]
	[InlineData("--no-tools")]
	[InlineData("--no-builtin-tools")]
	public void ExplicitDisableBlocksDeferredAutoActivation(params string[] extra)
	{
		var environment = CreateEnvironment(extra);
		Assert.True(environment.ToolSearchExplicitlyDisabled);

		using var session = environment.CreateSession(
			new CliArguments { NoSession = true },
			_root,
			extraTools: [DeferredTool()]);
		Assert.DoesNotContain(session.Tools, static tool => tool.Name == "tool_search");
		Assert.DoesNotContain(session.DeclaredTools, static tool => tool.Name == "tool_search");
	}

	public void Dispose()
	{
		if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
		GC.SuppressFinalize(this);
	}
}
