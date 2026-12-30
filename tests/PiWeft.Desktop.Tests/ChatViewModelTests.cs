using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Compatibility;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.Desktop;
using Xunit;

namespace PiWeft.Desktop.Tests;

internal static class FakeStreams
{
	public static Model Model(string id = "test-model") => new()
	{
		Id = id,
		Name = "Test Model",
		Provider = "test",
		Api = "anthropic-messages",
		BaseUrl = "https://example.invalid",
		MaxTokens = 4096,
		ContextWindow = 128_000,
		Reasoning = true,
		Cost = new ModelCost { Input = 1, Output = 2 },
	};

	public static AssistantMessageEventStream Text(Model model, string text, Task? gate = null)
	{
		var stream = new AssistantMessageEventStream();

		_ = Task.Run(async () =>
		{
			var blank = Blank(model);
			var message = blank with
			{
				Content = [new TextContent { Text = text }],
				StopReason = StopReason.Stop,
				Usage = new Usage { Input = 10, Output = 5, TotalTokens = 15, Cost = new UsageCost { Total = 0.5 } },
			};

			stream.Push(new StartEvent { Partial = blank });
			stream.Push(new TextStartEvent { ContentIndex = 0, Partial = blank });

			// Emit in two deltas so the view model's accumulation is observable.
			var half = text.Length / 2;
			if (half > 0)
			{
				stream.Push(new TextDeltaEvent { ContentIndex = 0, Delta = text[..half], Partial = message });
			}

			if (gate is not null)
			{
				await gate.ConfigureAwait(false);
			}

			stream.Push(new TextDeltaEvent { ContentIndex = 0, Delta = text[half..], Partial = message });
			stream.Push(new TextEndEvent { ContentIndex = 0, Content = text, Partial = message });
			stream.Push(new DoneEvent { Reason = StopReason.Stop, Partial = message });
		});

		return stream;
	}

	public static AssistantMessageEventStream ToolCall(Model model, string id, string name, JsonObject arguments)
	{
		var stream = new AssistantMessageEventStream();
		var blank = Blank(model);
		var call = new ToolCall { Id = id, Name = name, Arguments = arguments };
		var message = blank with { Content = [call], StopReason = StopReason.ToolUse };

		stream.Push(new StartEvent { Partial = blank });
		stream.Push(new ToolCallStartEvent { ContentIndex = 0, Partial = message });
		stream.Push(new ToolCallEndEvent { ContentIndex = 0, ToolCall = call, Partial = message });
		stream.Push(new DoneEvent { Reason = StopReason.ToolUse, Partial = message });
		return stream;
	}

	public static AssistantMessageEventStream Error(Model model, string message)
	{
		var stream = new AssistantMessageEventStream();
		var blank = Blank(model);
		var failed = blank with { StopReason = StopReason.Error, ErrorMessage = message };
		stream.Push(new StartEvent { Partial = blank });
		stream.Push(new ErrorEvent { Reason = StopReason.Error, Partial = failed });
		return stream;
	}

	private static AssistantMessage Blank(Model model) => new()
	{
		Api = model.Api,
		Provider = model.Provider,
		Model = model.Id,
		Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
	};
}

internal sealed class QueuedStreams
{
	private readonly Queue<Func<Model, StreamOptions, AssistantMessageEventStream>> _responses = new();

	public void Enqueue(Func<Model, AssistantMessageEventStream> response) =>
		_responses.Enqueue((model, _) => response(model));

	public void Enqueue(Func<Model, StreamOptions, AssistantMessageEventStream> response) =>
		_responses.Enqueue(response);

	public AssistantMessageEventStream Invoke(Model model, IReadOnlyList<Message> messages, StreamOptions options) =>
		_responses.Count > 0 ? _responses.Dequeue()(model, options) : FakeStreams.Text(model, "ok");
}

public class ChatViewModelTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-desktop-vm-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly QueuedStreams _streams = new();

	public ChatViewModelTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private CodingAgentSession NewSession(SessionManager? manager = null, StreamFn? streamFn = null, RetryPolicy? retry = null) =>
		new(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = FakeStreams.Model(),
			StreamFn = streamFn ?? _streams.Invoke,
			ThinkingLevel = "off",
			Session = manager ?? SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			Settings = new CodingAgentSettings { Retry = retry ?? new RetryPolicy() },
		});

	[Fact]
	public async Task AbortStopsStreamingAndAllowsTheNextPrompt()
	{
		var model = FakeStreams.Model();
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var partial = new AssistantMessage
		{
			Api = model.Api,
			Provider = model.Provider,
			Model = model.Id,
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
		};

		_streams.Enqueue((streamModel, options) =>
		{
			var stream = new AssistantMessageEventStream();
			stream.Push(new StartEvent { Partial = partial });
			partial = partial with { Content = [new TextContent { Text = "half an answer" }] };
			stream.Push(new TextDeltaEvent { ContentIndex = 0, Delta = "half an answer", Partial = partial });
			started.TrySetResult();
			_ = Task.Run(async () =>
			{
				try
				{
					await Task.Delay(Timeout.Infinite, options.CancellationToken);
				}
				catch (OperationCanceledException)
				{
					// 与真实 provider 一样在取消后补终止事件；阅读端可能已经先退出。
					stream.Push(new ErrorEvent
					{
						Reason = StopReason.Aborted,
						Partial = partial with { StopReason = StopReason.Aborted, ErrorMessage = "Request aborted" },
					});
				}
			});
			return stream;
		});

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var send = viewModel.SendAsync("hello");
		await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.True(viewModel.IsStreaming);

		viewModel.Abort();
		await send.WaitAsync(TimeSpan.FromSeconds(5));

		// 中断后必须回到可发送状态，并且不把「用户主动中断」当作错误行。
		Assert.False(viewModel.IsStreaming);
		Assert.Contains(viewModel.Entries(), entry =>
			entry.Role == ChatRole.Assistant && entry.Text.Contains("half an answer", StringComparison.Ordinal));
		Assert.DoesNotContain(viewModel.Entries(), entry => entry.Role == ChatRole.Error);

		_streams.Enqueue(streamModel => FakeStreams.Text(streamModel, "after abort"));
		await viewModel.SendAsync("again").WaitAsync(TimeSpan.FromSeconds(5));

		Assert.False(viewModel.IsStreaming);
		Assert.Contains(viewModel.Entries(), entry =>
			entry.Role == ChatRole.Assistant && entry.Text.Contains("after abort", StringComparison.Ordinal));
	}

	[Fact]
	public async Task AssistantAcpMetadataDoesNotLeakIntoTheBody()
	{
		_streams.Enqueue(model => FakeStreams.Text(model,
			"<acp tokens=\"2.1K\" type=\"text\">m00175</acp>\nvisible answer"));

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);
		await viewModel.SendAsync("hi").WaitAsync(TimeSpan.FromSeconds(10));

		var assistant = Assert.Single(viewModel.Entries(), static entry => entry.Role == ChatRole.Assistant);
		Assert.Equal("visible answer", assistant.Text);
		Assert.DoesNotContain("<acp", assistant.Text);
	}

	[Fact]
	public void OldDsmlLeakRowsAreHiddenWhenProjectingHistory()
	{
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = FakeStreams.Model("deepseek-v4.1-flash-1214"),
			StreamFn = _streams.Invoke,
			ThinkingLevel = "off",
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
		});
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = "</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>" }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		});
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = "前文</｜｜DSML｜｜ calls>" }],
			StopReason = StopReason.Stop,
			Timestamp = 2,
		});
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var entries = viewModel.Entries();
		Assert.DoesNotContain(entries, entry => entry.Text.Contains("DSML", StringComparison.Ordinal));
		Assert.Contains(entries, entry => entry.Role == ChatRole.Assistant && entry.Text == "前文");
	}

	[Fact]
	public void OldThinkingDsmlLeakIsStrippedWhenProjectingHistory()
	{
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = FakeStreams.Model("deepseek-v4.1-flash-1214"),
			StreamFn = _streams.Invoke,
			ThinkingLevel = "off",
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
		});
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content =
			[
				new ThinkingContent { Thinking = "<｜DSML｜tool_calls>\n</｜DSML｜tool_calls>" },
				new TextContent { Text = "在思考里泄漏的残片" },
			],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		});
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content =
			[
				new ThinkingContent { Thinking = "先想一下\n</｜｜DSML｜｜ calls>" },
				new TextContent { Text = "回复" },
			],
			StopReason = StopReason.Stop,
			Timestamp = 2,
		});
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var entries = viewModel.Entries();
		Assert.DoesNotContain(entries, entry => entry.Thinking.Contains("DSML", StringComparison.Ordinal));
		Assert.Contains(entries, entry => entry.Role == ChatRole.Assistant && entry.Thinking == "先想一下");
	}

	[Fact]
	public void OldBareXmlLeakRowsAreHiddenWhenProjectingHistory()
	{
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = FakeStreams.Model("deepseek-v4.1-flash-1214"),
			StreamFn = _streams.Invoke,
			ThinkingLevel = "off",
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
		});
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = "<invoke name=\"computer_read\">\n<parameter name=\"action\">screenshot</parameter>\n</invoke>" }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		});
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = "前文\n\n<invoke name=\"computer_read\">\n<parameter name=\"action\">screenshot</parameter>\n</invoke>" }],
			StopReason = StopReason.Stop,
			Timestamp = 2,
		});
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var entries = viewModel.Entries();
		Assert.DoesNotContain(entries, entry => entry.Text.Contains("<invoke", StringComparison.Ordinal));
		Assert.Contains(entries, entry => entry.Role == ChatRole.Assistant && entry.Text == "前文");
	}

	[Fact]
	public async Task ExhaustedRetryKeepsAttemptsAndReasonsOnTheErrorRow()
	{
		_streams.Enqueue(model => FakeStreams.Error(model, "Service Unavailable"));
		_streams.Enqueue(model => FakeStreams.Error(model, "Still down"));

		using var session = NewSession(retry: new RetryPolicy(BaseDelayMs: 10, MaxRetries: 1));
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		await viewModel.SendAsync("hi").WaitAsync(TimeSpan.FromSeconds(10));

		// 最终失败保留次数与原因：只闪一次 toast 的话，事后翻记录看不出重试过。
		var error = Assert.Single(viewModel.Entries(), static entry => entry.Role == ChatRole.Error);
		Assert.Equal(1, error.RetryAttempts);
		Assert.Contains("Service Unavailable", Assert.Single(error.RetryErrors!));
		Assert.Contains("Still down", error.Text);
	}

	[Fact]
	public async Task RetryHistoryDoesNotLeakIntoTheNextTurn()
	{
		// 第一轮失败一次后重试成功：本轮的重试原因留在 _retryErrors 里。
		_streams.Enqueue(model => FakeStreams.Error(model, "Service Unavailable"));
		_streams.Enqueue(model => FakeStreams.Text(model, "recovered"));

		using var session = NewSession(retry: new RetryPolicy(BaseDelayMs: 10, MaxRetries: 2));
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);
		await viewModel.SendAsync("first").WaitAsync(TimeSpan.FromSeconds(10));

		// 第二轮直接失败（凭据类错误不重试）：错误行不能带上一轮的重试次数。
		_streams.Enqueue(model => FakeStreams.Error(model, "invalid api key"));
		await viewModel.SendAsync("second").WaitAsync(TimeSpan.FromSeconds(10));

		var error = Assert.Single(viewModel.Entries(), static entry => entry.Role == ChatRole.Error);
		Assert.Equal(0, error.RetryAttempts);
		Assert.Null(error.RetryErrors);
	}

	[Fact]
	public async Task AutoRetryIsVisibleDuringBackoffAndReportsRecovery()
	{
		_streams.Enqueue(model => FakeStreams.Error(model, "Service Unavailable"));
		_streams.Enqueue(model => FakeStreams.Text(model, "recovered"));

		using var session = NewSession(retry: new RetryPolicy(BaseDelayMs: 250));
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var send = viewModel.SendAsync("hi");
		ChatRetryStatus? retry = null;
		for (var attempt = 0; attempt < 200 && retry is null; attempt++)
		{
			await Task.Delay(10);
			retry = viewModel.Retry;
		}

		// 退避期没有消息事件：界面靠视图模型的重试状态画「正在重试 1/3 · N 秒后」。
		Assert.NotNull(retry);
		Assert.True(retry!.Running);
		Assert.Equal(1, retry.Attempt);
		Assert.Equal(3, retry.MaxAttempts);
		Assert.True(retry.RetryAtUnixMs >= retry.StartedAtUnixMs);

		await send.WaitAsync(TimeSpan.FromSeconds(5));

		Assert.Null(viewModel.Retry);
		var notice = viewModel.TakeRetryNotice();
		Assert.NotNull(notice);
		Assert.True(notice!.Success);
		Assert.Equal(1, notice.Attempt);
		Assert.Null(viewModel.Error);
		Assert.Contains(viewModel.Entries(), entry =>
			entry.Role == ChatRole.Assistant && entry.Text.Contains("recovered", StringComparison.Ordinal));
		Assert.DoesNotContain(viewModel.Entries(), entry => entry.Role == ChatRole.Error);
	}

	[Fact]
	public async Task ExhaustedAutoRetryLeavesTheFinalErrorAndFailsTheNotice()
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			_streams.Enqueue(model => FakeStreams.Error(model, "Service Unavailable"));
		}

		using var session = NewSession(retry: new RetryPolicy(BaseDelayMs: 20, MaxRetries: 2));
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		await viewModel.SendAsync("hi").WaitAsync(TimeSpan.FromSeconds(5));

		Assert.Null(viewModel.Retry);
		var notice = viewModel.TakeRetryNotice();
		Assert.NotNull(notice);
		Assert.False(notice!.Success);
		Assert.Equal(2, notice.Attempt);
		Assert.Equal(2, notice.MaxAttempts);
		Assert.Contains("Service Unavailable", notice.FinalError);
		Assert.Equal("Service Unavailable", viewModel.Error);
		Assert.Contains(viewModel.Entries(), entry => entry.Role == ChatRole.Error);
	}

	[Fact]
	public async Task AbortingDuringRetryBackoffDoesNotReportARetryFailure()
	{
		_streams.Enqueue(model => FakeStreams.Error(model, "Service Unavailable"));

		using var session = NewSession(retry: new RetryPolicy(BaseDelayMs: 5_000));
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var send = viewModel.SendAsync("hi");
		for (var attempt = 0; attempt < 200 && viewModel.Retry is null; attempt++)
		{
			await Task.Delay(10);
		}
		Assert.NotNull(viewModel.Retry);

		viewModel.Abort();
		await send.WaitAsync(TimeSpan.FromSeconds(5));

		Assert.Null(viewModel.Retry);
		Assert.Null(viewModel.TakeRetryNotice());
		Assert.Null(viewModel.Error);
		Assert.DoesNotContain(viewModel.Entries(), entry => entry.Role == ChatRole.Error);
	}

	[Fact]
	public void AssistantRowSummarizesFilesChangedThisTurn()
	{
		var manager = SessionManager.InMemory(_root);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("edit"), Timestamp = 1 });
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content =
			[
				new ToolCall { Id = "c1", Name = "edit", Arguments = new JsonObject { ["path"] = "src/app.cs" } },
				new ToolCall { Id = "c2", Name = "write", Arguments = new JsonObject { ["path"] = "src/new.cs" } },
			],
			StopReason = StopReason.ToolUse,
			Timestamp = 2,
		});
		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "edit",
			Content = [new TextContent { Text = "ok" }],
			Details = new JsonObject
			{
				["patch"] = "--- src/app.cs\n+++ src/app.cs\n@@ -1,1 +1,2 @@\n-old\n+new\n+more\n",
			},
			Timestamp = 3,
		});
		// 失败的写入不计入汇总。
		manager.AppendMessage(new ToolResultMessage { ToolCallId = "c2", ToolName = "write", Content = [new TextContent { Text = "fail" }], IsError = true, Timestamp = 4 });
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content = [new TextContent { Text = "done" }],
			StopReason = StopReason.Stop,
			Timestamp = 5,
		});

		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var assistant = viewModel.Entries().Last(static entry => entry.Role == ChatRole.Assistant);
		var change = Assert.Single(assistant.ChangedFiles);
		Assert.Equal("src/app.cs", change.Path);
		Assert.Equal(1, change.Count);
		Assert.Equal(2, change.Added);
		Assert.Equal(1, change.Removed);
		Assert.Contains("+more", change.Patch, StringComparison.Ordinal);
	}

	[Fact]
	public void AssistantRowSumsRepeatedEditsOfTheSameFile()
	{
		var manager = SessionManager.InMemory(_root);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("edit twice"), Timestamp = 1 });
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content =
			[
				new ToolCall { Id = "c1", Name = "edit", Arguments = new JsonObject { ["path"] = "src/app.cs" } },
				new ToolCall { Id = "c2", Name = "edit", Arguments = new JsonObject { ["path"] = "src/app.cs" } },
			],
			StopReason = StopReason.ToolUse,
			Timestamp = 2,
		});
		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "edit",
			Content = [new TextContent { Text = "ok" }],
			Details = new JsonObject
			{
				["patch"] = "--- src/app.cs\n+++ src/app.cs\n@@ -1,1 +1,2 @@\n-a\n+b\n+c\n",
			},
			Timestamp = 3,
		});
		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c2",
			ToolName = "edit",
			Content = [new TextContent { Text = "ok" }],
			Details = new JsonObject
			{
				["patch"] = "--- src/app.cs\n+++ src/app.cs\n@@ -5,2 +5,1 @@\n-x\n-y\n+z\n",
			},
			Timestamp = 4,
		});
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content = [new TextContent { Text = "done" }],
			StopReason = StopReason.Stop,
			Timestamp = 5,
		});

		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var assistant = viewModel.Entries().Last(static entry => entry.Role == ChatRole.Assistant);
		var change = Assert.Single(assistant.ChangedFiles);
		Assert.Equal(2, change.Count);
		Assert.Equal(3, change.Added);
		Assert.Equal(3, change.Removed);
		Assert.Equal(2, change.Patch.Split("--- src/app.cs", StringSplitOptions.None).Length - 1);
	}

	[Fact]
	public void OnlyTheLastAssistantRowCarriesTheTurnChanges()
	{
		var manager = SessionManager.InMemory(_root);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("edit twice"), Timestamp = 1 });
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content = [new ToolCall { Id = "c1", Name = "edit", Arguments = new JsonObject { ["path"] = "src/app.cs" } }],
			StopReason = StopReason.ToolUse,
			Timestamp = 2,
		});
		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "edit",
			Content = [new TextContent { Text = "ok" }],
			Details = new JsonObject { ["patch"] = "--- src/app.cs\n+++ src/app.cs\n@@ -1,1 +1,2 @@\n-a\n+b\n+c\n" },
			Timestamp = 3,
		});
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content = [new TextContent { Text = "first" }],
			StopReason = StopReason.ToolUse,
			Timestamp = 4,
		});
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content = [new ToolCall { Id = "c2", Name = "edit", Arguments = new JsonObject { ["path"] = "src/app.cs" } }],
			StopReason = StopReason.ToolUse,
			Timestamp = 5,
		});
		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c2",
			ToolName = "edit",
			Content = [new TextContent { Text = "ok" }],
			Details = new JsonObject { ["patch"] = "--- src/app.cs\n+++ src/app.cs\n@@ -5,2 +5,1 @@\n-x\n-y\n+z\n" },
			Timestamp = 6,
		});
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content = [new TextContent { Text = "done" }],
			StopReason = StopReason.Stop,
			Timestamp = 7,
		});

		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var assistants = viewModel.Entries()
			.Where(static entry => entry.Role == ChatRole.Assistant && entry.Text.Length > 0)
			.ToList();
		Assert.Equal(["first", "done"], assistants.Select(static entry => entry.Text));
		Assert.Empty(assistants[0].ChangedFiles);
		var change = Assert.Single(assistants[1].ChangedFiles);
		Assert.Equal(2, change.Count);
	}

	[Fact]
	public void TurnFileChangesReusesTheJoinedPatch()
	{
		var changes = new TurnFileChanges();
		changes.Add("src/app.cs", 1, 0, "one");
		var first = Assert.Single(changes.Snapshot());
		changes.Add("src/app.cs", 1, 0, "two");
		var second = Assert.Single(changes.Snapshot());
		var third = Assert.Single(changes.Snapshot());

		Assert.Equal("one", first.Patch);
		Assert.Equal("one\ntwo", second.Patch);
		Assert.Same(second.Patch, third.Patch);
	}

	[Fact]
	public void AssistantRowCountsWholeFileWriteAsAdditions()
	{
		var manager = SessionManager.InMemory(_root);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("write"), Timestamp = 1 });
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content =
			[
				new ToolCall
				{
					Id = "c1",
					Name = "write",
					Arguments = new JsonObject { ["path"] = "src/new.cs", ["content"] = "line1\nline2" },
				},
			],
			StopReason = StopReason.ToolUse,
			Timestamp = 2,
		});
		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "write",
			Content = [new TextContent { Text = "ok" }],
			Timestamp = 3,
		});
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "test",
			Model = "test-model",
			Content = [new TextContent { Text = "done" }],
			StopReason = StopReason.Stop,
			Timestamp = 4,
		});

		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var assistant = viewModel.Entries().Last(static entry => entry.Role == ChatRole.Assistant);
		var change = Assert.Single(assistant.ChangedFiles);
		Assert.Equal("src/new.cs", change.Path);
		Assert.Equal(2, change.Added);
		Assert.Equal(0, change.Removed);
		Assert.Contains("+line2", change.Patch, StringComparison.Ordinal);
	}

	[Fact]
	public void AppendingAfterAttachKeepsHistoryAndReflectsEdits()
	{
		var manager = SessionManager.InMemory(_root);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("one"), Timestamp = 1 });
		var firstAssistant = manager.AppendMessage(new AssistantMessage
		{
			Api = "a", Provider = "p", Model = "m",
			Content = [new TextContent { Text = "first" }], StopReason = StopReason.Stop, Timestamp = 2,
		});
		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var initial = viewModel.Entries();
		Assert.Equal(2, initial.Count);
		Assert.Equal("one", initial[0].Text);
		Assert.Equal("first", initial[1].Text);

		// Appending a new turn must keep the earlier ChatEntry instances and add only the tail.
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("two"), Timestamp = 3 });
		manager.AppendMessage(new AssistantMessage
		{
			Api = "a", Provider = "p", Model = "m",
			Content = [new TextContent { Text = "second" }], StopReason = StopReason.Stop, Timestamp = 4,
		});
		var appended = viewModel.Entries();
		Assert.Equal(4, appended.Count);
		Assert.Same(initial[0], appended[0]);
		Assert.Same(initial[1], appended[1]);
		Assert.Equal("two", appended[2].Text);
		Assert.Equal("second", appended[3].Text);

		// A context edit changes an earlier row; the tail must still be mapped correctly.
		manager.AppendContextEdit(firstAssistant, MessageContent.FromText("first (edited)"));
		var edited = viewModel.Entries();
		Assert.Equal(4, edited.Count);
		Assert.Equal("first (edited)", edited[1].Text);
		Assert.Equal("second", edited[3].Text);
	}

	[Fact]
	public void HiddenExtensionContextDoesNotBecomeAUserRow()
	{
		var manager = SessionManager.InMemory(_root);
		// 目标模式注入的内部上下文：参与模型上下文，但 display:false 不该在对话里占气泡。
		manager.AppendCustomMessage("pi-deck-goal-context",
			MessageContent.FromText("[GOAL MODE ACTIVE]\nObjective: 修好它\nRound: 1/32"), display: false);
		manager.AppendMessage(new AssistantMessage
		{
			Api = "a", Provider = "p", Model = "m",
			Content = [new TextContent { Text = "ok" }], StopReason = StopReason.Stop, Timestamp = 2,
		});
		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var entries = viewModel.Entries();
		Assert.DoesNotContain(entries, static entry => entry.Role == ChatRole.User);
		Assert.Contains(entries, static entry => entry.Text == "ok");
		// 注入内容仍送给模型。
		Assert.Contains(session.Messages, static message => message is UserMessage { Display: false });
	}

	[Fact]
	public void VisibleExtensionContextStillBecomesAUserRow()
	{
		var manager = SessionManager.InMemory(_root);
		manager.AppendCustomMessage("subagent-notify", MessageContent.FromText("后台任务完成"), display: true);
		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var user = Assert.Single(viewModel.Entries(), static entry => entry.Role == ChatRole.User);
		Assert.Equal("后台任务完成", user.Text);
	}

	[Fact]
	public async Task UserAndAssistantTurnsBecomeRows()
	{
		_streams.Enqueue(static model => FakeStreams.Text(model, "hello back"));

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		Assert.Empty(viewModel.Entries());

		await viewModel.SendAsync("hello");

		var entries = viewModel.Entries();
		Assert.Equal(2, entries.Count);
		Assert.Equal(ChatRole.User, entries[0].Role);
		Assert.Equal("hello", entries[0].Text);
		Assert.Equal(ChatRole.Assistant, entries[1].Role);
		Assert.Equal("hello back", entries[1].Text);
		Assert.False(entries[1].IsStreaming);
		Assert.False(viewModel.IsStreaming);
	}

	[Fact]
	public async Task StreamingTextAppearsBeforeTheMessageIsCommitted()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_streams.Enqueue(model => FakeStreams.Text(model, "streamed answer", gate.Task));

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var run = viewModel.SendAsync("go");

		// The first delta arrives while the provider is still open.
		var streaming = await WaitForAsync(() => viewModel.Entries().LastOrDefault(static entry => entry.IsStreaming));
		Assert.NotNull(streaming);
		// Half of "streamed answer" arrived; the rest is still buffered in the provider.
		Assert.StartsWith(streaming!.Text, "streamed answer");
		Assert.NotEqual("streamed answer", streaming.Text);

		gate.SetResult();
		await run;

		var final = viewModel.Entries();
		Assert.DoesNotContain(final, static entry => entry.IsStreaming);
		Assert.Equal("streamed answer", final[^1].Text);
	}

	[Fact]
	public async Task ThinkingAndMultipleTextBlocksRemainSeparateWhileStreamingAndAfterCompletion()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_streams.Enqueue(model =>
		{
			var stream = new AssistantMessageEventStream();
			var message = new AssistantMessage
			{
				Api = model.Api, Provider = model.Provider, Model = model.Id, Timestamp = 123,
				Content = [new ThinkingContent { Thinking = "plan" }, new TextContent { Text = "first" }, new TextContent { Text = "second" }],
				StopReason = StopReason.Stop,
			};
			_ = Task.Run(async () =>
			{
				stream.Push(new StartEvent { Partial = message with { Content = [] } });
				stream.Push(new ThinkingStartEvent { ContentIndex = 0, Partial = message });
				stream.Push(new ThinkingDeltaEvent { ContentIndex = 0, Delta = "plan", Partial = message });
				stream.Push(new ThinkingEndEvent { ContentIndex = 0, Content = "plan", Partial = message });
				stream.Push(new TextStartEvent { ContentIndex = 1, Partial = message });
				stream.Push(new TextDeltaEvent { ContentIndex = 1, Delta = "first", Partial = message });
				stream.Push(new TextStartEvent { ContentIndex = 2, Partial = message });
				stream.Push(new TextDeltaEvent { ContentIndex = 2, Delta = "second", Partial = message });
				await gate.Task;
				stream.Push(new DoneEvent { Reason = StopReason.Stop, Partial = message });
			});
			return stream;
		});

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);
		var run = viewModel.SendAsync("go");
		try
		{
			var live = await WaitForAsync(() => viewModel.Entries().LastOrDefault(entry => entry.IsStreaming && entry.Text == "firstsecond"));
			Assert.NotNull(live);
			Assert.Equal("plan", live.Thinking);
			Assert.False(live.IsThinking);
			Assert.Equal(123, live.Timestamp);
			Assert.NotNull(live.ThinkingStartedAt);
			Assert.NotNull(live.ThinkingEndedAt);
			Assert.True(live.ThinkingDurationMs >= 0);
		}
		finally
		{
			gate.TrySetResult();
			await run;
		}

		var final = viewModel.Entries()[^1];
		Assert.Equal("firstsecond", final.Text);
		Assert.NotNull(final.ThinkingStartedAt);
		Assert.NotNull(final.ThinkingEndedAt);
		Assert.True(final.ThinkingDurationMs >= 0);
		Assert.True(viewModel.ThinkingTimings.ContainsKey(123));
		Assert.True(viewModel.ThinkingTimingsRevision > 0);
		Assert.Equal("plan", final.Thinking);
		Assert.False(final.IsStreaming);
	}

	[Fact]
	public async Task TextDeltaWithoutThinkingEndClosesTheThinkingStep()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_streams.Enqueue(model =>
		{
			var stream = new AssistantMessageEventStream();
			var message = new AssistantMessage
			{
				Api = model.Api, Provider = model.Provider, Model = model.Id, Timestamp = 321,
				Content = [new ThinkingContent { Thinking = "plan" }, new TextContent { Text = "answer" }],
				StopReason = StopReason.Stop,
			};
			_ = Task.Run(async () =>
			{
				stream.Push(new StartEvent { Partial = message with { Content = [] } });
				stream.Push(new ThinkingStartEvent { ContentIndex = 0, Partial = message });
				stream.Push(new ThinkingDeltaEvent { ContentIndex = 0, Delta = "plan", Partial = message });
				// provider 不补 ThinkingEndEvent：首个正文 delta 必须自己收口思考段。
				stream.Push(new TextStartEvent { ContentIndex = 1, Partial = message });
				stream.Push(new TextDeltaEvent { ContentIndex = 1, Delta = "answer", Partial = message });
				await gate.Task;
				stream.Push(new DoneEvent { Reason = StopReason.Stop, Partial = message });
			});
			return stream;
		});

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);
		var run = viewModel.SendAsync("go");
		try
		{
			var live = await WaitForAsync(() =>
				viewModel.Entries().LastOrDefault(entry => entry.IsStreaming && entry.Text == "answer"));
			Assert.NotNull(live);
			Assert.False(live.IsThinking);
			Assert.NotNull(live.ThinkingEndedAt);
			Assert.True(live.ThinkingDurationMs >= 0);

			// 过程组最后一步要收口：不再显示「正在思考…」，并带上思考段耗时。
			var group = Assert.Single(
				ExecutionProcess.Project(viewModel.Entries(), busy: true),
				row => row.Role == ChatRole.Process);
			var process = Assert.Single(group.ProcessEntries, entry => entry.Role == ChatRole.Assistant);
			Assert.False(process.IsThinking);
			Assert.Equal(live.ThinkingDurationMs, process.DurationMs);
		}
		finally
		{
			gate.TrySetResult();
			await run;
		}
	}

	[Fact]
	public void HistoricalThinkingOnlyMessagesRemainVisibleButRedactedContentDoesNot()
	{
		var manager = SessionManager.InMemory(_root);
		manager.AppendMessage(new AssistantMessage
		{
			Content =
			[
				new ThinkingContent { Thinking = "visible", ThinkingSignature = "opaque" },
				new ThinkingContent { Thinking = "secret", Redacted = true, ThinkingSignature = "encrypted" },
			],
			DurationMs = 2500,
		});
		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);
		var row = Assert.Single(viewModel.Entries());
		Assert.Equal("visible", row.Thinking);
		Assert.Empty(row.Text);
		Assert.Equal(2500, row.DurationMs);
		viewModel.Detach();
		Assert.Empty(viewModel.Entries());
	}

	[Fact]
	public void WhitespaceOnlyThinkingBlocksAreDroppedFromTheProjection()
	{
		var manager = SessionManager.InMemory(_root);
		// 有的 provider 只回一个空格：不能留下一条没有预览、展开也空白的思考步骤。
		manager.AppendMessage(new AssistantMessage
		{
			Timestamp = 10,
			Content = [new ThinkingContent { Thinking = " " }],
			DurationMs = 700,
		});
		manager.AppendMessage(new AssistantMessage
		{
			Timestamp = 11,
			Content =
			[
				new ThinkingContent { Thinking = "\n  " },
				new ThinkingContent { Thinking = "real plan" },
				new TextContent { Text = "answer" },
			],
			DurationMs = 1200,
		});

		using var session = NewSession(manager);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var row = Assert.Single(viewModel.Entries());
		Assert.Equal("answer", row.Text);
		Assert.Equal("real plan", row.Thinking);
		Assert.Equal(1, ExecutionProcess.Count(viewModel.Entries()).Thinking);
	}

	[Fact]
	public async Task StreamingWhitespaceOnlyThinkingIsNotExposedAsContent()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_streams.Enqueue(model =>
		{
			var stream = new AssistantMessageEventStream();
			var message = new AssistantMessage
			{
				Api = model.Api, Provider = model.Provider, Model = model.Id, Timestamp = 777,
				Content = [new ThinkingContent { Thinking = " " }, new TextContent { Text = "answer" }],
				StopReason = StopReason.Stop,
			};
			_ = Task.Run(async () =>
			{
				stream.Push(new StartEvent { Partial = message with { Content = [] } });
				stream.Push(new ThinkingStartEvent { ContentIndex = 0, Partial = message });
				stream.Push(new ThinkingDeltaEvent { ContentIndex = 0, Delta = " ", Partial = message });
				await gate.Task;
				stream.Push(new ThinkingEndEvent { ContentIndex = 0, Content = " ", Partial = message });
				stream.Push(new TextStartEvent { ContentIndex = 1, Partial = message });
				stream.Push(new TextDeltaEvent { ContentIndex = 1, Delta = "answer", Partial = message });
				stream.Push(new DoneEvent { Reason = StopReason.Stop, Partial = message });
			});
			return stream;
		});

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);
		var run = viewModel.SendAsync("go");
		try
		{
			// 正在思考（IsThinking）仍然保留状态行，但空白 delta 不算内容。
			var live = await WaitForAsync(() => viewModel.Entries().LastOrDefault(entry => entry.IsStreaming && entry.IsThinking));
			Assert.NotNull(live);
			Assert.Equal(0, live!.ThinkingLength);
			Assert.Empty(live.Thinking);
			Assert.Null(live.StreamedThinking);
		}
		finally
		{
			gate.TrySetResult();
			await run;
		}

		var final = viewModel.Entries()[^1];
		Assert.Equal("answer", final.Text);
		Assert.Equal(0, final.ThinkingLength);
		Assert.Empty(final.Thinking);
		Assert.Equal(0, ExecutionProcess.Count(viewModel.Entries()).Thinking);
	}

	[Fact]
	public void CommandSearchSupportsMultipleWordsAndKeepsThePrefixFirst()
	{
		PaletteCommand[] commands =
		[
			new("Open Git", "Current project", static () => { }),
			new("Git", "Project changes", static () => { }),
			new("Settings", "Environment", static () => { }),
		];
		Assert.Equal("Git", CommandPalette.Search(commands, "git")[0].Title);
		Assert.Equal(2, CommandPalette.Search(commands, "GIT project").Count);
		Assert.Empty(CommandPalette.Search(commands, "git missing"));
		Assert.Equal(3, CommandPalette.Search(commands, " ").Count);
		PaletteCommand[] models =
		[
			new("same-model", "provider-a · 图片", static () => { }),
			new("same-model", "provider-b · 推理", static () => { }),
		];
		Assert.Equal("provider-b · 推理", Assert.Single(CommandPalette.Search(models, "same-model provider-b")).Detail);
		Assert.Single(CommandPalette.Search(models, "图片"));
	}

	[Fact]
	public async Task ToolCallsAndResultsAreShownAsToolRows()
	{
		_streams.Enqueue(static model => FakeStreams.ToolCall(model, "call-1", "echo", new JsonObject { ["message"] = "hi" }));
		_streams.Enqueue(static model => FakeStreams.Text(model, "done"));

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var tool = new AgentTool
		{
			Name = "echo",
			Label = "echo",
			Description = "Echo a message",
			Parameters = new JsonObject
			{
				["type"] = "object",
				["properties"] = new JsonObject { ["message"] = new JsonObject { ["type"] = "string" } },
			},
			Execute = static invocation => Task.FromResult(new AgentToolResult
			{
				Content = [new TextContent { Text = "echoed:hi" }],
			}),
		};

		session.SetTools([.. session.Tools, tool]);

		await viewModel.SendAsync("use the tool");

		var entries = viewModel.Entries();
		Assert.Contains(entries, static entry => entry.Role == ChatRole.Tool && entry.ToolName == "echo");
		Assert.Contains(entries, static entry => entry.Role == ChatRole.Tool && entry.Text.Contains("echoed:hi", StringComparison.Ordinal));
		Assert.Equal("done", entries[^1].Text);
	}

	[Fact]
	public async Task RunningToolKeepsItsStartTimestampForTheLiveStopwatch()
	{
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_streams.Enqueue(static model => FakeStreams.ToolCall(model, "call-slow", "slow_tool", new JsonObject()));
		_streams.Enqueue(static model => FakeStreams.Text(model, "done"));

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);
		var tool = new AgentTool
		{
			Name = "slow_tool",
			Label = "slow_tool",
			Description = "阻塞到测试放行",
			Execute = async _ =>
			{
				started.TrySetResult();
				await gate.Task;
				return new AgentToolResult { Content = [new TextContent { Text = "slow done" }] };
			},
		};
		session.SetTools([.. session.Tools, tool]);

		var send = viewModel.SendAsync("run the slow tool");
		await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

		// 流式工具行要带开始时刻：过程投影拿它当秒表起点，不用每帧的当前时间重置。
		var live = Assert.Single(viewModel.Entries(), entry => entry.EntryId == "live-tool/call-slow");
		Assert.True(live.IsStreaming);
		Assert.NotNull(live.ToolStartedAt);
		Assert.Null(live.DurationMs);
		var projected = Assert.Single(ExecutionProcess.Project(viewModel.Entries(), true)[^1].ProcessEntries,
			entry => entry.ToolCallId == "call-slow");
		Assert.Equal(live.ToolStartedAt, projected.ToolStartedAt);

		gate.SetResult();
		await send.WaitAsync(TimeSpan.FromSeconds(5));

		var finished = Assert.Single(viewModel.Entries(), entry =>
			entry.Role == ChatRole.Tool && entry.ToolCallId == "call-slow" && !entry.IsStreaming);
		Assert.NotNull(finished.DurationMs);
		// 过程投影按调用 id 合并调用与结果：最终只剩一行，且不再挂着秒表起点。
		var finalProcess = Assert.Single(ExecutionProcess.Project(viewModel.Entries(), false), row =>
			row.Role == ChatRole.Process && row.ProcessEntries.Any(entry => entry.ToolCallId == "call-slow"));
		var finalTool = Assert.Single(finalProcess.ProcessEntries, entry => entry.ToolCallId == "call-slow");
		Assert.False(finalTool.IsStreaming);
		Assert.Null(finalTool.ToolStartedAt);
		Assert.Equal("done", viewModel.Entries()[^1].Text);
	}

	[Fact]
	public async Task UserRowsCarryTheirEntryIdSoTheUiCanBranch()
	{
		_streams.Enqueue(static model => FakeStreams.Text(model, "answer"));

		var sessionDir = Path.Combine(_root, "sessions");
		using var session = NewSession(SessionManager.Create(_root, sessionDir));
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		await viewModel.SendAsync("branch from me");

		var user = viewModel.Entries().First(static entry => entry.Role == ChatRole.User);
		Assert.False(string.IsNullOrEmpty(user.EntryId), "用户行必须带上会话条目 id，界面才能据此分支");

		// 界面点的「在此分支」就是这一步：会话换成新文件，旧文件留在历史里。
		var original = session.Session.SessionFile;
		var text = session.ForkAt(user.EntryId!);

		Assert.Equal("branch from me", text);
		Assert.NotEqual(original, session.Session.SessionFile);
		Assert.True(File.Exists(session.Session.SessionFile));
		Assert.Empty(session.Messages.OfType<UserMessage>());
	}

	[Fact]
	public async Task ToolPatchDetailBecomesADiffOnTheToolRow()
	{
		const string patch = """
			--- a/note.txt
			+++ b/note.txt
			@@ -1 +1 @@
			-old
			+new
			""";

		_streams.Enqueue(static model => FakeStreams.ToolCall(model, "call-1", "patch_tool", new JsonObject { ["path"] = "note.txt" }));
		_streams.Enqueue(static model => FakeStreams.Text(model, "done"));

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		// 名字不能与内置工具重名，否则解析到的是内置那个。
		var tool = new AgentTool
		{
			Name = "patch_tool",
			Label = "patch_tool",
			Description = "返回带补丁细节的工具结果",
			Parameters = new JsonObject
			{
				["type"] = "object",
				["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } },
			},
			Execute = _ => Task.FromResult(new AgentToolResult
			{
				Content = [new TextContent { Text = "已替换 1 处" }],
				Details = new JsonObject { ["patch"] = patch },
			}),
		};

		session.SetTools([.. session.Tools, tool]);
		await viewModel.SendAsync("改一下");

		var toolMessage = session.Messages.OfType<ToolResultMessage>().FirstOrDefault();
		var toolText = toolMessage is null
			? "<no toolResult>"
			: string.Concat(toolMessage.Content.OfType<TextContent>().Select(static block => block.Text));

		Assert.True(
			toolMessage?.Details is not null,
			$"details 丢失：isError={toolMessage?.IsError} text={toolText}");

		// 工具调用行在前、结果行在后；补丁挂在结果行上。
		var toolRow = viewModel.Entries().Last(static entry => entry.Role == ChatRole.Tool);
		Assert.True(toolRow.Patch is not null, $"patch 为空；行文本={toolRow.Text}");
		Assert.Contains("+new", toolRow.Patch!);
		Assert.Contains("@@ -1 +1 @@", toolRow.Patch!);
	}

	[Fact]
	public void StatusLineReportsModelUsageAndName()
	{
		using var session = NewSession();
		using var viewModel = new ChatViewModel();

		Assert.Equal(Strings.NoSession, viewModel.StatusLine());

		viewModel.Attach(session);
		session.Session.AppendSessionInfo("checkout fix");

		// 状态行只保留决策相关信息：会话名、模型、思考级别、上下文占用。
		var status = viewModel.StatusLine();
		Assert.StartsWith("checkout fix", status);
		Assert.Contains("test-model", status);
		Assert.Contains(Strings.ThinkingShort("off"), status);
		Assert.Contains(Strings.Context, status);
		Assert.DoesNotContain("cacheRead", status);
	}

	[Fact]
	public void AttachReplacesThePreviousSession()
	{
		_streams.Enqueue(static model => FakeStreams.Text(model, "one"));

		using var first = NewSession();
		using var second = NewSession();
		using var viewModel = new ChatViewModel();

		viewModel.Attach(first);
		Assert.Same(first, viewModel.Session);

		viewModel.Attach(second);
		Assert.Same(second, viewModel.Session);
		Assert.Empty(viewModel.Entries());

		viewModel.Detach();
		Assert.Null(viewModel.Session);
	}

	[Fact]
	public async Task FailedTurnOffersContinueAndTheEmptyMarkerOnlyShowsAsAReceipt()
	{
		_streams.Enqueue(static model => FakeStreams.Error(model, "Service Unavailable"));
		_streams.Enqueue(static model => FakeStreams.Text(model, "continued answer"));

		using var session = NewSession(retry: new RetryPolicy(Enabled: false));
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		await viewModel.SendAsync("hi").WaitAsync(TimeSpan.FromSeconds(5));
		Assert.True(viewModel.CanContinue());

		await viewModel.ContinueAsync().WaitAsync(TimeSpan.FromSeconds(5));

		var rows = viewModel.Entries();
		// 继续生成不冒充用户提问：时间线上只有原来那条提问，续轮留一行收据。
		Assert.Single(rows, static row => row.Role == ChatRole.User);
		var receipt = Assert.Single(rows, static row => row.Role == ChatRole.Notice);
		Assert.Equal(Strings.ContinueRequested, receipt.Text);
		Assert.Contains(rows, static row => row.Role == ChatRole.Assistant && row.Text == "continued answer");

		// 标记是空的隐藏消息，重开应用也只显示成收据。
		var marker = Assert.Single(session.Session.Entries.OfType<CustomMessageEntry>());
		Assert.Equal(PiWeftProtocol.ContinueGenerationRole, marker.CustomType);
		Assert.False(marker.Display);
		Assert.Equal(string.Empty, marker.Content.Text);
		Assert.False(viewModel.CanContinue());
	}

	[Fact]
	public async Task ContinueKeepsEligibilityWhenTheContinuedTurnFailsAgain()
	{
		_streams.Enqueue(static model => FakeStreams.Error(model, "Service Unavailable"));
		_streams.Enqueue(static model => FakeStreams.Error(model, "Service Unavailable"));

		using var session = NewSession(retry: new RetryPolicy(Enabled: false));
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		await viewModel.SendAsync("hi").WaitAsync(TimeSpan.FromSeconds(5));
		await viewModel.ContinueAsync().WaitAsync(TimeSpan.FromSeconds(5));

		Assert.True(viewModel.CanContinue());
		Assert.Single(viewModel.Entries(), static row => row.Role == ChatRole.Notice);
	}

	[Fact]
	public async Task CompletedTurnDoesNotOfferContinue()
	{
		_streams.Enqueue(static model => FakeStreams.Text(model, "done"));

		using var session = NewSession();
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		await viewModel.SendAsync("hi").WaitAsync(TimeSpan.FromSeconds(5));

		Assert.False(viewModel.CanContinue());
		Assert.DoesNotContain(viewModel.Entries(), static row => row.Role == ChatRole.Notice);
	}

	private static async Task<ChatEntry?> WaitForAsync(Func<ChatEntry?> probe)
	{
		for (var attempt = 0; attempt < 400; attempt++)
		{
			if (probe() is { } entry)
			{
				return entry;
			}

			await Task.Delay(10);
		}

		return null;
	}
	[Fact]
	public void LongBodyProjectionDefersTheStringAndStripsMarkersOnRead()
	{
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = FakeStreams.Model("deepseek-v4.1-flash-1214"),
			StreamFn = _streams.Invoke,
			ThinkingLevel = "off",
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
		});
		var body = new string('a', 9000) + "\nGOAL_COMPLETE\n<acp tokens=\"1\" type=\"text\">m00001</acp>可见</｜｜DSML｜｜ calls>";
		session.Session.AppendMessage(new UserMessage
		{
			Content = MessageContent.FromBlocks([new TextContent { Text = new string('u', 9000) + "<acp tokens=\"1\" type=\"text\">m00002</acp>问" }]),
			Timestamp = 1,
		});
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new TextContent { Text = body }],
			StopReason = StopReason.Stop,
			Timestamp = 2,
		});
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var entries = viewModel.Entries();
		var user = Assert.Single(entries, static entry => entry.Role == ChatRole.User);
		var assistant = Assert.Single(entries, static entry => entry.Role == ChatRole.Assistant);
		Assert.NotNull(user.Deferred);
		Assert.NotNull(assistant.Deferred);
		Assert.Equal(new string('u', 9000) + "问", user.Text);
		Assert.Equal(new string('a', 9000) + "\n可见", assistant.Text);
		Assert.DoesNotContain("GOAL_COMPLETE", assistant.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("DSML", assistant.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("<acp", assistant.Text, StringComparison.Ordinal);
		// 再次投影走同一批内容块，延迟来源按引用复用，不因每次 Entries 重解码。
		Assert.Same(assistant.Deferred, viewModel.Entries().Single(static entry => entry.Role == ChatRole.Assistant).Deferred);
	}

	[Fact]
	public void LongThinkingProjectionDefersTheStringAndFallsBackWhenMarkersExist()
	{
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = FakeStreams.Model("deepseek-v4.1-flash-1214"),
			StreamFn = _streams.Invoke,
			ThinkingLevel = "off",
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
		});
		var thinking = new string('t', 9000);
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content = [new ThinkingContent { Thinking = thinking }],
			StopReason = StopReason.Stop,
			Timestamp = 3,
		});
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "deepseek-v4.1-flash-1214",
			Content =
			[
				new ThinkingContent { Thinking = "  " },
				new ThinkingContent { Thinking = "<acp tokens=\"1\" type=\"text\">m00003</acp>思考" },
			],
			StopReason = StopReason.Stop,
			Timestamp = 4,
		});
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		var assistants = viewModel.Entries().Where(static entry => entry.Role == ChatRole.Assistant).ToArray();
		Assert.Equal(2, assistants.Length);
		var deferred = assistants[0];
		Assert.NotNull(deferred.DeferredThinking);
		Assert.Equal(9000, deferred.ThinkingLength);
		Assert.Equal(thinking, deferred.Thinking);
		Assert.Equal(thinking[..10], deferred.ThinkingSource.Slice(0, 10));
		Assert.True(deferred.ContainsThinking("tttt", StringComparison.Ordinal));
		Assert.Same(deferred.DeferredThinking, viewModel.Entries().Single(static entry => entry.Role == ChatRole.Assistant && entry.DeferredThinking is not null).DeferredThinking);

		var fallback = assistants[1];
		Assert.Null(fallback.DeferredThinking);
		Assert.Equal("思考", fallback.Thinking);
		Assert.True(fallback.ContainsThinking("思考", StringComparison.Ordinal));
	}

	[Fact]
	public void AppendedUserAfterDynamicSystemTailReusesEarlierRows()
	{
		using var session = NewSession();
		// 计划模式会在投影尾部生成动态 system 消息；它每次修订换新对象，
		// 不能因此把整段历史判成「前缀变了」而走全量重建。
		session.SetPlanMode(true);
		using var viewModel = new ChatViewModel();
		viewModel.Attach(session);

		session.Session.AppendMessage(new UserMessage { Content = MessageContent.FromText("first") });
		var firstRows = viewModel.Entries();
		var firstUser = Assert.Single(firstRows, static entry => entry.Role == ChatRole.User);
		Assert.IsType<SystemMessage>(session.Messages[^1]);

		session.Session.AppendMessage(new UserMessage { Content = MessageContent.FromText("second") });
		var secondRows = viewModel.Entries();
		var users = secondRows.Where(static entry => entry.Role == ChatRole.User).ToArray();
		Assert.Equal(["first", "second"], users.Select(static entry => entry.Text));
		Assert.Same(firstUser, users[0]);
	}

}
