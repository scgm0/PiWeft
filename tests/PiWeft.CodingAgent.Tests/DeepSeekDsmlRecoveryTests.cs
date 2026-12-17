using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.Compatibility;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

[Collection("process-environment")]
public sealed class DeepSeekDsmlRecoveryTests : IDisposable
{
	private const string Residue = "</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>";
	private const string BareXmlLeak =
		"<invoke name=\"computer_read\">\n<parameter name=\"action\">screenshot</parameter>\n</invoke>";
	private const string DeepSeekModel = "deepseek-v4.1-flash-1214";

	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-dsml-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir;

	public DeepSeekDsmlRecoveryTests()
	{
		Directory.CreateDirectory(_root);
		_previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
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

	private string SessionsDir => Path.Combine(_root, "sessions");

	private CodingAgentSession CreateSession(ScriptedStreamFn script, string modelId = DeepSeekModel) =>
		new(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(modelId),
			StreamFn = script.Invoke,
			Session = SessionManager.Create(_root, SessionsDir),
			Skills = [],
		});

	[Fact]
	public async Task LeakResponseIsStrippedAndModelIsNudgedToReissue()
	{
		var script = new ScriptedStreamFn();
		script.Enqueue(model => LeakStream(model, thinking: "先想一下"));
		script.EnqueueText("好了");
		using var session = CreateSession(script);

		await session.PromptAsync("hi");

		Assert.Equal(2, script.Requests.Count);
		var firstReply = session.Messages.OfType<AssistantMessage>().First();
		Assert.DoesNotContain("DSML", ReplyText(firstReply));
		Assert.Single(firstReply.Content.OfType<ThinkingContent>());
		Assert.Empty(firstReply.Content.OfType<TextContent>());

		var nudge = Assert.Single(script.Requests[1].OfType<UserMessage>(), user => user.CustomType == PiWeftProtocol.DsmlLeakContinueRole);
		Assert.False(nudge.Display);
		Assert.StartsWith("Tool call failed:", nudge.Content.Text);
		Assert.DoesNotContain(script.Requests[1].OfType<AssistantMessage>(), assistant => ReplyText(assistant).Contains("DSML", StringComparison.Ordinal));
		Assert.Equal("好了", ReplyText(session.Messages.OfType<AssistantMessage>().Last()));

		// 续轮结束后长提示缩成一句短收尾，不长期占用上下文。
		var retired = Assert.Single(session.Messages.OfType<UserMessage>(), user => user.CustomType == PiWeftProtocol.DsmlLeakContinueRole);
		Assert.Equal("[Malformed DeepSeek DSML tool-call markup was removed from the previous reply.]", retired.Content.Text);
	}

	[Fact]
	public async Task ConsecutiveLeaksAreNudgedAtMostTwice()
	{
		var script = new ScriptedStreamFn();
		script.Enqueue(model => LeakStream(model));
		script.Enqueue(model => LeakStream(model));
		script.Enqueue(model => LeakStream(model));
		using var session = CreateSession(script);

		await session.PromptAsync("hi");

		Assert.Equal(3, script.Requests.Count);
		var replies = session.Messages.OfType<AssistantMessage>().ToList();
		Assert.Equal(3, replies.Count);
		Assert.All(replies, reply => Assert.DoesNotContain("DSML", ReplyText(reply)));
		Assert.All(replies, reply => Assert.Empty(reply.Content));
	}

	[Fact]
	public async Task DsmlInsideCodeFenceIsKeptAndDoesNotTriggerNudge()
	{
		var script = new ScriptedStreamFn();
		const string text = "示例：\n```\n</｜｜DSML｜｜ invoke>\n</｜｜DSML｜｜ calls>\n```\n完毕。";
		script.EnqueueText(text);
		using var session = CreateSession(script);

		await session.PromptAsync("hi");

		Assert.Single(script.Requests);
		var reply = session.Messages.OfType<AssistantMessage>().Single();
		Assert.Equal(text, ReplyText(reply));
	}

	[Fact]
	public async Task NonDeepSeekModelKeepsTextAndDoesNotNudge()
	{
		var script = new ScriptedStreamFn();
		script.EnqueueText(Residue);
		using var session = CreateSession(script, "test-model");

		await session.PromptAsync("hi");

		Assert.Single(script.Requests);
		var reply = session.Messages.OfType<AssistantMessage>().Single();
		Assert.Equal(Residue, ReplyText(reply));
		Assert.DoesNotContain(session.Messages.OfType<UserMessage>(), user => user.CustomType == PiWeftProtocol.DsmlLeakContinueRole);
	}

	[Fact]
	public async Task ExistingHistoryDsmlIsRemovedFromRequests()
	{
		var script = new ScriptedStreamFn();
		script.EnqueueText("正常回复");
		using var session = CreateSession(script);
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = DeepSeekModel,
			Content = [new ThinkingContent { Thinking = "旧思考" }, new TextContent { Text = Residue }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		});

		await session.PromptAsync("继续");

		var request = script.Requests[0];
		var old = request.OfType<AssistantMessage>().Single(assistant => assistant.Content.OfType<ThinkingContent>().Any(thinking => thinking.Thinking == "旧思考"));
		Assert.Empty(old.Content.OfType<TextContent>());
		Assert.DoesNotContain(request.OfType<AssistantMessage>(), assistant => ReplyText(assistant).Contains("DSML", StringComparison.Ordinal));
		Assert.Contains(session.Messages.OfType<AssistantMessage>(), assistant => ReplyText(assistant).Contains("DSML", StringComparison.Ordinal));
	}

	[Fact]
	public async Task VirtualModelRoutePropagatesDsmlStripped()
	{
		var physical = ScriptedSessions.Model(DeepSeekModel);
		var registry = new ModelRegistry();
		registry.Add(physical);
		var definition = new VirtualModelDefinition
		{
			Provider = "router",
			Id = "auto",
			Name = "Auto",
			ThinkingLevels = [ThinkingLevels.Off, ThinkingLevels.High],
			Route = (request, _) =>
			{
				Assert.Equal(VirtualRouteReason.User, request.Reason);
				return Task.FromResult(new VirtualModelRoute
				{
					Model = physical,
					ThinkingLevel = ThinkingLevels.High,
				});
			},
		};
		registry.AddVirtual(definition);
		var virtualModel = registry.Get("router", "auto")!;
		var script = new ScriptedStreamFn();
		script.Enqueue(model => LeakStream(model));
		script.EnqueueText("修好了");
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = virtualModel,
			StreamFn = script.Invoke,
			Registry = registry,
			Session = SessionManager.Create(_root, SessionsDir),
			Skills = [],
		});

		await session.PromptAsync("hi");

		Assert.Equal(2, script.Requests.Count);
		Assert.Contains(script.Requests[1].OfType<UserMessage>(), user => user.CustomType == PiWeftProtocol.DsmlLeakContinueRole);
		Assert.Equal("修好了", ReplyText(session.Messages.OfType<AssistantMessage>().Last()));
	}

	[Fact]
	public async Task BareXmlLeakResponseIsStrippedAndModelIsNudgedToReissue()
	{
		var script = new ScriptedStreamFn();
		var leak = "LT 已重启（PID 252252，窗口 0x04c00003）。截图看画面。\n\n" + BareXmlLeak;
		script.Enqueue(model => LeakStream(model, leak, thinking: "先想一下"));
		script.EnqueueText("好了");
		using var session = CreateSession(script);

		await session.PromptAsync("hi");

		Assert.Equal(2, script.Requests.Count);
		var firstReply = session.Messages.OfType<AssistantMessage>().First();
		Assert.Equal("LT 已重启（PID 252252，窗口 0x04c00003）。截图看画面。", ReplyText(firstReply));
		Assert.Single(firstReply.Content.OfType<ThinkingContent>());
		Assert.Single(firstReply.Content.OfType<TextContent>());

		var nudge = Assert.Single(script.Requests[1].OfType<UserMessage>(), user => user.CustomType == PiWeftProtocol.DsmlLeakContinueRole);
		Assert.False(nudge.Display);
		Assert.StartsWith("Tool call failed:", nudge.Content.Text);
		Assert.DoesNotContain(script.Requests[1].OfType<AssistantMessage>(), assistant => ReplyText(assistant).Contains("<invoke", StringComparison.Ordinal));
		Assert.Equal("好了", ReplyText(session.Messages.OfType<AssistantMessage>().Last()));
	}

	[Fact]
	public async Task BareXmlLeakInsideCodeFenceIsKeptAndDoesNotTriggerNudge()
	{
		var script = new ScriptedStreamFn();
		var text = "示例：\n```\n" + BareXmlLeak + "\n```\n完毕。";
		script.EnqueueText(text);
		using var session = CreateSession(script);

		await session.PromptAsync("hi");

		Assert.Single(script.Requests);
		var reply = session.Messages.OfType<AssistantMessage>().Single();
		Assert.Equal(text, ReplyText(reply));
		Assert.DoesNotContain(session.Messages.OfType<UserMessage>(), user => user.CustomType == PiWeftProtocol.DsmlLeakContinueRole);
	}

	[Fact]
	public async Task ExistingHistoryBareXmlIsRemovedFromRequests()
	{
		var script = new ScriptedStreamFn();
		script.EnqueueText("正常回复");
		using var session = CreateSession(script);
		session.Session.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = DeepSeekModel,
			Content = [new ThinkingContent { Thinking = "旧思考" }, new TextContent { Text = "前文\n\n" + BareXmlLeak }],
			StopReason = StopReason.Stop,
			Timestamp = 1,
		});

		await session.PromptAsync("继续");

		var request = script.Requests[0];
		var old = request.OfType<AssistantMessage>().Single(assistant => assistant.Content.OfType<ThinkingContent>().Any(thinking => thinking.Thinking == "旧思考"));
		Assert.Equal("前文", Assert.Single(old.Content.OfType<TextContent>()).Text);
		Assert.DoesNotContain(request.OfType<AssistantMessage>(), assistant => ReplyText(assistant).Contains("<invoke", StringComparison.Ordinal));
		Assert.Contains(session.Messages.OfType<AssistantMessage>(), assistant => ReplyText(assistant).Contains("<invoke", StringComparison.Ordinal));
	}

	private static AssistantMessageEventStream LeakStream(Model model, string text = Residue, string? thinking = null)
	{
		var blank = ScriptedSessions.Blank(model);
		List<ContentBlock> content = [];
		if (thinking is not null)
		{
			content.Add(new ThinkingContent { Thinking = thinking });
		}

		content.Add(new TextContent { Text = text });
		var message = blank with { Content = content, StopReason = StopReason.Stop };
		var index = content.Count - 1;
		var stream = new AssistantMessageEventStream();
		stream.Push(new StartEvent { Partial = blank });
		stream.Push(new TextStartEvent { ContentIndex = index, Partial = message });
		stream.Push(new TextDeltaEvent { ContentIndex = index, Delta = text, Partial = message });
		stream.Push(new TextEndEvent { ContentIndex = index, Content = text, Partial = message });
		stream.Push(new DoneEvent { Reason = StopReason.Stop, Partial = message });
		return stream;
	}

	private static string ReplyText(AssistantMessage message)
	{
		List<string> parts = [];
		foreach (var block in message.Content)
		{
			if (block is TextContent text)
			{
				parts.Add(text.Text);
			}
		}

		return string.Concat(parts);
	}
}
