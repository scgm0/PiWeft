using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.CodingAgent.Compaction;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 增量上下文估算必须和 <see cref="ContextTokens.EstimateContextTokens"/> 逐位一致：
/// 它按消息引用复用已估算的前缀，所以任何改写历史的路径（追加、分支、上下文编辑、压缩）
/// 都不能让读数偏小或偏大。
public sealed class ContextEstimateIncrementalTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-ctx-estimate-" + Guid.NewGuid().ToString("N")[..8]);

	public ContextEstimateIncrementalTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private static SystemMessage System() => new()
	{
		Content = MessageContent.Empty,
		Sections = new Dictionary<string, string?> { ["preamble"] = "You are a coding assistant." },
		ToolsAdded = [new Tool { Name = "read", Description = "Read file contents", Parameters = new JsonObject { ["type"] = "object" } }],
		Timestamp = 0,
	};

	private static UserMessage User(string text, long timestamp) =>
		new() { Content = MessageContent.FromText(text), Timestamp = timestamp };

	private static AssistantMessage Assistant(string text, long timestamp, Usage? usage = null) => new()
	{
		Content = [new TextContent { Text = text }],
		Timestamp = timestamp,
		Usage = usage ?? new Usage(),
	};

	private static ToolResultMessage Tool(string text, long timestamp) => new()
	{
		ToolName = "read",
		ToolCallId = "call",
		Content = [new TextContent { Text = text }],
		Timestamp = timestamp,
	};

	private CodingAgentSession Create(SessionManager manager) => new(new CodingAgentSessionOptions
	{
		Cwd = _root,
		Model = ScriptedSessions.Model(),
		StreamFn = static (_, _, _) => throw new InvalidOperationException(),
		Session = manager,
		Skills = [],
	});

	[Fact]
	public void MatchesReferenceEstimateWhileTheHistoryGrows()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var session = Create(manager);

		AssertSame(session, manager);
		manager.AppendMessage(System());
		AssertSame(session, manager);
		manager.AppendMessage(User("第一个问题，稍微长一点好让估算有意义", 1));
		AssertSame(session, manager);
		manager.AppendMessage(Assistant("第一个回答", 2));
		AssertSame(session, manager);
		manager.AppendMessage(Tool("工具输出：一大段文本用来撑估算", 3));
		AssertSame(session, manager);
		manager.AppendMessage(User("第二个问题", 4));
		AssertSame(session, manager);

		// 反复读取走缓存，读数不漂。
		var stable = session.ContextTokens();
		Assert.Equal(stable, session.ContextTokens());
	}

	[Fact]
	public void MatchesReferenceEstimateWithAUsableUsageAnchor()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var session = Create(manager);
		manager.AppendMessage(System());
		manager.AppendMessage(User("问题", 1));
		manager.AppendMessage(Assistant("回答", 2, new Usage { Input = 1000, Output = 250, TotalTokens = 1250 }));
		manager.AppendMessage(User("后续问题", 3));
		manager.AppendMessage(Assistant("后续回答", 4, new Usage { Input = 2000, Output = 80, TotalTokens = 2080 }));
		manager.AppendMessage(User("再后续", 5));

		AssertSame(session, manager);
		var (tokens, index) = session.ContextTokens();
		Assert.NotNull(index);
		Assert.True(tokens >= 2080, "锚点之后的估算必须叠在真实用量上");
	}

	[Fact]
	public void MatchesReferenceEstimateAfterContextEditAndBranchNavigation()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var session = Create(manager);
		manager.AppendMessage(System());
		var first = manager.AppendMessage(User("将被替换的问题", 1));
		manager.AppendMessage(Assistant("回答", 2));
		var second = manager.AppendMessage(User("第二个问题", 3));
		manager.AppendMessage(Assistant("第二个回答", 4));

		AssertSame(session, manager);

		// 上下文编辑改写中间一条：前缀复用必须在那里停下来重算。
		manager.AppendContextEdit(first, MessageContent.FromText("替换后的问题，长度完全不同了"));
		AssertSame(session, manager);

		// 从早期节点重新分叉：投影整段换了引用，同样不能读到旧缓存。
		manager.Branch(second);
		AssertSame(session, manager);
		manager.AppendMessage(Assistant("分叉后的回答", 9));
		AssertSame(session, manager);
	}

	[Fact]
	public void IgnoresUsageAnchorAfterCompaction()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var session = Create(manager);
		manager.AppendMessage(System());
		manager.AppendMessage(User("问题", 1));
		manager.AppendMessage(Assistant("回答", 2, new Usage { Input = 500_000, Output = 1000, TotalTokens = 501_000 }));
		var kept = manager.AppendMessage(User("压缩后保留的最近问题", 3));

		var before = session.ContextTokens();
		Assert.True(before.Tokens >= 500_000, $"before={before.Tokens}");

		manager.AppendCompaction("summary", kept, before.Tokens);

		var (tokens, index) = session.ContextTokens();
		Assert.Null(index);
		Assert.True(tokens < 10_000, $"after compaction the stale usage anchor must be ignored, got {tokens}");
		// 尾部复用不能把压缩前的估算错位到新投影上。
		AssertSame(session, manager);
	}

	[Fact]
	public void IgnoresUsageAnchorAfterContextFoldCommit()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var session = Create(manager);
		manager.AppendMessage(System());
		manager.AppendMessage(User("问题", 1));
		manager.AppendMessage(Assistant("回答", 2, new Usage { Input = 500_000, Output = 1000, TotalTokens = 501_000 }));
		manager.AppendMessage(User("折叠提交后仍保留的问题", 3));

		var before = session.ContextTokens();
		Assert.NotNull(before.LastUsageIndex);
		Assert.True(before.Tokens >= 500_000, $"before={before.Tokens}");

		// 折叠快照不改变消息投影，但提交后的视图已不是那条 usage 测过的上下文。
		manager.AppendCustom(FoldStore.EntryType, new JsonObject { ["kind"] = "state" });

		var (tokens, index) = session.ContextTokens();
		Assert.Null(index);
		Assert.True(tokens < 10_000, $"after context-fold commit the stale usage anchor must be ignored, got {tokens}");
		AssertSame(session, manager);

		// 下一次请求的新 usage 落盘后恢复锚定。
		manager.AppendMessage(Assistant("折叠后的回答", 4, new Usage { Input = 1200, Output = 50, TotalTokens = 1250 }));
		var (anchored, anchoredIndex) = session.ContextTokens();
		Assert.NotNull(anchoredIndex);
		Assert.True(anchored >= 1250, $"anchored={anchored}");
		AssertSame(session, manager);
	}

	[Fact]
	public void MatchesReferenceEstimateAcrossRepeatedCompactionsAndNavigation()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var session = Create(manager);
		manager.AppendMessage(System());
		manager.AppendMessage(User("one", 1));
		manager.AppendMessage(Assistant("a1", 2));
		var kept = manager.AppendMessage(User("two", 3));
		manager.AppendMessage(Assistant("a2", 4));
		AssertSame(session, manager);

		manager.AppendCompaction("summary one", kept, 100);
		AssertSame(session, manager);

		manager.AppendMessage(User("three", 5));
		AssertSame(session, manager);
		manager.AppendMessage(Assistant("a3", 6));
		AssertSame(session, manager);
		var keptAgain = manager.AppendMessage(User("four", 7));
		manager.AppendMessage(Assistant("a4", 8));
		AssertSame(session, manager);

		manager.AppendCompaction("summary two", keptAgain, 200);
		AssertSame(session, manager);

		manager.Branch(kept);
		AssertSame(session, manager);
	}

	[Fact]
	public void MatchesReferenceEstimateUnderInterleavedHistoryChanges()
	{
		var random = new Random(20261113);
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var session = Create(manager);
		manager.AppendMessage(System());
		var messageIds = new List<string> { manager.AppendMessage(User("u0", 1)) };

		for (var step = 0; step < 120; step++)
		{
			switch (random.Next(6))
			{
				case 0:
					messageIds.Add(manager.AppendMessage(User($"u{step}", step * 4 + 2)));
					break;
				case 1:
					messageIds.Add(manager.AppendMessage(Assistant($"a{step}", step * 4 + 3)));
					break;
				case 2:
					if (messageIds.Count > 0)
					{
						manager.AppendContextEdit(
							messageIds[random.Next(messageIds.Count)],
							random.Next(2) == 0 ? (MessageContent?)null : MessageContent.FromText($"edited {step}"));
					}

					break;
				case 3:
					if (messageIds.Count > 0)
					{
						manager.AppendCompaction(
							$"summary {step}",
							messageIds[random.Next(messageIds.Count)],
							step * 100);
					}

					break;
				case 4:
					if (messageIds.Count > 0)
					{
						manager.Branch(messageIds[random.Next(messageIds.Count)]);
					}

					break;
				default:
					messageIds.Add(manager.AppendMessage(Tool($"tool {step}", step * 4 + 4)));
					break;
			}

			AssertSame(session, manager);
		}
	}

	[Fact]
	public void ContextTokensCountTheSystemPromptAndTheMidConversationSections()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var session = Create(manager);
		manager.AppendMessage(User("hi", 1));

		var messagesOnly = ContextTokens.EstimateContextTokens(manager.BuildProjectedMessages()).Tokens;
		var (withPrompt, _) = session.ContextTokens();
		// 提示词不入会话文件，读数里必须单独补上，不然压缩总是偏晚。
		Assert.True(withPrompt > messagesOnly, $"prompt not counted: {withPrompt} vs {messagesOnly}");

		// 中段章节也会发给模型，变了读数就得变。
		session.SetPlanMode(true);
		var (withPlanMode, _) = session.ContextTokens();
		Assert.True(withPlanMode > withPrompt, $"sections not counted: {withPlanMode} vs {withPrompt}");
	}

	private static void AssertSame(CodingAgentSession session, SessionManager manager)
	{
		var reference = ContextTokens.EstimateContextTokens(manager.BuildProjectedMessages());
		var incremental = session.ContextTokens();
		// 会话文件不存系统提示：读数里多出的是开头提示词与本轮中段章节。
		var prompt = PromptTokens(session, manager);
		if (UsageAnchorValid(manager))
		{
			Assert.Equal(reference.Tokens + prompt, incremental.Tokens);
			Assert.Equal(reference.LastUsageIndex, incremental.LastUsageIndex);
			return;
		}

		var total = manager.BuildProjectedMessages().Sum(ContextTokens.EstimateTokens) + prompt;
		Assert.Equal(total, incremental.Tokens);
		Assert.Null(incremental.LastUsageIndex);
	}

	/// 请求视图里不在会话文件投影中的 system：开头提示词与本轮还没落盘的章节差量。
	/// 会话文件里本来就有 system 条目时（压缩检查点、手工写入），它们在 reference 里已经算过。
	private static long PromptTokens(CodingAgentSession session, SessionManager manager)
	{
		var persisted = new HashSet<Message>(manager.BuildProjectedMessages(), ReferenceEqualityComparer.Instance);
		var messages = session.ProjectedMessages;
		long tokens = 0;
		for (var index = 0; index < messages.Count; index++)
		{
			if (messages[index] is not SystemMessage system || persisted.Contains(system))
			{
				continue;
			}

			// 中段条目的工具差量已经在 wire 的工具表里，不重复计；首条的声明是真实工具表，照算。
			tokens += ContextTokens.EstimateTokens(index == 0 ? system : system with { ToolsAdded = null, ToolsRemoved = null });
		}

		return tokens;
	}

	private static bool UsageAnchorValid(SessionManager manager)
	{
		var branch = manager.GetBranch();
		var lastInvalidating = -1;
		var lastUsage = -1;
		for (var index = 0; index < branch.Count; index++)
		{
			switch (branch[index])
			{
				case CompactionEntry or ContextEditEntry:
				case CustomEntry { CustomType: FoldStore.EntryType }:
					lastInvalidating = index;
					break;
				case SessionMessageEntry { Message: AssistantMessage assistant }
					when assistant.StopReason is not (StopReason.Aborted or StopReason.Error) &&
						ContextTokens.CalculateContextTokens(assistant.Usage) > 0:
					lastUsage = index;
					break;
			}
		}

		return lastUsage > lastInvalidating;
	}
}
