using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 折叠完整性与可观测性的回归：截断回取、状态持久化、实测 usage、锚点、pin 与检索过滤。
public sealed class ContextFoldRefinementTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-foldr-" + Guid.NewGuid().ToString("N")[..8]);

	public ContextFoldRefinementTests() => Directory.CreateDirectory(_root);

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

	private static AssistantMessage Call(string id, string name, string text = "calling", string? path = null)
	{
		var arguments = new JsonObject();
		if (path is { } filePath)
		{
			arguments["path"] = filePath;
		}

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

	private SessionManager NewSession(params Message[] messages)
	{
		var session = SessionManager.InMemory(_root);
		foreach (var message in messages)
		{
			session.AppendMessage(message);
		}

		return session;
	}

	private static FoldConfig SmallConfig(int window = 10_000) => new()
	{
		ModelContextLimit = window,
		MinCompressRangeChars = 10,
		MinSummaryChars = 1,
		MaxSummaryChars = 20_000,
		PreserveRecentMessages = 1,
		PreserveRecentTokens = 1,
		GrowthFloor = 500,
		GrowthCap = 500,
		MinGrowthFloor = 100,
		MinGrowthRatio = 0.1,
		MinContextLimitPct = 0.1,
	};

	private static FoldEngine Engine(SessionManager session, FoldConfig config) =>
		new(() => session, () => config);

	private static (IReadOnlyList<Message> Messages, IReadOnlyList<string?> Ids) Projection(SessionManager session) =>
		(session.BuildProjectedMessages(), session.BuildProjectedMessageIds());

	[Fact]
	public void Truncate_IsRetrievableAndKeepsTheOpeningMessageVisible()
	{
		var opening = new string('o', 8_000);
		var blob = new string('z', 24_000) + " UNIQUE_TRUNCATED_NEEDLE";
		var session = NewSession(
			User(opening),
			Call("c1", "bash"),
			Result("c1", "bash", blob),
			User("current question"));
		var config = SmallConfig(1_000) with
		{
			TruncateThreshold = 0.5,
			PreserveRecentMessages = 1,
			PreserveRecentTokens = 1,
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);

		var rendered = engine.Transform(messages, ids, out _);
		var turn = Assert.IsType<FoldTurn>(engine.LastTurn);
		var truncated = turn.View.FirstOrDefault(static item => item.MaskedPreserveBlocks);

		Assert.NotNull(truncated);
		Assert.Contains(FoldActions.TruncationMarker, truncated!.Text, StringComparison.Ordinal);
		var renderedTexts = rendered.Select(FoldText.VisibleText).ToList();
		Assert.Contains(renderedTexts, static text => text.Contains(FoldActions.TruncationMarker, StringComparison.Ordinal));
		// 开场用户消息钉住，应急截断也不能裁它。
		Assert.Contains(renderedTexts, text => text.Contains(opening, StringComparison.Ordinal));

		// 截断条目仍能从视图回取原文，检索也认得它。
		var retrieved = FoldActions.Retrieve(turn.View, truncated.Ref!, toFile: null, cwd: null);
		Assert.True(retrieved.Ok, retrieved.Text);
		Assert.Contains("UNIQUE_TRUNCATED_NEEDLE", retrieved.Text, StringComparison.Ordinal);
		var search = FoldActions.Search(turn.State, turn.Items, ["UNIQUE_TRUNCATED_NEEDLE"], 5, order: null, view: turn.View);
		Assert.Contains(truncated.Ref!, search, StringComparison.Ordinal);
	}

	[Fact]
	public void Truncate_RespectsProtectedTools()
	{
		var blob = new string('z', 24_000);
		var session = NewSession(
			User("run"),
			Call("c1", "bash"),
			Result("c1", "bash", blob),
			User("current question"));
		var config = SmallConfig(1_000) with
		{
			TruncateThreshold = 0.5,
			PreserveRecentMessages = 1,
			PreserveRecentTokens = 1,
			ProtectedTools = ["bash"],
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);

		var rendered = engine.Transform(messages, ids, out _);
		var texts = rendered.Select(FoldText.VisibleText).ToList();

		Assert.DoesNotContain(texts, static text => text.Contains(FoldActions.TruncationMarker, StringComparison.Ordinal));
		Assert.Contains(texts, text => text.Contains(blob, StringComparison.Ordinal));
	}

	[Fact]
	public void NudgeState_PersistsAcrossReopen()
	{
		var directory = Path.Combine(_root, "sessions");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User(new string('a', 800)));
		session.AppendMessage(Assistant(new string('b', 800)));
		session.AppendMessage(User(new string('c', 800)));
		session.AppendMessage(Assistant(new string('d', 800)));
		var config = SmallConfig(2_000) with
		{
			GrowthFloor = 200,
			GrowthCap = 200,
			MinGrowthFloor = 50,
			MinGrowthRatio = 0.1,
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);

		_ = engine.Transform(messages, ids, out var nudge);
		Assert.Contains("Compressible ranges", nudge, StringComparison.Ordinal);
		Assert.Contains(session.GetBranch().OfType<CustomEntry>(), static entry => entry.CustomType == FoldStore.MetaEntryType);

		var reopened = SessionManager.Open(session.SessionFile!, directory);
		var loaded = FoldStore.Load(reopened.GetBranch());
		Assert.True(loaded.Nudge.LastNudgeShownTokens > 0);

		var next = Engine(reopened, config);
		var (reopenedMessages, reopenedIds) = Projection(reopened);
		_ = next.Transform(reopenedMessages, reopenedIds, out var secondNudge);
		Assert.Equal(string.Empty, secondNudge);
	}

	[Fact]
	public void UsageAnchor_CalibratesFoldTokenEstimates()
	{
		var session = NewSession(
			User(new string('u', 8_000)),
			Assistant(new string('a', 8_000), new Usage { Input = 4_500 }));
		var config = SmallConfig(1_000_000);
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);

		// 重开后的第一轮先按估算，下一轮用上最后一条助手 usage。
		_ = engine.Transform(messages, ids, out _);
		_ = engine.Transform(messages, ids, out _);

		var turn = Assert.IsType<FoldTurn>(engine.LastTurn);
		Assert.Equal(4_500, turn.ViewTokens);
		Assert.Equal(4_500, turn.RawTokens);
	}

	[Fact]
	public void OrphanToolCall_GetsUnavailableResultInView()
	{
		var session = NewSession(
			User("opening task"),
			Call("c1", "bash"),
			User("current question"));
		var config = SmallConfig();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00001–m00001 Opening\nopening summary from the first message"),
			turn.RawTokens);
		Assert.Equal(1, applied.BlocksCreated);
		engine.Commit(applied.State);

		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out _);
		var texts = rendered.Select(FoldText.VisibleText).ToList();

		Assert.Contains(texts, static text => text.Contains("tool result unavailable", StringComparison.Ordinal));
		Assert.Contains(engine.LastTurn!.View, static item => item.Kind == FoldKind.ToolResult && item.ToolCallId == "c1");
	}

	[Fact]
	public void OpenObjectivesAndFiles_AreCarriedMechanically()
	{
		var session = NewSession(
			User("fix parser bug"),
			Call("c1", "read", path: "src/a.cs"),
			Result("c1", "read", "file contents of a"),
			Call("c2", "edit", path: "src/b.cs"),
			Result("c2", "edit", "edited b"),
			User("continue"));
		var config = SmallConfig();
		var engine = Engine(session, config);
		var first = engine.Snapshot();
		var applied = FoldApply.Apply(
			first.Items,
			first.State,
			config,
			FoldParser.Parse("m00001–m00005 Work\nDid work.\n\nOpen objectives: finish parser tests (m00001)"),
			first.RawTokens);
		Assert.Equal(1, applied.BlocksCreated);
		engine.Commit(applied.State);

		var block = engine.Snapshot().State.Blocks.Single();
		Assert.Contains("Open objectives: finish parser tests (m00001)", block.Summary, StringComparison.Ordinal);
		Assert.Contains(FoldFiles.Marker, block.Summary, StringComparison.Ordinal);
		Assert.Contains("- read: src/a.cs", block.Summary, StringComparison.Ordinal);
		Assert.Contains("- modified: src/b.cs", block.Summary, StringComparison.Ordinal);
		Assert.DoesNotContain("- read: src/b.cs", block.Summary, StringComparison.Ordinal);

		var second = engine.Snapshot();
		var distilled = FoldApply.Apply(
			second.Items,
			second.State,
			config,
			FoldParser.Parse("b1–b1 Distilled\nDistilled work without objectives."),
			second.RawTokens);
		Assert.Equal(1, distilled.BlocksCreated);
		var tier2 = distilled.State.Blocks.Single(candidate => candidate.Tier == FoldTier.Tier2);
		Assert.Contains("Open objectives: finish parser tests (m00001)", tier2.Summary, StringComparison.Ordinal);
		Assert.Contains("- read: src/a.cs", tier2.Summary, StringComparison.Ordinal);
		Assert.Contains("- modified: src/b.cs", tier2.Summary, StringComparison.Ordinal);
		Assert.Contains(distilled.Warnings, static warning => warning.Contains("carried forward", StringComparison.Ordinal));
	}

	[Fact]
	public void Ccr_DefersTheLatestToolOutputOneTurn()
	{
		var big = new string('z', 4_000);
		var session = NewSession(
			User("look at the log"),
			Call("c1", "bash"),
			Result("c1", "bash", big));
		var config = SmallConfig(100_000) with
		{
			CcrEnabled = true,
			CcrMinToolTokens = 100,
			CcrMaxHeadChars = 40,
			PreserveRecentMessages = 1,
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);

		var first = engine.Transform(messages, ids, out _);
		Assert.DoesNotContain(first, static message => FoldText.VisibleText(message).Contains(FoldCcr.Marker, StringComparison.Ordinal));
		Assert.DoesNotContain(engine.LastTurn!.View, static item => item.IsCcrStored);

		session.AppendMessage(Assistant("saw the output"));
		var (nextMessages, nextIds) = Projection(session);
		var second = engine.Transform(nextMessages, nextIds, out _);
		Assert.Contains(second, static message => FoldText.VisibleText(message).Contains(FoldCcr.Marker, StringComparison.Ordinal));
		Assert.Contains(engine.LastTurn!.View, static item => item.IsCcrStored);
	}

	[Fact]
	public void SmallWindow_GrowthThresholdScalesBelowTheWindow()
	{
		var small = new FoldConfig
		{
			ModelContextLimit = 32_000,
			GrowthFloor = 50_000,
			GrowthCap = 50_000,
			MinGrowthFloor = 20_000,
			GrowthRatio = 0.05,
			MinGrowthRatio = 0.45,
		};

		Assert.Equal(8_000, small.ResolveGrowthTokens());
		Assert.Equal(8_000, small.ResolveGrowthFloor(small.ResolveGrowthTokens()));

		var large = small with { ModelContextLimit = 200_000 };
		Assert.Equal(50_000, large.ResolveGrowthTokens());
		Assert.Equal(22_500, large.ResolveGrowthFloor(large.ResolveGrowthTokens()));
	}

	[Fact]
	public void Pin_ExcludesMessageFromFoldAndUnpinRestores()
	{
		var session = NewSession(
			User("alpha task"),
			Assistant("alpha answer"),
			User("current question"));
		var config = SmallConfig();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var pinned = FoldActions.Pin(turn.State, turn.Items, "m00002");
		Assert.True(pinned.Ok, pinned.Text);
		var state = Assert.IsType<FoldState>(pinned.State);
		Assert.Contains(FoldProtect.ComputeProtectedRefs(turn.Items, state, config), static reference => reference == "m00002");

		var applied = FoldApply.Apply(
			turn.Items,
			state,
			config,
			FoldParser.Parse("m00001–m00003 Fold\nfolded summary text"),
			turn.RawTokens);
		Assert.Equal(1, applied.BlocksCreated);
		var covered = applied.State.Blocks.Single().EffectiveMessageIds;
		Assert.DoesNotContain(turn.Items[1].Id, covered);

		var unpinned = FoldActions.Unpin(pinned.State!, turn.Items, "m00002");
		Assert.True(unpinned.Ok, unpinned.Text);
		Assert.DoesNotContain(FoldProtect.ComputeProtectedRefs(turn.Items, unpinned.State!, config), static reference => reference == "m00002");
	}

	[Fact]
	public void RewriteRevert_RestoresPreviousSummary()
	{
		var session = NewSession(User("alpha task"), Assistant("alpha answer"), User("current question"));
		var config = SmallConfig();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00001–m00002 Fold\nfirst summary text"),
			turn.RawTokens);
		var blockId = applied.State.Blocks.Single().BlockId;

		var rewritten = FoldActions.Rewrite(applied.State, blockId, "second summary text", config.MaxSummaryChars);
		Assert.True(rewritten.Ok, rewritten.Text);
		var reverted = FoldActions.RevertRewrite(rewritten.State!, blockId);
		Assert.True(reverted.Ok, reverted.Text);

		var block = reverted.State!.BlockById(blockId)!;
		Assert.Equal("first summary text", block.Summary);
		Assert.Equal("second summary text", block.PreviousSummary);
	}

	[Fact]
	public void Search_SupportsToolRoleAndBlockFilters()
	{
		var session = NewSession(
			User("alpha root question"),
			Call("c1", "bash"),
			Result("c1", "bash", "alpha bash output"),
			Call("c2", "read"),
			Result("c2", "read", "alpha read output"),
			User("last question"));
		var config = SmallConfig();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00001–m00005 Folded\nalpha block overview text"),
			turn.RawTokens);
		engine.Commit(applied.State);
		var snapshot = engine.Snapshot();

		var byTool = FoldActions.Search(snapshot.State, snapshot.Items, ["alpha"], 10, order: null, view: snapshot.View, tool: "bash");
		Assert.Contains("m00003", byTool, StringComparison.Ordinal);
		Assert.DoesNotContain("m00005", byTool, StringComparison.Ordinal);
		Assert.DoesNotContain("alpha block overview", byTool, StringComparison.Ordinal);

		var byUser = FoldActions.Search(snapshot.State, snapshot.Items, ["alpha"], 10, order: null, view: snapshot.View, role: "user");
		Assert.Contains("m00001", byUser, StringComparison.Ordinal);
		Assert.DoesNotContain("m00003", byUser, StringComparison.Ordinal);

		var bySummary = FoldActions.Search(snapshot.State, snapshot.Items, ["alpha"], 10, order: null, view: snapshot.View, role: "summary");
		Assert.Contains("alpha block overview", bySummary, StringComparison.Ordinal);
		Assert.DoesNotContain("m00003", bySummary, StringComparison.Ordinal);

		var byBlock = FoldActions.Search(snapshot.State, snapshot.Items, ["alpha"], 10, order: null, view: snapshot.View, blockId: "b1");
		Assert.Contains("alpha block overview", byBlock, StringComparison.Ordinal);
		Assert.Contains("m00003", byBlock, StringComparison.Ordinal);
	}

	[Fact]
	public void StatusReport_IncludesLastDecisionReason()
	{
		var session = NewSession(
			User(new string('a', 800)),
			Assistant(new string('b', 800)),
			User(new string('c', 800)),
			Assistant(new string('d', 800)));
		var config = SmallConfig(2_000) with
		{
			GrowthFloor = 200,
			GrowthCap = 200,
			MinGrowthFloor = 50,
			MinGrowthRatio = 0.1,
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out _);
		var turn = Assert.IsType<FoldTurn>(engine.LastTurn);

		var report = FoldReport.Build(
			turn.State,
			config,
			turn.View,
			turn.Items,
			turn.Recommendation,
			turn.ViewTokens,
			null,
			null,
			null,
			null,
			30,
			engine.LastDecisionReason);

		Assert.Contains("LAST NUDGE DECISION", report, StringComparison.Ordinal);
		Assert.False(string.IsNullOrWhiteSpace(engine.LastDecisionReason));
	}

	[Fact]
	public void BlockOpsRegisterPinAndUnpinTools()
	{
		var session = NewSession(User("hello"));
		var engine = Engine(session, SmallConfig());
		var tools = ContextFoldTools.Create(() => engine, () => "", blockOps: true).Select(static tool => tool.Tool.Name).ToList();

		Assert.Contains(ContextFoldTools.PinMessage, tools);
		Assert.Contains(ContextFoldTools.UnpinMessage, tools);
	}

	[Fact]
	public void ContextFoldSettings_ModelOverrideApplies()
	{
		var settings = new ContextFoldSettings
		{
			PreserveRecentMessages = 3,
			CcrMinToolTokens = 4_000,
			ModelOverrides = new Dictionary<string, ContextFoldModelOverride>(StringComparer.Ordinal)
			{
				["p/m"] = new()
				{
					PreserveRecentMessages = 8,
					CcrEnabled = true,
					NeverPreserveRecentTools = ["skill"],
					PreserveRecentTools = ["read"],
				},
			},
		};
		var effective = settings.ForModel(new Model { Provider = "p", Id = "m" });

		Assert.Equal(8, effective.PreserveRecentMessages);
		Assert.True(effective.CcrEnabled);
		Assert.Equal(["skill"], effective.NeverPreserveRecentTools);
		Assert.Equal(["read"], effective.PreserveRecentTools);
		Assert.Equal(3, settings.ForModel(new Model { Provider = "p", Id = "other" }).PreserveRecentMessages);
	}
}
