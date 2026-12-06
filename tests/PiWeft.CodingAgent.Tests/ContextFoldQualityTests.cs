using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 折叠质量门：严缩小、原话锚点、窄语法审计、CCR 占位符与检索接口。
public sealed class ContextFoldQualityTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-foldq-" + Guid.NewGuid().ToString("N")[..8]);

	public ContextFoldQualityTests() => Directory.CreateDirectory(_root);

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

	private static AssistantMessage Call(string id, string name) => new()
	{
		Api = "test",
		Provider = "test",
		Model = "m",
		Content = [new TextContent { Text = "calling" }, new ToolCall { Id = id, Name = name }],
		StopReason = StopReason.ToolUse,
		Timestamp = 2,
	};

	private static ToolResultMessage Result(string callId, string name, string text) => new()
	{
		ToolCallId = callId,
		ToolName = name,
		Content = [new TextContent { Text = text }],
		Timestamp = 3,
	};

	private static string Blob(int chars, char fill = 'a') => new(fill, chars);

	private SessionManager NewSession(params Message[] messages)
	{
		var session = SessionManager.InMemory(_root);
		foreach (var message in messages)
		{
			session.AppendMessage(message);
		}

		return session;
	}

	private static FoldConfig Config(
		bool ccr = false,
		bool audit = true,
		int anchorMessages = 4,
		int anchorTokens = 960) => new()
	{
		ModelContextLimit = 200_000,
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
		AuditConstraints = audit,
		PreserveAnchorMessages = anchorMessages,
		PreserveAnchorTokens = anchorTokens,
		CcrEnabled = ccr,
		CcrMinToolTokens = 100,
		CcrMaxHeadChars = 40,
	};

	private static FoldEngine Engine(SessionManager session, FoldConfig config) =>
		new(() => session, () => config);

	[Fact]
	public void ShrinkGate_RejectsASummaryLargerThanTheRange()
	{
		var session = NewSession(
			User("please analyse the log"),
			Call("c1", "bash"),
			Result("c1", "bash", Blob(8_000, 'x')),
			User("what did the log say?"));
		var config = Config();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		// 8000 字符的工具输出约 2000 token；写一条 12000 字符的摘要必然更大。
		var ranges = FoldParser.Parse("m00001–m00003\n" + Blob(12_000, 'y'));

		var result = FoldApply.Apply(turn.Items, turn.State, config, ranges, turn.RawTokens);

		Assert.Equal(0, result.BlocksCreated);
		Assert.Contains(result.Errors, static error => error.Contains("would not shrink", StringComparison.Ordinal));
	}

	[Fact]
	public void ShrinkGate_AcceptsACompactSummary()
	{
		var session = NewSession(
			User("please analyse the log"),
			Call("c1", "bash"),
			Result("c1", "bash", Blob(8_000, 'x')),
			User("what did the log say?"));
		var config = Config();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00003\nlog analysis: the build failed on the parser test, no other errors");

		var result = FoldApply.Apply(turn.Items, turn.State, config, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		Assert.Empty(result.Errors);
	}

	[Fact]
	public void Anchors_AppendVerbatimUserQuotesToTheBlockSummary()
	{
		var session = NewSession(
			User("不要动 runner 的并发上限，其余随你改。先跑一遍测试。"),
			Call("c1", "bash"),
			Result("c1", "bash", Blob(8_000, 'x')),
			User("continue"));
		var config = Config();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00002\nran the suite; three failures");

		var result = FoldApply.Apply(turn.Items, turn.State, config, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		var summary = result.Created[0].Summary;
		Assert.Contains(FoldAnchors.Marker, summary, StringComparison.Ordinal);
		Assert.Contains("不要动 runner 的并发上限", summary, StringComparison.Ordinal);
		Assert.Contains("m00001", summary, StringComparison.Ordinal);
		// 工具输出不进锚点：引文只取用户原话。
		Assert.DoesNotContain(Blob(20, 'x'), summary, StringComparison.Ordinal);
	}

	[Fact]
	public void Anchors_TruncateLongQuotesAndKeepTheCap()
	{
		// 粘贴几万字的消息只该贡献开头一段；引文行有硬上限，不然锚点会把摘要顶大。
		var session = NewSession(
			User(new string('q', 20_000) + "TAIL-MARKER"),
			Call("c1", "bash"),
			Result("c1", "bash", Blob(8_000, 'x')),
			User("continue"));
		var config = Config();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00003\n" + new string('s', 400));

		var result = FoldApply.Apply(turn.Items, turn.State, config, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		var quotes = FoldAnchors.Parse(result.Created[0].Summary);
		Assert.Single(quotes);
		Assert.True(quotes[0].Text.Length <= 601, $"anchor line too long: {quotes[0].Text.Length}");
		Assert.DoesNotContain("TAIL-MARKER", result.Created[0].Summary, StringComparison.Ordinal);
	}

	[Fact]
	public void Anchors_AreSkippedWhenTheRangeIsSmall()
	{
		var session = NewSession(
			User("keep the并发上限"),
			User("now do it"),
			Call("c1", "bash"),
			Result("c1", "bash", "small output"));
		var config = Config();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00003\nsum");

		var result = FoldApply.Apply(turn.Items, turn.State, config, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		Assert.DoesNotContain(FoldAnchors.Marker, result.Created[0].Summary, StringComparison.Ordinal);
	}

	[Fact]
	public void Audit_RejectsAFlippedBooleanSwitch()
	{
		var session = NewSession(
			User("turn caching=true before you rerun the tests"),
			Call("c1", "bash"),
			Result("c1", "bash", Blob(8_000, 'x')),
			User("go on"));
		var config = Config();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00003\nwe set caching=false and reran the tests");

		var result = FoldApply.Apply(turn.Items, turn.State, config, ranges, turn.RawTokens);

		Assert.Equal(0, result.BlocksCreated);
		Assert.Contains(result.Errors, static error => error.Contains("polarity flipped", StringComparison.Ordinal));
	}

	[Fact]
	public void Audit_IsOptional()
	{
		var session = NewSession(
			User("turn caching=true before you rerun the tests"),
			Call("c1", "bash"),
			Result("c1", "bash", Blob(8_000, 'x')),
			User("go on"));
		var config = Config(audit: false);
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00003\nwe set caching=false and reran the tests");

		var result = FoldApply.Apply(turn.Items, turn.State, config, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
	}

	[Fact]
	public void Ccr_SkipsSmallResults()
	{
		var item = Item("c1", "bash", "short output", tokens: 20);
		var config = Config(ccr: true);

		var view = FoldCcr.Apply([item], config, new HashSet<string>(StringComparer.Ordinal), out var count);

		Assert.Equal(0, count);
		Assert.Same(item, view[0]);
	}

	[Fact]
	public void Ccr_LeavesResultsWithoutAResolvableRefAlone()
	{
		// 没有可解析引用的条目换占位符等于把正文丢掉：acp_retrieve 只认 mNNNNN。
		var item = new FoldItem
		{
			Id = "id-c1",
			Ref = null,
			Message = Result("c1", "bash", Blob(4_000, 'x')),
			Kind = FoldKind.ToolResult,
			ToolName = "bash",
			ToolCallId = "c1",
			Tokens = 1_200,
		};
		var config = Config(ccr: true);

		var view = FoldCcr.Apply([item], config, new HashSet<string>(StringComparer.Ordinal), out var count);

		Assert.Equal(0, count);
		Assert.False(view[0].IsMasked);
	}

	[Fact]
	public void Ccr_ReplacesLargeResultsWithAStablePlaceholder()
	{
		var item = Item("c1", "bash", Blob(4_000, 'x'), tokens: 1_200);
		var config = Config(ccr: true);

		var view = FoldCcr.Apply([item], config, new HashSet<string>(StringComparer.Ordinal), out var count);
		var again = FoldCcr.Apply([item], config, new HashSet<string>(StringComparer.Ordinal), out _);

		Assert.Equal(1, count);
		Assert.True(view[0].IsMasked);
		Assert.StartsWith(FoldCcr.Marker, view[0].MaskedText, StringComparison.Ordinal);
		// 占位符必须稳定：同一消息两轮渲染出同一串字节，前缀缓存才不抖。
		Assert.Equal(view[0].MaskedText, again[0].MaskedText);
		Assert.Contains(FoldCcr.RetrieveToolName, view[0].MaskedText, StringComparison.Ordinal);
		// 消息本体保持原文，回取才有东西可给。
		Assert.Equal(Blob(4_000, 'x'), FoldText.FullText(view[0].Message!));
	}

	[Fact]
	public void Retrieve_ReturnsTheStoredOriginal()
	{
		var session = NewSession(
			User("look at the build log"),
			Call("c1", "bash"),
			Result("c1", "bash", Blob(4_000, 'x')),
			User("continue"),
			Call("c2", "bash"),
			Result("c2", "bash", "ok"),
			User("so?"));
		var config = Config(ccr: true);
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var masked = turn.View.FirstOrDefault(static item => item.IsMasked);
		Assert.NotNull(masked);

		var outcome = FoldActions.Retrieve(turn.View, masked!.Ref!, toFile: null, cwd: null);

		Assert.True(outcome.Ok);
		Assert.Contains(Blob(4_000, 'x'), outcome.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_RunsSeveralQueriesInOneCall()
	{
		var session = NewSession(
			User("first question"),
			Call("c1", "bash"),
			Result("c1", "bash", "alpha fault in the parser"),
			User("second question"),
			Call("c2", "bash"),
			Result("c2", "bash", "beta fault in the loader"),
			User("now"));
		var config = Config();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var compressed = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00001–m00005\nboth faults recorded"),
			turn.RawTokens);
		engine.Commit(compressed.State);
		var snapshot = engine.Snapshot();

		var text = FoldActions.Search(snapshot.State, snapshot.Items, ["alpha", "beta"], 5, order: null);

		Assert.Contains("2 queries", text, StringComparison.Ordinal);
		Assert.Contains("alpha", text, StringComparison.Ordinal);
		Assert.Contains("beta", text, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_ChronologicalOrdersTheOldestHitFirst()
	{
		var session = NewSession(
			User("first question"),
			Call("c1", "bash"),
			Result("c1", "bash", "needle early occurrence"),
			User("second question"),
			Call("c2", "bash"),
			Result("c2", "bash", "needle later occurrence needle needle"),
			User("now"));
		var config = Config();
		var engine = Engine(session, config);
		var turn = engine.Snapshot();
		var compressed = FoldApply.Apply(
			turn.Items,
			turn.State,
			config,
			FoldParser.Parse("m00001–m00006\nboth runs mentioned the needle"),
			turn.RawTokens);
		engine.Commit(compressed.State);
		var snapshot = engine.Snapshot();

		var byScore = FoldActions.Search(snapshot.State, snapshot.Items, ["needle"], 5, order: null);
		var chronological = FoldActions.Search(snapshot.State, snapshot.Items, ["needle"], 5, order: "chronological");

		// 词频高的那条按分数排在前；时间序里 m00003 必须排在 m00005 之前。
		var early = chronological.IndexOf("\nm00003  ", StringComparison.Ordinal);
		var late = chronological.IndexOf("\nm00006  ", StringComparison.Ordinal);
		Assert.True(early >= 0 && late >= 0, chronological);
		Assert.True(early < late, chronological);
		Assert.NotEqual(byScore, chronological);
	}

	[Fact]
	public void Ccr_RendersThePlaceholderAndSearchStillFindsTheOriginal()
	{
		var session = NewSession(
			User("look at the build log"),
			Call("c1", "bash"),
			Result("c1", "bash", Blob(4_000, 'x') + " uniqueNeedleMarker"),
			User("continue"),
			Call("c2", "bash"),
			Result("c2", "bash", "ok"),
			User("so?"));
		var config = Config(ccr: true);
		var engine = Engine(session, config);

		var rendered = engine.Transform(session.BuildProjectedMessages(), session.BuildProjectedMessageIds(), out _);
		var texts = rendered.Select(FoldText.VisibleText).ToList();
		Assert.Contains(texts, static text => text.Contains(FoldCcr.Marker, StringComparison.Ordinal));
		Assert.DoesNotContain(texts, static text => text.Contains("uniqueNeedleMarker", StringComparison.Ordinal));

		var snapshot = engine.Snapshot();
		var search = FoldActions.Search(snapshot.State, snapshot.Items, ["uniqueNeedleMarker"], 5, order: null, view: snapshot.View);
		Assert.Contains("placeholder → " + FoldCcr.RetrieveToolName, search, StringComparison.Ordinal);
	}

	[Fact]
	public void Tools_RegisterRetrieveOnlyWhenCcrIsOn()
	{
		var session = NewSession(User("hello"));
		var engine = Engine(session, Config(ccr: true));

		var withCcr = ContextFoldTools.Create(() => engine, () => "", ccr: true).Select(static tool => tool.Tool.Name).ToList();
		var without = ContextFoldTools.Create(() => engine, () => "").Select(static tool => tool.Tool.Name).ToList();

		Assert.Contains(FoldCcr.RetrieveToolName, withCcr);
		Assert.DoesNotContain(FoldCcr.RetrieveToolName, without);
	}

	private static FoldItem Item(string callId, string tool, string text, long tokens) => new()
	{
		Id = "id-" + callId,
		Ref = "m00002",
		Message = Result(callId, tool, text),
		Kind = FoldKind.ToolResult,
		ToolName = tool,
		ToolCallId = callId,
		ToolCallIds = [],
		Tokens = tokens,
		Index = 1,
	};
}
