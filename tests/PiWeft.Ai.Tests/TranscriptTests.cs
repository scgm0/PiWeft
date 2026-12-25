using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 请求容量预估只影响内存分配，估小了最多少分几次容；这里锁住「大图必须被计入」，
/// 否则带图的请求会按默认容量反复翻倍扩容。
public class TranscriptTests
{
	[Fact]
	public void EstimateRequestBytesCountsTheImagePayload()
	{
		var imageData = new string('A', 400_000);
		var messages = new Message[]
		{
			new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
			new ToolResultMessage
			{
				ToolCallId = "c1",
				ToolName = "read",
				Content =
				[
					new TextContent { Text = "Read image file [image/png]" },
					new ImageContent { Data = imageData, MimeType = "image/png" },
				],
				Timestamp = 2,
			},
		};

		var estimate = Transcript.EstimateRequestBytes(
			messages,
			[new Tool { Name = "read", Parameters = new JsonObject { ["type"] = "object" } }]);

		Assert.True(estimate >= imageData.Length, $"estimate {estimate} is below the image payload {imageData.Length}");
	}

	[Fact]
	public void EstimateRequestBytesUsesDeferredUtf8Length()
	{
		var text = new string('x', 50_000);
		var messages = new Message[]
		{
			new ToolResultMessage
			{
				ToolCallId = "c1",
				ToolName = "bash",
				Content = [TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length)],
			},
		};

		// 延迟正文按已知 UTF-8 长度估算（含转义与 JSON 引号），不再按 UTF-16 长度乘二高估。
		Assert.InRange(Transcript.EstimateRequestBytes(messages), 4096 + 50_000, 4096 + 50_000 + 1024);
	}

	[Fact]
	public void EstimateRequestBytesStaysSmallWithoutImages()
	{
		var messages = new Message[] { new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 } };

		Assert.InRange(Transcript.EstimateRequestBytes(messages), 4096, 16_384);
	}

	[Fact]
	public void NormalizeEmitsTheSystemPromptOnce()
	{
		var system = new SystemMessage
		{
			Content = MessageContent.FromText("BASE"),
			Sections = new Dictionary<string, string?> { ["rules"] = "RULES" },
			Timestamp = 1,
		};
		var normalized = Transcript.Normalize(new Context { Messages = [system] });

		// 章节已经拼进 Content，provider 取初始系统文本时不能再追加一遍。
		Assert.Equal("BASE\n\nRULES", Transcript.GetInitialSystemText(normalized));
	}

	[Fact]
	public void NormalizeReusesCachedSystemTextWithoutCopying()
	{
		var system = new SystemMessage
		{
			Sections = new Dictionary<string, string?> { ["rules"] = "RULES" },
		};
		var cached = Transcript.GetText(system);

		var normalized = Transcript.Normalize(new Context { Messages = [system] });
		var head = Assert.IsType<SystemMessage>(Assert.Single(normalized));

		// 只有一段提示词时直接复用缓存字符串，不再每轮复制几十 KB。
		Assert.Same(cached, head.Content.Text);
	}

	[Fact]
	public void CachedSystemTextDoesNotLeakThroughWith()
	{
		var system = new SystemMessage
		{
			Sections = new Dictionary<string, string?> { ["rules"] = "one" },
		};
		Assert.Equal("one", Transcript.GetText(system));

		// `with` 出来的检查点快照换了章节，不能继承旧文本。
		var changed = system with { Sections = new Dictionary<string, string?> { ["rules"] = "two" } };
		Assert.Equal("two", Transcript.GetText(changed));
		Assert.Equal("one", Transcript.GetText(system));
	}

	[Fact]
	public void NormalizeKeepsMidConversationSystemWhenTheModelSupportsIt()
	{
		var leading = new SystemMessage { Content = MessageContent.FromText("BASE"), Timestamp = 1 };
		var update = new SystemMessage
		{
			Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
			Timestamp = 2,
		};
		var model = new Model
		{
			Id = "claude-sonnet-4-5",
			Provider = "anthropic",
			Api = "anthropic-messages",
			Compat = new JsonObject { ["supportsMidConvoSystemMessages"] = true },
		};
		var normalized = Transcript.Normalize(
			new Context
			{
				Messages =
				[
					leading,
					new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
					update,
				],
			},
			model);

		// 首条合并成一条放在最前，中段 system 保留原位：开头前缀逐字节不变。
		Assert.IsType<SystemMessage>(normalized[0]);
		Assert.Equal("BASE", Transcript.GetText((SystemMessage)normalized[0]));
		Assert.Same(update, normalized[^1]);
	}

	[Fact]
	public void NormalizeFoldsMidConversationSystemByDefault()
	{
		var leading = new SystemMessage { Content = MessageContent.FromText("BASE"), Timestamp = 1 };
		var update = new SystemMessage
		{
			Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
			Timestamp = 2,
		};
		var model = new Model { Id = "claude-sonnet-4-5", Provider = "anthropic", Api = "anthropic-messages" };
		var normalized = Transcript.Normalize(
			new Context
			{
				Messages = [leading, new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 }, update],
			},
			model);

		// 开头提示词不随章节变：章节作为 system-reminder 跟着本轮消息走，否则每轮都要重写前缀。
		Assert.Equal("BASE", Transcript.GetInitialSystemText(normalized));
		var reminder = Assert.IsType<UserMessage>(normalized[^1]);
		Assert.Equal(
			"<system-reminder>\nPLAN\n</system-reminder>",
			reminder.Content.Text);
	}

	[Fact]
	public void NormalizeFoldsEvenWhenTheApiCannotRenderMidConversationSystem()
	{
		var leading = new SystemMessage { Content = MessageContent.FromText("BASE"), Timestamp = 1 };
		var update = new SystemMessage
		{
			Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
			Timestamp = 2,
		};
		var model = new Model
		{
			Id = "gemini-3-pro",
			Provider = "google",
			Api = "google-generative-ai",
			Compat = new JsonObject { ["supportsMidConvoSystemMessages"] = true },
		};
		var normalized = Transcript.Normalize(
			new Context
			{
				Messages = [leading, update],
			},
			model);

		Assert.Single(normalized.OfType<SystemMessage>());
		Assert.Equal("BASE", Transcript.GetInitialSystemText(normalized));
		Assert.Contains("PLAN", Assert.IsType<UserMessage>(normalized[^1]).Content.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void NormalizeFoldedReminderExplainsRetractedSections()
	{
		var leading = new SystemMessage { Content = MessageContent.FromText("BASE"), Timestamp = 1 };
		var update = new SystemMessage
		{
			Sections = new Dictionary<string, string?> { ["plan_mode"] = null },
			Timestamp = 2,
		};
		var model = new Model { Id = "deepseek-chat", Provider = "deepseek", Api = "openai-completions" };

		var normalized = Transcript.Normalize(new Context { Messages = [leading, update] }, model);

		// 只发 null 的章节也必须让模型知道那一节撤了，否则它会继续按旧规则办事。
		var reminder = Assert.IsType<UserMessage>(normalized[^1]);
		Assert.Equal(
			"<system-reminder>\nThe earlier instructions from \"plan_mode\" no longer apply.\n</system-reminder>",
			reminder.Content.Text);
	}

	[Fact]
	public void NormalizeFoldsIntoTheLeadingPromptWithoutAModel()
	{
		var leading = new SystemMessage { Content = MessageContent.FromText("BASE"), Timestamp = 1 };
		var update = new SystemMessage
		{
			Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
			Timestamp = 2,
		};

		// 没有协议信息时按最保守的方式折进开头：不知道对方能不能收提醒消息。
		var normalized = Transcript.Normalize(new Context { Messages = [leading, update] });

		Assert.Single(normalized.OfType<SystemMessage>());
		Assert.Contains("PLAN", Transcript.GetInitialSystemText(normalized), StringComparison.Ordinal);
	}

	[Fact]
	public void NormalizeFoldsToolChangesIntoTheLeadingDeclaration()
	{
		var leading = new SystemMessage
		{
			Content = MessageContent.FromText("BASE"),
			ToolsAdded = [Tool("read")],
			Timestamp = 1,
		};
		var update = new SystemMessage
		{
			Content = MessageContent.Empty,
			ToolsAdded = [Tool("write")],
			Timestamp = 2,
		};
		var model = new Model { Id = "gemini-3-pro", Provider = "google", Api = "google-generative-ai" };

		var normalized = Transcript.Normalize(
			new Context { Messages = [leading, update] },
			model);

		// 折叠掉的中段 system 带的是差量；开头声明必须是合并后的全集，否则模型只能用最后加的那个工具。
		Assert.Equal(
			["read", "write"],
			Assert.IsType<SystemMessage>(Assert.Single(normalized.OfType<SystemMessage>())).ToolsAdded!
				.Select(static tool => tool.Name).ToList());
	}

	[Fact]
	public void NormalizeFoldsToolRemovalsIntoTheLeadingDeclaration()
	{
		var leading = new SystemMessage
		{
			Content = MessageContent.FromText("BASE"),
			ToolsAdded = [Tool("read"), Tool("write")],
			Timestamp = 1,
		};
		var update = new SystemMessage
		{
			Content = MessageContent.Empty,
			ToolsRemoved = [new ToolReference { Name = "write" }],
			Timestamp = 2,
		};
		var model = new Model { Id = "gemini-3-pro", Provider = "google", Api = "google-generative-ai" };

		var normalized = Transcript.Normalize(
			new Context { Messages = [leading, update] },
			model);

		// 删掉的工具不能留在折叠后的声明里，否则计划模式这类只读限制形同虚设。
		Assert.Equal(
			["read"],
			Assert.IsType<SystemMessage>(Assert.Single(normalized.OfType<SystemMessage>())).ToolsAdded!
				.Select(static tool => tool.Name).ToList());
	}

	[Fact]
	public void NormalizeFoldsToolChangesWithoutFallingBackToTheCallerToolSet()
	{
		var leading = new SystemMessage
		{
			Content = MessageContent.FromText("BASE"),
			ToolsAdded = [Tool("read")],
			Timestamp = 1,
		};
		var update = new SystemMessage
		{
			Content = MessageContent.Empty,
			ToolsAdded = [Tool("late")],
			Timestamp = 2,
		};
		var model = new Model { Id = "bedrock-claude", Provider = "amazon-bedrock", Api = "bedrock-converse-stream" };

		// 调用方给的当前工具集与重放结果矛盾时以消息为准：pi 的 collapse 也是重放 messages。
		var normalized = Transcript.Normalize(
			new Context { Messages = [leading, update], Tools = [Tool("stale")] },
			model);

		Assert.Equal(
			["read", "late"],
			Assert.IsType<SystemMessage>(Assert.Single(normalized.OfType<SystemMessage>())).ToolsAdded!
				.Select(static tool => tool.Name).ToList());
	}

	[Theory]
	[InlineData("anthropic-messages", true)]
	[InlineData("openai-completions", true)]
	[InlineData("openai-responses", true)]
	[InlineData("openai-codex-responses", true)]
	[InlineData("azure-openai-responses", true)]
	[InlineData("bedrock-converse-stream", false)]
	[InlineData("google-generative-ai", false)]
	[InlineData("mistral-conversations", false)]
	public void NormalizeKeepsMidConversationSystemOnlyOnApisThatCanRenderIt(string api, bool expected)
	{
		var leading = new SystemMessage { Content = MessageContent.FromText("BASE"), Timestamp = 1 };
		var update = new SystemMessage
		{
			Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
			Timestamp = 2,
		};
		var model = new Model
		{
			Id = "m",
			Provider = "p",
			Api = api,
			Compat = new JsonObject { ["supportsMidConvoSystemMessages"] = true },
		};

		var normalized = Transcript.Normalize(new Context { Messages = [leading, update] }, model);

		// 新增 provider 忘了登记 api 时这条会失败：折叠掉的中段章节永远出现在开头。
		Assert.Equal(expected, normalized.OfType<SystemMessage>().Count() == 2);
	}

	private static Tool Tool(string name) => new()
	{
		Name = name,
		Description = $"Use {name}.",
		Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
	};

	[Fact]
	public void RenderSystemMessageUpdateNamesTheSection()
	{
		var update = new SystemMessage
		{
			Sections = new Dictionary<string, string?>
			{
				["plan_mode"] = "PLAN",
				["goal_mode"] = null,
			},
		};

		Assert.Equal(
			"Updated system prompt section \"plan_mode\":\n\nPLAN\n\nRemoved system prompt section \"goal_mode\".",
			Transcript.RenderSystemMessageUpdate(update));
	}
}
