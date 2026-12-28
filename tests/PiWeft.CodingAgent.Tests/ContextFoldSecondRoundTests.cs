using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 第二轮折叠能力：确定性 stub、缓存账本、失败修复、观察、隐藏、交接与检索分页。
public sealed class ContextFoldSecondRoundTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-fold2-" + Guid.NewGuid().ToString("N")[..8]);

	public ContextFoldSecondRoundTests() => Directory.CreateDirectory(_root);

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

	private static FoldConfig SmallConfig(int window = 100_000) => new()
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

	private static string ResultText(AgentToolResult result) =>
		result.Content.OfType<TextContent>().First().Text;

	private static AgentToolInvocation Invoke(string name, JsonObject arguments) => new()
	{
		ToolCallId = "call-" + name,
		ToolName = name,
		Arguments = arguments,
	};

	[Fact]
	public void DeterministicFold_ReplacesConsumedLargeToolResultWithStableStubAndKeepsOriginalRetrievable()
	{
		var blob = new string('x', 8_000) + " DETERMINISTIC_NEEDLE";
		var session = NewSession(
			User("opening"),
			Call("c1", "bash"),
			Result("c1", "bash", blob),
			Assistant("finished step"),
			User("current question"));
		var config = SmallConfig() with
		{
			DeterministicFoldEnabled = true,
			DeterministicFoldMinToolTokens = 100,
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);

		var rendered = engine.Transform(messages, ids, out _);
		var turn = Assert.IsType<FoldTurn>(engine.LastTurn);
		var stub = turn.View.Single(static item => item.IsDeterministicStored);
		Assert.Contains(FoldDeterministic.Marker, stub.Text, StringComparison.Ordinal);
		Assert.DoesNotContain(blob, stub.Text, StringComparison.Ordinal);
		Assert.True(stub.Tokens < 300);
		Assert.DoesNotContain(rendered.Select(FoldText.VisibleText), text => text.Contains(blob, StringComparison.Ordinal));
		Assert.Contains(rendered.Select(FoldText.VisibleText), text => text.Contains(FoldDeterministic.Marker, StringComparison.Ordinal));

		var retrieved = FoldActions.Retrieve(turn.View, stub.Ref!, toFile: null, cwd: null);
		Assert.True(retrieved.Ok, retrieved.Text);
		Assert.Contains("DETERMINISTIC_NEEDLE", retrieved.Text, StringComparison.Ordinal);
		var search = FoldActions.Search(turn.State, turn.Items, ["DETERMINISTIC_NEEDLE"], 5, order: null, view: turn.View);
		Assert.Contains(stub.Ref!, search, StringComparison.Ordinal);

		// 同一消息第二次渲染仍是同一串 stub 字节。
		var again = engine.Transform(messages, ids, out _);
		var stubAgain = engine.LastTurn!.View.Single(static item => item.IsDeterministicStored);
		Assert.Equal(stub.Text, stubAgain.Text);
		Assert.Contains(again.Select(FoldText.VisibleText), text => text.Contains(FoldDeterministic.Marker, StringComparison.Ordinal));
	}

	[Fact]
	public void DeterministicFold_ProtectsCurrentStepAndCanBeDisabled()
	{
		var blob = new string('x', 8_000);
		var session = NewSession(
			User("opening"),
			Call("c1", "bash"),
			Result("c1", "bash", blob));
		var config = SmallConfig() with
		{
			DeterministicFoldEnabled = true,
			DeterministicFoldMinToolTokens = 100,
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);

		var rendered = engine.Transform(messages, ids, out _);
		Assert.DoesNotContain(rendered.Select(FoldText.VisibleText), text => text.Contains(FoldDeterministic.Marker, StringComparison.Ordinal));
		Assert.Contains(rendered.Select(FoldText.VisibleText), text => text.Contains(blob, StringComparison.Ordinal));

		var disabled = Engine(session, config with { DeterministicFoldEnabled = false });
		var second = disabled.Transform(messages, ids, out _);
		Assert.DoesNotContain(second.Select(FoldText.VisibleText), text => text.Contains(FoldDeterministic.Marker, StringComparison.Ordinal));
	}

	[Fact]
	public void DeterministicFold_RunsBeforeCcrAndRegistersRetrieveWithoutCcr()
	{
		var blob = new string('x', 8_000);
		var session = NewSession(
			User("opening"),
			Call("c1", "bash"),
			Result("c1", "bash", blob),
			Assistant("finished"),
			User("current"));
		var config = SmallConfig() with
		{
			DeterministicFoldEnabled = true,
			DeterministicFoldMinToolTokens = 100,
			CcrEnabled = true,
			CcrMinToolTokens = 100,
		};
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out _);
		var view = engine.LastTurn!.View;
		Assert.Single(view, static item => item.IsDeterministicStored);
		Assert.DoesNotContain(view, static item => item.IsCcrStored);

		var tools = ContextFoldTools.Create(() => engine, () => _root, ccr: false, deterministic: true)
			.Select(static tool => tool.Tool.Name)
			.ToList();
		Assert.Contains(ContextFoldTools.Retrieve, tools);
	}

	[Fact]
	public void CacheMetrics_RecordUsageReadsAndPrefixRewriteThenPersist()
	{
		var directory = Path.Combine(_root, "sessions");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User("opening task"));
		session.AppendMessage(Call("c1", "bash"));
		session.AppendMessage(Result("c1", "bash", new string('r', 500)));
		session.AppendMessage(Assistant("summary", new Usage { Input = 100, CacheRead = 700, CacheWrite = 300 }));
		session.AppendMessage(User("current"));
		var config = SmallConfig(10_000) with { GrowthFloor = 10_000, GrowthCap = 10_000 };
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out _);
		var turn = engine.Snapshot();
		Assert.Equal(700, turn.State.LastCacheReadTokens);
		Assert.Equal(300, turn.State.LastCacheWriteTokens);

		var applied = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00001–m00003 Opening\nshort summary keeps detail"),
			turn.RawTokens);
		Assert.Equal(1, applied.BlocksCreated);
		engine.Commit(applied.State);

		var reopened = SessionManager.Open(session.SessionFile!, directory);
		var stored = FoldStore.Load(reopened.GetBranch());
		Assert.True(stored.PrefixRewriteTokens > 0);
		Assert.Equal(700, stored.LastCacheReadTokens);
		Assert.Equal(300, stored.LastCacheWriteTokens);

		var report = FoldReport.Build(
			stored,
			config,
			[],
			turn.Items,
			new FoldRecommendation { Compressible = [], Protected = [], ZoneRefs = [], ProtectedIds = [] },
			0,
			scope: null,
			viewMode: null,
			toolFilter: null,
			sort: null,
			limit: 5);
		Assert.Contains("CACHE —", report, StringComparison.Ordinal);
	}

	[Fact]
	public void CacheMetrics_UseLatestAssistantUsageAfterReplyAndReopen()
	{
		var directory = Path.Combine(_root, "sessions");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User("opening task"));
		session.AppendMessage(Call("c1", "bash"));
		session.AppendMessage(Result("c1", "bash", new string('r', 500)));
		session.AppendMessage(Assistant("summary", new Usage { Input = 100, CacheRead = 700, CacheWrite = 300 }));
		session.AppendMessage(User("current"));
		var config = SmallConfig(10_000);
		var engine = Engine(session, config);
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out _);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00001–m00003 Opening\nshort summary keeps detail"),
			turn.RawTokens);
		Assert.Equal(1, applied.BlocksCreated);
		engine.Commit(applied.State);
		Assert.Equal(700, engine.Status()!.LastCacheReadTokens);

		// 新回复落盘后不必等下一次请求，折叠缓存的读/写就跟着最近一条助手用量。
		session.AppendMessage(Assistant("next reply", new Usage { Input = 50, CacheRead = 40, CacheWrite = 10 }));
		var status = engine.Status()!;
		Assert.Equal(40, status.LastCacheReadTokens);
		Assert.Equal(10, status.LastCacheWriteTokens);

		// 重开时不能用上次提交快照里的旧读数。
		var reopened = SessionManager.Open(session.SessionFile!, directory);
		var reopenedStatus = Engine(reopened, config).Status()!;
		Assert.Equal(40, reopenedStatus.LastCacheReadTokens);
		Assert.Equal(10, reopenedStatus.LastCacheWriteTokens);
	}

	[Fact]
	public void CompressFailure_IncludesRepairTargetAndFeedsNextNudge()
	{
		var session = NewSession(
			User(new string('a', 800)),
			Assistant(new string('b', 800)),
			User(new string('c', 800)),
			Assistant(new string('d', 800)));
		var config = SmallConfig(2_000) with
		{
			MinSummaryChars = 50,
			MaxSummaryChars = 20,
			GrowthFloor = 200,
			GrowthCap = 200,
			MinGrowthFloor = 50,
			MinGrowthRatio = 0.1,
		};
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00001–m00002 Opening\nshort"),
			turn.RawTokens);
		Assert.Equal(0, applied.BlocksCreated);
		var receipt = FoldApply.Receipt(applied);
		Assert.Contains("to repair", receipt, StringComparison.Ordinal);

		engine.NoteCompressFailure(receipt);
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out var nudge);
		Assert.Contains("Previous compress attempt failed", nudge, StringComparison.Ordinal);
		Assert.Contains("to repair", nudge, StringComparison.Ordinal);

		// 失败提示只用一次，下一轮 nudge 不再重复。
		_ = engine.Transform(messages, ids, out var nextNudge);
		Assert.DoesNotContain("Previous compress attempt failed", nextNudge, StringComparison.Ordinal);
	}

	[Fact]
	public void Observations_InjectIntoViewSearchHandoffAndPersist()
	{
		var directory = Path.Combine(_root, "sessions");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User("opening task says Node 22 required"));
		session.AppendMessage(Assistant("ack"));
		session.AppendMessage(User("current"));
		var config = SmallConfig() with { GrowthFloor = 10_000, GrowthCap = 10_000 };
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var source = turn.Items.First(static item => item.Message is UserMessage).Ref!;

		var observed = FoldActions.Observe(turn.State, turn.Items, "Keep Node 22 compatibility", source);
		Assert.True(observed.Ok, observed.Text);
		engine.Commit(observed.State!);

		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out _);
		var texts = rendered.Select(FoldText.VisibleText).ToList();
		Assert.Contains(texts, static text => text.Contains("OBSERVATIONS", StringComparison.Ordinal));
		Assert.Contains(texts, static text => text.Contains("Keep Node 22 compatibility", StringComparison.Ordinal));
		var current = engine.LastTurn!;
		Assert.Contains(current.View, static item => item.Id == "acp_observations");
		var search = FoldActions.Search(current.State, current.Items, ["Node 22 compatibility"], 5, order: null, view: current.View);
		Assert.Contains("[o1]", search, StringComparison.Ordinal);

		var handoff = FoldHandoff.Build(current.State, config, "## Session progress\n- Goal: finish");
		Assert.Contains("## Observations", handoff, StringComparison.Ordinal);
		Assert.Contains("Keep Node 22 compatibility", handoff, StringComparison.Ordinal);
		Assert.Contains("finish", handoff, StringComparison.Ordinal);

		var reopened = SessionManager.Open(session.SessionFile!, directory);
		var stored = FoldStore.Load(reopened.GetBranch());
		Assert.Equal("o1", Assert.Single(stored.Observations).Id);
		Assert.Equal(source, stored.Observations[0].Ref);

		var removed = FoldActions.Unobserve(stored, "1");
		Assert.True(removed.Ok, removed.Text);
		Assert.Empty(removed.State!.Observations);
	}

	[Fact]
	public void Observation_RejectsEmptyOverlongAndUnknownSource()
	{
		var session = NewSession(User("hello"));
		var engine = Engine(session, SmallConfig());
		var turn = engine.Snapshot();
		Assert.False(FoldActions.Observe(turn.State, turn.Items, "  ", null).Ok);
		var longText = FoldActions.Observe(turn.State, turn.Items, new string('x', 900), null);
		Assert.False(longText.Ok);
		Assert.Contains("shorten by", longText.Text, StringComparison.Ordinal);
		Assert.False(FoldActions.Observe(turn.State, turn.Items, "fact", "m99999").Ok);
		Assert.False(FoldActions.Unobserve(turn.State, "o404").Ok);
	}

	[Fact]
	public void Hide_OmitsFromViewButSearchStillFindsItAndUnhideRestores()
	{
		var directory = Path.Combine(_root, "sessions");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User("opening task"));
		session.AppendMessage(Assistant("HIDDEN_NOISE_TOKEN assistant detail"));
		session.AppendMessage(User("current question"));
		var config = SmallConfig() with { GrowthFloor = 10_000, GrowthCap = 10_000 };
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var noise = turn.Items.Single(static item => item.Message is AssistantMessage).Ref!;

		var hidden = FoldActions.Hide(turn.State, turn.Items, noise);
		Assert.True(hidden.Ok, hidden.Text);
		engine.Commit(hidden.State!);

		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out _);
		Assert.DoesNotContain(rendered.Select(FoldText.VisibleText), text => text.Contains("HIDDEN_NOISE_TOKEN", StringComparison.Ordinal));
		var current = engine.LastTurn!;
		var search = FoldActions.Search(current.State, current.Items, ["HIDDEN_NOISE_TOKEN"], 5, order: null, view: current.View);
		Assert.Contains(noise, search, StringComparison.Ordinal);
		Assert.Contains("hidden", search, StringComparison.Ordinal);
		var report = FoldReport.Build(
			current.State,
			config,
			current.View,
			current.Items,
			current.Recommendation,
			0,
			scope: null,
			viewMode: null,
			toolFilter: null,
			sort: null,
			limit: 5);
		Assert.Contains("HIDDEN — 1", report, StringComparison.Ordinal);

		var reopened = SessionManager.Open(session.SessionFile!, directory);
		var stored = FoldStore.Load(reopened.GetBranch());
		Assert.Single(stored.HiddenMessageIds);

		var shown = FoldActions.Unhide(stored, turn.Items, noise);
		Assert.True(shown.Ok, shown.Text);
		engine.Commit(shown.State!);
		_ = engine.Transform(messages, ids, out _);
		Assert.Contains(engine.LastTurn!.View.Select(static item => item.Text), text => text.Contains("HIDDEN_NOISE_TOKEN", StringComparison.Ordinal));

		var opening = turn.Items.First(static item => item.Message is UserMessage).Ref!;
		var rejected = FoldActions.Hide(stored, turn.Items, opening);
		Assert.False(rejected.Ok);
		Assert.Contains("opening user message", rejected.Text, StringComparison.Ordinal);
	}

	[Fact]
	public async Task HandoffTool_TerminalNudgeAndToolRegistration()
	{
		var session = NewSession(User("hello"));
		var engine = Engine(session, SmallConfig());
		var tools = ContextFoldTools.Create(() => engine, () => _root, blockOps: true, deterministic: true)
			.ToDictionary(static tool => tool.Tool.Name, StringComparer.Ordinal);
		Assert.Contains(ContextFoldTools.Handoff, tools.Keys);
		Assert.Contains(ContextFoldTools.Observe, tools.Keys);
		Assert.Contains(ContextFoldTools.Unobserve, tools.Keys);
		Assert.Contains(ContextFoldTools.Hide, tools.Keys);
		Assert.Contains(ContextFoldTools.Unhide, tools.Keys);

		var result = await tools[ContextFoldTools.Handoff].Tool
			.Execute(Invoke(ContextFoldTools.Handoff, new JsonObject()));
		Assert.False(result.IsError);
		var text = ResultText(result);
		Assert.Contains("# Handoff brief", text, StringComparison.Ordinal);
		Assert.Contains("## Open objectives", text, StringComparison.Ordinal);

		var decision = new FoldNudgeDecision(
			ShouldInject: true,
			Tier: null,
			Reason: "terminal",
			Ranges: [],
			ProtectedRanges: [],
			TierTargets: [],
			GrowthSinceReference: 0,
			GrowthReference: 0,
			PendingTier1: 0,
			PendingTier2: 0,
			PendingTier3: 0,
			Terminal: true);
		var nudge = FoldNudge.Render(decision, engine.State, SmallConfig(), [], [], 0);
		Assert.Contains(ContextFoldTools.Handoff, nudge, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_SupportsOffsetPagingAndRefRangeFilter()
	{
		var session = NewSession(
			User("opening ALPHA_NEEDLE"),
			Assistant("first ALPHA_NEEDLE"),
			User("second ALPHA_NEEDLE"),
			Assistant("third ALPHA_NEEDLE"),
			User("current"));
		var config = SmallConfig() with { GrowthFloor = 10_000, GrowthCap = 10_000 };
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00002–m00004 Range\nsummary also mentions ALPHA_NEEDLE"),
			turn.RawTokens);
		Assert.Equal(1, applied.BlocksCreated);
		engine.Commit(applied.State);
		var snapshot = engine.Snapshot();
		var state = snapshot.State;
		var items = snapshot.Items;
		var view = snapshot.View;

		var all = FoldActions.Search(state, items, ["ALPHA_NEEDLE"], 10, order: "chronological", view: view);
		var firstPage = FoldActions.Search(state, items, ["ALPHA_NEEDLE"], 1, order: "chronological", view: view);
		var page = FoldActions.Search(state, items, ["ALPHA_NEEDLE"], 1, order: "chronological", view: view, offset: 1);
		Assert.Contains("b1 (T1", firstPage, StringComparison.Ordinal);
		Assert.Contains("offset 1", page, StringComparison.Ordinal);
		Assert.Contains("m00002  ", page, StringComparison.Ordinal);
		Assert.DoesNotContain("b1 (T1", page, StringComparison.Ordinal);
		Assert.NotEqual(all, page);

		var ranged = FoldActions.Search(
			state,
			items,
			["ALPHA_NEEDLE"],
			10,
			order: "chronological",
			view: view,
			fromRef: "m00003",
			toRef: "m00004");
		Assert.Contains("m00003", ranged, StringComparison.Ordinal);
		Assert.Contains("m00004", ranged, StringComparison.Ordinal);
		Assert.DoesNotContain("\nm00002  ", ranged, StringComparison.Ordinal);

		var rangedAssistant = FoldActions.Search(
			state,
			items,
			["ALPHA_NEEDLE"],
			10,
			order: null,
			view: view,
			role: "assistant",
			fromRef: "m00003",
			toRef: "m00004");
		Assert.Contains("m00004", rangedAssistant, StringComparison.Ordinal);
		Assert.DoesNotContain("m00002", rangedAssistant, StringComparison.Ordinal);

		var outside = FoldActions.Search(state, items, ["ALPHA_NEEDLE"], 10, order: null, view: view, fromRef: "m00005");
		Assert.Contains("No matches", outside, StringComparison.Ordinal);

		var bad = FoldActions.Search(state, items, ["ALPHA_NEEDLE"], 5, order: null, fromRef: "bad");
		Assert.Contains("FAILED", bad, StringComparison.Ordinal);
		var backwards = FoldActions.Search(state, items, ["ALPHA_NEEDLE"], 5, order: null, fromRef: "m00004", toRef: "m00002");
		Assert.Contains("after toRef", backwards, StringComparison.Ordinal);
	}

	[Fact]
	public void Defaults_KeepEmergencyBeforeTruncateMakeGrowthRatioActiveAndExposeBuiltins()
	{
		var config = FoldConfig.Default(200_000);
		Assert.Equal(20_000, config.GrowthFloor);
		Assert.Equal(50_000, config.GrowthCap);
		Assert.True(config.EmergencyThresholdPct < config.TruncateThreshold);
		Assert.Equal(0.90, config.EmergencyThresholdPct);
		Assert.Equal(0.95, config.TruncateThreshold);
		Assert.Equal(20_000, config.ResolveGrowthTokens());
		Assert.Equal(20_000, config.ResolveGrowthFloor(config.ResolveGrowthTokens()));
		Assert.Equal(50_000, FoldConfig.Default(1_000_000).ResolveGrowthTokens());

		var settings = new ContextFoldSettings();
		Assert.Equal(20_000, settings.GrowthFloor);
		Assert.Equal(50_000, settings.GrowthCap);
		Assert.Equal(0.90, settings.EmergencyThresholdPct);
		Assert.Equal(0.95, settings.TruncateThreshold);
		Assert.Equal(1.5, settings.Tier2GrowthMultiplier);
		Assert.Contains("read", ContextFoldSettings.DefaultNeverPreserveRecentTools);
		Assert.Contains("bash", ContextFoldSettings.DefaultNeverPreserveRecentTools);
		Assert.Contains("search_context", ContextFoldSettings.DefaultNeverPreserveRecentTools);
	}

	[Fact]
	public void NudgeRender_DistinguishesHighPressureFromEmergencyAndEfficiency()
	{
		var config = SmallConfig(1_000) with
		{
			MinContextLimitPct = 0.45,
			MaxContextLimitPct = 0.75,
			EmergencyThresholdPct = 0.90,
			TruncateThreshold = 0.95,
			LeanPrompts = true,
		};
		var state = new FoldState();
		var highPressure = new FoldNudgeDecision(
			ShouldInject: true,
			Tier: FoldTier.Tier1,
			Reason: "OVER-LIMIT T1",
			Ranges: [],
			ProtectedRanges: [],
			TierTargets: [],
			GrowthSinceReference: 0,
			GrowthReference: 0,
			PendingTier1: 0,
			PendingTier2: 0,
			PendingTier3: 0);
		var pressureText = FoldNudge.Render(highPressure, state, config, [], [], 800);
		Assert.Contains("Context pressure is high", pressureText, StringComparison.Ordinal);
		Assert.DoesNotContain("efficiency nudge", pressureText, StringComparison.Ordinal);
		var emergencyText = FoldNudge.Render(highPressure, state, config, [], [], 920);
		Assert.Contains("Context limit reached", emergencyText, StringComparison.Ordinal);

		Assert.Contains("STORED TOOL OUTPUT", FoldPrompts.SystemPrompt(deterministic: true), StringComparison.Ordinal);
		Assert.DoesNotContain("STORED TOOL OUTPUT", FoldPrompts.SystemPrompt(), StringComparison.Ordinal);
	}
}
