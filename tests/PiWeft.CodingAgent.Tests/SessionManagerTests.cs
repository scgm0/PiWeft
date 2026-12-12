using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public class SessionManagerTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-sessions-" + Guid.NewGuid().ToString("N")[..8]);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private string SessionDir => Path.Combine(_root, "sessions");

	private static string UserText(Message message) =>
		Assert.IsType<UserMessage>(message).Content.Text ?? string.Empty;

	[Fact]
	public void Create_WritesPiCompatibleHeaderAndFileName()
	{
		var now = new DateTimeOffset(2026, 10, 12, 3, 53, 32, 360, TimeSpan.Zero);
		var manager = SessionManager.Create("/workspace/project", SessionDir, id: "01a12e3e-87c8-7569-a0de-3e85a3ed2265", now: now);

		var fileName = Path.GetFileName(manager.SessionFile!);
		Assert.Equal("2026-10-12T03-53-32-360Z_01a12e3e-87c8-7569-a0de-3e85a3ed2265.jsonl", fileName);

		var firstLine = File.ReadLines(manager.SessionFile!).First();
		var obj = JsonNode.Parse(firstLine)!.AsObject();
		Assert.Equal("session", obj["type"]!.GetValue<string>());
		Assert.Equal(3, obj["version"]!.GetValue<int>());
		Assert.Equal("01a12e3e-87c8-7569-a0de-3e85a3ed2265", obj["id"]!.GetValue<string>());
		Assert.Equal("/workspace/project", obj["cwd"]!.GetValue<string>());
		Assert.Equal("2026-10-12T03:53:32.360Z", obj["timestamp"]!.GetValue<string>());
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	public void Open_FallsBackToProcessCwdWhenHeaderCwdIsBlank(string cwd)
	{
		Directory.CreateDirectory(_root);
		var path = Path.Combine(_root, "external.jsonl");
		var header = new SessionHeader
		{
			Id = "external-1",
			Timestamp = "2026-10-19T16:52:43.514Z",
			Cwd = cwd,
		};
		File.WriteAllText(path, SessionJson.Serialize(header) + "\n");

		var manager = SessionManager.Open(path);

		Assert.Equal(Path.GetFullPath(Environment.CurrentDirectory), manager.Cwd);
	}

	[Fact]
	public void Open_UsesExplicitFallbackWhenHeaderCwdIsBlank()
	{
		Directory.CreateDirectory(_root);
		var path = Path.Combine(_root, "external-fallback.jsonl");
		File.WriteAllText(path, SessionJson.Serialize(new SessionHeader
		{
			Id = "external-2",
			Timestamp = "2026-10-19T16:52:43.514Z",
			Cwd = string.Empty,
		}) + "\n");

		var manager = SessionManager.Open(path, cwdFallback: Path.Combine(_root, "project"));

		Assert.Equal(Path.GetFullPath(Path.Combine(_root, "project")), manager.Cwd);
	}

	[Fact]
	public void EntrySnapshotsStayStableWhileMoreEntriesArrive()
	{
		var manager = SessionManager.InMemory(_root);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("one") });
		var first = manager.Entries;
		var count = first.Count;

		// 没变化时同一个实例：切面每轮都会读它。
		Assert.Same(first, manager.Entries);

		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("two") });
		var second = manager.Entries;

		Assert.Equal(count + 1, second.Count);
		// 发出去的快照不被后续追加改写。
		Assert.Equal(count, first.Count);
		Assert.NotSame(first, second);
	}

	[Fact]
	public void AppendMessage_WritesEntriesWithTreeLinks()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);

		var user = manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 });
		var assistant = manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "anthropic",
			Model = "claude-sonnet-4-5",
			Content = [new TextContent { Text = "hello" }],
			StopReason = StopReason.Stop,
			Timestamp = 2,
		});

		var lines = File.ReadAllLines(manager.SessionFile!);
		Assert.Equal(3, lines.Length);

		var userEntry = JsonNode.Parse(lines[1])!.AsObject();
		Assert.Equal("message", userEntry["type"]!.GetValue<string>());
		Assert.Equal(user, userEntry["id"]!.GetValue<string>());
		Assert.True(userEntry.ContainsKey("parentId"));
		Assert.Null(userEntry["parentId"]);
		Assert.Equal("hi", userEntry["message"]!["content"]!.GetValue<string>());

		var assistantEntry = JsonNode.Parse(lines[2])!.AsObject();
		Assert.Equal(user, assistantEntry["parentId"]!.GetValue<string>());
		Assert.Equal(assistant, assistantEntry["id"]!.GetValue<string>());
		Assert.Equal("assistant", assistantEntry["message"]!["role"]!.GetValue<string>());
		Assert.Equal("stop", assistantEntry["message"]!["stopReason"]!.GetValue<string>());
	}

	[Fact]
	public void Open_DefersImageBytesUntilRequested()
	{
		var payload = new byte[64 * 1024];
		new Random(11).NextBytes(payload);
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		manager.AppendMessage(new UserMessage
		{
			Content = MessageContent.FromBlocks([
				new TextContent { Text = "look" },
				ImageContent.FromBytes(payload, "image/png"),
			]),
		});

		var reopened = SessionManager.Open(manager.SessionFile!);
		var image = Assert.IsType<ImageContent>(Assert.Single(
			Assert.IsType<UserMessage>(Assert.IsType<SessionMessageEntry>(reopened.Entries[0]).Message).Content.Blocks!.OfType<ImageContent>()));

		// 解析时只记位置；删掉文件后读不到字节，证明没有被提前解出来常驻。
		Assert.True(image.IsByteBacked);
		Assert.True(image.TryGetByteArray(out var bytes));
		Assert.Equal(payload, bytes);
		File.Delete(manager.SessionFile!);
		Assert.False(image.TryGetByteArray(out _));
	}

	[Fact]
	public void Append_ReleasesImageBytesAfterPersist()
	{
		var payload = new byte[64 * 1024];
		new Random(12).NextBytes(payload);
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		var image = ImageContent.FromBytes(payload, "image/png");
		var textImage = new ImageContent { Data = Convert.ToBase64String(payload), MimeType = "image/png" };
		manager.AppendMessage(new UserMessage
		{
			Content = MessageContent.FromBlocks([image, textImage]),
		});

		Assert.True(image.TryGetByteArray(out var bytes));
		Assert.Equal(payload, bytes);
		Assert.True(textImage.TryGetByteArray(out bytes));
		Assert.Equal(payload, bytes);
		Assert.True(manager.PersistBufferCapacity <= 64 * 1024);

		// 现场消息也改成按需读文件：文件挪走后原对象读不到字节，证明 append 后没有继续常驻。
		File.Move(manager.SessionFile!, manager.SessionFile + ".bak");
		Assert.False(image.TryGetByteArray(out _));
		Assert.False(textImage.TryGetByteArray(out _));
	}

	[Fact]
	public void Append_CleansEchoesButKeepsToolArguments()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		manager.AppendMessage(new AssistantMessage
		{
			Api = "test",
			Provider = "test",
			Model = "m",
			Content =
			[
				new TextContent { Text = "<acp tokens=\"1\" type=\"text\">m00001</acp>\nanswer" },
				new ToolCall
				{
					Id = "c1",
					Name = "bash",
					Arguments = new JsonObject { ["command"] = "echo <acp x>raw</acp>" },
				},
			],
			StopReason = StopReason.ToolUse,
			Timestamp = 1,
		});

		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "bash",
			Content = [new TextContent { Text = "literal <acp tokens=\"1\">m00001</acp> output" }],
			Timestamp = 2,
		});

		var reopened = SessionManager.Open(manager.SessionFile!);
		var messages = reopened.BuildProjectedMessages();
		var assistant = Assert.IsType<AssistantMessage>(messages[0]);
		Assert.Equal("answer", Assert.IsType<TextContent>(assistant.Content[0]).Text);
		Assert.Equal(
			"echo <acp x>raw</acp>",
			Assert.IsType<ToolCall>(assistant.Content[1]).Arguments["command"]!.GetValue<string>());
		Assert.Equal(
			"literal <acp tokens=\"1\">m00001</acp> output",
			Assert.IsType<TextContent>(Assert.IsType<ToolResultMessage>(messages[1]).Content[0]).Text);
	}

	[Fact]
	public void ToSessionInfo_CarriesTheLastSessionNameAndTheFirstHumanMessage()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		// 机器派生的用户消息不该当标题：首条 authored 的才是 FirstMessage。
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("machine text"), Timestamp = 1, CustomType = "subagent" });
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("human text"), Timestamp = 2 });
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "anthropic",
			Model = "m",
			Content = [new TextContent { Text = "reply" }],
			Timestamp = 3,
		});
		manager.AppendSessionInfo("First name");
		manager.AppendSessionInfo("Second name");

		var info = SessionManager.Open(manager.SessionFile!).ToSessionInfo();

		Assert.Equal("Second name", info.Name);
		Assert.Equal("human text", info.FirstMessage);
		Assert.Equal(3, info.MessageCount);
		Assert.Contains("machine text", info.AllMessagesText, StringComparison.Ordinal);
		Assert.True(info.Modified > DateTimeOffset.UnixEpoch);
	}

	[Fact]
	public void Open_RoundTripsEveryEntryType()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("hello"), Timestamp = 1 });
		manager.AppendMessage(new AssistantMessage
		{
			Api = "anthropic-messages",
			Provider = "anthropic",
			Model = "m",
			Content = [new ToolCall { Id = "c1", Name = "read", Arguments = new JsonObject { ["path"] = "a" } }],
			StopReason = StopReason.ToolUse,
			Usage = new Usage { Input = 5, Output = 2, TotalTokens = 7 },
			Timestamp = 2,
		});
		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "c1",
			ToolName = "read",
			Content = [new TextContent { Text = "contents" }],
			Timestamp = 3,
		});
		manager.AppendModelChange("openai", "gpt-5");
		manager.AppendThinkingLevelChange("high");
		manager.AppendUsage("cache_warm", "anthropic", "m", new Usage { Input = 1, TotalTokens = 1 }, "warm");
		manager.AppendCustom("my-ext", new JsonObject { ["count"] = 42 });
		manager.AppendSessionInfo("Refactor auth");
		manager.AppendLabelChange(manager.Entries[0].Id, "checkpoint-1");

		var reopened = SessionManager.Open(manager.SessionFile!);

		Assert.Equal(SessionFormat.CurrentVersion, reopened.Header!.Version);
		Assert.Equal("/tmp/p", reopened.Header.Cwd);
		Assert.Equal("Refactor auth", reopened.SessionName());
		Assert.Equal("checkpoint-1", reopened.Labels[reopened.Entries[0].Id]);

		var kinds = reopened.Entries.Select(entry => entry.Type).ToList();
		Assert.Equal(
			["message", "message", "message", "model_change", "thinking_level_change", "usage", "custom", "session_info", "label"],
			kinds);

		var toolResult = Assert.IsType<ToolResultMessage>(Assert.IsType<SessionMessageEntry>(reopened.Entries[2]).Message);
		Assert.Equal("c1", toolResult.ToolCallId);
		Assert.Equal("contents", Assert.IsType<TextContent>(toolResult.Content[0]).Text);

		var usage = Assert.IsType<UsageEntry>(reopened.Entries[5]);
		Assert.Equal("cache_warm", usage.Kind);
		Assert.Equal("warm", usage.Note);
		Assert.Equal(1, usage.Usage.TotalTokens);

		var model = reopened.BuildSessionContext().Model;
		Assert.Equal(("openai", "gpt-5"), model);
		Assert.Equal("high", reopened.BuildSessionContext().ThinkingLevel);
	}

	[Fact]
	public void BuildContextEntries_HonorsCompaction()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("one"), Timestamp = 1 });
		manager.AppendMessage(new AssistantMessage { Api = "a", Provider = "p", Model = "m", Timestamp = 2 });
		var kept = manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("two"), Timestamp = 3 });

		// Everything before "two" is summarized away; "two" is the first kept entry.
		manager.AppendCompaction("earlier conversation", kept, 1000);

		var entries = manager.BuildContextEntries();

		Assert.Equal(2, entries.Count);
		Assert.IsType<CompactionEntry>(entries[0]);
		Assert.Equal("two", UserText(Assert.IsType<SessionMessageEntry>(entries[1]).Message));

		var context = manager.BuildSessionContext();
		Assert.Equal(2, context.Messages.Count);
		var summary = Assert.IsType<UserMessage>(context.Messages[0]);
		Assert.Contains("earlier conversation", summary.Content.Text);
		Assert.Contains("<summary>", summary.Content.Text);
	}

	[Fact]
	public void BuildContextEntries_DropsOlderCompactionsInTheKeptRange()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		var one = manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("one"), Timestamp = 1 });
		manager.AppendMessage(new AssistantMessage { Api = "a", Provider = "p", Model = "m", Timestamp = 2 });
		manager.AppendCompaction("first summary", one, 100);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("two"), Timestamp = 3 });
		manager.AppendMessage(new AssistantMessage { Api = "a", Provider = "p", Model = "m", Timestamp = 4 });

		// 第二次压缩把切点放回第一次压缩之前的条目：旧 compaction 落在保留范围内。
		manager.AppendCompaction("second summary", one, 200);

		var entries = manager.BuildContextEntries();

		Assert.Single(entries.OfType<CompactionEntry>());
		Assert.Equal("second summary", Assert.IsType<CompactionEntry>(entries[0]).Summary);
		Assert.DoesNotContain(entries, static entry => entry is CompactionEntry { Summary: "first summary" });

		var context = manager.BuildProjectedMessages();
		Assert.Contains(context, static message =>
			message is UserMessage user && user.Content.Text!.Contains("second summary", StringComparison.Ordinal));
		Assert.DoesNotContain(context, static message =>
			message is UserMessage user && user.Content.Text!.Contains("first summary", StringComparison.Ordinal));
	}

	[Fact]
	public void BuildProjectedMessages_AppliesContextEdits()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		var first = manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("one"), Timestamp = 1 });

		// Append the edit through the file so the entry type is exercised end to end.
		var editLine = SessionJson.Serialize(new ContextEditEntry
		{
			Id = "eeeeeeee",
			ParentId = manager.LeafId,
			Timestamp = SessionPaths.ToIso8601(DateTimeOffset.UtcNow),
			TargetId = first,
			Replacement = MessageContent.FromText("one (edited)"),
		});
		File.AppendAllText(manager.SessionFile!, editLine + "\n");

		var reopened = SessionManager.Open(manager.SessionFile!);
		var messages = reopened.BuildProjectedMessages();

		var user = Assert.IsType<UserMessage>(Assert.Single(messages));
		Assert.Equal("one (edited)", user.Content.Text);
	}

	[Fact]
	public void BuildProjectedMessages_OmitsTargetsWithNullReplacement()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		var first = manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("drop me"), Timestamp = 1 });
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("keep me"), Timestamp = 2 });

		File.AppendAllText(
			manager.SessionFile!,
			SessionJson.Serialize(new ContextEditEntry
			{
				Id = "ffffffff",
				ParentId = manager.LeafId,
				Timestamp = SessionPaths.ToIso8601(DateTimeOffset.UtcNow),
				TargetId = first,
				Replacement = null,
			}) + "\n");

		var messages = SessionManager.Open(manager.SessionFile!).BuildProjectedMessages();

		var user = Assert.IsType<UserMessage>(Assert.Single(messages));
		Assert.Equal("keep me", user.Content.Text);
	}

	[Fact]
	public void BuildProjectedMessages_ExtendsAnAppendedBranchAndInvalidatesForEdits()
	{
		var manager = SessionManager.InMemory("/tmp/p");
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("one"), Timestamp = 1 });
		var firstAssistant = manager.AppendMessage(new AssistantMessage
		{
			Api = "a", Provider = "p", Model = "m",
			Content = [new TextContent { Text = "first" }], StopReason = StopReason.Stop, Timestamp = 2,
		});

		var first = manager.BuildProjectedMessages();
		Assert.Equal(2, first.Count);
		var firstMessage = first[0];

		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("two"), Timestamp = 3 });
		var extended = manager.BuildProjectedMessages();
		Assert.Equal(3, extended.Count);
		Assert.Same(firstMessage, extended[0]);
		Assert.Equal("two", UserText(extended[2]));

		manager.AppendContextEdit(firstAssistant, MessageContent.FromText("first (edited)"));
		var edited = manager.BuildProjectedMessages();
		Assert.Equal("first (edited)", Assert.IsType<AssistantMessage>(edited[1]).Content
			.OfType<TextContent>().Single().Text);
		Assert.Equal("two", UserText(edited[2]));

		// A branch switch cannot reuse the prefix from the old leaf.
		manager.Branch(firstAssistant);
		manager.AppendMessage(new AssistantMessage
		{
			Api = "a", Provider = "p", Model = "m",
			Content = [new TextContent { Text = "branched" }], StopReason = StopReason.Stop, Timestamp = 4,
		});
		var branched = manager.BuildProjectedMessages();
		Assert.Equal(3, branched.Count);
		// The edit was appended after this leaf, so the new branch must not include it.
		Assert.Equal("first",
			Assert.IsType<AssistantMessage>(branched[1]).Content.OfType<TextContent>().Single().Text);
		Assert.Equal("branched",
			Assert.IsType<AssistantMessage>(branched[2]).Content.OfType<TextContent>().Single().Text);
	}

	[Fact]
	public void Branch_MovesTheLeafSoLaterEntriesFormANewChild()
	{
		var manager = SessionManager.Create("/tmp/p", SessionDir);
		var root = manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("root"), Timestamp = 1 });
		var leftLeaf = manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("left"), Timestamp = 2 });

		manager.Branch(root);
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("right"), Timestamp = 3 });

		Assert.Equal(2, manager.GetBranch().Count);
		Assert.Equal("right", UserText(Assert.IsType<SessionMessageEntry>(manager.GetBranch()[1]).Message));
		Assert.Equal("left", UserText(Assert.IsType<SessionMessageEntry>(manager.GetBranch(leftLeaf)[1]).Message));

		// Both children exist in the file, so the tree survives a reload.
		var reopened = SessionManager.Open(manager.SessionFile!);
		Assert.Equal(3, reopened.Entries.Count);
		Assert.Equal(leftLeaf, reopened.Entries[1].Id);
		Assert.Equal(reopened.Entries[0].Id, reopened.Entries[1].ParentId);
		Assert.Equal(reopened.Entries[0].Id, reopened.Entries[2].ParentId);
	}

	[Fact]
	public void SessionPaths_EncodeCwdLikePi()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		Assert.Equal("--home-user-RiderProjects-Example--", SessionPaths.EncodeCwd("/home/user/RiderProjects/Example"));
		Assert.Equal("--tmp--", SessionPaths.EncodeCwd("/tmp"));
	}

	[Fact]
	public void ListSessions_ReturnsNewestFirst()
	{
		var older = SessionManager.Create("/tmp/p", SessionDir, id: "older", now: DateTimeOffset.UtcNow.AddHours(-2));
		older.AppendMessage(new UserMessage { Content = MessageContent.FromText("old"), Timestamp = 1 });
		var newer = SessionManager.Create("/tmp/p", SessionDir, id: "newer", now: DateTimeOffset.UtcNow);
		newer.AppendMessage(new UserMessage { Content = MessageContent.FromText("new"), Timestamp = 2 });

		var sessions = SessionManager.ListSessions(SessionDir, "/tmp/p");

		Assert.Equal(2, sessions.Count);
		Assert.Equal("newer", sessions[0].Id);
		Assert.Equal("new", sessions[0].FirstMessage);
		Assert.Equal(1, sessions[0].MessageCount);
	}

	[Fact]
	public void OpenWithoutASessionDirTargetsTheCwdDefaultDirectory()
	{
		var created = SessionManager.Create("/tmp/p", SessionDir);
		created.AppendMessage(new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 });
		var copyPath = Path.Combine(_root, "elsewhere", "copy.jsonl");
		Directory.CreateDirectory(Path.GetDirectoryName(copyPath)!);
		File.Copy(created.SessionFile!, copyPath);

		var opened = SessionManager.Open(copyPath, sessionDir: null);

		// 打开的文件不变；新会话该落在 cwd 的默认目录（pi 1.8 的语义），不是文件所在目录。
		Assert.Equal(copyPath, opened.SessionFile);
		Assert.Equal(SessionPaths.GetDefaultSessionDir("/tmp/p"), opened.SessionDir);
	}

	[Fact]
	public void UnknownMessageRole_RoundTripsLosslessly()
	{
		const string line =
			"""{"type":"message","id":"aabbccdd","parentId":null,"timestamp":"2026-01-01T00:00:00.000Z","message":{"role":"bashExecution","command":"ls","output":"a\nb","exitCode":0,"cancelled":false,"truncated":false,"timestamp":1767225600000}}""";

		var parsed = SessionLines.Entry(SessionJson.ParseLine(line));
		var message = Assert.IsType<CustomMessage>(Assert.IsType<SessionMessageEntry>(parsed).Message);
		Assert.Equal("bashExecution", message.CustomRole);

		var reserialized = SessionJson.Serialize(parsed);
		Assert.True(
			JsonNode.DeepEquals(JsonNode.Parse(line), JsonNode.Parse(reserialized)),
			$"round trip changed the payload:\n{reserialized}");
	}
}

/// 外部工具写出的会话文件可能没有 session 头。追加时应当把头部补回第一行，
/// 否则 pi 与 PiDeck 都解析不出会话身份（它们都按「首行是 session 头」读）。
public class HeaderRepairTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-header-" + Guid.NewGuid().ToString("N")[..8]);

	public HeaderRepairTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void HeaderlessFileKeepsImagesReadableAfterHeaderRepair()
	{
		var source = SessionManager.Create(_root, _root);
		var payload = new byte[64 * 1024];
		Random.Shared.NextBytes(payload);
		source.AppendMessage(new UserMessage
		{
			Content = MessageContent.FromBlocks([ImageContent.FromBytes(payload, "image/png")]),
		});

		// 去掉首行 header，模拟外部工具写出的无头会话。
		var path = Path.Combine(_root, "headerless-image.jsonl");
		File.WriteAllLines(path, File.ReadAllLines(source.SessionFile!).Skip(1));

		var manager = SessionManager.Open(path, _root);
		Assert.Null(manager.Header);
		var image = manager.GetBranch()
			.OfType<SessionMessageEntry>()
			.Select(static entry => entry.Message)
			.OfType<UserMessage>()
			.SelectMany(static message => message.Content.Blocks ?? [])
			.OfType<ImageContent>()
			.Single();

		Assert.True(image.IsByteBacked);
		Assert.True(image.TryGetByteArray(out var before));
		Assert.Equal(payload, before);

		// 第一次追加会前插 header，所有行偏移后移；图片不能因此读错位置。
		manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("补头之后") });
		Assert.True(image.TryGetByteArray(out var after));
		Assert.Equal(payload, after);
		Assert.NotNull(manager.Header);
	}

	[Fact]
	public void AppendingToAHeaderlessFileWritesTheHeaderFirst()
	{
		var path = Path.Combine(_root, "headerless.jsonl");
		var message = new SessionMessageEntry
		{
			Id = "aaaa1111",
			Timestamp = "2026-10-13T06:56:46.268Z",
			Message = new PiWeft.Ai.UserMessage { Content = PiWeft.Ai.MessageContent.FromText("外部工具写的") },
		};

		var originalLine = PiWeft.CodingAgent.Session.SessionJson.Serialize(message);
		File.WriteAllText(path, originalLine + "\n");

		var manager = SessionManager.Open(path, _root);
		Assert.Null(manager.Header);

		manager.AppendMessage(new PiWeft.Ai.UserMessage { Content = PiWeft.Ai.MessageContent.FromText("本端口追加的") });

		var lines = File.ReadAllLines(path);
		Assert.Equal(3, lines.Length);
		// 补头部是逐字节搬移原文，不是重新序列化：外部工具写的未知字段必须原样保留。
		Assert.Equal(originalLine, lines[1]);

		var header = System.Text.Json.Nodes.JsonNode.Parse(lines[0])!;
		Assert.Equal("session", header["type"]!.GetValue<string>());
		Assert.Equal(manager.SessionId, header["id"]!.GetValue<string>());
		// 无头文件没有工作目录可依据，按打开时的 cwd 记录（与 pi 相同）。
		Assert.Equal(manager.Cwd, header["cwd"]!.GetValue<string>());

		// 重新解析时头部已经在第一行，原有内容没有丢。
		var reopened = SessionManager.Open(path, _root);
		Assert.NotNull(reopened.Header);
		Assert.Equal(2, reopened.Entries.Count(static entry => entry.Type == "message"));
	}
}

/// 会话文件保留可读 UTF-8 内容，并能无损读回工具参数与回复耗时。
public class SessionFileEncodingTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-enc-" + Guid.NewGuid().ToString("N")[..8]);

	public SessionFileEncodingTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void UnknownHeaderFieldsAndMissingToolNameRoundTrip()
	{
		const string headerLine =
			"""{"type":"session","version":3,"id":"external","timestamp":"2026-10-19T16:52:43.514Z","cwd":"","vendorExtras":{"session_id":"unknown","mode":"test"}}""";
		var header = Assert.IsType<SessionHeader>(SessionLines.Header(SessionJson.ParseLine(headerLine)));
		Assert.True(JsonNode.DeepEquals(JsonNode.Parse(headerLine), JsonNode.Parse(SessionJson.Serialize(header))));

		const string resultLine =
			"""{"type":"message","id":"aaaa1111","parentId":null,"timestamp":"2026-10-19T16:52:43.514Z","message":{"role":"toolResult","toolCallId":"call_1","content":[],"isError":false,"timestamp":1}}""";
		var result = Assert.IsType<SessionMessageEntry>(SessionLines.Entry(SessionJson.ParseLine(resultLine)));
		Assert.True(JsonNode.DeepEquals(JsonNode.Parse(resultLine), JsonNode.Parse(SessionJson.Serialize(result))));
	}

	[Fact]
	public void HeaderFieldsIncludingOriginRoundTrip()
	{
		// origin 曾经只写不读：排除名单里有它、却没有赋给属性，重写一次就把子代理来源永久丢掉。
		const string headerLine =
			"""{"type":"session","version":3,"id":"child","timestamp":"2026-10-19T16:52:43.514Z","cwd":"/w","parentSession":"/p","origin":"subagent"}""";
		var header = Assert.IsType<SessionHeader>(SessionLines.Header(SessionJson.ParseLine(headerLine)));
		Assert.Equal("subagent", header.Origin);
		Assert.True(JsonNode.DeepEquals(JsonNode.Parse(headerLine), JsonNode.Parse(SessionJson.Serialize(header))));
	}

	[Theory]
	[InlineData("""{"type":"label","id":"l1","parentId":"m1","timestamp":"t","targetId":"m1","label":"chapter-1"}""")]
	[InlineData("""{"type":"label","id":"l2","parentId":null,"timestamp":"t","targetId":"m1"}""")]
	[InlineData("""{"type":"session_info","id":"i1","parentId":null,"timestamp":"t","name":"重构会话"}""")]
	[InlineData("""{"type":"session_info","id":"i2","parentId":null,"timestamp":"t"}""")]
	public void LabelAndSessionInfoEntriesRoundTrip(string line)
	{
		// 这两种条目以前没有往返用例，写错字段名不会被发现。
		var entry = SessionLines.Entry(SessionJson.ParseLine(line));
		Assert.True(JsonNode.DeepEquals(JsonNode.Parse(line), JsonNode.Parse(SessionJson.Serialize(entry))));
	}

	[Fact]
	public void ChineseAndQuotesAreWrittenReadable()
	{
		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));

		manager.AppendMessage(new UserMessage
		{
			Content = MessageContent.FromText("echo \"=== 我这条会话的启动时间 ===\""),
		});
		manager.AppendMessage(new AssistantMessage
		{
			Timestamp = 1,
			Api = "openai-completions",
			Provider = "openai",
			Model = "gpt-test",
			StopReason = StopReason.ToolUse,
			DurationMs = 1234.5,
			Content =
			[
				new ThinkingContent { Thinking = "检查引号与中文" },
				new ToolCall
				{
					Id = "call_1",
					Name = "bash",
					Arguments = new JsonObject { ["command"] = "echo \"=== 你好 ===\"" },
				},
			],
		});

		var raw = File.ReadAllText(manager.SessionFile!);

		Assert.Contains("我这条会话的启动时间", raw);
		Assert.Contains("你好", raw);
		Assert.DoesNotContain("\\u0022", raw);
		Assert.DoesNotContain("\\u6211", raw);
		Assert.DoesNotContain("\\u4F60", raw);

		// 读回来仍然是同样的内容（转义不出现在值里）。
		var reopened = SessionManager.Open(manager.SessionFile!, _root);
		var user = (UserMessage)reopened.Entries.OfType<SessionMessageEntry>().First().Message;
		var text = user.Content.Text;
		Assert.Equal("echo \"=== 我这条会话的启动时间 ===\"", text);
		var assistant = Assert.IsType<AssistantMessage>(reopened.Entries.OfType<SessionMessageEntry>().Last().Message);
		Assert.Equal(1234.5, assistant.DurationMs);
		Assert.Equal("检查引号与中文", Assert.IsType<ThinkingContent>(assistant.Content[0]).Thinking);
		Assert.Equal("echo \"=== 你好 ===\"", Assert.IsType<ToolCall>(assistant.Content[1]).Arguments["command"]!.GetValue<string>());
	}

	[Fact]
	public void Append_RollsBackMemoryWhenTheFileCannotBeWritten()
	{
		if (OperatingSystem.IsWindows())
		{
			return; // 用 Unix 权限位制造写失败
		}

		var manager = SessionManager.Create(_root, Path.Combine(_root, "sessions"));
		var first = manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("first"), Timestamp = 1 });
		var entriesBefore = manager.Entries.Count;
		var leafBefore = manager.LeafId;
		Assert.Equal(first, leafBefore);

		// 去掉写权限：追加必须失败，而且失败后内存里不能留下那条没写进文件的条目。
		var mode = File.GetUnixFileMode(manager.SessionFile!);
		File.SetUnixFileMode(manager.SessionFile!, mode & ~(UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
		Assert.ThrowsAny<Exception>(() =>
			manager.AppendMessage(new AssistantMessage
			{
				Timestamp = 2,
				Api = "openai-completions",
				Provider = "openai",
				Model = "gpt-test",
				Content = [new TextContent { Text = "must not survive" }],
			}));

		Assert.Equal(leafBefore, manager.LeafId);
		Assert.Equal(entriesBefore, manager.Entries.Count);
		Assert.DoesNotContain(manager.Entries, static entry =>
			entry is SessionMessageEntry { Message: AssistantMessage assistant } &&
			assistant.Content.OfType<TextContent>().Any(static block => block.Text == "must not survive"));

		// 恢复写权限后继续追加：新条目的父级仍指向最后一条成功落盘的条目，文件链完整。
		File.SetUnixFileMode(manager.SessionFile!, mode);
		var second = manager.AppendMessage(new AssistantMessage
		{
			Timestamp = 3,
			Api = "openai-completions",
			Provider = "openai",
			Model = "gpt-test",
			Content = [new TextContent { Text = "second answer" }],
		});

		var reopened = SessionManager.Open(manager.SessionFile!, _root);
		Assert.Equal(second, reopened.LeafId);
		var ids = reopened.Entries.Select(static entry => entry.Id).ToHashSet(StringComparer.Ordinal);
		Assert.All(reopened.Entries, entry => Assert.True(entry.ParentId is null || ids.Contains(entry.ParentId),
			$"entry {entry.Id} points at missing parent {entry.ParentId}"));
		Assert.Contains(reopened.Entries, entry => entry.Id == second);
		var last = Assert.IsType<AssistantMessage>(reopened.Entries.OfType<SessionMessageEntry>().Last().Message);
		Assert.Equal("second answer", Assert.IsType<TextContent>(last.Content[0]).Text);
	}
}
