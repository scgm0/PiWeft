using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 延迟正文不能改变会话文件的字节与后续操作的结果：打开、序列化、fork、context_edit 都按同一段文字走。
public sealed class SessionDeferredTextTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-deferred-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string _sessions;

	public SessionDeferredTextTests()
	{
		_sessions = Path.Combine(_root, "sessions");
		Directory.CreateDirectory(_sessions);
	}

	public void Dispose()
	{
		try
		{
			Directory.Delete(_root, recursive: true);
		}
		catch (IOException)
		{
			// 临时目录清理失败不影响断言结论。
		}
	}

	[Fact]
	public void LargeToolResultSurvivesOpenAndSerializesByteForByte()
	{
		var text = LargeText("原始工具输出", 600);
		var manager = SessionManager.Create(_root, _sessions);
		var entryId = manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "call-1",
			ToolName = "bash",
			Content = [TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length)],
			Timestamp = 1,
		});

		var path = manager.SessionFile!;
		var expected = File.ReadAllLines(path);

		var opened = SessionManager.Open(path);
		var actual = new List<string>();
		if (opened.Header is { } header)
		{
			actual.Add(SessionJson.Serialize(header));
		}

		foreach (var entry in opened.Entries)
		{
			actual.Add(SessionJson.Serialize(entry));
		}

		Assert.Equal(expected, actual);

		var result = Assert.IsType<ToolResultMessage>(
			Assert.IsType<SessionMessageEntry>(opened.Entries.Single(entry => entry.Id == entryId)).Message);
		var block = Assert.IsType<TextContent>(Assert.Single(result.Content));
		Assert.True(block.IsTextDeferred);
		Assert.Equal(text, block.Text);
	}

	[Fact]
	public void ForkKeepsTheFullDeferredToolResult()
	{
		var text = LargeText("fork 前的正文", 400);
		var manager = SessionManager.Create(_root, _sessions);
		manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "call-1",
			ToolName = "bash",
			Content = [TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length)],
			Timestamp = 1,
		});

		var fork = SessionManager.ForkFrom(manager.SessionFile!, Path.Combine(_root, "fork"), _sessions, id: "fork-1");
		var result = Assert.IsType<ToolResultMessage>(fork.BuildProjectedMessages().Single(message => message is ToolResultMessage));
		Assert.Equal(text, Assert.IsType<TextContent>(Assert.Single(result.Content)).Text);

		// 派生会话也按 v3 落盘：再打开一次正文仍完整。
		var reopened = SessionManager.Open(fork.SessionFile!);
		var reopenedResult = Assert.IsType<ToolResultMessage>(reopened.BuildProjectedMessages().Single(message => message is ToolResultMessage));
		Assert.Equal(text, Assert.IsType<TextContent>(Assert.Single(reopenedResult.Content)).Text);
	}

	[Fact]
	public void ContextEditReplacementUsesDeferredTextAndSurvivesReopen()
	{
		var original = LargeText("被替换的正文", 200);
		var replacement = LargeText("替换后的正文", 300);
		var manager = SessionManager.Create(_root, _sessions);
		var targetId = manager.AppendMessage(new ToolResultMessage
		{
			ToolCallId = "call-1",
			ToolName = "bash",
			Content = [TextContent.FromUtf8(Encoding.UTF8.GetBytes(original), original.Length)],
			Timestamp = 1,
		});

		manager.AppendContextEdit(targetId, MessageContent.FromBlocks(
		[
			TextContent.FromUtf8(Encoding.UTF8.GetBytes(replacement), replacement.Length),
		]));

		var path = manager.SessionFile!;
		var reopened = SessionManager.Open(path);
		var projected = Assert.IsType<ToolResultMessage>(
			reopened.BuildProjectedMessages().Single(message => message is ToolResultMessage));
		var block = Assert.IsType<TextContent>(Assert.Single(projected.Content));
		Assert.True(block.IsTextDeferred);
		Assert.Equal(replacement, block.Text);

		// 原条目仍在文件里，context_edit 只改投影。
		Assert.Contains("被替换的正文 0", File.ReadAllText(path));
	}

	[Fact]
	public void LargeThinkingSurvivesOpenAndSerializesByteForByte()
	{
		var text = LargeText("思考原文", 300);
		var manager = SessionManager.Create(_root, _sessions);
		var entryId = manager.AppendMessage(new AssistantMessage
		{
			Api = "openai-responses",
			Provider = "test",
			Model = "m",
			Content = [new ThinkingContent { Thinking = text, ThinkingSignature = "sig", Redacted = false }],
			StopReason = StopReason.Stop,
			Timestamp = 2,
		});

		var path = manager.SessionFile!;
		var expected = File.ReadAllLines(path);
		var opened = SessionManager.Open(path);
		var actual = new List<string>();
		if (opened.Header is { } header)
		{
			actual.Add(SessionJson.Serialize(header));
		}

		foreach (var entry in opened.Entries)
		{
			actual.Add(SessionJson.Serialize(entry));
		}

		Assert.Equal(expected, actual);
		var message = Assert.IsType<AssistantMessage>(
			Assert.IsType<SessionMessageEntry>(opened.Entries.Single(entry => entry.Id == entryId)).Message);
		var thinking = Assert.IsType<ThinkingContent>(Assert.Single(message.Content));
		Assert.True(thinking.IsThinkingDeferred);
		Assert.Equal(text, thinking.Thinking);
		Assert.Equal("sig", thinking.ThinkingSignature);
		Assert.False(thinking.Redacted);
	}

	[Fact]
	public void EscapedLargeThinkingCountsUtf16UnitsAndRoundTrips()
	{
		var body = string.Join('\n', Enumerable.Repeat("行 with emoji 😀 and thought", 100));
		var line = """{"type":"message","id":"e1","parentId":null,"timestamp":"t","message":{"role":"assistant","content":[{"type":"thinking","thinking":"__THINKING__","thinkingSignature":"sig"}],"api":"test","provider":"test","model":"m","stopReason":"stop","timestamp":1}}"""
			.Replace("\"__THINKING__\"", "\"" + System.Text.Json.JsonEncodedText.Encode(body) + "\"");
		var parsed = SessionJsonReader.Parse(Encoding.UTF8.GetBytes(line));
		var entry = Assert.IsType<SessionMessageEntry>(parsed!.Value.Entry);
		var message = Assert.IsType<AssistantMessage>(entry.Message);
		var thinking = Assert.IsType<ThinkingContent>(Assert.Single(message.Content));

		Assert.True(thinking.IsThinkingDeferred);
		Assert.Equal(body.Length, thinking.ThinkingLength);
		Assert.Equal(body, thinking.Thinking);
		Assert.Equal("sig", thinking.ThinkingSignature);
	}

	[Fact]
	public void DuplicateTextFieldUsesLastValueAndClearsDeferredBytes()
	{
		var large = LargeText("重复字段", 80);
		var firstDeferred = """{"type":"message","id":"e1","parentId":null,"timestamp":"t","message":{"role":"assistant","content":[{"type":"text","text":"__LARGE__","text":"short"}],"api":"test","provider":"test","model":"m","stopReason":"stop","timestamp":1}}"""
			.Replace("\"__LARGE__\"", "\"" + System.Text.Json.JsonEncodedText.Encode(large) + "\"");
		var parsedDeferredThenShort = SessionJsonReader.Parse(Encoding.UTF8.GetBytes(firstDeferred));
		var assistant1 = Assert.IsType<AssistantMessage>(
			Assert.IsType<SessionMessageEntry>(parsedDeferredThenShort!.Value.Entry).Message);
		var block1 = Assert.IsType<TextContent>(Assert.Single(assistant1.Content));
		Assert.False(block1.IsTextDeferred);
		Assert.Equal("short", block1.Text);

		var secondLine = """{"type":"message","id":"e2","parentId":null,"timestamp":"t","message":{"role":"assistant","content":[{"type":"text","text":"short","text":"__LARGE__"}],"api":"test","provider":"test","model":"m","stopReason":"stop","timestamp":1}}"""
			.Replace("\"__LARGE__\"", "\"" + System.Text.Json.JsonEncodedText.Encode(large) + "\"");
		var parsedShortThenDeferred = SessionJsonReader.Parse(Encoding.UTF8.GetBytes(secondLine));
		var assistant2 = Assert.IsType<AssistantMessage>(
			Assert.IsType<SessionMessageEntry>(parsedShortThenDeferred!.Value.Entry).Message);
		var block2 = Assert.IsType<TextContent>(Assert.Single(assistant2.Content));
		Assert.True(block2.IsTextDeferred);
		Assert.Equal(large, block2.Text);

		var thinkingLine = """{"type":"message","id":"e3","parentId":null,"timestamp":"t","message":{"role":"assistant","content":[{"type":"thinking","thinking":"__LARGE__","thinking":"final"}],"api":"test","provider":"test","model":"m","stopReason":"stop","timestamp":1}}"""
			.Replace("\"__LARGE__\"", "\"" + System.Text.Json.JsonEncodedText.Encode(large) + "\"");
		var parsedThinking = SessionJsonReader.Parse(Encoding.UTF8.GetBytes(thinkingLine));
		var assistant3 = Assert.IsType<AssistantMessage>(
			Assert.IsType<SessionMessageEntry>(parsedThinking!.Value.Entry).Message);
		var thinking = Assert.IsType<ThinkingContent>(Assert.Single(assistant3.Content));
		Assert.False(thinking.IsThinkingDeferred);
		Assert.Equal("final", thinking.Thinking);
	}

	[Fact]
	public void DuplicateImageDataUsesLastValue()
	{
		const string line = """{"type":"message","id":"e1","parentId":null,"timestamp":"t","message":{"role":"user","content":[{"type":"image","data":"AAAA","mimeType":"image/png","data":"not-base64!"}],"timestamp":1}}""";
		var parsed = SessionJsonReader.Parse(Encoding.UTF8.GetBytes(line));
		var entry = Assert.IsType<SessionMessageEntry>(parsed!.Value.Entry);
		var message = Assert.IsType<UserMessage>(entry.Message);
		var image = Assert.IsType<ImageContent>(Assert.Single(message.Content.Blocks!));
		Assert.Equal("not-base64!", image.Data);
	}

	private static string LargeText(string label, int lines)
	{
		var builder = new StringBuilder();
		for (var index = 0; index < lines; index++)
		{
			builder.Append(label).Append(' ').Append(index)
				.Append(" 中文与 emoji 😀 混排，用来跨过延迟阈值并带上代理对。\n");
		}

		return builder.ToString();
	}
}
