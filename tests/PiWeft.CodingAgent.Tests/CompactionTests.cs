using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.Compaction;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public class CompactionTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-compact-" + Guid.NewGuid().ToString("N")[..8]);

	public CompactionTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private string SessionsDir => Path.Combine(_root, "sessions");

	private static SystemMessage SystemPromptMessage() => new()
	{
		Content = MessageContent.Empty,
		Sections = new Dictionary<string, string?> { ["preamble"] = "You are a coding assistant." },
		ToolsAdded = [new Tool { Name = "read", Description = "Read file contents", Parameters = new JsonObject { ["type"] = "object" } }],
		Timestamp = 0,
	};

	private static UserMessage User(string text, long timestamp = 1) =>
		new() { Content = MessageContent.FromText(text), Timestamp = timestamp };

	private static AssistantMessage Assistant(string text, long timestamp = 2, Usage? usage = null) => new()
	{
		Api = "test",
		Provider = "test",
		Model = "m",
		Content = [new TextContent { Text = text }],
		StopReason = StopReason.Stop,
		Usage = usage ?? new Usage(),
		Timestamp = timestamp,
	};


	[Fact]
	public void ShouldCompact_RespectsReserveTokensAndEnabledFlag()
	{
		var settings = new CompactionSettings { Enabled = true, ReserveTokens = 1000 };

		Assert.False(ContextTokens.ShouldCompact(89_000, 100_000, settings));
		Assert.True(ContextTokens.ShouldCompact(99_001, 100_000, settings));
		Assert.False(ContextTokens.ShouldCompact(99_001, 100_000, settings with { Enabled = false }));
	}

	[Fact]
	public void EstimateContextTokens_UsesLastAssistantUsageAsBase()
	{
		var messages = new List<Message>
		{
			new UserMessage { Content = MessageContent.FromText(new string('x', 4000)), Timestamp = 1 },
			Assistant("hi", usage: new Usage { Input = 10_000, Output = 50, TotalTokens = 10_050 }),
			new UserMessage { Content = MessageContent.FromText(new string('y', 400)), Timestamp = 3 },
		};

		var (tokens, index) = ContextTokens.EstimateContextTokens(messages);

		Assert.Equal(1, index);
		// 10_050 usage + ~100 tokens for the trailing 400 characters.
		Assert.InRange(tokens, 10_140, 10_160);
	}

	[Fact]
	public void EstimateContextTokens_WithoutUsage_EstimatesEverything()
	{
		var messages = new List<Message> { User(new string('x', 4000)), Assistant("answer") };
		var (tokens, index) = ContextTokens.EstimateContextTokens(messages);

		Assert.Null(index);
		Assert.True(tokens >= 1000);
	}

	[Fact]
	public void EstimateTokens_CountsSystemSectionsAndTools()
	{
		var system = SystemPromptMessage();
		var tokens = ContextTokens.EstimateTokens(system);

		Assert.True(tokens > 10);
		Assert.True(tokens < 100);
	}

	[Fact]
	public void EstimateTokens_CountsCjkAtOneTokenPerCharacter()
	{
		var message = new UserMessage { Content = MessageContent.FromText(new string('界', 100)) };

		Assert.Equal(100, ContextTokens.EstimateTokens(message));
	}

	[Fact]
	public void EstimateTokens_CountsCjkAndAsciiSeparately()
	{
		var text = new string('界', 100) + new string('x', 400);
		var message = new UserMessage { Content = MessageContent.FromText(text) };

		Assert.Equal(200, ContextTokens.EstimateTokens(message));
	}

	[Fact]
	public void EstimateTokens_CountsCjkInDeferredTextWithoutDecodingIt()
	{
		var text = new string('界', 10_000);
		var block = TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length);
		var message = new UserMessage { Content = MessageContent.FromBlocks([block]) };

		Assert.True(block.IsTextDeferred);
		Assert.Equal(10_000, ContextTokens.EstimateTokens(message));
	}

	[Fact]
	public void EstimateTokens_DoesNotFreezeStreamingText()
	{
		var buffer = new StringBuilder(new string('界', 100));
		var block = TextContent.FromStreaming(buffer);
		var message = new UserMessage { Content = MessageContent.FromBlocks([block]) };

		Assert.True(block.IsStreaming);
		Assert.Equal(25, ContextTokens.EstimateTokens(message));

		buffer.Append(new string('界', 100));
		Assert.Equal(200, block.Text.Length);
		Assert.Equal(50, ContextTokens.EstimateTokens(message));
	}

	[Fact]
	public void EstimateTokens_DoesNotFreezeStreamingThinking()
	{
		var buffer = new StringBuilder(new string('界', 100));
		var block = ThinkingContent.FromStreaming(buffer);
		var message = new UserMessage { Content = MessageContent.FromBlocks([block]) };

		Assert.True(block.IsStreaming);
		Assert.Equal(25, ContextTokens.EstimateTokens(message));

		buffer.Append(new string('界', 100));
		Assert.True(block.IsStreaming);
		Assert.Equal(50, ContextTokens.EstimateTokens(message));
		Assert.Equal(200, block.Thinking.Length);
	}

	[Fact]
	public void EstimateTokens_CountsBashExecutionOutput()
	{
		var message = CodingMessages.BashExecution(
			"ls",
			new string('o', 800),
			exitCode: 0,
			cancelled: false,
			truncated: false,
			fullOutputPath: null,
			excludeFromContext: false,
			timestamp: 1);

		Assert.True(ContextTokens.EstimateTokens(message) >= 200);
	}


	[Fact]
	public void Serialize_RendersRolesAndTruncatesToolResults()
	{
		var messages = new List<Message>
		{
			User("do the thing"),
			new AssistantMessage
			{
				Api = "test",
				Provider = "test",
				Model = "m",
				Content =
				[
					new TextContent { Text = "on it" },
					new ToolCall { Id = "c1", Name = "read", Arguments = new JsonObject { ["path"] = "a.txt" } },
				],
				Timestamp = 2,
			},
			new ToolResultMessage
			{
				ToolCallId = "c1",
				ToolName = "read",
				Content = [new TextContent { Text = new string('z', 3000) }],
				Timestamp = 3,
			},
		};

		var text = ConversationSerializer.Serialize(messages);

		Assert.Contains("[User]: do the thing", text);
		Assert.Contains("[Assistant]: on it", text);
		Assert.Contains("[Assistant tool calls]: read(path=\"a.txt\")", text);
		Assert.Contains("[Tool result]: zzz", text);
		Assert.Contains("more characters truncated", text);
	}

	[Fact]
	public void CollectFileOperations_TracksReadsAndWrites()
	{
		var messages = new List<Message>
		{
			new AssistantMessage
			{
				Api = "t",
				Provider = "t",
				Model = "m",
				Content =
				[
					new ToolCall { Id = "1", Name = "read", Arguments = new JsonObject { ["path"] = "read.txt" } },
					new ToolCall { Id = "2", Name = "write", Arguments = new JsonObject { ["path"] = "new.txt" } },
					new ToolCall { Id = "3", Name = "edit", Arguments = new JsonObject { ["path"] = "edit.txt" } },
					new ToolCall { Id = "4", Name = "grep", Arguments = new JsonObject { ["path"] = "src" } },
				],
				Timestamp = 1,
			},
		};

		var operations = ConversationSerializer.CollectFileOperations(messages);

		Assert.Contains("read.txt", operations.ReadFiles);
		Assert.Contains("new.txt", operations.ModifiedFiles);
		Assert.DoesNotContain("edit.txt", operations.ReadFiles);
		Assert.Contains("edit.txt", operations.ModifiedFiles);
		// 目录不是读过的文件。
		Assert.DoesNotContain("src", operations.ReadFiles);

		var formatted = ConversationSerializer.FormatFileOperations(operations.ReadFiles, operations.ModifiedFiles);
		Assert.StartsWith("\n\n", formatted);
		Assert.Contains("<read-files>\nread.txt\n</read-files>", formatted);
		Assert.Contains("<modified-files>\nedit.txt\nnew.txt\n</modified-files>", formatted);
		Assert.DoesNotContain("read-files>\nread.txt\nedit.txt", formatted);
	}


	[Fact]
	public void FindCutPoint_PrefersTheTurnStartWhenKeepingRecentTokens()
	{
		var session = SessionManager.InMemory("/tmp");
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("one", 1));
		session.AppendMessage(Assistant("a1", 2));
		session.AppendMessage(User("two", 3));
		session.AppendMessage(Assistant("a2", 4));

		var entries = session.BuildContextEntries();
		var plan = Compactor.FindCutPoint(entries, 1, entries.Count, keepRecentTokens: 1);

		Assert.NotNull(plan);
		// The budget is exhausted by the last assistant message, so the cut lands inside that turn.
		Assert.True(plan!.IsSplitTurn);
		Assert.True(plan.TurnStartIndex > 0);
		Assert.Equal("two", Assert.IsType<UserMessage>(
			SessionManager.MessagesForEntry(entries[plan.TurnStartIndex])[0]).Content.Text);
	}

	[Fact]
	public void FindCutPoint_WithoutCutPoints_KeepsFromTheStart()
	{
		var session = SessionManager.InMemory("/tmp");
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "read",
			Content = [new TextContent { Text = "x" }],
			Timestamp = 1,
		});

		var entries = session.BuildContextEntries();
		var plan = Compactor.FindCutPoint(entries, 1, entries.Count, keepRecentTokens: 1);

		Assert.NotNull(plan);
		Assert.Equal(1, plan!.FirstKeptEntryIndex);
		Assert.False(plan.IsSplitTurn);
	}

	[Fact]
	public void SummarizationFailure_DetectsBrokenResponses()
	{
		var aborted = Assistant("", 1) with { StopReason = StopReason.Aborted };
		Assert.Contains("aborted", Compactor.SummarizationFailure(aborted)!);

		var error = Assistant("", 1) with { StopReason = StopReason.Error, ErrorMessage = "boom" };
		Assert.Contains("boom", Compactor.SummarizationFailure(error)!);

		var truncated = Assistant("partial", 1) with { StopReason = StopReason.Length };
		Assert.Contains("token cap", Compactor.SummarizationFailure(truncated)!);

		var withTool = Assistant("", 1) with
		{
			Content = [new ToolCall { Id = "c", Name = "read", Arguments = new JsonObject() }],
		};
		Assert.Contains("call a tool", Compactor.SummarizationFailure(withTool)!);

		Assert.Null(Compactor.SummarizationFailure(Assistant("fine")));
	}


	[Fact]
	public async Task CompactAsync_AppendsACompactionEntryAndRewritesTheContext()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first question", 1));
		session.AppendMessage(Assistant("first answer", 2));
		session.AppendMessage(User("second question", 3));

		var script = new ScriptedStreamFn();
		script.EnqueueText("## Goal\nsummarized the first turn");

		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 });

		Assert.NotNull(result);
		Assert.Equal("## Goal\nsummarized the first turn", result!.Summary);

		var compaction = Assert.IsType<CompactionEntry>(session.Entries[^1]);
		Assert.Equal(result.Summary, compaction.Summary);
		Assert.Contains(compaction.FirstKeptEntryId, session.Entries.Select(static e => e.Id));
		Assert.True(compaction.TokensBefore > 0);
		Assert.NotNull(compaction.SystemMessage);
		Assert.Equal("You are a coding assistant.", compaction.SystemMessage!.Sections!["preamble"]);

		// The summary enters the model context as a prefixed user message.
		var context = session.BuildSessionContext();
		Assert.Contains(
			context.Messages,
			static m => m is UserMessage user &&
				user.Content.Text is not null &&
				user.Content.Text.Contains("compacted into the following summary", StringComparison.Ordinal));

		// One summarization request was made, carrying the serialized conversation.
		var request = Assert.Single(script.Requests);
		Assert.Contains(
			request,
			static m => m is UserMessage user &&
				user.Content.Text is not null &&
				user.Content.Text.Contains("<conversation>", StringComparison.Ordinal));
	}

	[Fact]
	public async Task CompactAsync_SplitTurnSummarizesHistoryAndTurnPrefixSeparately()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first question", 1));
		session.AppendMessage(Assistant("first answer", 2));
		session.AppendMessage(User("second question", 3));
		session.AppendMessage(Assistant("second answer", 4));

		var script = new ScriptedStreamFn();
		script.EnqueueText("history summary");
		script.EnqueueText("turn prefix summary");

		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 });

		Assert.NotNull(result);
		Assert.Contains("history summary", result!.Summary);
		Assert.Contains("**Turn Context (split turn):**", result.Summary);
		Assert.Contains("turn prefix summary", result.Summary);
		Assert.Equal(2, script.Requests.Count);
	}

	[Fact]
	public async Task CompactAsync_NothingToCompact_ReturnsNull()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("only question", 1));

		var script = new ScriptedStreamFn();
		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 100_000 });

		Assert.Null(result);
		Assert.Empty(script.Requests);
	}

	[Fact]
	public async Task CompactAsync_UsesTheUpdatePromptWhenAPreviousSummaryExists()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("turn one", 1));
		session.AppendMessage(Assistant("answer one", 2));
		session.AppendCompaction("summary of turn one", session.Entries[1].Id, 500);
		session.AppendMessage(User("turn two", 3));

		var script = new ScriptedStreamFn();
		script.EnqueueText("updated summary");

		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 });

		Assert.NotNull(result);
		var prompt = Assert.IsType<UserMessage>(script.Requests[0][1]).Content.Text!;
		Assert.Contains("<previous-summary>\nsummary of turn one\n</previous-summary>", prompt);
		Assert.Contains("Update the existing structured summary", prompt);
	}

	[Fact]
	public void PrefillCapacityErrorsAreOverflowButPlainRateLimitsAreNot()
	{
		Assert.True(ContextOverflow.IsOverflowText(
			"OpenAI-compatible request failed (429): {\"error\":{\"message\":\"Upstream request failed: [prefill_cap_refused] the cell is at capacity; retry shortly (after 5 s)\"}}"));
		Assert.True(ContextOverflow.IsOverflowText("413 Payload Too Large"));
		Assert.False(ContextOverflow.IsOverflowText("429 Too Many Requests: rate limit exceeded"));
		Assert.False(ContextOverflow.IsOverflowText("The upstream pool is cooling and resumes in 74445s"));
	}

	[Fact]
	public void OpenCodeGoBodyLimitIsOverflowAndBedrockThrottlingIsNot()
	{
		// pi 1.8：48 MiB 请求体走 HTTP 400，不带 413，也不该按瞬态的 "Upstream request failed" 重试。
		Assert.True(ContextOverflow.IsOverflowText(
			"400: {\"error\":{\"message\":\"Upstream request failed: [invalid_request_error] decoded body exceeds 50331648 bytes (request_id: req_1)\"}}"));

		// Bedrock 的令牌限流带 "Too many tokens"，不能当成上下文溢出。
		Assert.False(ContextOverflow.IsOverflowText("Throttling error: Too many tokens, please wait before trying again."));
	}

	[Fact]
	public async Task GenerateSummarySplitsWhenTheGatewayRejectsPrefill()
	{
		var model = ScriptedSessions.Model();
		var messages = Enumerable.Range(0, 20)
			.Select(i => (Message)User(new string((char)('a' + i % 26), 8_000), i + 1))
			.ToArray();
		var calls = 0;

		AssistantMessageEventStream Invoke(Model current, IReadOnlyList<Message> request, StreamOptions options)
		{
			calls++;
			var prompt = string.Concat(request.OfType<UserMessage>().Select(static message => message.Content.Text));
			if (prompt.Length > 60_000)
			{
				return ScriptedSessions.Error(
					current,
					"OpenAI-compatible request failed (429): {\"error\":{\"message\":\"Upstream request failed: [prefill_cap_refused] the cell is at capacity; retry shortly\"}}");
			}

			return ScriptedSessions.Text(current, $"summary-{calls}");
		}

		var (text, usage) = await Compactor.GenerateSummaryAsync(
			model,
			Invoke,
			new StreamOptions(),
			new CompactionSettings(),
			messages,
			customInstructions: null,
			previousSummary: null,
			CancellationToken.None);

		Assert.StartsWith("summary-", text);
		Assert.True(calls > 1, $"expected recursive chunking, got {calls} call(s)");
		Assert.True(usage.Output > 5);
	}

	[Fact]
	public async Task PrefillFailureCompactsTheSessionAndThePromptSucceeds()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first question", 1));
		session.AppendMessage(Assistant("first answer", 2));
		session.AppendMessage(User("second question", 3));
		session.AppendMessage(Assistant("second answer", 4));

		var stream = new PrefillRecoveryStreamFn();
		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = stream.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { Enabled = true, ReserveTokens = 1, KeepRecentTokens = 1 },
				Retry = new RetryPolicy(Enabled: false),
			},
		});

		await coding.PromptAsync("new question");

		Assert.True(stream.PromptCalls >= 2, $"prompt calls={stream.PromptCalls}");
		Assert.True(stream.SummaryCalls >= 1, $"summary calls={stream.SummaryCalls}");
		Assert.Contains(session.Entries, static entry => entry is CompactionEntry);
		Assert.True(coding.ContextTokens().Tokens < 10_000, $"context={coding.ContextTokens().Tokens}");
		var lastAssistant = coding.Messages.OfType<AssistantMessage>().Last();
		Assert.Equal("recovered answer", string.Concat(lastAssistant.Content.OfType<TextContent>().Select(static block => block.Text)));
	}

	[Fact]
	public async Task SessionAutoCompactsBeforePrompting()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first", 1));
		session.AppendMessage(Assistant("answer", 2));
		session.AppendMessage(User("second", 3));

		var script = new ScriptedStreamFn();
		script.EnqueueText("summary text");
		script.EnqueueText("final answer");

		var settings = new CodingAgentSettings
		{
			// Tiny window so any context is over the threshold.
			Compaction = new CompactionSettings { Enabled = true, ReserveTokens = 1, KeepRecentTokens = 1 },
		};

		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model() with { ContextWindow = 10 },
			StreamFn = script.Invoke,
			Session = session,
			Settings = settings,
		});

		Assert.True(coding.ShouldCompact());
		await coding.PromptAsync("next question");

		Assert.Contains(session.Entries, static entry => entry is CompactionEntry);
		Assert.Equal(2, script.Requests.Count);
	}

	[Fact]
	public async Task ManualCompactionIsExposedOnTheSession()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first", 1));
		session.AppendMessage(Assistant("answer", 2));
		session.AppendMessage(User("second", 3));

		var script = new ScriptedStreamFn();
		script.EnqueueText("manual summary");

		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = script.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 },
			},
		});

		var result = await coding.CompactAsync("focus on the migration");

		Assert.NotNull(result);
		var prompt = Assert.IsType<UserMessage>(script.Requests[0][1]).Content.Text!;
		Assert.Contains("Additional focus: focus on the migration", prompt);
	}

	[Fact]
	public async Task CompactAsync_SummarizesTheProjectedContextWithoutHiddenAttempts()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first question", 1));

		// 一次失败尝试随后被 context_edit 隐藏：它不能重新进入摘要请求。
		var failed = session.AppendMessage(Assistant("FAILED_ATTEMPT_TEXT", 2));
		session.AppendContextEdit(failed, replacement: null);

		session.AppendMessage(User("second question", 3));
		var replaced = session.AppendMessage(Assistant("OLD_ATTEMPT_TEXT", 4));
		session.AppendContextEdit(replaced, MessageContent.FromText("NEW_ATTEMPT_TEXT"));
		session.AppendMessage(User("third question", 5));
		session.AppendMessage(Assistant("third answer", 6));

		var script = new ScriptedStreamFn();
		script.EnqueueText("## Goal\nsummary");
		script.EnqueueText("## Goal\nturn prefix");
		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 });

		Assert.NotNull(result);
		var prompt = string.Join(
			"\n",
			script.Requests.SelectMany(static request => request.OfType<UserMessage>())
				.Select(static user => user.Content.Text ?? string.Empty));
		Assert.DoesNotContain("FAILED_ATTEMPT_TEXT", prompt);
		Assert.Contains("NEW_ATTEMPT_TEXT", prompt);
		Assert.DoesNotContain("OLD_ATTEMPT_TEXT", prompt);
	}

	[Fact]
	public async Task BranchSummarySkipsToolResultsAndSummarizesTheProjectedContext()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		var root = session.AppendMessage(User("root question", 1));

		// 被放弃的路径：隐藏的失败尝试、工具结果、被替换的助手回复。
		var failed = session.AppendMessage(Assistant("FAILED_ATTEMPT_TEXT", 2));
		session.AppendContextEdit(failed, replacement: null);
		session.AppendMessage(new ToolResultMessage
		{
			ToolName = "bash",
			ToolCallId = "call_1",
			Content = [new TextContent { Text = "TOOL_OUTPUT_BODY" }],
		});
		var replaced = session.AppendMessage(Assistant("OLD_ATTEMPT_TEXT", 3));
		session.AppendContextEdit(replaced, MessageContent.FromText("NEW_ATTEMPT_TEXT"));

		// 嵌套分支摘要的文件清单要带进这次摘要（即使它本身被预算挤掉）。
		session.AppendBranchSummary("root", "nested branch", details: new JsonObject
		{
			["readFiles"] = new JsonArray("nested-read.txt"),
			["modifiedFiles"] = new JsonArray("nested-edit.txt"),
		});

		var script = new ScriptedStreamFn();
		script.EnqueueText("branch summary");
		var result = await BranchSummarizer.NavigateWithSummaryAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings(),
			new BranchSummarySettings(),
			root);

		Assert.NotNull(result);
		var prompt = Assert.IsType<UserMessage>(Assert.Single(script.Requests)[1]).Content.Text!;
		Assert.DoesNotContain("FAILED_ATTEMPT_TEXT", prompt);
		Assert.DoesNotContain("TOOL_OUTPUT_BODY", prompt);
		Assert.Contains("NEW_ATTEMPT_TEXT", prompt);
		Assert.DoesNotContain("OLD_ATTEMPT_TEXT", prompt);

		var appended = Assert.IsType<BranchSummaryEntry>(session.Entries[^1]);
		var details = Assert.IsType<JsonObject>(appended.Details);
		Assert.Contains("nested-read.txt",
			Assert.IsType<JsonArray>(details["readFiles"]).Select(static node => node!.GetValue<string>()));
		Assert.Contains("nested-edit.txt",
			Assert.IsType<JsonArray>(details["modifiedFiles"]).Select(static node => node!.GetValue<string>()));
	}

	[Fact]
	public async Task NavigateWithSummaryMovesTheBranchWhenSummaryIsSkipped()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		var root = session.AppendMessage(User("root", 1));
		session.AppendMessage(Assistant("answer", 2));
		session.AppendMessage(User("leaf", 3));

		var script = new ScriptedStreamFn();
		var result = await BranchSummarizer.NavigateWithSummaryAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings(),
			new BranchSummarySettings { SkipPrompt = true },
			root);

		// pi 1.8：选中用户消息时它离开上下文，正文交回编辑器，叶子回到它的父级。
		Assert.NotNull(result);
		Assert.Equal("root", result!.EditorText);
		Assert.Empty(script.Requests);
		Assert.Null(session.LeafId);
	}

	[Fact]
	public async Task NavigateWithSummaryMovesTheBranchWhenOnlyToolResultsAreAbandoned()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(User("root", 1));
		var reply = session.AppendMessage(Assistant("answer", 2));
		session.AppendMessage(new ToolResultMessage
		{
			ToolName = "read",
			ToolCallId = "call",
			Content = [new TextContent { Text = "tool output" }],
			Timestamp = 3,
		});

		var script = new ScriptedStreamFn();
		var result = await BranchSummarizer.NavigateWithSummaryAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings(),
			new BranchSummarySettings(),
			reply);

		// 被放弃的只有工具结果：没有可摘要内容，不发请求，叶子直接回到那条助手回复。
		Assert.Null(result);
		Assert.Empty(script.Requests);
		Assert.Equal(reply, session.LeafId);
	}

	[Fact]
	public async Task NavigatingToAUserMessageSummarizesTheSelectedPrompt()
	{
		// hello / reply / migrate the parser… / Done.：选中第二条提示时，它自己也要进摘要，
		// 否则摘要里永远没有「被放弃的分支被要求做什么」。
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(User("hello", 1));
		var reply = session.AppendMessage(Assistant("hi", 2));
		var selected = session.AppendMessage(User("migrate the parser", 3));
		session.AppendMessage(Assistant("Done.", 4));

		var script = new ScriptedStreamFn();
		script.EnqueueText("branch summary");
		var result = await BranchSummarizer.NavigateWithSummaryAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings(),
			new BranchSummarySettings(),
			selected);

		Assert.NotNull(result);
		Assert.Equal("migrate the parser", result!.EditorText);
		var prompt = Assert.IsType<UserMessage>(Assert.Single(script.Requests)[1]).Content.Text!;
		Assert.Contains("migrate the parser", prompt);
		Assert.Contains("Done.", prompt);
		// 叶子先落到选中消息的父级（那条助手回复），摘要条目追加后成为新的叶子。
		Assert.IsType<BranchSummaryEntry>(session.GetEntry(session.LeafId!));
		Assert.Equal(reply, Assert.IsType<BranchSummaryEntry>(session.GetEntry(session.LeafId!)).ParentId);
	}

	[Fact]
	public async Task SummarizationRequestsUseTheSessionThinkingLevel()
	{
		// 推理模型：会话思考级别要传给摘要请求（固定 off 会让支持推理的模型只拿 effort=none，
		// 部分模型会以 400 拒绝整次压缩/分支摘要）。
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first question", 1));
		session.AppendMessage(Assistant("first answer", 2));
		session.AppendMessage(User("second question", 3));

		var script = new ScriptedStreamFn();
		script.EnqueueText("summary");
		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 },
			thinkingLevel: ThinkingLevels.High);

		Assert.NotNull(result);
		Assert.Equal(ThinkingLevels.High, script.LastOptions!.ThinkingLevel);
		// 摘要是一次性请求：不写缓存前缀。
		Assert.Equal(CacheRetentions.None, script.LastOptions.CacheRetention);

		var branchSession = SessionManager.Create(_root, SessionsDir);
		var root = branchSession.AppendMessage(User("root", 1));
		branchSession.AppendMessage(Assistant("answer", 2));
		var branchScript = new ScriptedStreamFn();
		branchScript.EnqueueText("branch summary");
		var branch = await BranchSummarizer.NavigateWithSummaryAsync(
			branchSession,
			ScriptedSessions.Model(),
			branchScript.Invoke,
			new StreamOptions(),
			new CompactionSettings(),
			new BranchSummarySettings(),
			root,
			thinkingLevel: ThinkingLevels.High);

		Assert.NotNull(branch);
		Assert.Equal(ThinkingLevels.High, branchScript.LastOptions!.ThinkingLevel);
	}


	[Fact]
	public void OverflowDetection_CoversSilentAndLengthStops()
	{
		var silent = Assistant("ok") with
		{
			StopReason = StopReason.Stop,
			Usage = new Usage { Input = 1200, TotalTokens = 1200 },
		};
		Assert.True(ContextOverflow.IsOverflow(silent, 1000));
		Assert.False(ContextOverflow.IsOverflow(silent with { Usage = new Usage { Input = 100 } }, 1000));

		var truncated = Assistant("") with
		{
			StopReason = StopReason.Length,
			Usage = new Usage { Input = 990, Output = 0 },
		};
		Assert.True(ContextOverflow.IsOverflow(truncated, 1000));
		Assert.False(ContextOverflow.IsOverflow(
			truncated with { Usage = new Usage { Input = 100, Output = 10 } },
			1000));

		Assert.True(ContextOverflow.IsRecoverableLength(truncated with { Usage = new Usage { Output = 100 } }, 4096));
		Assert.False(ContextOverflow.IsRecoverableLength(truncated with { Usage = new Usage { Output = 4096 } }, 4096));

		Assert.True(ContextOverflow.IsOverflowText("context window exceeded"));
		Assert.True(ContextOverflow.IsOverflowText("model_context_window_exceeded"));
		Assert.False(ContextOverflow.IsOverflowText("429 rate limit exceeded"));
	}

	[Fact]
	public async Task CompactAsync_AppendsFileListsAndAccumulatesPreviousDetails()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("one", 1));
		session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content =
			[
				new ToolCall { Id = "r", Name = "read", Arguments = new JsonObject { ["path"] = "a.txt" } },
				new ToolCall { Id = "e", Name = "edit", Arguments = new JsonObject { ["path"] = "b.txt" } },
			],
			StopReason = StopReason.ToolUse,
			Usage = new Usage(),
			Timestamp = 2,
		});
		session.AppendMessage(Assistant("done one", 3));
		session.AppendMessage(User("two", 4));
		session.AppendMessage(Assistant("done two", 5));

		var settings = new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 };
		var script = new ScriptedStreamFn();
		script.EnqueueText("history summary");
		script.EnqueueText("turn prefix");
		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			settings);

		Assert.NotNull(result);
		Assert.Contains("<read-files>\na.txt\n</read-files>", result!.Summary);
		Assert.Contains("<modified-files>\nb.txt\n</modified-files>", result.Summary);
		var details = Assert.IsType<JsonObject>(result.Details);
		Assert.Equal(["a.txt"], details["readFiles"]!.AsArray().Select(static node => node!.GetValue<string>()));
		Assert.Equal(["b.txt"], details["modifiedFiles"]!.AsArray().Select(static node => node!.GetValue<string>()));

		// 第二次压缩：上一次的文件清单仍要留在 details 里。
		session.AppendMessage(User("three", 6));
		session.AppendMessage(Assistant("done three", 7));
		session.AppendMessage(User("four", 8));
		session.AppendMessage(Assistant("done four", 9));
		var second = new ScriptedStreamFn();
		second.EnqueueText("history two");
		second.EnqueueText("turn prefix two");
		var again = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			second.Invoke,
			new StreamOptions(),
			settings);

		Assert.NotNull(again);
		var secondDetails = Assert.IsType<JsonObject>(again!.Details);
		Assert.Equal(["a.txt"], secondDetails["readFiles"]!.AsArray().Select(static node => node!.GetValue<string>()));
		Assert.Equal(["b.txt"], secondDetails["modifiedFiles"]!.AsArray().Select(static node => node!.GetValue<string>()));
		Assert.Contains("<modified-files>\nb.txt\n</modified-files>", again.Summary);
	}

	[Fact]
	public async Task CompactAsync_SplitTurnWithoutHistoryReusesPreviousSummary()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("old", 1));
		session.AppendMessage(Assistant("old answer", 2));
		session.AppendCompaction("previous summary", session.Entries[1].Id, 100);

		var script = new ScriptedStreamFn();
		script.EnqueueText("turn prefix only");
		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 });

		Assert.NotNull(result);
		Assert.Single(script.Requests);
		Assert.StartsWith("previous summary\n\n---\n\n**Turn Context (split turn):**", result!.Summary);
		Assert.Contains("turn prefix only", result.Summary);
	}

	[Fact]
	public async Task CompactAsync_MergesSystemMessagesInTheCheckpoint()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(new SystemMessage
		{
			Content = MessageContent.Empty,
			Sections = new Dictionary<string, string?> { ["preamble"] = "base" },
			ToolsAdded = [new Tool { Name = "read", Description = "", Parameters = new JsonObject { ["type"] = "object" } }],
			Timestamp = 0,
		});
		session.AppendMessage(new SystemMessage
		{
			Content = MessageContent.Empty,
			Sections = new Dictionary<string, string?> { ["extra"] = "more" },
			ToolsAdded = [new Tool { Name = "write", Description = "", Parameters = new JsonObject { ["type"] = "object" } }],
			ToolsRemoved = [new ToolReference { Name = "read" }],
			Timestamp = 0,
		});
		session.AppendMessage(User("one", 1));
		session.AppendMessage(Assistant("a1", 2));
		session.AppendMessage(User("two", 3));

		var script = new ScriptedStreamFn();
		script.EnqueueText("summary");
		var result = await Compactor.CompactAsync(
			session,
			ScriptedSessions.Model(),
			script.Invoke,
			new StreamOptions(),
			new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 });

		Assert.NotNull(result);
		var checkpoint = Assert.IsType<CompactionEntry>(session.Entries[^1]).SystemMessage;
		Assert.NotNull(checkpoint);
		Assert.Equal("base", checkpoint!.Sections!["preamble"]);
		Assert.Equal("more", checkpoint.Sections["extra"]);
		Assert.Equal(["write"], checkpoint.ToolsAdded!.Select(static tool => tool.Name));
	}

	[Fact]
	public async Task AutoCompactionFailureDoesNotBlockThePrompt()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first", 1));
		session.AppendMessage(Assistant("answer", 2));

		var script = new ScriptedStreamFn();
		script.EnqueueError("invalid api key");
		script.EnqueueText("answer without compaction");

		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model() with { ContextWindow = 10 },
			StreamFn = script.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { Enabled = true, ReserveTokens = 1, KeepRecentTokens = 1 },
				Retry = new RetryPolicy(Enabled: false),
			},
		});

		await coding.PromptAsync("next question");

		Assert.DoesNotContain(session.Entries, static entry => entry is CompactionEntry);
		var last = coding.Messages.OfType<AssistantMessage>().Last();
		Assert.Equal("answer without compaction", string.Concat(last.Content.OfType<TextContent>().Select(static block => block.Text)));
	}

	[Fact]
	public async Task RecoverableLengthStopCompactsAndRetries()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("earlier", 1));
		session.AppendMessage(Assistant("earlier answer", 2));

		var script = new ScriptedStreamFn();
		script.Enqueue(model => ScriptedSessions.Truncated(model, "partial answer", outputTokens: 10));
		script.EnqueueText("summary");
		script.EnqueueText("recovered answer");

		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = script.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { Enabled = true, ReserveTokens = 16384, KeepRecentTokens = 1 },
				Retry = new RetryPolicy(Enabled: false),
			},
		});

		await coding.PromptAsync("go");

		Assert.Contains(session.Entries, static entry => entry is CompactionEntry);
		var last = coding.Messages.OfType<AssistantMessage>().Last();
		Assert.Equal("recovered answer", string.Concat(last.Content.OfType<TextContent>().Select(static block => block.Text)));
		Assert.Equal(3, script.Requests.Count);
	}

	[Fact]
	public async Task RecoverableLengthWithoutCompactableHistoryStillRetries()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());

		var script = new ScriptedStreamFn();
		script.Enqueue(model => ScriptedSessions.Truncated(model, "partial answer", outputTokens: 10));
		script.EnqueueText("recovered answer");

		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = script.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				// 默认 keepRecent 远大于这段上下文：压缩找不到切点，但截断仍应重试一次。
				Compaction = new CompactionSettings { Enabled = true, ReserveTokens = 16384, KeepRecentTokens = 20000 },
				Retry = new RetryPolicy(Enabled: false),
			},
		});

		await coding.PromptAsync("go");

		Assert.DoesNotContain(session.Entries, static entry => entry is CompactionEntry);
		Assert.Contains(session.Entries, static entry => entry is ContextEditEntry);
		var last = coding.Messages.OfType<AssistantMessage>().Last();
		Assert.Equal("recovered answer", string.Concat(last.Content.OfType<TextContent>().Select(static block => block.Text)));
		Assert.Equal(2, script.Requests.Count);
	}

	[Fact]
	public async Task RecoverableLengthRetriesEvenWhenSummarizationFails()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("earlier", 1));
		session.AppendMessage(Assistant("earlier answer", 2));

		var script = new ScriptedStreamFn();
		script.Enqueue(model => ScriptedSessions.Truncated(model, "partial answer", outputTokens: 10));
		script.EnqueueError("invalid api key");
		script.EnqueueText("recovered answer");

		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = script.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { Enabled = true, ReserveTokens = 16384, KeepRecentTokens = 1 },
				Retry = new RetryPolicy(Enabled: false),
			},
		});

		await coding.PromptAsync("go");

		Assert.DoesNotContain(session.Entries, static entry => entry is CompactionEntry);
		var last = coding.Messages.OfType<AssistantMessage>().Last();
		Assert.Equal("recovered answer", string.Concat(last.Content.OfType<TextContent>().Select(static block => block.Text)));
		Assert.Equal(3, script.Requests.Count);
	}

	[Fact]
	public async Task RetryableErrorFromAnotherModelStillRetries()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());

		var script = new ScriptedStreamFn();
		script.Enqueue(_ => ScriptedSessions.Error(ScriptedSessions.Model("other-model"), "rate limit exceeded"));
		script.EnqueueText("recovered answer");

		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = script.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { Enabled = true, ReserveTokens = 16384, KeepRecentTokens = 20000 },
				Retry = new RetryPolicy(Enabled: true, MaxRetries: 1, BaseDelayMs: 0),
			},
		});

		var events = new List<AgentEvent>();
		using var subscription = coding.Subscribe(@event =>
		{
			events.Add(@event);
			return ValueTask.CompletedTask;
		});

		await coding.PromptAsync("go");

		Assert.Contains(events, static @event => @event is AgentEndEvent { WillRetry: true });
		Assert.Equal(2, script.Requests.Count);
		var last = coding.Messages.OfType<AssistantMessage>().Last();
		Assert.Equal("recovered answer", string.Concat(last.Content.OfType<TextContent>().Select(static block => block.Text)));
	}

	[Fact]
	public async Task SilentOverflowCompactsWithoutDiscardingTheAnswer()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("earlier", 1));
		session.AppendMessage(Assistant("earlier answer", 2));

		var script = new ScriptedStreamFn();
		script.Enqueue(model => ScriptedSessions.Text(
			model,
			"answer",
			new Usage { Input = 200_000, Output = 5, TotalTokens = 200_005 }));
		script.EnqueueText("history summary");
		script.EnqueueText("turn prefix");

		using var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = script.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { Enabled = true, ReserveTokens = 16384, KeepRecentTokens = 1 },
				Retry = new RetryPolicy(Enabled: false),
			},
		});

		await coding.PromptAsync("go");

		Assert.Contains(session.Entries, static entry => entry is CompactionEntry);
		var last = coding.Messages.OfType<AssistantMessage>().Last();
		Assert.Equal("answer", string.Concat(last.Content.OfType<TextContent>().Select(static block => block.Text)));
	}

	[Fact]
	public async Task SummarizationRetriesOnlyTransientErrors()
	{
		var session = SessionManager.Create(_root, SessionsDir);
		session.AppendMessage(SystemPromptMessage());
		session.AppendMessage(User("first", 1));
		session.AppendMessage(Assistant("answer", 2));
		session.AppendMessage(User("second", 3));

		var deterministic = new ScriptedStreamFn();
		deterministic.EnqueueError("invalid api key");
		using (var coding = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = deterministic.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 },
				Retry = new RetryPolicy(Enabled: true, MaxRetries: 2, BaseDelayMs: 0),
			},
		}))
		{
			await Assert.ThrowsAsync<InvalidOperationException>(() => coding.CompactAsync());
		}

		Assert.Single(deterministic.Requests);

		var transient = new ScriptedStreamFn();
		transient.EnqueueError("rate limit exceeded");
		transient.EnqueueText("summary after retry");
		using var retry = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = transient.Invoke,
			Session = session,
			Settings = new CodingAgentSettings
			{
				Compaction = new CompactionSettings { ReserveTokens = 4096, KeepRecentTokens = 1 },
				Retry = new RetryPolicy(Enabled: true, MaxRetries: 2, BaseDelayMs: 0),
			},
		});

		var result = await retry.CompactAsync();

		Assert.NotNull(result);
		Assert.Equal(2, transient.Requests.Count);
		Assert.Contains("summary after retry", result!.Summary);
	}

internal sealed class PrefillRecoveryStreamFn
{
	public int PromptCalls { get; private set; }

	public int SummaryCalls { get; private set; }

	public AssistantMessageEventStream Invoke(Model model, IReadOnlyList<Message> messages, StreamOptions options)
	{
		var text = messages.OfType<UserMessage>().FirstOrDefault()?.Content.Text ?? string.Empty;
		if (text.Contains("<conversation>", StringComparison.Ordinal))
		{
			SummaryCalls++;
			return ScriptedSessions.Text(model, $"summary {SummaryCalls}");
		}

		PromptCalls++;
		return PromptCalls == 1
			? ScriptedSessions.Error(
				model,
				"OpenAI-compatible request failed (429): {\"error\":{\"message\":\"Upstream request failed: [prefill_cap_refused] the cell is at capacity; retry shortly (after 5 s)\"}}")
			: ScriptedSessions.Text(model, "recovered answer");
	}
}

}
