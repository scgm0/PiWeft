using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Tools;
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

	private static UserMessage User(string text, string? customType = null) =>
		new() { Content = MessageContent.FromText(text), CustomType = customType, Timestamp = 1 };

	private static AssistantMessage Assistant(string text, Usage? usage = null) => new()
	{
		Api = "test",
		Provider = "test",
		Model = "m",
		Content = [new TextContent { Text = text }],
		StopReason = StopReason.Stop,
		Timestamp = 2,
		Usage = usage ?? new Usage(),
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
	public void Commit_StatusReusesRawItemsWithoutSnapshotRebuild()
	{
		var session = SessionManager.InMemory(_root);
		var openingId = session.AppendMessage(User("opening"));
		var engine = Engine(session, Config());
		var turn = engine.Snapshot();
		var before = engine.SnapshotBuilds;
		Assert.Equal(1, before);

		var observed = FoldActions.Observe(turn.State, turn.Items, "commit should reuse raw items", null);
		var state = observed.State!;
		state.Blocks.Add(new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Summary = "folded opening summary",
			DirectMessageIds = [openingId],
			EffectiveMessageIds = [openingId],
			StartRef = "m00001",
			EndRef = "m00001",
			CompressedTokens = 100,
			Active = true,
		});
		var rangesBefore = engine.RecommendationBuilds;
		engine.Commit(state);

		Assert.Equal(before, engine.SnapshotBuilds);
		Assert.Equal(rangesBefore, engine.RecommendationBuilds);
		var status = engine.Status();
		Assert.NotNull(status);
		Assert.Equal(before, engine.SnapshotBuilds);
		Assert.Equal(0, engine.StatusRecomputes);
		Assert.Equal(rangesBefore, engine.RecommendationBuilds);
		Assert.Equal(1, status.ActiveBlocks);

		var fresh = engine.Snapshot();
		Assert.Equal(before + 1, engine.SnapshotBuilds);
		Assert.Equal(rangesBefore + 1, engine.RecommendationBuilds);
		Assert.Equal(fresh.RawTokens, status.RawTokens);
		Assert.Equal(fresh.ViewTokens, status.ViewTokens);

		// 新消息进来后缓存的原始条目失效，统计刷新必须回到完整快照。
		session.AppendMessage(User("next question"));
		_ = engine.Status();
		Assert.Equal(before + 2, engine.SnapshotBuilds);
	}

	[Fact]
	public void WarmView_MatchesTransformViewWithCoveredContentCcrAndHidden()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening question"));
		var callId = session.AppendMessage(Call("r1", "read"));
		var resultId = session.AppendMessage(Result("r1", "read", new string('r', 5_000) + " COVERED_TOOL_NEEDLE"));
		var hiddenId = session.AppendMessage(Assistant("hidden assistant detail"));
		session.AppendMessage(Call("r2", "bash"));
		session.AppendMessage(Result("r2", "bash", new string('s', 5_000) + " UNCOVERED_TOOL_NEEDLE"));
		session.AppendMessage(Assistant("second answer"));
		session.AppendMessage(User("current question"));
		var config = Config() with
		{
			CcrEnabled = true,
			CcrMinToolTokens = 100,
			DeterministicFoldEnabled = true,
			DeterministicFoldMinToolTokens = 100,
		};
		var engine = Engine(session, config);
		var snapshot = engine.Snapshot();
		var callRef = snapshot.Items.Single(static item => item.ToolCallIds.Contains("r1")).Ref!;
		var resultRef = snapshot.Items.Single(static item => item.ToolCallId == "r1").Ref!;
		var hiddenRef = snapshot.Items.Single(item => item.Id == hiddenId).Ref!;
		var hidden = FoldActions.Hide(snapshot.State, snapshot.Items, hiddenRef);
		Assert.True(hidden.Ok, hidden.Text);
		var state = hidden.State!;
		state.Blocks.Add(new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Summary = "folded non-opening tool range",
			DirectMessageIds = [callId, resultId],
			EffectiveMessageIds = [callId, resultId],
			StartRef = callRef,
			EndRef = resultRef,
			CompressedTokens = 1_000,
			Active = true,
		});
		engine.Commit(state);

		var (messages, ids) = Projection(session);
		var warm = engine.WarmView(messages, ids);
		var transformed = engine.Transform(messages, ids, out var nudge);
		Assert.Equal(string.Empty, nudge);
		Assert.Equal(transformed.Count, warm.Count);
		var warmText = string.Join("\n", warm.Select(FoldText.FullText));
		var transformedText = string.Join("\n", transformed.Select(FoldText.FullText));
		Assert.Equal(transformedText, warmText);
		Assert.Contains("folded non-opening tool range", warmText, StringComparison.Ordinal);
		Assert.DoesNotContain("COVERED_TOOL_NEEDLE", warmText, StringComparison.Ordinal);
		Assert.DoesNotContain("hidden assistant detail", warmText, StringComparison.Ordinal);
		Assert.DoesNotContain("UNCOVERED_TOOL_NEEDLE", warmText, StringComparison.Ordinal);
	}

	[Fact]
	public void StatusAfterCommit_MatchesSnapshotWhenTruncating()
	{
		var session = SessionManager.InMemory(_root);
		var openingId = session.AppendMessage(User("opening"));
		session.AppendMessage(Assistant(new string('x', 20_000)));
		session.AppendMessage(User("current"));
		var config = Config() with { ModelContextLimit = 2_000, TruncateThreshold = 0.9 };
		var engine = Engine(session, config);
		var snapshot = engine.Snapshot();
		var state = snapshot.State;
		state.Blocks.Add(new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Summary = "folded opening summary",
			DirectMessageIds = [openingId],
			EffectiveMessageIds = [openingId],
			StartRef = "m00001",
			EndRef = "m00001",
			CompressedTokens = 100,
			Active = true,
		});
		engine.Commit(state);

		var buildsBefore = engine.SnapshotBuilds;
		var rangesBefore = engine.RecommendationBuilds;
		var status = engine.Status();
		Assert.NotNull(status);
		Assert.Equal(buildsBefore, engine.SnapshotBuilds);
		Assert.Equal(rangesBefore + 1, engine.RecommendationBuilds);
		var fresh = engine.Snapshot();
		Assert.Equal(buildsBefore + 1, engine.SnapshotBuilds);
		Assert.Equal(fresh.RawTokens, status.RawTokens);
		Assert.Equal(fresh.ViewTokens, status.ViewTokens);
	}

	[Fact]
	public void Commit_DoesNotReuseRawItemsFromAnotherSessionWithSameRevision()
	{
		var sessionA = SessionManager.InMemory(_root);
		sessionA.AppendMessage(User("opening A"));
		SessionManager current = sessionA;
		var engine = new FoldEngine(() => current, () => Config());
		_ = engine.Snapshot();
		var sessionB = SessionManager.InMemory(_root);
		sessionB.AppendMessage(User("opening B"));
		Assert.Equal(sessionA.Revision, sessionB.Revision);
		current = sessionB;
		var buildsBefore = engine.SnapshotBuilds;

		engine.Commit(new FoldState());
		_ = engine.Status();

		Assert.Equal(buildsBefore + 1, engine.SnapshotBuilds);
	}

	[Fact]
	public void ObservationView_ReusesItemAndInvalidatesOnInPlaceLedgerChange()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		var engine = Engine(session, Config());
		var turn = engine.Snapshot();
		var observed = FoldActions.Observe(turn.State, turn.Items, "first durable fact", null);
		engine.Commit(observed.State!);
		var (messages, ids) = Projection(session);

		_ = engine.Transform(messages, ids, out _);
		var firstTurn = engine.LastTurn!;
		Assert.DoesNotContain(firstTurn.Items, static item => item.Id == "acp_observations");
		Assert.NotSame(firstTurn.Items, firstTurn.View);
		var first = firstTurn.View.Single(static item => item.Id == "acp_observations");
		_ = engine.Transform(messages, ids, out _);
		var second = engine.LastTurn!.View.Single(static item => item.Id == "acp_observations");
		Assert.Same(first, second);
		Assert.Same(first.Message, second.Message);

		var pinTarget = engine.LastTurn.Items.First(static item => item.Message is UserMessage).Ref!;
		var pinned = FoldActions.Pin(engine.LastTurn.State, engine.LastTurn.Items, pinTarget);
		Assert.True(pinned.Ok, pinned.Text);
		engine.Commit(pinned.State!);
		_ = engine.Transform(messages, ids, out _);
		Assert.Same(second, engine.LastTurn!.View.Single(static item => item.Id == "acp_observations"));

		// 同一个 FoldState 上原地改账本：key 必须失效，不能靠 Clone 丢掉缓存蒙混过关。
		var state = engine.LastTurn!.State;
		state.Observations.Add(new FoldObservation("o999", "in-place fact", null));
		var warnings = new List<string>();
		var mutatedView = FoldPrune.BuildView(engine.LastTurn.Items, state, Config(), warnings);
		var mutated = mutatedView.Single(static item => item.Id == "acp_observations");
		Assert.NotSame(second, mutated);
		Assert.Contains("in-place fact", mutated.Text, StringComparison.Ordinal);
		Assert.Contains("first durable fact", mutated.Text, StringComparison.Ordinal);
		var cachedAgain = FoldPrune.BuildView(engine.LastTurn.Items, state, Config(), warnings)
			.Single(static item => item.Id == "acp_observations");
		Assert.Same(mutated, cachedAgain);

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
	public void DeterministicAndCcr_LeaveAllAcpToolResultsUnmasked()
	{
		var probe = Engine(SessionManager.InMemory(_root), Config());
		var toolNames = ContextFoldTools.Create(() => probe, () => _root, blockOps: true, ccr: true, deterministic: true)
			.Select(static tool => tool.Tool.Name)
			.ToArray();
		Assert.Equal(15, toolNames.Length);

		foreach (var toolName in toolNames)
		{
			var (masked, containsBlob) = RenderToolResult(toolName);
			Assert.False(masked, toolName);
			Assert.True(containsBlob, toolName);
		}

		var (bashMasked, _) = RenderToolResult("bash");
		Assert.True(bashMasked);
	}

	private (bool Masked, bool ContainsBlob) RenderToolResult(string toolName)
	{
		var blob = new string('y', 8_000) + " KEEP_ACP_RESULT";
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		session.AppendMessage(Call("c1", toolName));
		session.AppendMessage(Result("c1", toolName, blob));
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

		return (engine.LastTurn!.View.Any(static item => item.IsMasked),
			rendered.Any(static message => message is ToolResultMessage && FoldText.FullText(message).Contains("KEEP_ACP_RESULT", StringComparison.Ordinal)));
	}

	[Fact]
	public void SessionSwitch_InvalidatesStatusDecisionAndFailureCaches()
	{
		var sessionA = SessionManager.InMemory(_root);
		var entryId = sessionA.AppendMessage(User("opening A"));
		SessionManager current = sessionA;
		var config = Config();
		var engine = new FoldEngine(() => current, () => config);
		var (messagesA, idsA) = Projection(sessionA);
		_ = engine.Transform(messagesA, idsA, out _);
		Assert.NotEqual(string.Empty, engine.LastDecisionReason);

		var stateA = new FoldState();
		stateA.Blocks.Add(new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Summary = "summary A",
			DirectMessageIds = [entryId],
			EffectiveMessageIds = [entryId],
			StartRef = "m00001",
			EndRef = "m00001",
		});
		engine.Commit(stateA);
		engine.NoteCompressFailure("A FAILURE");
		Assert.NotNull(engine.Status());

		var revision = sessionA.Revision;
		var sessionB = SessionManager.InMemory(_root);
		while (sessionB.Revision < revision)
		{
			sessionB.AppendCustom("pad", new JsonObject());
		}

		Assert.Equal(revision, sessionB.Revision);
		current = sessionB;
		var (messagesB, idsB) = Projection(sessionB);
		_ = engine.WarmView(messagesB, idsB);
		Assert.Null(engine.Status());
		Assert.Equal(string.Empty, engine.LastDecisionReason);

		config = config with
		{
			GrowthFloor = 1,
			GrowthCap = 1,
			MinGrowthFloor = 1,
			MinGrowthRatio = 0.01,
			MinContextLimitPct = 0.01,
			PreserveRecentTokens = 0,
		};
		sessionB.AppendMessage(User("opening B"));
		sessionB.AppendMessage(Assistant(new string('b', 8_000)));
		sessionB.AppendMessage(User("current B"));
		var (messagesB2, idsB2) = Projection(sessionB);
		_ = engine.Transform(messagesB2, idsB2, out var nudge);
		Assert.NotEqual(string.Empty, nudge);
		Assert.DoesNotContain("A FAILURE", nudge, StringComparison.Ordinal);
	}

	[Fact]
	public void Commit_InvalidatesUsageFromAllPreCommitAssistants()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		session.AppendMessage(Assistant("older answer", new Usage { Input = 3_000 }));
		session.AppendMessage(User("middle question"));
		session.AppendMessage(Assistant("latest answer", new Usage { Input = 4_000 }));
		var config = Config();
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out _);

		var snapshot = engine.Snapshot();
		var latestRef = snapshot.Items.Last(static item => item.Message is AssistantMessage).Ref!;
		var hidden = FoldActions.Hide(snapshot.State, snapshot.Items, latestRef);
		Assert.True(hidden.Ok, hidden.Text);
		engine.Commit(hidden.State!);
		_ = engine.Transform(messages, ids, out _);
		Assert.True(engine.LastTurn!.ViewTokens < 1_000, $"stale pre-commit usage leaked: {engine.LastTurn.ViewTokens}");

		// 重开引擎后折叠快照本身也是 usage 边界：前两轮都不能用提交前的旧 usage。
		var reopened = Engine(session, config);
		_ = reopened.Transform(messages, ids, out _);
		_ = reopened.Transform(messages, ids, out _);
		Assert.True(reopened.LastTurn!.ViewTokens < 1_000, $"reopened stale usage leaked: {reopened.LastTurn.ViewTokens}");

		session.AppendMessage(Assistant("new answer", new Usage { Input = 1_234 }));
		var (freshMessages, freshIds) = Projection(session);
		_ = engine.Transform(freshMessages, freshIds, out _);
		Assert.Equal(1_234, engine.LastTurn!.ViewTokens);
	}

	[Fact]
	public void FoldItems_ReusesDuplicateEntryIdCheckpointAndSummarySeparately()
	{
		var refs = new FoldRefMap();
		Message[] messages = [new SystemMessage { Content = MessageContent.FromText("checkpoint") }, User("summary")];
		string?[] ids = ["e1", "e1"];
		var cache = new Dictionary<string, FoldItem>(StringComparer.Ordinal);

		var first = FoldItems.Build(messages, ids, refs, cache);
		var second = FoldItems.Build(messages, ids, refs, cache);

		Assert.Equal(2, cache.Count);
		Assert.Same(first[0], second[0]);
		Assert.Same(first[1], second[1]);
		Assert.Equal(FoldKind.System, first[0].Kind);
	}

	[Fact]
	public void Hide_RejectsLatestAuthoredUserEvenWhenInjectedUserFollows()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		session.AppendMessage(User("earlier question"));
		session.AppendMessage(Assistant("answer"));
		session.AppendMessage(User("real latest question"));
		session.AppendMessage(User("injected context", "reminder"));
		var engine = Engine(session, Config());
		var turn = engine.Snapshot();
		var latest = turn.Items.Single(static item => item.Message is UserMessage { Content.Text: "real latest question" }).Ref!;
		var earlier = turn.Items.Single(static item => item.Message is UserMessage { Content.Text: "earlier question" }).Ref!;

		var rejected = FoldActions.Hide(turn.State, turn.Items, latest);
		Assert.False(rejected.Ok);
		Assert.Contains("latest user message", rejected.Text, StringComparison.Ordinal);

		var allowed = FoldActions.Hide(turn.State, turn.Items, earlier);
		Assert.True(allowed.Ok, allowed.Text);
	}

	[Fact]
	public void FoldItems_ReclaimsChangedSyntheticMessagesButKeepsPinnedHead()
	{
		var refs = new FoldRefMap();
		var head = new SystemMessage { Content = MessageContent.FromText("head prompt") };
		var dynamic1 = new SystemMessage { Content = MessageContent.FromText("dynamic one") };
		var dynamic2 = new SystemMessage { Content = MessageContent.FromText("dynamic two") };
		var cache = new Dictionary<string, FoldItem>(StringComparer.Ordinal);
		Message[] firstMessages = [head, dynamic1];
		string?[] ids = [null, null];

		var first = FoldItems.Build(firstMessages, ids, refs, cache);
		var second = FoldItems.Build(firstMessages, ids, refs, cache);
		Assert.Same(first[0], second[0]);
		Assert.Same(first[1], second[1]);
		Assert.Equal(2, cache.Count);

		var changed = FoldItems.Build([head, dynamic2], ids, refs, cache);
		Assert.Same(first[0], changed[0]);
		Assert.NotSame(first[1], changed[1]);
		Assert.Equal(2, cache.Count);

		// Snapshot 看不到宿主提示词：动态消息离场要回收，头部提示词要留下。
		var snapshot = FoldItems.Build([], [], refs, cache);
		Assert.Empty(snapshot);
		Assert.Single(cache);
		Assert.Same(first[0], FoldItems.Build([head], [null], refs, cache)[0]);
	}
}
