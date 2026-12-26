using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.Ai.Auth;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

[Collection("process-environment")]
public sealed class CredentialModelFilterTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-credential-filter-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir;

	public CredentialModelFilterTests()
	{
		Directory.CreateDirectory(_root);
		_previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
		GC.SuppressFinalize(this);
	}

	private CodingAgentSession CreateSession(ModelRegistry registry, Func<string, string?>? apiKeyForProvider = null)
	{
		var tools = BuiltinTools.CatalogTools(_root);
		return new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = new Model { Id = "test", Provider = "test", Api = "openai-completions" },
			StreamFn = new ScriptedStreamFn().Invoke,
			Session = SessionManager.Create(_root, Path.Combine(_root, "sessions")),
			Skills = [],
			Settings = new CodingAgentSettings(),
			Tools = tools,
			Registry = registry,
			ApiKeyForProvider = apiKeyForProvider ?? (_ => null),
		});
	}

	private static AgentToolInvocation Invoke(string tool, string code) => new()
	{
		ToolCallId = "call-1",
		ToolName = tool,
		Arguments = new JsonObject { ["code"] = code },
	};

	private static string Text(AgentToolResult result) =>
		string.Join("\n", result.Content.Select(static block => block switch
		{
			TextContent text => text.Text,
			_ => string.Empty,
		}));

	[Fact]
	public async Task AvailableModelsRespectCopilotAccountCatalogForChatAndClassifiers()
	{
		OAuthStore.Save("github-copilot", new OAuthCredential
		{
			Access = "access",
			Refresh = "refresh",
			AvailableModelIds = ["chat-allowed"],
			AvailableClassifierModelIds = ["classifier-allowed"],
		});
		var registry = new ModelRegistry();
		registry.Add(new Model { Id = "chat-allowed", Provider = "github-copilot", Api = "openai-completions" });
		registry.Add(new Model { Id = "chat-blocked", Provider = "github-copilot", Api = "openai-completions" });
		registry.Add(new Model
		{
			Id = "classifier-allowed",
			Provider = "github-copilot",
			Api = "openai-decisions",
			Type = ModelType.Classifier,
		});
		registry.Add(new Model
		{
			Id = "classifier-blocked",
			Provider = "github-copilot",
			Api = "openai-decisions",
			Type = ModelType.Classifier,
		});

		using var session = CreateSession(registry);
		var codemode = session.Tools.Single(static tool => tool.Name == CodeModeTool.Name);
		var result = await codemode.Execute(Invoke(CodeModeTool.Name, """
			return JSON.stringify({
			  chat: models.getAvailableOfType("chat", "github-copilot").map(m => m.id).sort(),
			  classifier: models.getAvailableOfType("classifier", "github-copilot").map(m => m.id).sort(),
			});
			"""));
		var text = Text(result);
		Assert.False(result.IsError, text);
		Assert.Contains("chat-allowed", text);
		Assert.DoesNotContain("chat-blocked", text);
		Assert.Contains("classifier-allowed", text);
		Assert.DoesNotContain("classifier-blocked", text);
	}

	[Fact]
	public async Task ApiKeyOverrideBypassesOAuthCatalogFilteringInCodeMode()
	{
		OAuthStore.Save("github-copilot", new OAuthCredential
		{
			Access = "access",
			Refresh = "refresh",
			AvailableModelIds = ["chat-allowed"],
			AvailableClassifierModelIds = ["classifier-allowed"],
		});
		var registry = new ModelRegistry();
		registry.Add(new Model { Id = "chat-allowed", Provider = "github-copilot", Api = "openai-completions" });
		registry.Add(new Model { Id = "chat-blocked", Provider = "github-copilot", Api = "openai-completions" });
		registry.Add(new Model
		{
			Id = "classifier-blocked",
			Provider = "github-copilot",
			Api = "openai-decisions",
			Type = ModelType.Classifier,
		});

		using var session = CreateSession(registry, provider => provider == "github-copilot" ? "api-key" : null);
		var codemode = session.Tools.Single(static tool => tool.Name == CodeModeTool.Name);
		var result = await codemode.Execute(Invoke(CodeModeTool.Name, """
			return JSON.stringify({
			  chat: models.getAvailableOfType("chat", "github-copilot").map(m => m.id).sort(),
			  classifier: models.getAvailableOfType("classifier", "github-copilot").map(m => m.id).sort(),
			});
			"""));
		var text = Text(result);
		Assert.False(result.IsError, text);
		Assert.Contains("chat-blocked", text);
		Assert.Contains("classifier-blocked", text);
	}

	[Fact]
	public async Task OpenAiChatGptOAuthHidesClassifierModelsInCodeMode()
	{
		OAuthStore.Save("openai", new OAuthCredential { Access = "access", Refresh = "refresh" });
		var registry = new ModelRegistry();
		registry.Add(new Model { Id = "openai-chat", Provider = "openai", Api = "openai-responses" });
		registry.Add(new Model
		{
			Id = "openai-classifier",
			Provider = "openai",
			Api = "openai-decisions",
			Type = ModelType.Classifier,
		});

		using var session = CreateSession(registry);
		var codemode = session.Tools.Single(static tool => tool.Name == CodeModeTool.Name);
		var result = await codemode.Execute(Invoke(CodeModeTool.Name, """
			return JSON.stringify({
			  chat: models.getAvailableOfType("chat", "openai").map(m => m.id),
			  classifier: models.getAvailableOfType("classifier", "openai").map(m => m.id),
			});
			"""));
		var text = Text(result);
		Assert.False(result.IsError, text);
		Assert.Contains("openai-chat", text);
		Assert.DoesNotContain("openai-classifier", text);
	}
}
