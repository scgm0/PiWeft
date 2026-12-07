using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Compatibility;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 关联会话：子会话回合结束回报父会话、自动续跑额度与互相发消息。
[Collection("process-environment")]
public sealed class LinkedSessionTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-linked-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");

	public LinkedSessionTests()
	{
		Directory.CreateDirectory(_root);
		// 关系表落到 agent 目录：测试必须指到临时目录，不能写用户的 ~/.pi/agent。
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private CodingAgentSession CreateSession(ScriptedStreamFn stream, ILinkedSessionHost? host = null, string? sessionId = null) =>
		new(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = stream.Invoke,
			Session = SessionManager.InMemory(_root, sessionId),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
			Settings = new CodingAgentSettings(),
			LinkedSessionHost = host,
		});

	[Fact]
	public async Task StartSession_ReportsTheFinalReplyAndStartsAParentTurn()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("子会话把构建修好了。");
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);

		var started = await hub.StartAsync("修构建", "把构建修到全绿。");
		Assert.True(started.Ok, started.Text);
		Assert.Contains("\"sessionId\"", started.Text);

		var child = Assert.Single(host.Children);
		Assert.Equal("把构建修到全绿。", host.Contexts[0].Prompt);
		Assert.Contains("关联子会话", host.Contexts[0].SystemBrief);

		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));

		var link = Assert.Single(hub.Children);
		Assert.Equal("修构建", link.Title);
		Assert.Equal(LinkedSessionLink.Idle, link.State);
		Assert.Equal(1, link.TurnCount);
		Assert.Contains("子会话把构建修好了。", link.LastReport);

		// 回报自动拉起父会话的一轮；正文带上「这是子会话自述」的限定。
		var request = Assert.Single(parentStream.Requests);
		var report = Assert.IsType<UserMessage>(request.Single(message => message is UserMessage
		{
			CustomType: PiWeftProtocol.LinkedReportMessageType,
		}));
		Assert.Contains("子会话「修构建」结束了一轮。", report.Content.Text);
		Assert.Contains("这是子会话的自述", report.Content.Text);
		Assert.True(report.Display);

		child.Dispose();
	}

	[Fact]
	public async Task AutoContinue_StopsAtTheQuotaAndResetsOnUserPrompt()
	{
		var parentStream = new ScriptedStreamFn();
		for (var index = 0; index < LinkedSessionHub.MaxAutoContinue + 1; index++)
		{
			parentStream.EnqueueText($"父会话第 {index + 1} 次继续。");
		}

		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("第一轮完成。");
		for (var index = 0; index < LinkedSessionHub.MaxAutoContinue + 1; index++)
		{
			childStream.EnqueueText($"追加一轮 {index + 1}。");
		}

		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		Assert.True((await hub.StartAsync("跑长任务", "分多轮做完。")).Ok);
		var childId = Assert.Single(hub.Children).ChildSessionId;
		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));

		// 连续回报：前 6 次各拉起父会话一轮，第 7 次只记在关系表里。
		for (var turn = 2; turn <= LinkedSessionHub.MaxAutoContinue + 1; turn++)
		{
			var sent = await hub.SendAsync(childId, $"继续第 {turn} 轮。");
			Assert.True(sent.Ok, sent.Text);
			await WaitForReportsAsync(hub, turn);
			await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));
		}

		Assert.Equal(LinkedSessionHub.MaxAutoContinue, parentStream.Requests.Count);
		Assert.Equal(LinkedSessionHub.MaxAutoContinue + 1, Assert.Single(hub.Children).TurnCount);

		// 用户一说话额度清零：下一份回报又能拉起父会话。
		parent.PrepareInput("我来接手一下");
		var next = await hub.SendAsync(childId, "再跑一轮。");
		Assert.True(next.Ok, next.Text);
		await WaitForReportsAsync(hub, LinkedSessionHub.MaxAutoContinue + 2);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.Equal(LinkedSessionHub.MaxAutoContinue + 1, parentStream.Requests.Count);

		foreach (var child in host.Children)
		{
			child.Dispose();
		}
	}

	[Fact]
	public async Task SendToSession_DeliversToTheChildWithTheParentLabel()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("第一轮完成。");
		childStream.EnqueueText("补充要求也做完了。");
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		Assert.True((await hub.StartAsync("修构建", "把构建修到全绿。")).Ok);
		var childId = Assert.Single(hub.Children).ChildSessionId;
		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));

		var sent = await hub.SendAsync(childId, "顺便补一下文档。");
		Assert.True(sent.Ok, sent.Text);
		Assert.Contains("\"status\":\"sent\"", sent.Text);
		await WaitForReportsAsync(hub, 2);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));

		var request = childStream.Requests[^1];
		var message = Assert.IsType<UserMessage>(request.Last(item => item is UserMessage));
		Assert.Contains("来自父会话", message.Content.Text);
		Assert.Contains("顺便补一下文档。", message.Content.Text);

		var listed = hub.List();
		var children = Assert.IsType<JsonArray>(listed["children"]);
		Assert.Equal(childId, children[0]!["session_id"]!.GetValue<string>());

		foreach (var child in host.Children)
		{
			child.Dispose();
		}
	}

	[Fact]
	public async Task SendToSession_SteerReachesARunningChildBeforeItsNextRequest()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var childStream = new ScriptedStreamFn();
		childStream.Enqueue(model => GatedText(model, "第一轮完成。", gate.Task));
		childStream.EnqueueText("按提醒补完了。");
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		Assert.True((await hub.StartAsync("等提醒", "先跑第一轮。")).Ok);
		var childId = Assert.Single(hub.Children).ChildSessionId;
		var child = Assert.Single(host.Children);
		await Eventually.IsTrue(() => child.IsRunning, "子会话进入运行态");

		var sent = await hub.SendAsync(childId, "顺便检查 null。", MessageDeliveryMode.Steer);
		Assert.True(sent.Ok, sent.Text);
		Assert.Contains("\"status\":\"steered\"", sent.Text);
		Assert.Contains("\"mode\":\"steer\"", sent.Text);
		await Eventually.IsTrue(() => child.PendingQueues().Steering.Count > 0, "steer 进入子会话队列");

		gate.SetResult();
		await Eventually.IsTrue(() => childStream.Requests.Count >= 2, "steer 后子会话继续请求");
		Assert.Contains(childStream.Requests, request => request.Any(message =>
			message is UserMessage user &&
			user.Content.Text is { } text &&
			text.Contains("顺便检查 null", StringComparison.Ordinal)));

		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));
		foreach (var childSession in host.Children)
		{
			childSession.Dispose();
		}
	}

	[Fact]
	public async Task ReportClipsLongRepliesAndCollapsesBlankLines()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("第一段。\r\n\r\n\r\n第二段。" + new string('长', 600));
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		Assert.True((await hub.StartAsync("长回复", "写一份长报告。")).Ok);
		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));

		var report = Assert.Single(hub.Children).LastReport;
		Assert.NotNull(report);
		Assert.StartsWith("第一段。\n\n第二段。", report);
		Assert.Equal(LinkedSessionHub.ReportMaxChars + 1, report.Length);
		Assert.EndsWith("…", report);

		foreach (var child in host.Children)
		{
			child.Dispose();
		}
	}

	[Fact]
	public async Task ChildCanSendToItsParent()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		parentStream.EnqueueText("父会话收到子会话的消息。");
		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("第一轮完成。");
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		Assert.True((await hub.StartAsync("修构建", "把构建修到全绿。")).Ok);
		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));

		var child = Assert.Single(host.Children);
		var childHub = Assert.IsType<LinkedSessionHub>(child.Linked);
		var parentEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var subscription = parent.Subscribe(@event =>
		{
			if (@event is AgentEndEvent { WillRetry: false })
			{
				parentEnded.TrySetResult();
			}

			return ValueTask.CompletedTask;
		});

		var sent = await childHub.SendAsync(parent.Session.SessionId, "这一步需要你拍板。");
		Assert.True(sent.Ok, sent.Text);
		await parentEnded.Task.WaitAsync(TimeSpan.FromSeconds(5));

		var request = parentStream.Requests[^1];
		Assert.Contains(request, static message => message is UserMessage user &&
			(user.Content.Text ?? string.Empty).Contains("来自子会话", StringComparison.Ordinal) &&
			(user.Content.Text ?? string.Empty).Contains("这一步需要你拍板。", StringComparison.Ordinal));

		child.Dispose();
	}

	[Fact]
	public async Task OwnInitiativeRegistersACardAndNewSessionStartsTheChild()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("后续任务完成。");
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		var proposed = await hub.StartAsync("补测试", "给关联会话补一组测试。", LinkedSessionProposal.OwnInitiative);
		Assert.True(proposed.Ok, proposed.Text);
		Assert.Contains("\"status\":\"proposed\"", proposed.Text);
		Assert.Contains("\"proposalId\"", proposed.Text);
		Assert.Empty(host.Children);
		var proposal = Assert.Single(hub.Proposals);
		Assert.Equal(LinkedSessionProposal.Pending, proposal.Status);
		Assert.Equal(LinkedSessionProposal.OwnInitiative, proposal.Initiation);
		var listed = Assert.IsType<JsonArray>(hub.List()["proposals"]);
		Assert.Equal(proposal.Id, listed[0]!["proposal_id"]!.GetValue<string>());
		Assert.Equal(proposal.Id, listed[0]!["proposalId"]!.GetValue<string>());

		var answered = await hub.AnswerProposalAsync(proposal.Id, LinkedSessionAnswers.New);
		Assert.True(answered.Ok, answered.Text);
		var child = Assert.Single(host.Children);
		Assert.Equal(LinkedSessionProposal.Started, Assert.Single(hub.Proposals).Status);
		Assert.Equal(child.Session.SessionId, Assert.Single(hub.Children).ChildSessionId);

		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));
		child.Dispose();
	}

	[Fact]
	public async Task OfferWaitsForTheCardAndReturnsTheAnswerStatus()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("批准的会话做完了。");
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);

		// 先拒绝一个 offer。
		var declinedRun = hub.StartAsync("不要这个", "这件事先不做。", LinkedSessionProposal.Offer);
		var declined = await WaitForPendingProposalAsync(hub, 1);
		Assert.True((await hub.AnswerProposalAsync(declined.Id, LinkedSessionAnswers.Dismiss)).Ok);
		var declinedResult = await declinedRun.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.True(declinedResult.Ok, declinedResult.Text);
		Assert.Contains("\"status\":\"declined\"", declinedResult.Text);
		Assert.Empty(host.Children);

		// 再批准一个 offer：工具调用在用户点「新会话」后返回 started。
		var acceptedRun = hub.StartAsync("批准这个", "这件事值得开。", LinkedSessionProposal.Offer);
		var accepted = await WaitForPendingProposalAsync(hub, 1);
		Assert.True((await hub.AnswerProposalAsync(accepted.Id, LinkedSessionAnswers.New)).Ok);
		var acceptedResult = await acceptedRun.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.True(acceptedResult.Ok, acceptedResult.Text);
		Assert.Contains("\"status\":\"started\"", acceptedResult.Text);
		var child = Assert.Single(host.Children);
		Assert.Equal(LinkedSessionProposal.Started, hub.Proposals.Single(p => p.Id == accepted.Id).Status);

		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));
		child.Dispose();
	}

	[Fact]
	public async Task OwnInitiativeHereSendsTheBriefBackToTheParent()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话接手做。");
		var host = new FakeHost(_root);
		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);

		Assert.True((await hub.StartAsync("补文档", "补一段桌面文档。", LinkedSessionProposal.OwnInitiative)).Ok);
		var proposal = Assert.Single(hub.Proposals);
		var answered = await hub.AnswerProposalAsync(proposal.Id, LinkedSessionAnswers.Here);
		Assert.True(answered.Ok, answered.Text);
		Assert.Equal(LinkedSessionProposal.Here, hub.Proposals.Single().Status);

		var request = Assert.Single(parentStream.Requests);
		Assert.Contains(request, static message => message is UserMessage user &&
			(user.Content.Text ?? string.Empty).Contains("在这里做：补文档", StringComparison.Ordinal) &&
			(user.Content.Text ?? string.Empty).Contains("补一段桌面文档。", StringComparison.Ordinal));
	}

	[Fact]
	public async Task OfferIsExpiredWhenTheRunIsCancelled()
	{
		var host = new FakeHost(_root);
		using var parent = CreateSession(new ScriptedStreamFn(), host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		using var cancel = new CancellationTokenSource();
		cancel.CancelAfter(TimeSpan.FromMilliseconds(50));

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			hub.StartAsync("等不到回答", "没人会点这张卡。", LinkedSessionProposal.Offer, cancellationToken: cancel.Token));
		Assert.Equal(LinkedSessionProposal.Expired, Assert.Single(hub.Proposals).Status);
		Assert.Empty(host.Children);
	}

	private static async Task<LinkedSessionProposal> WaitForPendingProposalAsync(LinkedSessionHub hub, int count)
	{
		for (var attempt = 0; attempt < 400; attempt++)
		{
			var pending = hub.Proposals.Where(static proposal => proposal.Status == LinkedSessionProposal.Pending).ToArray();
			if (pending.Length >= count)
			{
				return pending[^1];
			}

			await Task.Delay(10);
		}

		throw new TimeoutException("pending proposal did not appear");
	}

	[Fact]
	public void WithoutAHostTheLinkedToolsAreNotRegistered()
	{
		using var session = CreateSession(new ScriptedStreamFn());

		Assert.Null(session.Linked);
		Assert.DoesNotContain(session.Tools, tool => LinkedSessionsTool.IsName(tool.Name));
	}

	[Fact]
	public void WithAHostTheLinkedToolsAreRegistered()
	{
		var host = new FakeHost(_root);
		using var session = CreateSession(new ScriptedStreamFn(), host);

		Assert.NotNull(session.Linked);
		Assert.Contains(session.Tools, static tool => tool.Name == LinkedSessionsTool.StartName);
		Assert.Contains(session.Tools, static tool => tool.Name == LinkedSessionsTool.SendName);
		Assert.Contains(session.Tools, static tool => tool.Name == LinkedSessionsTool.ListName);
	}

	private static AssistantMessageEventStream GatedText(Model model, string text, Task gate)
	{
		var stream = new AssistantMessageEventStream();
		_ = Task.Run(async () =>
		{
			var blank = ScriptedSessions.Blank(model);
			var message = blank with
			{
				Content = [new TextContent { Text = text }],
				StopReason = StopReason.Stop,
				Usage = new Usage { Input = 10, Output = 5, TotalTokens = 15 },
			};

			stream.Push(new StartEvent { Partial = blank });
			stream.Push(new TextStartEvent { ContentIndex = 0, Partial = message });
			await gate.ConfigureAwait(false);
			stream.Push(new TextDeltaEvent { ContentIndex = 0, Delta = text, Partial = message });
			stream.Push(new TextEndEvent { ContentIndex = 0, Content = text, Partial = message });
			stream.Push(new DoneEvent { Reason = StopReason.Stop, Partial = message });
		});

		return stream;
	}

	private static async Task WaitForReportsAsync(LinkedSessionHub hub, int turns)
	{
		if (hub.Children.Any(link => link.TurnCount >= turns))
		{
			return;
		}

		var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		void Check()
		{
			if (hub.Children.Any(link => link.TurnCount >= turns))
			{
				completion.TrySetResult();
			}
		}

		hub.Changed += Check;
		try
		{
			Check();
			await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
		}
		finally
		{
			hub.Changed -= Check;
		}
	}

	private sealed class FakeHost(string root) : ILinkedSessionHost
	{
		public Queue<ScriptedStreamFn> Streams { get; } = new();

		public List<CodingAgentSession> Children { get; } = [];

		public List<LinkedSessionStartContext> Contexts { get; } = [];

		public List<LinkedSessionReopenContext> ReopenContexts { get; } = [];

		/// 子会话落不落盘：跨重启重开的测试要它有真的会话文件。
		public bool Persist { get; init; }

		public int ReopenCount => ReopenContexts.Count;

		public Task<CodingAgentSession?> CreateChildAsync(
			LinkedSessionStartContext context,
			CancellationToken cancellationToken)
		{
			if (Streams.Count == 0)
			{
				throw new InvalidOperationException("no scripted child stream");
			}

			var stream = Streams.Dequeue();
			var child = new CodingAgentSession(new CodingAgentSessionOptions
			{
				Cwd = root,
				Model = ScriptedSessions.Model(),
				StreamFn = stream.Invoke,
				Session = Persist
					? SessionManager.Create(root, Path.Combine(root, "children"))
					: SessionManager.InMemory(root),
				Persist = Persist,
				Skills = [],
				PromptTemplates = [],
				Settings = new CodingAgentSettings(),
				LinkedSessionHost = this,
				LinkedParent = context.Parent,
				LinkedParentTitle = context.ParentTitle,
			});
			Children.Add(child);
			Contexts.Add(context);
			return Task.FromResult<CodingAgentSession?>(child);
		}

		public Task<CodingAgentSession?> ReopenChildAsync(
			LinkedSessionReopenContext context,
			CancellationToken cancellationToken)
		{
			ReopenContexts.Add(context);
			if (!File.Exists(context.SessionFile))
			{
				return Task.FromResult<CodingAgentSession?>(null);
			}

			var stream = Streams.Count > 0 ? Streams.Dequeue() : new ScriptedStreamFn();
			var manager = SessionManager.Open(context.SessionFile);
			var child = new CodingAgentSession(new CodingAgentSessionOptions
			{
				Cwd = manager.Cwd,
				Model = ScriptedSessions.Model(),
				StreamFn = stream.Invoke,
				Session = manager,
				Persist = true,
				Skills = [],
				PromptTemplates = [],
				Settings = new CodingAgentSettings(),
				LinkedSessionHost = this,
				LinkedParent = context.Parent,
				LinkedParentTitle = context.ParentTitle,
			});
			Children.Add(child);
			return Task.FromResult<CodingAgentSession?>(child);
		}
	}

	[Fact]
	public async Task OwnInitiativeProposalCanBeStartedByProposalId()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("第二个任务完成。");
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		var proposed = await hub.StartAsync("补文档", "补一段桌面文档。", LinkedSessionProposal.OwnInitiative);
		Assert.True(proposed.Ok, proposed.Text);
		var proposal = Assert.Single(hub.Proposals);

		// PiDeck 0.12 的 start_session { proposal_id }：不再重复给 title/prompt。
		var started = await hub.StartAsync(null, string.Empty, LinkedSessionProposal.OwnInitiative, proposal.Id);

		Assert.True(started.Ok, started.Text);
		Assert.Contains("\"status\":\"started\"", started.Text);
		Assert.Contains("\"sessionId\"", started.Text);
		Assert.Equal(LinkedSessionProposal.Started, Assert.Single(hub.Proposals).Status);
		Assert.Single(host.Children);

		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));
		host.Children[0].Dispose();
	}

	[Fact]
	public async Task RelationshipsAndProposalsSurviveARestart()
	{
		var parentStream = new ScriptedStreamFn();
		parentStream.EnqueueText("父会话收到回报。");
		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("子会话做完了一轮。");
		var host = new FakeHost(_root);
		host.Streams.Enqueue(childStream);

		string sessionId;
		using (var parent = CreateSession(parentStream, host))
		{
			sessionId = parent.Session.SessionId;
			var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
			Assert.True((await hub.StartAsync("修构建", "把构建修到全绿。")).Ok);
			Assert.True((await hub.StartAsync("补文档", "补一段桌面文档。", LinkedSessionProposal.OwnInitiative)).Ok);
			await WaitForReportsAsync(hub, 1);
			await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));
		}

		Assert.True(File.Exists(Path.Combine(_root, "agent", "linked-sessions.json")));

		// 重启：关系与待决定提议都要回来；子会话没有活运行时，状态按 stopped 恢复。
		using var reopened = CreateSession(new ScriptedStreamFn(), host, sessionId);
		var restored = Assert.IsType<LinkedSessionHub>(reopened.Linked);
		var child = Assert.Single(restored.Children);
		Assert.Equal("修构建", child.Title);
		Assert.Equal(LinkedSessionLink.Stopped, child.State);
		Assert.Equal(1, child.TurnCount);
		Assert.Contains("子会话做完了一轮。", child.LastReport);
		var proposal = Assert.Single(restored.Proposals);
		Assert.Equal("补文档", proposal.Title);
		Assert.Equal(LinkedSessionProposal.OwnInitiative, proposal.Initiation);
	}

	[Fact]
	public async Task SendToSession_ReopensAChildThatOnlyExistsOnDisk()
	{
		var parentStream = new ScriptedStreamFn();
		for (var index = 0; index < 3; index++)
		{
			parentStream.EnqueueText("父会话收到回报。");
		}

		var firstStream = new ScriptedStreamFn();
		firstStream.EnqueueText("第一轮完成。");
		var secondStream = new ScriptedStreamFn();
		secondStream.EnqueueText("重开之后又做完一轮。");
		var host = new FakeHost(_root) { Persist = true };
		host.Streams.Enqueue(firstStream);

		using var parent = CreateSession(parentStream, host);
		var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
		Assert.True((await hub.StartAsync("修构建", "把构建修到全绿。")).Ok);
		var link = Assert.Single(hub.Children);
		var childId = link.ChildSessionId;
		Assert.NotNull(link.ChildSessionFile);
		await WaitForReportsAsync(hub, 1);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));

		// 模拟进程重启：活会话没了，只剩关系表与会话文件。
		hub.NoteChildClosed(childId);
		Assert.Equal(LinkedSessionLink.Stopped, Assert.Single(hub.Children).State);

		host.Streams.Enqueue(secondStream);
		var sent = await hub.SendAsync(childId, "接着补文档。");
		Assert.True(sent.Ok, sent.Text);
		Assert.Equal(1, host.ReopenCount);
		Assert.Equal(childId, host.ReopenContexts[0].ChildSessionId);

		await WaitForReportsAsync(hub, 2);
		await hub.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));

		var reopened = Assert.Single(hub.Children);
		Assert.Equal(LinkedSessionLink.Idle, reopened.State);
		Assert.Equal(2, reopened.TurnCount);
		Assert.Contains("重开之后又做完一轮。", reopened.LastReport);
		host.Children[^1].Dispose();
	}

	[Fact]
	public async Task RestoredProposalCanStillBeStarted()
	{
		var host = new FakeHost(_root);
		string proposalId;
		string sessionId;
		using (var parent = CreateSession(new ScriptedStreamFn(), host))
		{
			sessionId = parent.Session.SessionId;
			var hub = Assert.IsType<LinkedSessionHub>(parent.Linked);
			Assert.True((await hub.StartAsync("补测试", "补一组测试。", LinkedSessionProposal.OwnInitiative)).Ok);
			proposalId = Assert.Single(hub.Proposals).Id;
		}

		var childStream = new ScriptedStreamFn();
		childStream.EnqueueText("补好了。");
		host.Streams.Enqueue(childStream);
		using var reopened = CreateSession(new ScriptedStreamFn(), host, sessionId);
		var restored = Assert.IsType<LinkedSessionHub>(reopened.Linked);

		var started = await restored.StartAsync(null, string.Empty, LinkedSessionProposal.OwnInitiative, proposalId);

		Assert.True(started.Ok, started.Text);
		Assert.Contains("\"status\":\"started\"", started.Text);
		Assert.Single(host.Children);
		await WaitForReportsAsync(restored, 1);
		await restored.DeliveryBarrier.WaitAsync(TimeSpan.FromSeconds(5));
		host.Children[0].Dispose();
	}

	[Fact]
	public void ExpiredProposalsAreNotRestored()
	{
		var directory = Path.Combine(_root, "agent");
		Directory.CreateDirectory(directory);
		var created = DateTimeOffset.UtcNow.AddDays(-8).ToUnixTimeMilliseconds();
		File.WriteAllText(
			Path.Combine(directory, "linked-sessions.json"),
			$$"""
			{"links":[],"proposals":[{"id":"old","parentSessionId":"parent","title":"旧提议","prompt":"p","initiation":"own_initiative","status":"pending","createdAt":{{created}}}]}
			""");

		var snapshot = LinkedSessionStore.Load(directory);

		Assert.Empty(snapshot.Proposals);
	}
}
