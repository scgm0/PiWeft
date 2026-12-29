using System.Text.Json.Nodes;
using PiWeft.Agent;
using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 上下文折叠：引用、压缩、保护、解压、解析与 nudge。
public sealed class ContextFoldTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-fold-" + Guid.NewGuid().ToString("N")[..8]);

	public ContextFoldTests() => Directory.CreateDirectory(_root);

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

	private static AssistantMessage Call(string id, string name, string text = "calling") => new()
	{
		Api = "test",
		Provider = "test",
		Model = "m",
		Content = [new TextContent { Text = text }, new ToolCall { Id = id, Name = name }],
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

	private static FoldEngine Engine(SessionManager session, FoldConfig? config = null) =>
		new(() => session, () => config ?? SmallConfig());

	private static (IReadOnlyList<Message> Messages, IReadOnlyList<string?> Ids) Projection(SessionManager session) =>
		(session.BuildProjectedMessages(), session.BuildProjectedMessageIds());

	private static IReadOnlyList<string> Texts(IReadOnlyList<Message> messages) =>
		[.. messages.Select(FoldText.VisibleText)];

	[Fact]
	public void LeanPromptDropsTheVerboseSections()
	{
		var full = FoldPrompts.SystemPrompt();
		var lean = FoldPrompts.SystemPrompt(lean: true);

		Assert.True(lean.Length < full.Length);
		Assert.Contains("HOW TO COMPRESS", lean, StringComparison.Ordinal);
		Assert.DoesNotContain("Compression Philosophy", lean, StringComparison.Ordinal);
		Assert.True(FoldPrompts.LeanHowToCompress.Length < FoldPrompts.HowToCompressRules.Length);
		Assert.Contains("INTEGRITY", FoldPrompts.LeanHowToCompress, StringComparison.Ordinal);
		Assert.Contains("Preserve the source conversation's primary language", FoldPrompts.LeanHowToCompress, StringComparison.Ordinal);
	}

	[Fact]
	public void LeanToolsUseShortDescriptionsAndNoSnippets()
	{
		var full = ContextFoldTools.Create(() => null, () => "/tmp");
		var lean = ContextFoldTools.Create(() => null, () => "/tmp", lean: true);

		Assert.True(lean[0].Tool.Description.Length < full[0].Tool.Description.Length);
		Assert.Empty(lean[0].Snippet);
		Assert.Empty(lean[0].Guidelines);
	}

	[Fact]
	public void LeanNudgeUsesTheLeanContract()
	{
		var state = new FoldState();
		var nudge = new FoldNudgeDecision(true, FoldTier.Tier1, string.Empty, [], [], [], 0, 0, 0, 0, 0);
		var config = SmallConfig() with { LeanPrompts = true, ModelContextLimit = 200_000 };

		var text = FoldNudge.Render(nudge, state, config, [], [], 100_000);

		Assert.Contains("HOW TO COMPRESS", text, StringComparison.Ordinal);
		Assert.DoesNotContain("Compression Philosophy", text, StringComparison.Ordinal);
		Assert.Contains("Preserve the source conversation's primary language", text, StringComparison.Ordinal);
	}

	[Fact]
	public void FoldPromptsKeepTheConversationLanguage()
	{
		Assert.Contains(FoldPrompts.LanguagePreservationRule, FoldPrompts.CompressPhilosophy, StringComparison.Ordinal);
		Assert.Contains(FoldPrompts.LanguagePreservationRule, FoldPrompts.HowToCompressRules, StringComparison.Ordinal);
		Assert.Contains(FoldPrompts.LanguagePreservationRule, FoldPrompts.Tier2DistillRules, StringComparison.Ordinal);
		Assert.Contains(FoldPrompts.LanguagePreservationRule, FoldPrompts.Tier3CondenseRules, StringComparison.Ordinal);
	}

	[Fact]
	public void SystemPromptsIncludeTheWhenNotToCompressGate()
	{
		Assert.Contains("WHEN NOT TO COMPRESS", FoldPrompts.SystemPrompt(), StringComparison.Ordinal);
		Assert.Contains("WHEN NOT TO COMPRESS", FoldPrompts.SystemPrompt(lean: true), StringComparison.Ordinal);
		Assert.Contains("closing ritual", FoldPrompts.SystemPrompt(), StringComparison.Ordinal);
		Assert.Contains("closing ritual", FoldPrompts.SystemPrompt(lean: true), StringComparison.Ordinal);
	}

	[Fact]
	public void ToolResultsAreNotTagged()
	{
		var result = Result("c1", "bash", "output");
		Assert.Same(result, FoldText.WithTag(result, "m00003", 5, "tool:bash"));
	}

	[Fact]
	public void StripTagsRemovesOnlyAcpMetadata()
	{
		var text = "<acp tokens=\"2.1K\" type=\"text\">m00175</acp>\nvisible answer";
		Assert.Equal("visible answer", FoldText.StripTags(text));
		Assert.Equal("visible answer", FoldText.StripTags(
			"<acp tokens=\"1\" type=\"text\">visible answer</acp>"));
		Assert.Equal("visible answer", FoldText.StripTags(
			"<acp tokens=\"1\" type=\"text\">\nvisible answer"));
		Assert.Equal("plain <acp-ish> text", FoldText.StripTags("plain <acp-ish> text"));
		Assert.Equal("visible", FoldText.StripTags("visible<acp tokens=\"1\""));
		Assert.Equal("kept", FoldText.StripTags("<acp tokens=\"1\">kept</acp"));
		Assert.Equal("visible", FoldText.StripTags("visible</acp"));
		Assert.Equal("kept", FoldText.StripTags("<acp tokens=\"1\">kept</acp"));
		Assert.Equal("visible", FoldText.StripTags("visible</acp"));
	}

	[Fact]
	public void WithTagReplacesItsOwnTagInsteadOfStacking()
	{
		var user = FoldText.WithTag(User("hello"), "m00001", 5, "text");
		var twice = FoldText.WithTag(user, "m00001", 5, "text");
		var text = ((UserMessage)twice).Content.Text!;

		Assert.Equal(1, text.Split("<acp ", StringSplitOptions.None).Length - 1);
		Assert.Equal("hello", FoldText.StripTags(text));

		var renumbered = FoldText.WithTag(user, "m00009", 5, "text");
		Assert.Equal(1, ((UserMessage)renumbered).Content.Text!.Split("<acp ").Length - 1);

		var assistant = FoldText.WithTag(Assistant("answer"), "m00002", 5, "text");
		var again = FoldText.WithTag(assistant, "m00002", 5, "text");
		Assert.Equal(1, ((AssistantMessage)again).Content[0] is TextContent { Text: var body }
			? body.Split("<acp ", StringSplitOptions.None).Length - 1
			: 0);
	}

	[Fact]
	public void WithTagKeepsLargeDeferredTextDeferredAndReplacesOwnTag()
	{
		var body = string.Concat(Enumerable.Repeat("长正文 mixed 内容\n", 400));
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(body), body.Length) with { TextSignature = "sig" };
		var assistant = new AssistantMessage
		{
			Api = "test", Provider = "test", Model = "m",
			Content = [block],
		};

		var tagged = Assert.IsType<AssistantMessage>(FoldText.WithTag(assistant, "m00002", 1234, "text"));
		var text1 = Assert.IsType<TextContent>(Assert.Single(tagged.Content));
		Assert.True(text1.IsTextDeferred);
		Assert.Equal("sig", text1.TextSignature);
		var expected = FoldText.Tag("m00002", 1234, "text") + body;
		Assert.Equal(expected, text1.Text);

		var again = Assert.IsType<AssistantMessage>(FoldText.WithTag(tagged, "m00002", 1234, "text"));
		var text2 = Assert.IsType<TextContent>(Assert.Single(again.Content));
		Assert.True(text2.IsTextDeferred);
		Assert.Equal(expected, text2.Text);
		Assert.Equal(1, text2.Text.Split("<acp ", StringSplitOptions.None).Length - 1);
	}

	[Fact]
	public void VisibleTextHidesAcpEchoes()
	{
		var message = Assistant("<acp tokens=\"1\" type=\"text\">m00001</acp>\nanswer");
		Assert.Equal("answer", FoldText.VisibleText(message));
	}

	[Fact]
	public void FoldTextLengthAndPrefixMatchTheVisibleText()
	{
		var result = new ToolResultMessage
		{
			ToolName = "bash",
			Content = [new TextContent { Text = "alpha" }, new TextContent { Text = "beta" }],
		};
		Assert.Equal("alpha\nbeta", FoldText.VisibleText(result));
		Assert.Equal("alpha\nbeta".Length, FoldText.TextLength(result));
		Assert.Equal("alpha", FoldText.Prefix(result, 5));
		Assert.True(FoldText.StartsWithText(result, "alpha"));
		Assert.False(FoldText.StartsWithText(result, "beta"));

		var code = Assistant("```c\nvar x = 1;\n```");
		Assert.True(FoldText.ContainsCodeFence(code));
		Assert.False(FoldText.ContainsCodeFence(Assistant("plain answer")));

		var user = User("hello");
		Assert.Equal(5, FoldText.TextLength(user));
		Assert.Equal("hel", FoldText.Prefix(user, 3));
	}

	[Fact]
	public void FoldItemsReuseUnchangedEntriesAndDropStaleOnes()
	{
		var refs = new FoldRefMap();
		var messages = new Message[] { User("one"), Assistant("two") };
		var ids = new string?[] { "e1", "e2" };
		var cache = new Dictionary<string, FoldItem>(StringComparer.Ordinal);

		var first = FoldItems.Build(messages, ids, refs, cache);
		var second = FoldItems.Build(messages, ids, refs, cache);
		Assert.Same(first[0], second[0]);
		Assert.Same(first[1], second[1]);
		Assert.Equal(2, cache.Count);

		var changed = new Message[] { messages[0], Assistant("changed") };
		var third = FoldItems.Build(changed, ids, refs, cache);
		Assert.Same(first[0], third[0]);
		Assert.NotSame(second[1], third[1]);

		// 条目位置会变，缓存条目跟着更新 Index。
		var shifted = FoldItems.Build([messages[1]], ["e2"], refs, cache);
		Assert.Equal(0, shifted[0].Index);
		var shiftedAgain = FoldItems.Build([messages[1]], ["e2"], refs, cache);
		Assert.Same(shifted[0], shiftedAgain[0]);

		// 离开投影的条目从缓存里清掉。
		_ = FoldItems.Build([messages[0]], ["e1"], refs, cache);
		Assert.Single(cache);
	}

	[Fact]
	public void ProjectedMessageIds_AlignWithMessages()
	{
		var session = NewSession(User("hello"), Assistant("world"), User("again"));

		var (messages, ids) = Projection(session);

		Assert.Equal(messages.Count, ids.Count);
		Assert.All(ids, id => Assert.False(string.IsNullOrEmpty(id)));
	}

	[Fact]
	public void Refs_AreSequentialAndStable()
	{
		var session = NewSession(User("hello"), Assistant("world"));
		var refs = FoldRefs.Build(session.Entries);

		Assert.Equal("m00001", refs.RefOf(session.Entries[0].Id));
		Assert.Equal("m00002", refs.RefOf(session.Entries[1].Id));

		session.AppendMessage(User("third"));
		var extended = FoldRefs.Build(session.Entries);
		Assert.Equal("m00003", extended.RefOf(session.Entries[2].Id));
		Assert.Equal("m00001", extended.RefOf(session.Entries[0].Id));
	}

	[Fact]
	public void Compress_PrunesRangeAndInsertsSummary()
	{
		var session = NewSession(
			User("intro question"),
			Assistant("intro answer"),
			User("second question"),
			Assistant("second answer"),
			User("current question"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00002 Topic A\nfirst exchange summary");
		var result = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		engine.Commit(result.State);

		var (messages, _) = Projection(session);
		var rendered = engine.Transform(messages, session.BuildProjectedMessageIds(), out _);
		var text = string.Join("\n---\n", Texts(rendered));

		Assert.Contains("first exchange summary", text, StringComparison.Ordinal);
		Assert.Contains("current question", text, StringComparison.Ordinal);
		Assert.DoesNotContain("intro answer", text, StringComparison.Ordinal);
	}

	[Fact]
	public void Compress_StripsAcpEchoesFromSummary()
	{
		var session = NewSession(User("question"), Assistant("answer"), User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse(
			"m00001–m00002 Topic\n<acp tokens=\"1\" type=\"text\">m00001</acp>\nvisible summary");
		var result = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		var summary = result.State.Blocks[0].Summary;
		Assert.DoesNotContain("<acp", summary, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("visible summary", summary, StringComparison.Ordinal);
	}

	[Fact]
	public void Compress_KeepsFirstUserMessagePinned()
	{
		var session = NewSession(
			User("opening task"),
			Assistant("answer one"),
			User("later"),
			Assistant("answer two"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00003 Whole session\nsummary of everything");
		var result = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig, ranges, turn.RawTokens);
		Assert.Equal(1, result.BlocksCreated);
		engine.Commit(result.State);

		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out _);
		Assert.Contains(rendered, message => FoldText.VisibleText(message).Contains("opening task", StringComparison.Ordinal));
	}

	[Fact]
	public void Compress_WidensRangeToKeepToolPairTogether()
	{
		var session = NewSession(
			User("run it"),
			Call("call-1", "bash", "running"),
			Result("call-1", "bash", "output"),
			Assistant("done"),
			User("next"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		// 只写调用那一行：边界自动补齐到结果，整对一起折。
		var ranges = FoldParser.Parse("m00002–m00002 Split\nsummary of the command exchange");
		var result = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		var covered = result.State.Blocks[0].EffectiveMessageIds;
		Assert.Equal(2, covered.Count);
		Assert.Contains(session.Entries[1].Id, covered);
		Assert.Contains(session.Entries[2].Id, covered);
	}

	[Fact]
	public void Compress_WidensAcrossAChainOfToolPairs()
	{
		var session = NewSession(
			User("run both"),
			Call("call-1", "bash", "first"),
			Result("call-1", "bash", "one"),
			Call("call-2", "bash", "second"),
			Result("call-2", "bash", "two"),
			Assistant("done"),
			User("next"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		// 边界落在第一对的结果与第二对的调用之间，两个工具对都必须完整。
		var ranges = FoldParser.Parse("m00003–m00004 Chain\nsummary of both calls");
		var result = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig, ranges, turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		var covered = result.State.Blocks[0].EffectiveMessageIds;
		Assert.Equal(4, covered.Count);
		Assert.Contains(session.Entries[1].Id, covered);
		Assert.Contains(session.Entries[2].Id, covered);
		Assert.Contains(session.Entries[3].Id, covered);
		Assert.Contains(session.Entries[4].Id, covered);
	}

	[Fact]
	public void ProtectedToolStaysVisibleAndSplitsTheRange()
	{
		var session = NewSession(
			User("run it"),
			Call("call-1", "bash", "running"),
			Result("call-1", "bash", "output"),
			Assistant("done"),
			User("next"));
		var engine = Engine(session, SmallConfig() with { ProtectedTools = ["bash"], PreserveRecentMessages = 0, PreserveRecentTokens = 0 });
		var turn = engine.Snapshot();
		var result = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00004 Whole\nsummary of the whole exchange"), turn.RawTokens);

		Assert.Equal(1, result.BlocksCreated);
		var covered = result.State.Blocks[0].EffectiveMessageIds;
		Assert.Contains(session.Entries[0].Id, covered);
		Assert.Contains(session.Entries[3].Id, covered);
		Assert.DoesNotContain(session.Entries[1].Id, covered);
		Assert.DoesNotContain(session.Entries[2].Id, covered);
	}

	[Fact]
	public void SnapshotIsCompressedAndRoundTrips()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("question two"),
			Assistant("answer two"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 One\nsummary one"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = Assert.IsType<CustomEntry>(session.GetBranch()[^1]);
		Assert.Equal(FoldStore.EntryType, snapshot.CustomType);
		var data = Assert.IsType<JsonObject>(snapshot.Data);
		Assert.Equal("br", data["encoding"]!.GetValue<string>());
		Assert.NotNull(data["payload"]);
		Assert.Null(data["blocks"]);

		var loaded = FoldStore.Load(session.GetBranch());
		Assert.Single(loaded.Blocks);
		Assert.Equal("summary one", loaded.Blocks[0].Summary);
	}

	[Fact]
	public void IdenticalStateReusesSnapshot()
	{
		var session = NewSession(User("opening"));
		var state = new FoldState();
		var first = FoldStore.Save(session, state);
		var second = FoldStore.Save(session, state);

		Assert.Equal(first, second);
		Assert.Single(session.GetBranch().OfType<CustomEntry>(),
			entry => entry.CustomType == FoldStore.EntryType);

		state.CompressionCount = 1;
		var third = FoldStore.Save(session, state);
		Assert.NotEqual(first, third);
		Assert.Equal(2, session.GetBranch().OfType<CustomEntry>()
			.Count(entry => entry.CustomType == FoldStore.EntryType));
	}

	[Fact]
	public void OldSnapshotsBecomeLazyButStillLoad()
	{
		var session = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		session.AppendMessage(User("opening"));
		var state = new FoldState();
		FoldStore.Save(session, state);
		state.CompressionCount = 1;
		FoldStore.Save(session, state);

		var snapshots = session.GetBranch()
			.OfType<CustomEntry>()
			.Where(entry => entry.CustomType == FoldStore.EntryType)
			.ToList();
		Assert.Equal(2, snapshots.Count);

		var oldData = Assert.IsType<JsonObject>(snapshots[0].Data);
		Assert.True(oldData["lazy"]!.GetValue<bool>());
		Assert.Null(oldData["payload"]);

		var latestData = Assert.IsType<JsonObject>(snapshots[1].Data);
		Assert.Null(latestData["lazy"]);
		Assert.NotNull(latestData["payload"]);
		Assert.Equal(1, FoldStore.Load(session.GetBranch()).CompressionCount);
	}

	[Fact]
	public void OpenKeepsEverySnapshotLazyUntilTheStateIsNeeded()
	{
		var directory = Path.Combine(_root, "sessions");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User("opening"));
		var state = new FoldState();
		FoldStore.Save(session, state);
		state.CompressionCount = 1;
		FoldStore.Save(session, state);

		var reopened = SessionManager.Open(session.SessionFile!, directory);
		var snapshots = reopened.GetBranch()
			.OfType<CustomEntry>()
			.Where(entry => entry.CustomType == FoldStore.EntryType)
			.ToList();
		Assert.Equal(2, snapshots.Count);

		// 打开会话不该建出任何一份快照正文：只留行位置。
		Assert.All(snapshots, snapshot => Assert.True(snapshot.IsLazyData));
		Assert.All(snapshots, snapshot => Assert.Null(Assert.IsType<JsonObject>(snapshot.Data)["payload"]));

		// 第一次真要状态时按偏移回读最后一份，旧快照仍然不用碰。
		Assert.NotNull(FoldStore.LatestSnapshotId(reopened.GetBranch()));
		Assert.Equal(1, FoldStore.Load(reopened.GetBranch()).CompressionCount);
		Assert.True(snapshots[0].IsLazyData);
		// 最新一份读完就留住：下一次提交换快照要比对 payload。
		Assert.False(snapshots[1].IsLazyData);
	}

	[Fact]
	public void LazySnapshotSurvivesReopenAndFork()
	{
		var directory = Path.Combine(_root, "sessions");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User("opening"));
		var state = new FoldState();
		FoldStore.Save(session, state);
		state.CompressionCount = 1;
		FoldStore.Save(session, state);

		var reopened = SessionManager.Open(session.SessionFile!, directory);
		Assert.Equal(1, FoldStore.Load(reopened.GetBranch()).CompressionCount);

		var fork = SessionManager.ForkFrom(session.SessionFile!, _root, Path.Combine(_root, "forks"));

		// fork 重写时旧快照必须先物化；加载才把它重新压缩成标记。
		var old = fork.GetBranch().OfType<CustomEntry>().First(entry => entry.CustomType == FoldStore.EntryType);
		Assert.False(old.IsLazyData);
		Assert.Equal(1, FoldStore.Load(fork.GetBranch()).CompressionCount);
		state.CompressionCount = 2;
		FoldStore.Save(fork, state);
		Assert.True(old.IsLazyData);
		Assert.Equal(2, FoldStore.Load(fork.GetBranch()).CompressionCount);
	}

	[Fact]
	public void HeaderRepairKeepsLazySnapshotsReadable()
	{
		var directory = Path.Combine(_root, "headerless");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User("opening"));
		var state = new FoldState();
		FoldStore.Save(session, state);
		state.CompressionCount = 1;
		FoldStore.Save(session, state);

		// 外部工具写出的会话可能没有头；重开并第一次追加会前插头，旧偏移整体后移。
		var path = session.SessionFile!;
		File.WriteAllLines(path, File.ReadAllLines(path).Skip(1));
		var reopened = SessionManager.Open(path, directory);
		FoldStore.Load(reopened.GetBranch());
		var old = reopened.GetBranch().OfType<CustomEntry>().First();
		Assert.True(old.IsLazyData);

		reopened.AppendMessage(User("after repair"));
		Assert.NotNull(old.LoadData());
		Assert.Equal(1, FoldStore.Load(reopened.GetBranch()).CompressionCount);
	}

	[Fact]
	public void LegacyUncompressedSnapshotStillLoads()
	{
		var session = NewSession(User("one"), Assistant("two"));
		session.AppendCustom(FoldStore.EntryType, new JsonObject
		{
			["kind"] = "state",
			["blocks"] = new JsonArray(new JsonObject
			{
				["blockId"] = "b1",
				["summary"] = "old",
				["tier"] = 1,
				["active"] = true,
			}),
			["nextBlockId"] = 2,
		});

		var loaded = FoldStore.Load(session.GetBranch());
		Assert.Single(loaded.Blocks);
		Assert.Equal("old", loaded.Blocks[0].Summary);
	}

	[Fact]
	public void UnreadableLatestSnapshotFallsBackToPrevious()
	{
		var branch = new List<SessionEntry>
		{
			new CustomEntry
			{
				CustomType = FoldStore.EntryType,
				Data = new JsonObject
				{
					["kind"] = "state",
					["blocks"] = new JsonArray(new JsonObject
					{
						["blockId"] = "b1",
						["summary"] = "fallback",
						["tier"] = 1,
						["active"] = true,
					}),
					["nextBlockId"] = 2,
				},
			},
			new CustomEntry
			{
				CustomType = FoldStore.EntryType,
				Data = new JsonObject
				{
					["kind"] = "state",
					["encoding"] = "br",
					["payload"] = "not-base64",
				},
			},
		};

		var loaded = FoldStore.Load(branch);
		Assert.Single(loaded.Blocks);
		Assert.Equal("fallback", loaded.Blocks[0].Summary);
	}

	[Fact]
	public void Decompress_RestoresOriginals()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("question two"),
			Assistant("answer two"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00002 One\nsummary one");
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig, ranges, turn.RawTokens);
		engine.Commit(applied.State);

		Assert.Single(FoldStore.Load(session.GetBranch()).Blocks);
		var compressed = engine.Snapshot();
		var outcome = FoldActions.Decompress(compressed.State, compressed.Items, "b1", full: true, inline: true, toFile: null, cwd: _root);
		Assert.True(outcome.Ok, outcome.Text);
		Assert.NotNull(outcome.State);
		engine.Commit(outcome.State!);

		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out _);
		Assert.Contains(rendered, message => FoldText.VisibleText(message).Contains("answer one", StringComparison.Ordinal));
	}

	[Fact]
	public void Decompress_AcceptsAMessageRef()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("question two"),
			Assistant("answer two"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var ranges = FoldParser.Parse("m00001–m00002 One\nsummary one");
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig, ranges, turn.RawTokens);
		engine.Commit(applied.State);

		var compressed = engine.Snapshot();
		var outcome = FoldActions.Decompress(compressed.State, compressed.Items, "m00001", full: true, inline: true, toFile: null, cwd: _root);

		Assert.True(outcome.Ok, outcome.Text);
		Assert.Contains("Block b1", outcome.Text, StringComparison.Ordinal);
		Assert.Contains("opening", outcome.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void Parser_LineForm()
	{
		var ranges = FoldParser.Parse("m00150–m00220 Auth\nfirst summary\nline two\nm00300—m00350 Deploy\nsecond summary");

		Assert.Equal(2, ranges.Count);
		Assert.Equal("m00150", ranges[0].StartRef);
		Assert.Equal("m00220", ranges[0].EndRef);
		Assert.Equal("Auth", ranges[0].Topic);
		Assert.Contains("line two", ranges[0].Summary, StringComparison.Ordinal);
		Assert.Equal("m00350", ranges[1].EndRef);
	}

	[Fact]
	public void Parser_JsonArrayAndObjectForms()
	{
		var array = FoldParser.Parse("""[{"startId":"m1","endId":"m2","summary":"s","topic":"t"}]""");
		Assert.Single(array);
		Assert.Equal("m00001", array[0].StartRef);

		var single = FoldParser.Parse("""{"startRef":"m00003","endRef":"b2","summary":"block merge"}""");
		Assert.Single(single);
		Assert.Equal("b2", single[0].EndRef);

		// 单区间漂移：引用在顶层，content 只有摘要正文。
		var flat = FoldParser.ParseArguments(new JsonObject
		{
			["startId"] = "m1",
			["endId"] = "m2",
			["content"] = "summary text for the flat form",
		});
		Assert.Single(flat);
		Assert.Equal("m00001", flat[0].StartRef);
		Assert.Equal("summary text for the flat form", flat[0].Summary);
	}

	[Fact]
	public void Nudge_FiresOnGrowth()
	{
		var session = NewSession(
			User(new string('a', 800)),
			Assistant(new string('b', 800)),
			User(new string('c', 800)),
			Assistant(new string('d', 800)));
		var engine = Engine(session, SmallConfig(2_000) with
		{
			GrowthFloor = 200,
			GrowthCap = 200,
			MinGrowthFloor = 50,
			MinGrowthRatio = 0.1,
		});
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out var nudge);

		Assert.Contains("Compressible ranges", nudge, StringComparison.Ordinal);
		Assert.Contains("m00001", nudge, StringComparison.Ordinal);
	}

	[Fact]
	public void Nudge_GrowthBelowMinimumUsageDoesNotFire()
	{
		var recommendation = new FoldRecommendation
		{
			Compressible = [new FoldRange("m00001", "m00010", 10, 60_000, 60_000, 50, 0, 0, 9)],
			Protected = [],
			ZoneRefs = [],
			ProtectedIds = [],
		};
		var config = new FoldConfig
		{
			ModelContextLimit = 1_000_000,
			MinCompressRangeChars = 0,
			GrowthFloor = 50_000,
			GrowthCap = 50_000,
			MinGrowthFloor = 0,
			MinGrowthRatio = 0,
			MinContextLimitPct = 0.45,
		};
		var low = new FoldState();
		low.Nudge.LastPerMessageNudgeTokens = 10_000;
		Assert.False(FoldNudge.Decide(low, config, [], recommendation, 80_000).ShouldInject);

		var high = new FoldState();
		high.Nudge.LastPerMessageNudgeTokens = 10_000;
		var decision = FoldNudge.Decide(high, config, [], recommendation, 500_000);
		Assert.True(decision.ShouldInject);
		Assert.Equal(FoldTier.Tier1, decision.Tier);
	}

	[Fact]
	public void StatusDoesNotConsumeThePendingNudge()
	{
		var session = NewSession(
			User(new string('a', 800)),
			Assistant(new string('b', 800)),
			User(new string('c', 800)),
			Assistant(new string('d', 800)));
		var engine = Engine(session, SmallConfig(2_000) with
		{
			GrowthFloor = 200,
			GrowthCap = 200,
			MinGrowthFloor = 50,
			MinGrowthRatio = 0.1,
		});

		// 界面在请求前读状态，不能把这次 nudge 的节流时间戳写掉。
		_ = engine.Status();
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out var nudge);

		Assert.Contains("Compressible ranges", nudge, StringComparison.Ordinal);
	}

	[Fact]
	public void ToolSnapshotDoesNotConsumeThePendingNudge()
	{
		var session = NewSession(
			User(new string('a', 800)),
			Assistant(new string('b', 800)),
			User(new string('c', 800)),
			Assistant(new string('d', 800)));
		var engine = Engine(session, SmallConfig(2_000) with
		{
			GrowthFloor = 200,
			GrowthCap = 200,
			MinGrowthFloor = 50,
			MinGrowthRatio = 0.1,
		});

		// 模型按工具描述先看状态再压缩；这次读取不能把 nudge 的节流基线推到当前值。
		_ = engine.Snapshot();
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out var nudge);

		Assert.Contains("Compressible ranges", nudge, StringComparison.Ordinal);
	}

	[Fact]
	public void Tier2_DistillsBlocksAndRestoresOneTierUp()
	{
		var session = NewSession(
			User("alpha one"),
			Assistant("alpha two"),
			User("beta one"),
			Assistant("beta two"),
			User("gamma one"),
			Assistant("gamma two"));
		var engine = Engine(session);

		var first = engine.Snapshot();
		var b1 = FoldApply.Apply(first.Items, first.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Alpha\nsummary alpha"), first.RawTokens);
		engine.Commit(b1.State);
		var second = engine.Snapshot();
		var b2 = FoldApply.Apply(second.Items, second.State, engine.CurrentConfig,
			FoldParser.Parse("m00003–m00004 Beta\nsummary beta"), second.RawTokens);
		engine.Commit(b2.State);

		var third = engine.Snapshot();
		var merge = FoldApply.Apply(third.Items, third.State, engine.CurrentConfig,
			FoldParser.Parse("b1–b2 Distilled\nsummary of alpha and beta together"), third.RawTokens);
		Assert.Equal(1, merge.BlocksCreated);
		var tier2 = merge.State.Blocks.Single(block => block.Tier == FoldTier.Tier2);
		Assert.Equal(4, tier2.EffectiveMessageIds.Count);
		Assert.Equal(2, tier2.DirectBlockIds.Count);
		engine.Commit(merge.State);

		var compressed = engine.Snapshot();
		var viewText = string.Join("\n", compressed.View.Select(static item => item.Text));
		Assert.Contains("summary of alpha and beta together", viewText, StringComparison.Ordinal);
		Assert.DoesNotContain("alpha two", viewText, StringComparison.Ordinal);

		var restored = FoldActions.Decompress(compressed.State, compressed.Items, tier2.BlockId, full: false, inline: true, toFile: null, cwd: _root);
		Assert.True(restored.Ok, restored.Text);
		engine.Commit(restored.State!);

		var after = engine.Snapshot();
		Assert.False(after.State.BlockById(tier2.BlockId)!.Active);
		Assert.True(after.State.BlockById("b1")!.Active);
		var afterText = string.Join("\n", after.View.Select(static item => item.Text));
		Assert.Contains("summary alpha", afterText, StringComparison.Ordinal);
		Assert.Contains("summary beta", afterText, StringComparison.Ordinal);
	}

	[Fact]
	public void DecompressConsumedChildDeactivatesItsParent()
	{
		var session = NewSession(
			User("alpha one"),
			Assistant("alpha two"),
			User("beta one"),
			Assistant("beta two"),
			User("gamma one"),
			Assistant("gamma two"));
		var engine = Engine(session);
		var first = engine.Snapshot();
		engine.Commit(FoldApply.Apply(first.Items, first.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Alpha\nsummary alpha"), first.RawTokens).State);
		var second = engine.Snapshot();
		engine.Commit(FoldApply.Apply(second.Items, second.State, engine.CurrentConfig,
			FoldParser.Parse("m00003–m00004 Beta\nsummary beta"), second.RawTokens).State);
		var third = engine.Snapshot();
		engine.Commit(FoldApply.Apply(third.Items, third.State, engine.CurrentConfig,
			FoldParser.Parse("b1–b2 Distilled\nsummary of alpha and beta"), third.RawTokens).State);

		var compressed = engine.Snapshot();
		var outcome = FoldActions.Decompress(compressed.State, compressed.Items, "b1", full: false, inline: true, toFile: null, cwd: _root);
		Assert.True(outcome.Ok, outcome.Text);
		engine.Commit(outcome.State!);

		var after = engine.Snapshot();
		Assert.False(after.State.BlockById("b1")!.Active);
		Assert.False(after.State.BlockById("b3")!.Active);
		var text = string.Join("\n", after.View.Select(static item => item.Text));
		Assert.Contains("alpha two", text, StringComparison.Ordinal);
		// 同级的 beta 摘要继续留在视图里，没有被顺手解压成原文。
		Assert.True(after.State.BlockById("b2")!.Active);
		Assert.Contains("summary beta", text, StringComparison.Ordinal);
	}

	[Fact]
	public void NudgeDoesNotRepeatAfterASmallMessageAppend()
	{
		var session = NewSession(
			User(new string('a', 800)),
			Assistant(new string('b', 800)),
			User(new string('c', 800)),
			Assistant(new string('d', 800)));
		var config = SmallConfig(2_000) with
		{
			GrowthFloor = 100,
			GrowthCap = 100,
			MinGrowthFloor = 10,
			MinGrowthRatio = 0.1,
		};
		var engine = Engine(session, config);

		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out var first);
		Assert.Contains("Compressible ranges", first, StringComparison.Ordinal);

		// 普通追加只改修订号，折叠快照没变：nudge 的节流状态必须保留，否则每轮都会重发提示。
		session.AppendMessage(User("ok"));
		var (more, moreIds) = Projection(session);
		_ = engine.Transform(more, moreIds, out var second);
		Assert.Equal(string.Empty, second);
	}

	[Fact]
	public void Nudge_EmitsTerminalEscapeAfterThreeStuckTurns()
	{
		var state = new FoldState();
		var config = SmallConfig(1_000);
		var recommendation = new FoldRecommendation
		{
			Compressible = [],
			Protected = [],
			ZoneRefs = [],
			ProtectedIds = [],
		};

		Assert.False(FoldNudge.Decide(state, config, [], recommendation, 1_000).ShouldInject);
		Assert.False(FoldNudge.Decide(state, config, [], recommendation, 1_000).ShouldInject);
		var third = FoldNudge.Decide(state, config, [], recommendation, 1_000);
		Assert.True(third.Terminal);
		Assert.True(third.ShouldInject);
		Assert.Contains("CONTEXT FLOOR", FoldNudge.Render(third, state, config, [], [], 1_000), StringComparison.Ordinal);
		Assert.False(FoldNudge.Decide(state, config, [], recommendation, 1_000).ShouldInject);
	}

	[Fact]
	public void Nudge_PromotesTier2WhenSummariesAccumulate()
	{
		var session = NewSession(
			User(new string('a', 800)),
			Assistant(new string('b', 800)),
			User(new string('c', 800)),
			Assistant(new string('d', 800)),
			User(new string('e', 800)),
			Assistant(new string('f', 800)));
		var engine = Engine(session, SmallConfig(2_000) with
		{
			GrowthFloor = 1,
			GrowthCap = 1,
			MinGrowthFloor = 1,
			MinGrowthRatio = 0.01,
			Tier2Trigger = 2,
			Tier3Trigger = 4,
		});

		var first = engine.Snapshot();
		engine.Commit(FoldApply.Apply(first.Items, first.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Alpha\nsummary alpha"), first.RawTokens).State);
		var second = engine.Snapshot();
		engine.Commit(FoldApply.Apply(second.Items, second.State, engine.CurrentConfig,
			FoldParser.Parse("m00003–m00004 Beta\nsummary beta"), second.RawTokens).State);

		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out var nudge);

		Assert.Contains("TIER 2 DISTILLATION", nudge, StringComparison.Ordinal);
		Assert.Contains("Target tier-1 blocks to distill (2)", nudge, StringComparison.Ordinal);
		Assert.Contains("b1", nudge, StringComparison.Ordinal);
		Assert.Contains("b2", nudge, StringComparison.Ordinal);
	}

	[Fact]
	public void BlockSummaryTokensFollowTheCurrentSummary()
	{
		var block = new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Summary = "plain english summary",
		};
		var initial = block.SummaryTokens;

		block.Summary = new string('缓', 400);

		Assert.True(block.SummaryTokens > initial * 2);
		Assert.Equal(block.SummaryTokens, FoldReport.SummaryTokens(block));
	}

	[Fact]
	public void Nudge_UsesCjkAwareSummaryTokensForTier2()
	{
		var state = new FoldState();
		state.Blocks.Add(new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Summary = new string('缓', 400),
		});
		state.Blocks.Add(new FoldBlock
		{
			BlockId = "b2",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Summary = new string('存', 400),
		});
		var recommendation = new FoldRecommendation
		{
			Compressible = [],
			Protected = [],
			ZoneRefs = [],
			ProtectedIds = [],
		};
		var config = new FoldConfig
		{
			ModelContextLimit = 10_000,
			Tier2Trigger = 1_000,
			Tier3Trigger = 1_000,
			GrowthFloor = 200,
			GrowthCap = 200,
			MinGrowthFloor = 200,
			MinGrowthRatio = 0,
			GrowthRatio = 0,
			MinContextLimitPct = 0,
		};

		var decision = FoldNudge.Decide(state, config, [], recommendation, 1_000);

		Assert.Equal(FoldTier.Tier2, decision.Tier);
	}

	[Fact]
	public void Nudge_PrefersDistillationWhenT1Stalls()
	{
		var session = NewSession(
			User(new string('a', 800)),
			Assistant(new string('b', 800)),
			User(new string('c', 800)),
			Assistant(new string('d', 800)),
			User(new string('e', 800)),
			Assistant(new string('f', 800)));
		var engine = Engine(session, SmallConfig(2_000) with
		{
			GrowthFloor = 1,
			GrowthCap = 1,
			MinGrowthFloor = 1,
			MinGrowthRatio = 0.01,
			Tier2Trigger = 2,
			Tier3Trigger = 4,
		});

		var first = engine.Snapshot();
		engine.Commit(FoldApply.Apply(first.Items, first.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Alpha\nsummary alpha"), first.RawTokens).State);
		var second = engine.Snapshot();
		engine.Commit(FoldApply.Apply(second.Items, second.State, engine.CurrentConfig,
			FoldParser.Parse("m00003–m00004 Beta\nsummary beta"), second.RawTokens).State);
		var stalled = engine.Snapshot();
		stalled.State.Nudge.T1HarvestStall = true;
		engine.Commit(stalled.State);

		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out var nudge);

		Assert.Contains("TIER 2 DISTILLATION", nudge, StringComparison.Ordinal);
	}

	[Fact]
	public void StatusReportsBlocksForTheUi()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("current"));
		var engine = Engine(session);
		Assert.Null(engine.Status());

		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\nsummary one"), turn.RawTokens);
		engine.Commit(applied.State);

		var status = engine.Status();
		Assert.NotNull(status);
		Assert.Equal(1, status.ActiveBlocks);
		Assert.Equal(1, status.TotalBlocks);
		Assert.True(status.TokensCompressed > 0);
		// 提交后视图已经变小：状态必须按新状态重算，不能继续显示提交前的视图。
		Assert.Equal(turn.RawTokens, status.RawTokens);
		Assert.True(status.ViewTokens > 0);
		Assert.NotEqual(turn.ViewTokens, status.ViewTokens);
	}

	[Fact]
	public void StatusAfterReopenComputesRawAndViewTokens()
	{
		var directory = Path.Combine(_root, "reopen-status");
		var session = SessionManager.Create(_root, directory);
		session.AppendMessage(User("opening"));
		session.AppendMessage(Assistant("answer one"));
		session.AppendMessage(User("current"));

		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\nsummary one"), turn.RawTokens);
		engine.Commit(applied.State);

		// 重开后内存里没有上一轮 raw/view；Status 必须按磁盘快照重算，而不是报 0。
		Assert.Single(FoldStore.Load(session.GetBranch()).Blocks);
		var reopened = SessionManager.Open(session.SessionFile!, directory);
		Assert.Single(reopened.GetBranch().OfType<CustomEntry>(), entry => entry.CustomType == FoldStore.EntryType);
		Assert.Single(FoldStore.Load(reopened.GetBranch()).Blocks);
		var status = Engine(reopened).Status();

		Assert.NotNull(status);
		Assert.True(status.RawTokens > 0);
		Assert.True(status.ViewTokens > 0);
		Assert.Equal(1, status.ActiveBlocks);
	}

	[Fact]
	public void IncrementalRefsStayMonotonicAfterInMemoryTruncation()
	{
		var session = NewSession(
			User("first"),
			Assistant("second"),
			User("third"),
			Assistant("fourth"));
		var map = new FoldRefMap();
		FoldRefs.Extend(session.Entries, map);
		Assert.Equal("m00004", map.RefOf(session.Entries[3].Id));

		// 内存会话截断会直接删条目；增量发号不回收，替换消息拿到下一个号。
		session.TruncateForResend(session.Entries[2].Id);
		session.AppendMessage(User("replacement"));
		FoldRefs.Extend(session.Entries, map);

		Assert.Equal("m00001", map.RefOf(session.Entries[0].Id));
		Assert.Equal("m00005", map.RefOf(session.Entries[^1].Id));
	}

	[Fact]
	public void TransformAssignsRefsToAppendedMessagesOnly()
	{
		var session = NewSession(User("one"), Assistant("two"), User("three"), Assistant("four"));
		var engine = Engine(session);
		var (messages, ids) = Projection(session);
		_ = engine.Transform(messages, ids, out _);
		var before = engine.LastTurn!.Items.Select(static item => item.Ref).ToArray();
		Assert.Equal("m00001,m00002,m00003,m00004", string.Join(",", before));

		session.AppendMessage(User("five"));
		var (more, moreIds) = Projection(session);
		_ = engine.Transform(more, moreIds, out _);
		var after = engine.LastTurn!.Items.Select(static item => item.Ref).ToArray();
		Assert.Equal("m00001,m00002,m00003,m00004,m00005", string.Join(",", after));
	}

	[Fact]
	public void BranchSwitchDropsBlocksFromTheAbandonedBranch()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("branch point"),
			Assistant("answer two"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\nsummary one"), turn.RawTokens);
		engine.Commit(applied.State);

		// 折叠快照追加在分支末尾；切到更早的条目后它不在分支上，块随状态一起消失。
		session.Branch(session.Entries[2].Id);
		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out _);
		var text = string.Join("\n", rendered.Select(FoldText.VisibleText));

		Assert.DoesNotContain("summary one", text, StringComparison.Ordinal);
		Assert.Empty(engine.LastTurn!.State.Blocks);
	}

	[Fact]
	public void TruncatedBranchDoesNotReuseRefs()
	{
		// 持久化会话在截断处留墓碑；内存会话直接删条目，引用号本来就会前移。
		var session = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		session.AppendMessage(User("first"));
		session.AppendMessage(Assistant("second"));
		session.AppendMessage(User("third"));
		session.AppendMessage(Assistant("fourth"));
		session.TruncateForResend(session.Entries[2].Id);
		session.AppendMessage(User("replacement"));

		var refs = FoldRefs.Build(session.Entries);
		var newEntry = session.Entries[^1];
		Assert.Equal("m00001", refs.RefOf(session.Entries[0].Id));
		Assert.Equal("m00005", refs.RefOf(newEntry.Id));
	}

	[Fact]
	public void ApplyDetectsAStalledT1Harvest()
	{
		var session = NewSession(User("opening"), Assistant("answer one"), User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		turn.State.Nudge.LastT1FirePending = 1_000_000;

		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Fold\nsummary"), turn.RawTokens);

		Assert.True(applied.State.Nudge.T1HarvestStall);
		Assert.Equal(0, applied.State.Nudge.LastT1FirePending);
	}

	[Fact]
	public void Fold_AppendsImageRefsAndCarriesThemThroughDistillation()
	{
		var image = new ImageContent { Data = "aGk=" };
		var withImage = new UserMessage
		{
			Content = MessageContent.FromBlocks([new TextContent { Text = "look at this" }, image]),
			Timestamp = 1,
		};
		var session = NewSession(withImage, Assistant("answer"), User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Image\nsummary"), turn.RawTokens);
		engine.Commit(applied.State);

		var block = Assert.Single(applied.State.Blocks);
		Assert.Contains(FoldMediaRefs.Marker, block.Summary, StringComparison.Ordinal);
		Assert.Contains("[image: m00001]", block.Summary, StringComparison.Ordinal);

		var carried = FoldMediaRefs.Collect([], [block]);
		var distilled = FoldMediaRefs.Apply("condensed", carried);
		Assert.Contains("[image: m00001]", distilled, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_FindsFoldedContent()
	{
		var session = NewSession(
			User("opening"),
			Assistant("needle-xyz lives here"),
			User("mid"),
			Assistant("mid answer"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Needle\nsummary about needle-xyz"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = engine.Snapshot();
		var results = FoldActions.Search(snapshot.State, snapshot.Items, ["needle-xyz"], 5, order: null);
		Assert.Contains("b1", results, StringComparison.Ordinal);
		Assert.Contains("needle-xyz", results, StringComparison.Ordinal);
		// 命中行带归属块，模型可以直接 decompress b1。
		Assert.Contains("block b1", results, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_PrefersWholeWordsOverSubstrings()
	{
		var session = NewSession(
			User("theater"),
			Assistant("answer"),
			User("the"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00003 Noise\nnoise summary"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = engine.Snapshot();
		var results = FoldActions.Search(snapshot.State, snapshot.Items, ["the"], 5, order: null);

		var wholeWord = results.IndexOf("m00003", StringComparison.Ordinal);
		var substring = results.IndexOf("m00001", StringComparison.Ordinal);
		Assert.True(wholeWord >= 0, results);
		Assert.True(substring >= 0, results);
		Assert.True(wholeWord < substring, results);
	}

	[Fact]
	public void Compress_ClampsAnEndRefBeyondTheLastMessage()
	{
		var session = NewSession(User("opening"), Assistant("body text enough to fold"), User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();

		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m99999 Clamped\nsummary"), turn.RawTokens);

		Assert.Equal(1, applied.BlocksCreated);
		Assert.Equal("m00003", applied.Created[0].EndRef);
		Assert.Contains(applied.Warnings, warning => warning.Contains("clamped", StringComparison.Ordinal));
	}

	[Fact]
	public void Search_FindsCjkThroughBigrams()
	{
		var session = NewSession(
			User("opening"),
			Assistant("登录缓存与令牌"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 CJK\nsummary"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = engine.Snapshot();
		var results = FoldActions.Search(snapshot.State, snapshot.Items, ["缓存"], 5, order: null);

		Assert.Contains("m00002", results, StringComparison.Ordinal);
		Assert.Contains("登录缓存与令牌", results, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_FindsNearMissesThroughCharacterBigrams()
	{
		var session = NewSession(
			User("opening"),
			Assistant("compression pipeline uses tokens"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Fuzzy\nsummary"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = engine.Snapshot();
		var results = FoldActions.Search(snapshot.State, snapshot.Items, ["compresing"], 5, order: null);

		Assert.Contains("m00002", results, StringComparison.Ordinal);
		Assert.Contains("compression pipeline", results, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_ScansLargeBodiesWithoutBuildingAWholeTokenIndex()
	{
		var body = string.Concat(Enumerable.Repeat("filler text without the target. ", 5_000)) +
			"uniqueNeedle appears near the end";
		var session = NewSession(
			User("opening"),
			Assistant(body),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Large\nsummary"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = engine.Snapshot();
		var results = FoldActions.Search(snapshot.State, snapshot.Items, ["uniqueNeedle"], 5, order: null);

		Assert.Contains("m00002", results, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_FindsMorphologicalVariants()
	{
		var session = NewSession(
			User("opening"),
			Assistant("compression pipeline uses tokens"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Morphology\nsummary"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = engine.Snapshot();
		var results = FoldActions.Search(snapshot.State, snapshot.Items, ["compressing"], 5, order: null);

		Assert.Contains("m00002", results, StringComparison.Ordinal);
		Assert.Contains("compression pipeline", results, StringComparison.Ordinal);
	}

	[Fact]
	public void FormatRangesMergesAdjacentProtectedAndCompressibleSlices()
	{
		var compressible = new FoldRange("m00001", "m00002", 2, 200, 800, 50, 1, 0, 1);
		var protectedRange = new FoldProtectedRange("m00003", "m00004", 2, 300, ["bash"], 2, 3);

		var text = FoldNudge.FormatRanges([compressible], [protectedRange]);

		Assert.Contains("m00001–m00004  4 msgs", text, StringComparison.Ordinal);
		Assert.Contains("200 compressible | 300 protected: bash", text, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_ShowsTheMatchedMessageText()
	{
		var session = NewSession(
			User("opening"),
			Assistant("needle-xyz lives here"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 Unrelated\nunrelated summary"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = engine.Snapshot();
		var results = FoldActions.Search(snapshot.State, snapshot.Items, ["needle-xyz"], 5, order: null);

		Assert.Contains("m00002", results, StringComparison.Ordinal);
		Assert.Contains("needle-xyz lives here", results, StringComparison.Ordinal);
	}

	[Fact]
	public void Search_RanksUserIntentAboveToolNoise()
	{
		const string phrase = "alpha beta gamma delta epsilon zeta";
		var session = NewSession(
			User(phrase),
			Call("call-1", "bash", "running"),
			Result("call-1", "bash", phrase),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00003 Search\nfolded"), turn.RawTokens);
		engine.Commit(applied.State);

		var snapshot = engine.Snapshot();
		var results = FoldActions.Search(snapshot.State, snapshot.Items, ["alpha"], 10, order: null);

		var user = results.IndexOf("m00001", StringComparison.Ordinal);
		var tool = results.IndexOf("m00003", StringComparison.Ordinal);
		Assert.True(user >= 0 && tool >= 0, results);
		Assert.True(user < tool, results);
	}

	[Fact]
	public void Truncate_ClipsLargeToolResultsNearTheLimit()
	{
		var big = new string('z', 10_000);
		var session = NewSession(
			User("run"),
			Call("call-1", "bash", "running"),
			Result("call-1", "bash", big),
			Assistant("done"),
			User("current"));
		var engine = Engine(session, SmallConfig(1_000) with
		{
			TruncateThreshold = 0.5,
			PreserveRecentMessages = 1,
		});
		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out _);
		var text = string.Join("\n", rendered.Select(FoldText.VisibleText));

		Assert.Contains(FoldActions.TruncationMarker, text, StringComparison.Ordinal);
		Assert.DoesNotContain(new string('z', 5000), text, StringComparison.Ordinal);
	}

	[Fact]
	public void FoldedHistoryDoesNotTriggerNudgeOrTruncateOnTheView()
	{
		var old = new string('a', 1_000);
		var big = new string('z', 20_000);
		var session = NewSession(
			User(old), Assistant(old), User(old), Assistant(old),
			User(old), Assistant(old), User(old), Assistant(old),
			User("run"), Call("call-1", "bash", "running"), Result("call-1", "bash", big), Assistant("done"));
		var engine = Engine(session, SmallConfig(20_000) with
		{
			TruncateThreshold = 0.95,
			MinContextLimitPct = 0.45,
			PreserveRecentMessages = 1,
		});
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00008 Old\nsummary"), turn.ViewTokens);
		engine.Commit(applied.State);

		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out var nudge);
		var text = string.Join("\n", rendered.Select(FoldText.VisibleText));

		Assert.DoesNotContain(FoldActions.TruncationMarker, text, StringComparison.Ordinal);
		Assert.Equal(string.Empty, nudge);
	}

	[Fact]
	public void StatusAfterARequestReusesTheFreshSnapshot()
	{
		var session = NewSession(User("opening"), Assistant("answer one"), User("current"), Assistant("next"), User("latest"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\nsummary"), turn.ViewTokens);
		engine.Commit(applied.State);
		var messages = session.BuildProjectedMessages();
		_ = engine.Transform(messages, session.BuildProjectedMessageIds(), out _);

		// 请求路径已经算过这一轮的数值：界面接着读 Status 不该再摊一遍整份投影。
		var status = engine.Status();

		Assert.NotNull(status);
		Assert.Equal(0, engine.StatusRecomputes);
	}

	[Fact]
	public void StatusRefreshesWhenTheBranchRevisionChanges()
	{
		var session = NewSession(User("opening"), Assistant("answer one"), User("current"), Assistant("next"), User("latest"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\nsummary"), turn.ViewTokens);
		engine.Commit(applied.State);
		var before = engine.Status();
		Assert.NotNull(before);

		session.AppendMessage(User("later"));
		var after = engine.Status();
		Assert.NotNull(after);
		Assert.True(after.RawTokens > before.RawTokens);
	}

	[Fact]
	public void TruncateReplacesAllTextBlocksAndKeepsSurrogatesWhole()
	{
		var emoji = string.Concat(Enumerable.Repeat("😀", 3000));
		for (var pad = 0; pad < 6; pad++)
		{
			var result = new ToolResultMessage
			{
				ToolName = "bash",
				Content =
				[
					new TextContent { Text = new string('z', 10_000) + new string('!', pad) },
					new TextContent { Text = emoji },
				],
			};
			var item = FoldItems.Build([result], [null], new FoldRefMap())[0];
			var clipped = FoldActions.Truncate([item], SmallConfig(1_000) with
			{
				TruncateThreshold = 0.5,
				PreserveRecentMessages = 0,
			}, 900);

			var replaced = Assert.IsType<ToolResultMessage>(clipped[0].Message);
			Assert.Single(replaced.Content.OfType<TextContent>());
			var text = FoldText.VisibleText(replaced);
			Assert.Contains(FoldActions.TruncationMarker, text, StringComparison.Ordinal);
			Assert.True(text.Length < FoldText.VisibleText(result).Length);
			Assert.False(HasLoneSurrogate(text), $"pad={pad}");
		}
	}

	private static bool HasLoneSurrogate(string text)
	{
		for (var index = 0; index < text.Length; index++)
		{
			if (char.IsHighSurrogate(text[index]))
			{
				if (index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]))
				{
					return true;
				}

				index++;
				continue;
			}

			if (char.IsLowSurrogate(text[index]))
			{
				return true;
			}
		}

		return false;
	}

	[Fact]
	public void Status_ListsScopes()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			Call("call-status", "bash", "running"),
			Result("call-status", "bash", "command output"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\nsummary one"), turn.RawTokens);
		engine.Commit(applied.State);
		var snapshot = engine.Snapshot();

		string Report(string? scope, string? view) => FoldReport.Build(
			snapshot.State,
			engine.CurrentConfig,
			snapshot.View,
			snapshot.Items,
			snapshot.Recommendation,
			snapshot.RawTokens,
			scope,
			view,
			null,
			null,
			30);

		var overview = Report(null, null);
		Assert.Contains("CONTEXT —", overview, StringComparison.Ordinal);
		Assert.Contains("CONTEXT BREAKDOWN", overview, StringComparison.Ordinal);
		Assert.Contains("summaries", overview, StringComparison.Ordinal);
		Assert.Contains("Top tools:", overview, StringComparison.Ordinal);
		Assert.Contains("COMPRESSED BLOCKS", overview, StringComparison.Ordinal);

		var ranges = Report("uncompressed", null);
		Assert.Contains("UNCOMPRESSED —", ranges, StringComparison.Ordinal);
		Assert.Contains("Sorted by size", ranges, StringComparison.Ordinal);
		Assert.Contains("ALREADY-COMPRESSED SUMMARY NODES", ranges, StringComparison.Ordinal);

		Assert.Contains("m00003", Report("uncompressed", "messages"), StringComparison.Ordinal);
		Assert.Contains("b1", Report("compressed", null), StringComparison.Ordinal);
	}

	[Fact]
	public void Compress_GatesSummaryLength()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("current"));
		var engine = Engine(session, SmallConfig() with { MinSummaryChars = 100 });
		var turn = engine.Snapshot();
		var shortSummary = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\ntoo short"), turn.RawTokens);
		Assert.Equal(0, shortSummary.BlocksCreated);
		Assert.Contains(shortSummary.Errors, error => error.Contains("too short", StringComparison.Ordinal));

		var unknown = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m90000–m90001 Missing\n" + new string('s', 120)), turn.RawTokens);
		Assert.Equal(0, unknown.BlocksCreated);
		Assert.Contains(unknown.Errors, error => error.Contains("不存在", StringComparison.Ordinal));
	}

	[Fact]
	public void RefoldReusesTheExpandedBlockId()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("mid"),
			Assistant("mid answer"),
			User("current"));
		var engine = Engine(session);
		var first = engine.Snapshot();
		var applied = FoldApply.Apply(first.Items, first.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\nfirst summary of the opening"), first.RawTokens);
		engine.Commit(applied.State);

		var compressed = engine.Snapshot();
		var restored = FoldActions.Decompress(compressed.State, compressed.Items, "b1", full: true, inline: true, toFile: null, cwd: _root);
		engine.Commit(restored.State!);

		var visible = engine.Snapshot();
		var refolded = FoldApply.Apply(visible.Items, visible.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First again\nsecond summary of the opening exchange"), visible.RawTokens);

		Assert.Equal(1, refolded.BlocksCreated);
		Assert.Single(refolded.State.Blocks);
		Assert.Equal("b1", refolded.State.Blocks[0].BlockId);
		Assert.True(refolded.State.Blocks[0].Active);
		Assert.False(refolded.State.Blocks[0].Expanded);
		Assert.Contains("second summary", refolded.State.Blocks[0].Summary, StringComparison.Ordinal);

		engine.Commit(refolded.State);
		var reloaded = engine.Snapshot();
		Assert.Single(reloaded.State.Blocks);
		Assert.True(reloaded.State.Blocks[0].Active);
		Assert.Contains("second summary", reloaded.State.Blocks[0].Summary, StringComparison.Ordinal);
	}

	[Fact]
	public void FailedAndNoopReceiptsUseFoldablePrefixes()
	{
		var failed = new FoldCompressResult(new FoldState(), 0, 0, ["[m1..m2] cannot anchor"], [], false, [], []);
		Assert.StartsWith("[Compression FAILED", FoldApply.Receipt(failed), StringComparison.Ordinal);

		var noop = new FoldCompressResult(new FoldState(), 0, 0, [], ["already covered"], true, [], []);
		Assert.StartsWith("[Compression no-op", FoldApply.Receipt(noop), StringComparison.Ordinal);

		foreach (var receipt in new[] { FoldApply.Receipt(failed), FoldApply.Receipt(noop) })
		{
			var item = new FoldItem
			{
				Id = "x",
				Kind = FoldKind.ToolResult,
				ToolName = FoldItems.CompressToolName,
				Text = receipt,
			};
			Assert.True(FoldProtect.IsFailedCompressResult(item));
		}
	}

	[Fact]
	public void ContextEditHidingCoveredMessagesDeactivatesBlock()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 First\nsummary one"), turn.RawTokens);
		engine.Commit(applied.State);

		foreach (var entry in session.Entries.Take(2).ToArray())
		{
			session.AppendContextEdit(entry.Id, replacement: null);
		}

		var (messages, ids) = Projection(session);
		var rendered = engine.Transform(messages, ids, out _);
		var text = string.Join("\n", rendered.Select(FoldText.VisibleText));
		Assert.DoesNotContain("summary one", text, StringComparison.Ordinal);
		Assert.True(engine.LastTurn!.State.Blocks.Count == 1);
		Assert.False(engine.LastTurn.State.Blocks[0].Active);
	}

	[Fact]
	public async Task Tools_CompressThenStatusThenDecompress()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("question two"),
			Assistant("answer two"),
			User("current"));
		var engine = Engine(session, new FoldConfig
		{
			ModelContextLimit = 10_000,
			MinCompressRangeChars = 10,
			MinSummaryChars = 1,
			PreserveRecentMessages = 1,
			PreserveRecentTokens = 1,
		});
		var tools = ContextFoldTools.Create(() => engine, () => _root);
		var compress = tools.Single(tool => tool.Tool.Name == "compress").Tool;

		var result = await compress.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-9",
			ToolName = "compress",
			Arguments = new JsonObject { ["content"] = "m00001–m00002 First\nsummary of the first exchange" },
		});

		Assert.False(result.IsError);

		var status = tools.Single(tool => tool.Tool.Name == "acp_status").Tool;
		var report = await status.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-10",
			ToolName = "acp_status",
			Arguments = new JsonObject(),
		});
		var text = string.Join("\n", report.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.Contains("COMPRESSED BLOCKS", text, StringComparison.Ordinal);
		Assert.Contains("b1", text, StringComparison.Ordinal);

		var decompress = tools.Single(tool => tool.Tool.Name == "decompress").Tool;
		var restored = await decompress.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-11",
			ToolName = "decompress",
			Arguments = new JsonObject { ["blockId"] = "b1", ["full"] = true },
		});
		Assert.False(restored.IsError);
	}

	[Fact]
	public void BlockOps_RetireRestoreAndRewrite()
	{
		var state = new FoldState();
		state.Blocks.Add(new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Summary = "old summary",
			Active = true,
			CompressedTokens = 500,
		});

		var retired = FoldActions.Retire(state, "b1");
		Assert.True(retired.Ok);
		Assert.NotNull(retired.State);
		Assert.True(retired.State!.BlockById("b1")!.Retired);
		Assert.False(state.BlockById("b1")!.Retired);

		var repeated = FoldActions.Retire(retired.State, "b1");
		Assert.True(repeated.Ok);
		Assert.Null(repeated.State);

		var restored = FoldActions.Restore(retired.State, "b1");
		Assert.True(restored.Ok);
		Assert.False(restored.State!.BlockById("b1")!.Retired);

		var rewritten = FoldActions.Rewrite(restored.State, "b1", "new summary", 100);
		Assert.True(rewritten.Ok);
		var block = rewritten.State!.BlockById("b1")!;
		Assert.Equal("new summary", block.Summary);
		Assert.Equal("old summary", block.PreviousSummary);
		Assert.True(block.RewrittenAt > 0);
		Assert.Equal(500, block.CompressedTokens);

		var inactive = state.BlockById("b1")!;
		inactive.Active = false;
		var rejected = FoldActions.Retire(state, "b1");
		Assert.False(rejected.Ok);
		Assert.Contains("only active blocks can be operated on", rejected.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void BlockOps_AcceptShortBlockIdsAndRejectAnIdenticalRewrite()
	{
		var state = new FoldState();
		state.Blocks.Add(new FoldBlock
		{
			BlockId = "b001",
			RunId = "r1",
			Summary = "old summary",
			Active = true,
			CompressedTokens = 500,
		});

		Assert.Same(state.Blocks[0], state.BlockById("1"));
		Assert.Same(state.Blocks[0], state.BlockById("001"));
		Assert.Same(state.Blocks[0], state.BlockById("b1"));

		var rewritten = FoldActions.Rewrite(state, "1", "new summary", 100);
		Assert.True(rewritten.Ok);
		Assert.Equal("new summary", rewritten.State!.BlockById("b001")!.Summary);

		var identical = FoldActions.Rewrite(rewritten.State, "b1", "new summary", 100);
		Assert.False(identical.Ok);
		Assert.Contains("already has this summary", identical.Text, StringComparison.Ordinal);
		Assert.Null(identical.State);
	}

	[Fact]
	public void SnapshotPersistsBlockLifecycleFields()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("current"));
		var engine = Engine(session);
		var turn = engine.Snapshot();
		var applied = FoldApply.Apply(turn.Items, turn.State, engine.CurrentConfig,
			FoldParser.Parse("m00001–m00002 One\nsummary one"), turn.RawTokens);
		var block = Assert.Single(applied.State.Blocks);
		block.Retired = true;
		block.PreviousSummary = "earlier";
		block.RewrittenAt = 1234;
		engine.Commit(applied.State);

		var loaded = FoldStore.Load(session.GetBranch());
		var restored = Assert.Single(loaded.Blocks);
		Assert.True(restored.Retired);
		Assert.Equal("earlier", restored.PreviousSummary);
		Assert.Equal(1234, restored.RewrittenAt);
	}

	[Fact]
	public async Task Tools_BlockOpsOnlyWhenEnabledAndSurviveDecompress()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("current"));
		var engine = Engine(session, new FoldConfig
		{
			ModelContextLimit = 10_000,
			MinCompressRangeChars = 10,
			MinSummaryChars = 1,
			PreserveRecentMessages = 1,
			PreserveRecentTokens = 1,
		});
		var disabled = ContextFoldTools.Create(() => engine, () => _root);
		Assert.DoesNotContain(disabled, static tool => tool.Tool.Name == ContextFoldTools.RetireBlock);

		var tools = ContextFoldTools.Create(() => engine, () => _root, blockOps: true);
		var compress = tools.Single(tool => tool.Tool.Name == ContextFoldTools.Compress).Tool;
		var compressed = await compress.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-1",
			ToolName = ContextFoldTools.Compress,
			Arguments = new JsonObject { ["content"] = "m00001–m00002 First\nsummary of the first exchange" },
		});
		Assert.False(compressed.IsError);

		var retire = tools.Single(tool => tool.Tool.Name == ContextFoldTools.RetireBlock).Tool;
		var retired = await retire.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-2",
			ToolName = ContextFoldTools.RetireBlock,
			Arguments = new JsonObject { ["blockId"] = "b1" },
		});
		Assert.False(retired.IsError);

		var status = tools.Single(tool => tool.Tool.Name == ContextFoldTools.Status).Tool;
		var report = await status.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-3",
			ToolName = ContextFoldTools.Status,
			Arguments = new JsonObject(),
		});
		var text = string.Join("\n", report.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.Contains("0 resident, 1 retired", text, StringComparison.Ordinal);

		var restore = tools.Single(tool => tool.Tool.Name == ContextFoldTools.RestoreBlock).Tool;
		var resident = await restore.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-4",
			ToolName = ContextFoldTools.RestoreBlock,
			Arguments = new JsonObject { ["blockId"] = "b1" },
		});
		Assert.False(resident.IsError);

		var decompress = tools.Single(tool => tool.Tool.Name == ContextFoldTools.Decompress).Tool;
		var restored = await decompress.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-5",
			ToolName = ContextFoldTools.Decompress,
			Arguments = new JsonObject { ["blockId"] = "b1", ["full"] = true },
		});
		Assert.False(restored.IsError);

		var rejected = await restore.Execute(new AgentToolInvocation
		{
			ToolCallId = "call-6",
			ToolName = ContextFoldTools.RestoreBlock,
			Arguments = new JsonObject { ["blockId"] = "b1" },
		});
		Assert.True(rejected.IsError);
	}

	[Fact]
	public async Task Tools_RetireAndRestoreABatch()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("question two"),
			Assistant("answer two"),
			User("current"));
		var engine = Engine(session, new FoldConfig
		{
			ModelContextLimit = 10_000,
			MinCompressRangeChars = 10,
			MinSummaryChars = 1,
			PreserveRecentMessages = 1,
			PreserveRecentTokens = 1,
		});
		var tools = ContextFoldTools.Create(() => engine, () => _root, blockOps: true);
		var compress = tools.Single(tool => tool.Tool.Name == ContextFoldTools.Compress).Tool;
		var retire = tools.Single(tool => tool.Tool.Name == ContextFoldTools.RetireBlock).Tool;
		var restore = tools.Single(tool => tool.Tool.Name == ContextFoldTools.RestoreBlock).Tool;
		var status = tools.Single(tool => tool.Tool.Name == ContextFoldTools.Status).Tool;

		async Task<string> Run(AgentTool tool, string callId, JsonObject arguments)
		{
			var result = await tool.Execute(new AgentToolInvocation
			{
				ToolCallId = callId,
				ToolName = tool.Name,
				Arguments = arguments,
			});
			Assert.False(result.IsError);
			return string.Join("\n", result.Content.OfType<TextContent>().Select(static block => block.Text));
		}

		await Run(compress, "call-1", new JsonObject
		{
			["content"] = "m00001–m00002 First\nsummary one\nm00003–m00004 Second\nsummary two",
		});
		await Run(retire, "call-2", new JsonObject { ["ids"] = new JsonArray("b1", "b2") });
		Assert.Contains("0 resident, 2 retired", await Run(status, "call-3", new JsonObject()), StringComparison.Ordinal);
		await Run(restore, "call-4", new JsonObject { ["ids"] = new JsonArray("b1", "b2") });
		Assert.Contains("2 resident", await Run(status, "call-5", new JsonObject()), StringComparison.Ordinal);
	}

	[Fact]
	public async Task RefoldAfterDecompressClearsRetired()
	{
		var session = NewSession(
			User("opening"),
			Assistant("answer one"),
			User("current"));
		var engine = Engine(session, new FoldConfig
		{
			ModelContextLimit = 10_000,
			MinCompressRangeChars = 10,
			MinSummaryChars = 1,
			PreserveRecentMessages = 1,
			PreserveRecentTokens = 1,
		});
		var tools = ContextFoldTools.Create(() => engine, () => _root, blockOps: true);
		var compress = tools.Single(tool => tool.Tool.Name == ContextFoldTools.Compress).Tool;
		var retire = tools.Single(tool => tool.Tool.Name == ContextFoldTools.RetireBlock).Tool;
		var decompress = tools.Single(tool => tool.Tool.Name == ContextFoldTools.Decompress).Tool;

		async Task Run(AgentTool tool, string id, JsonObject arguments) =>
			Assert.False((await tool.Execute(new AgentToolInvocation
			{
				ToolCallId = id,
				ToolName = tool.Name,
				Arguments = arguments,
			})).IsError);

		var content = "m00001–m00002 First\nsummary of the first exchange";
		await Run(compress, "call-1", new JsonObject { ["content"] = content });
		await Run(retire, "call-2", new JsonObject { ["blockId"] = "b1" });
		await Run(decompress, "call-3", new JsonObject { ["blockId"] = "b1", ["full"] = true });
		Assert.False(engine.Snapshot().State.Blocks[0].Retired);
		await Run(compress, "call-4", new JsonObject { ["content"] = content });

		var block = Assert.Single(engine.Snapshot().State.Blocks);
		Assert.True(block.Active);
		Assert.False(block.Retired);
		Assert.Null(block.PreviousSummary);
	}
}
