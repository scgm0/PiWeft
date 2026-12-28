using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 内置扩展接入：默认关闭，显式开启后注册工具、加提示词章节，并在请求前折叠。
[Collection("process-environment")]
public sealed class ContextFoldIntegrationTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-fold-int-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir;
	private readonly ScriptedStreamFn _script = new();

	public ContextFoldIntegrationTests()
	{
		Directory.CreateDirectory(_root);
		_previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		try
		{
			Directory.Delete(_root, recursive: true);
		}
		catch (IOException)
		{
		}
	}

	private static UserMessage User(string text, long timestamp = 1) =>
		new() { Content = MessageContent.FromText(text), Timestamp = timestamp };

	private static AssistantMessage Assistant(string text, long timestamp = 2) => new()
	{
		Api = "test",
		Provider = "test",
		Model = "m",
		Content = [new TextContent { Text = text }],
		StopReason = StopReason.Stop,
		Timestamp = timestamp,
	};

	private CodingAgentSession CreateSession(
		IReadOnlyList<string>? extensions = null,
		ContextFoldSettings? foldSettings = null,
		Model? model = null)
	{
		var session = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		session.AppendMessage(User("opening task " + new string('a', 3000)));
		session.AppendMessage(Assistant("first answer " + new string('b', 3000)));
		session.AppendMessage(User("small follow-up " + new string('c', 7000)));
		session.AppendMessage(Assistant("second reply " + new string('d', 7000)));
		session.AppendMessage(User("another question " + new string('e', 7000)));
		session.AppendMessage(Assistant("last reply " + new string('f', 7000)));
		return new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model ?? ScriptedSessions.Model(),
			StreamFn = _script.Invoke,
			Session = session,
			Skills = [],
			Settings = new CodingAgentSettings
			{
				ExtensionRules = extensions is null
					? ExtensionRules.Empty
					: new ExtensionRules(extensions, []),
				ContextFold = foldSettings ?? new ContextFoldSettings(),
			},
		});
	}

	[Fact]
	public void Builtin_IsOffByDefault()
	{
		using var session = CreateSession();

		Assert.Null(session.Fold);
		Assert.DoesNotContain(session.Tools, static tool => tool.Name == "compress");
		Assert.DoesNotContain("COMPRESSION SUMMARIES IN CONTEXT", session.CurrentSystemPrompt, StringComparison.Ordinal);
	}

	[Fact]
	public void ModelOverridesRebuildToolsAndPromptAcrossSetModel()
	{
		var fold = new ContextFoldSettings
		{
			ModelOverrides = new Dictionary<string, ContextFoldModelOverride>(StringComparer.Ordinal)
			{
				["test/test-model"] = new()
				{
					BlockOpsEnabled = true,
					CcrEnabled = false,
					DeterministicFoldEnabled = true,
					LeanPrompts = true,
					Tier2GrowthMultiplier = 2.5,
				},
			},
		};
		using var session = CreateSession(["+builtin:context-fold"], fold, ScriptedSessions.Model());

		var tools = session.Tools.ToDictionary(static tool => tool.Name, StringComparer.Ordinal);
		Assert.Contains("acp_retrieve", tools.Keys);
		Assert.Contains("acp_retire", tools.Keys);
		Assert.Contains("acp_observe", tools.Keys);
		Assert.Contains("acp_hide", tools.Keys);
		Assert.Equal(FoldPrompts.LeanRetrieveToolDescription, tools["acp_retrieve"].Description);
		Assert.Contains("STORED TOOL OUTPUT", session.CurrentSystemPrompt, StringComparison.Ordinal);
		Assert.Contains("BLOCK LIFECYCLE", session.CurrentSystemPrompt, StringComparison.Ordinal);
		Assert.Equal(2.5, session.Fold!.CurrentConfig.Tier2GrowthMultiplier);

		// 换到没有覆盖的模型：工具和提示词一起回到基础配置。
		session.SetModel(ScriptedSessions.Model("other-model"));
		var fallback = session.Tools.Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal);
		Assert.DoesNotContain("acp_retrieve", fallback);
		Assert.DoesNotContain("acp_retire", fallback);
		Assert.DoesNotContain("STORED TOOL OUTPUT", session.CurrentSystemPrompt, StringComparison.Ordinal);
		Assert.DoesNotContain("BLOCK LIFECYCLE", session.CurrentSystemPrompt, StringComparison.Ordinal);
		Assert.Equal(1.5, session.Fold!.CurrentConfig.Tier2GrowthMultiplier);

		// 切回有覆盖的模型：按模型覆盖重新生效。
		session.SetModel(ScriptedSessions.Model());
		Assert.Contains("acp_retrieve", session.Tools.Select(static tool => tool.Name));
		Assert.Contains("STORED TOOL OUTPUT", session.CurrentSystemPrompt, StringComparison.Ordinal);
		Assert.Equal(2.5, session.Fold!.CurrentConfig.Tier2GrowthMultiplier);
	}

	[Fact]
	public void Builtin_RegistersToolsAndPromptWhenEnabled()
	{
		using var session = CreateSession(["+builtin:context-fold"]);

		Assert.NotNull(session.Fold);
		var names = session.Tools.Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal);
		Assert.Contains("compress", names);
		Assert.Contains("decompress", names);
		Assert.Contains("search_context", names);
		Assert.Contains("acp_status", names);
		Assert.Contains("COMPRESSION SUMMARIES IN CONTEXT", session.CurrentSystemPrompt, StringComparison.Ordinal);
	}

	[Fact]
	public async Task AgentLoop_CompressToolFoldsNextRequest()
	{
		using var session = CreateSession(["+builtin:context-fold"]);
		_script.Enqueue(model => ScriptedSessions.ToolCall(model, "call-c1", "compress", new JsonObject
		{
			["content"] = "m00001–m00002 Opening exchange\nSummary of the opening exchange from the live loop: the task was opened and answered with a detailed setup walkthrough that now stands as the record.",
		}));
		_script.EnqueueText("folded");

		await session.PromptAsync("fold the opening");

		Assert.True(_script.Requests.Count >= 2);
		var second = _script.Requests[^1];
		var text = string.Join("\n---\n", second.Select(FoldText.VisibleText));
		Assert.DoesNotContain(new string('b', 100), text, StringComparison.Ordinal);
		var calls = second.OfType<AssistantMessage>()
			.SelectMany(static message => message.Content)
			.OfType<ToolCall>()
			.Where(static call => call.Name == "compress")
			.Select(static call => call.Arguments.ToJsonString())
			.ToArray();
		Assert.Contains(calls, static args => args.Contains("Summary of the opening exchange from the live loop", StringComparison.Ordinal));
	}

	[Fact]
	public async Task SettingsControlCompressGate()
	{
		using var session = CreateSession(["+builtin:context-fold"], new ContextFoldSettings
		{
			MinCompressRange = 50_000,
			MinSummaryLength = 1,
			PreserveRecentMessages = 0,
			PreserveRecentTokens = 0,
		});
		var compress = session.Tools.Single(static tool => tool.Name == "compress");
		var outcome = await compress.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-c2",
			ToolName = "compress",
			Arguments = new JsonObject
			{
				["content"] = "m00001–m00002 Opening\nsummary that is long enough but the range is too small for the configured gate",
			},
		});

		Assert.True(outcome.IsError);
		var text = string.Join("\n", outcome.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.Contains("too small", text, StringComparison.Ordinal);
	}

	[Fact]
	public void Snapshot_CountsHostPromptLikeRequestView()
	{
		using var session = CreateSession(["+builtin:context-fold"]);
		var snapshot = session.Fold!.Snapshot();
		var withoutHost = session.Session.BuildProjectedMessages()
			.Sum(static message => PiWeft.CodingAgent.Compaction.ContextTokens.EstimateTokens(message));
		Assert.True(snapshot.RawTokens > withoutHost, $"raw={snapshot.RawTokens}, projected={withoutHost}");
	}

	[Fact]
	public async Task CompressCommit_InvalidatesStaleUsageAnchorUntilNextReply()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		manager.AppendMessage(User("opening task " + new string('a', 3000)));
		manager.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content = [new TextContent { Text = "first answer " + new string('b', 3000) }],
			StopReason = StopReason.Stop,
			Timestamp = 2,
			Usage = new Usage { Input = 500_000, Output = 1_000, TotalTokens = 501_000 },
		});
		manager.AppendMessage(User("small follow-up " + new string('c', 7000)));
		manager.AppendMessage(Assistant("second reply " + new string('d', 7000)));
		manager.AppendMessage(User("another question " + new string('e', 7000)));
		manager.AppendMessage(Assistant("last reply " + new string('f', 7000)));
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = _script.Invoke,
			Session = manager,
			Skills = [],
			Settings = new CodingAgentSettings
			{
				ExtensionRules = new ExtensionRules(["+builtin:context-fold"], []),
				ContextFold = new ContextFoldSettings(),
			},
		});

		var before = session.ContextTokens();
		Assert.NotNull(before.LastUsageIndex);
		Assert.True(before.Tokens >= 500_000, $"before={before.Tokens}");

		var compress = session.Tools.Single(static tool => tool.Name == "compress");
		var outcome = await compress.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-compress",
			ToolName = "compress",
			Arguments = new JsonObject
			{
				["content"] = "m00001–m00002 Opening exchange\nSummary of the opening exchange: the user asked to open the task and the first answer explained the initial setup in enough detail to stand alone.",
			},
		});
		Assert.False(outcome.IsError);

		// 提交后到下一次请求前，旧 usage 测的是折叠前的投影，立即改用折叠视图估算。
		var (tokens, index) = session.ContextTokens();
		Assert.Null(index);
		Assert.True(tokens < 100_000, $"after compress the stale usage anchor must be ignored, got {tokens}");
		var fold = session.Fold!.Status();
		Assert.NotNull(fold);
		Assert.True(fold.ViewTokens < fold.RawTokens, $"raw={fold.RawTokens}, view={fold.ViewTokens}");
		Assert.True(fold.EffectiveContextTokens(tokens, index is not null) < 100_000);

		// 下一次请求的新 usage 落盘后才恢复锚定。
		manager.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content = [new TextContent { Text = "folded reply" }],
			StopReason = StopReason.Stop,
			Timestamp = 4,
			Usage = new Usage { Input = 3_000, Output = 100, TotalTokens = 3_100 },
		});
		var after = session.ContextTokens();
		Assert.NotNull(after.LastUsageIndex);
		Assert.True(after.Tokens >= 3_100, $"after next reply={after.Tokens}");
	}

	[Fact]
	public async Task Enabled_FoldsRequestBeforeSending()
	{
		using var session = CreateSession(["+builtin:context-fold"]);
		var compress = session.Tools.Single(static tool => tool.Name == "compress");
		var outcome = await compress.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-compress",
			ToolName = "compress",
			Arguments = new JsonObject
			{
				["content"] = "m00001–m00002 Opening exchange\nSummary of the opening exchange: the user asked to open the task and the first answer explained the initial setup in enough detail to stand alone.",
			},
		});

		Assert.False(outcome.IsError);

		_script.EnqueueText("done");
		await session.PromptAsync("next step");

		var request = _script.Requests[^1];
		var text = string.Join("\n---\n", request.Select(FoldText.VisibleText));
		Assert.DoesNotContain(new string('b', 100), text, StringComparison.Ordinal);
		Assert.Contains("small follow-up", text, StringComparison.Ordinal);

		// 直接调用工具时没有真实的 compress 调用消息，块摘要按锚点渲染进视图。
		Assert.Contains("Summary of the opening exchange", text, StringComparison.Ordinal);
		Assert.Contains("[Compressed conversation section]", text, StringComparison.Ordinal);
	}
}
