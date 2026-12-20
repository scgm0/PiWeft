using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 热路径优化与审计修复：缓存复用、引用区间、Commit 免重建、并行工具配对保护与 ACP 结果跳过折叠。
public sealed class ContextFoldOptimizationTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-foldopt-" + Guid.NewGuid().ToString("N")[..8]);

	public ContextFoldOptimizationTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		try
		{
			Directory.Delete(_root, recursive: true);
		}
		catch (IOException)
		{
		}
	}

	private static UserMessage User(string text) =>
		new() { Content = MessageContent.FromText(text), Timestamp = 1 };

	private static AssistantMessage Assistant(string text) => new()
	{
		Api = "test",
		Provider = "test",
		Model = "m",
		Content = [new TextContent { Text = text }],
		StopReason = StopReason.Stop,
		Timestamp = 2,
	};

	private static AssistantMessage ParallelCall(string id1, string id2, string name, string text = "calling")
	{
		var arguments = new JsonObject();
		return new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content = [new TextContent { Text = text }, new ToolCall { Id = id1, Name = name, Arguments = arguments }, new ToolCall { Id = id2, Name = name, Arguments = arguments }],
			StopReason = StopReason.ToolUse,
			Timestamp = 2,
		};
	}

	private static AssistantMessage Call(string id, string name, string text = "calling")
	{
		var arguments = new JsonObject();
		return new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content = [new TextContent { Text = text }, new ToolCall { Id = id, Name = name, Arguments = arguments }],
			StopReason = StopReason.ToolUse,
			Timestamp = 2,
		};
	}

	private static ToolResultMessage Result(string callId, string name, string text) => new()
	{
		ToolCallId = callId,
		ToolName = name,
		Content = [new TextContent { Text = text }],
		Timestamp = 3,
	};

	private static FoldConfig Config() => new()
	{
		ModelContextLimit = 100_000,
		MinCompressRangeChars = 10,
		MinSummaryChars = 1,
		MaxSummaryChars = 20_000,
		PreserveRecentMessages = 1,
		PreserveRecentTokens = 1,
		GrowthFloor = 10_000,
		GrowthCap = 10_000,
		MinGrowthFloor = 10_000,
		MinGrowthRatio = 0.5,
		MinContextLimitPct = 0.9,
	};

	private static FoldEngine Engine(SessionManager session, FoldConfig config) =>
		new(() => session, () => config);

	private static (IReadOnlyList<Message> Messages, IReadOnlyList<string?> Ids) Projection(SessionManager session) =>
		(session.BuildProjectedMessages(), session.BuildProjectedMessageIds());

	[Fact]
	public void Hide_RejectsLatestUserMessage()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		session.AppendMessage(Assistant("answer"));
		session.AppendMessage(User("latest question"));
		var engine = Engine(session, Config());
		var turn = engine.Snapshot();
		var latest = turn.Items.Last(static item => item.Message is UserMessage).Ref!;

		var outcome = FoldActions.Hide(turn.State, turn.Items, latest);

		Assert.False(outcome.Ok);
		Assert.Contains("latest user message", outcome.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_RefRangeUsesCanonicalRefInsteadOfVisibleIndex()
	{
		// 视图里的下标随折叠变化，消息引用仍按会话文件顺序；区间过滤必须解析 Ref。
		var item = new FoldItem
		{
			Id = "e2",
			Ref = "m00002",
			Message = User("hidden NEEDLE text"),
			Kind = FoldKind.Text,
			Text = "hidden NEEDLE text",
			MaskedText = "placeholder",
			Tokens = 10,
			Index = 5,
		};
		var state = new FoldState();

		var result = FoldActions.Search(
			state,
			[item],
			["NEEDLE"],
			5,
			order: null,
			view: [item],
			fromRef: "m00002",
			toRef: "m00002");

		Assert.Contains("m00002", result, StringComparison.Ordinal);
		Assert.DoesNotContain("No matches", result, StringComparison.Ordinal);
	}

	[Fact]
	public void Commit_DoesNotRebuildSnapshotAndStatusRecomputesOnDemand()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		var engine = Engine(session, Config());
		var turn = engine.Snapshot();
		var before = engine.SnapshotBuilds;
		Assert.Equal(1, before);

		var observed = FoldActions.Observe(turn.State, turn.Items, "commit should reuse raw items", null);
		engine.Commit(observed.State!);

		Assert.Equal(before, engine.SnapshotBuilds);
		_ = engine.Status();
		Assert.Equal(before + 1, engine.SnapshotBuilds);
	}

	[Fact]
	public void ObservationView_ReusesItemUntilLedgerChanges()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		var engine = Engine(session, Config());
		var turn = engine.Snapshot();
		var observed = FoldActions.Observe(turn.State, turn.Items, "first durable fact", null);
		engine.Commit(observed.State!);
		var (messages, ids) = Projection(session);

		_ = engine.Transform(messages, ids, out _);
		var first = engine.LastTurn!.View.Single(static item => item.Id == "acp_observations");
		_ = engine.Transform(messages, ids, out _);
		var second = engine.LastTurn!.View.Single(static item => item.Id == "acp_observations");
		Assert.Same(first, second);
		Assert.Same(first.Message, second.Message);

		var again = FoldActions.Observe(engine.LastTurn!.State, engine.LastTurn.Items, "second durable fact", null);
		engine.Commit(again.State!);
		_ = engine.Transform(messages, ids, out _);
		var third = engine.LastTurn!.View.Single(static item => item.Id == "acp_observations");
		Assert.NotSame(second, third);
		Assert.Contains("second durable fact", third.Text, StringComparison.Ordinal);
		Assert.Contains("first durable fact", third.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void ProtectedRefs_ProtectAllParallelToolCallsAndResults()
	{
		Message[] messages = [User("opening"), ParallelCall("c1", "c2", "custom"), Result("c1", "custom", "one"), Result("c2", "custom", "two")];
		string?[] ids = ["e1", "e2", "e3", "e4"];
		var refs = new FoldRefMap { NextIndex = 5 };
		for (var index = 0; index < ids.Length; index++)
		{
			var entryId = ids[index]!;
			var reference = FoldRefs.IndexToRef(index + 1);
			refs.ByEntryId[entryId] = reference;
			refs.ByRef[reference] = entryId;
		}

		var items = FoldItems.Build(messages, ids, refs);
		var config = Config() with { PreserveRecentMessages = 1, PreserveRecentTokens = 0 };
		var assistantRef = items.Single(static item => item.ToolCallIds.Count == 2).Ref!;
		var firstResultRef = items.Single(static item => item.ToolCallId == "c1").Ref!;
		var secondResultRef = items.Single(static item => item.ToolCallId == "c2").Ref!;

		var protectedRefs = FoldProtect.ComputeProtectedRefs(items, new FoldState(), config, new HashSet<string>(StringComparer.Ordinal));

		Assert.Contains(secondResultRef, protectedRefs);
		Assert.Contains(assistantRef, protectedRefs);
		Assert.Contains(firstResultRef, protectedRefs);
	}

	[Fact]
	public void DeterministicAndCcr_LeaveAcpToolResultsUnmasked()
	{
		var blob = new string('y', 8_000) + " KEEP_ACP_RESULT";
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		session.AppendMessage(Call("c1", "search_context"));
		session.AppendMessage(Result("c1", "search_context", blob));
		session.AppendMessage(Assistant("done"));
		session.AppendMessage(User("current question"));
		var config = Config() with
		{
			DeterministicFoldEnabled = true,
			DeterministicFoldMinToolTokens = 100,
			CcrEnabled = true,
			CcrMinToolTokens = 100,
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);

		var rendered = engine.Transform(messages, ids, out _);

		Assert.DoesNotContain(engine.LastTurn!.View, static item => item.IsMasked);
		Assert.Contains(rendered, static message => message is ToolResultMessage && FoldText.FullText(message).Contains("KEEP_ACP_RESULT", StringComparison.Ordinal));
	}
}
