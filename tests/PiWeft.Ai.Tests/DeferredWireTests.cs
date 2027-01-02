using System.Net;
using System.Text;
using PiWeft.Ai;
using PiWeft.Ai.Providers;
using PiWeft.Ai.Providers.Anthropic;
using PiWeft.Ai.Providers.Google;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 延迟 UTF-8 正文写进各 provider 请求时，必须与普通字符串正文逐字节一致。
public sealed class DeferredWireTests
{
	private const int Threshold = TextContent.DeferredTextThreshold;

	[Fact]
	public async Task OpenAiResponsesDeferredTextMatchesInlineText()
	{
		await AssertSamePayloadAsync(
			http => new OpenAiResponsesProvider(http),
			() => new Model
			{
				Id = "gpt-5",
				Provider = "openai",
				Api = OpenAiResponsesProvider.ApiId,
				BaseUrl = "https://api.openai.com/v1",
				Reasoning = true,
				ContextWindow = 400_000,
				MaxTokens = 128_000,
			});
	}

	[Fact]
	public async Task OpenAiCompletionsDeferredTextMatchesInlineText()
	{
		await AssertSamePayloadAsync(
			http => new OpenAiCompletionsProvider(http),
			() => new Model
			{
				Id = "deepseek-chat",
				Provider = "deepseek",
				Api = OpenAiCompletionsProvider.ApiId,
				BaseUrl = "https://api.deepseek.com/v1",
				Reasoning = true,
				ContextWindow = 64_000,
				MaxTokens = 8192,
			});
	}

	[Fact]
	public async Task AnthropicDeferredTextMatchesInlineText()
	{
		await AssertSamePayloadAsync(
			http => new AnthropicProvider(http),
			() => new Model
			{
				Id = "claude-sonnet-4-5",
				Provider = "anthropic",
				Api = AnthropicProvider.ApiId,
				BaseUrl = "https://api.anthropic.com",
				Reasoning = true,
				ContextWindow = 200_000,
				MaxTokens = 8192,
			});
	}

	[Fact]
	public async Task GoogleDeferredTextMatchesInlineText()
	{
		await AssertSamePayloadAsync(
			http => new GoogleGenerativeAiProvider(http),
			() => new Model
			{
				Id = "gemini-2.5-flash",
				Provider = "google",
				Api = GoogleGenerativeAiProvider.ApiId,
				BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
				Reasoning = true,
				ContextWindow = 1_048_576,
				MaxTokens = 65_536,
			});
	}

	[Fact]
	public async Task AnthropicDeferredThinkingMatchesInlineThinking()
	{
		await AssertSameThinkingPayloadAsync(
			http => new AnthropicProvider(http),
			() => new Model
			{
				Id = "claude-sonnet-4-5",
				Provider = "anthropic",
				Api = AnthropicProvider.ApiId,
				BaseUrl = "https://api.anthropic.com",
				Reasoning = true,
				ContextWindow = 200_000,
				MaxTokens = 8192,
			});
	}

	[Fact]
	public async Task GoogleDeferredThinkingMatchesInlineThinking()
	{
		await AssertSameThinkingPayloadAsync(
			http => new GoogleGenerativeAiProvider(http),
			() => new Model
			{
				Id = "gemini-2.5-flash",
				Provider = "google",
				Api = GoogleGenerativeAiProvider.ApiId,
				BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
				Reasoning = true,
				ContextWindow = 1_048_576,
				MaxTokens = 65_536,
			});
	}

	private static async Task AssertSameThinkingPayloadAsync(
		Func<HttpClient, IApiProvider> createProvider,
		Func<Model> createModel)
	{
		var inline = await RunThinkingAsync(createProvider, createModel, deferred: false);
		var deferred = await RunThinkingAsync(createProvider, createModel, deferred: true);
		Assert.Equal(inline, deferred);
	}

	private static async Task<string> RunThinkingAsync(
		Func<HttpClient, IApiProvider> createProvider,
		Func<Model> createModel,
		bool deferred)
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
			{
				Content = new StringContent("err"),
			},
		};
		var provider = createProvider(new HttpClient(handler));
		var thinking = "思考 path /tmp/文件\nline\t\"quoted\" \\ 全角！©\n" + new string('思', Threshold + 16);
		var block = deferred
			? ThinkingContent.FromUtf8(Encoding.UTF8.GetBytes(thinking), thinking.Length)
			: new ThinkingContent { Thinking = thinking };
		var messages = new List<Message>
		{
			new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
			new AssistantMessage
			{
				Content = [block, new TextContent { Text = "answer" }],
				Timestamp = 2,
			},
			new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 3 },
		};

		var stream = provider.Stream(createModel(), new Context { SystemPrompt = "system", Messages = messages }, new StreamOptions
		{
			ApiKey = "test-key",
		});
		await foreach (var _ in stream)
		{
		}

		return handler.LastBody!;
	}

	private static async Task AssertSamePayloadAsync(
		Func<HttpClient, IApiProvider> createProvider,
		Func<Model> createModel)
	{
		var inline = await RunAsync(createProvider, createModel, MakeBlock(deferred: false));
		var deferred = await RunAsync(createProvider, createModel, MakeBlock(deferred: true));
		Assert.Equal(inline, deferred);
	}

	private static async Task<string> RunAsync(
		Func<HttpClient, IApiProvider> createProvider,
		Func<Model> createModel,
		TextContent text)
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
			{
				Content = new StringContent("err"),
			},
		};
		var provider = createProvider(new HttpClient(handler));
		var messages = new List<Message>
		{
			new UserMessage { Content = MessageContent.FromBlocks([text]), Timestamp = 1 },
			new AssistantMessage
			{
				Content = [text, new ToolCall { Id = "c1", Name = "read", Arguments = new() { ["path"] = "a.txt" } }],
				Timestamp = 2,
			},
			new ToolResultMessage
			{
				ToolCallId = "c1",
				ToolName = "read",
				Content = [text],
				Timestamp = 3,
			},
		};

		var stream = provider.Stream(createModel(), new Context { SystemPrompt = "system", Messages = messages }, new StreamOptions
		{
			ApiKey = "test-key",
		});
		await foreach (var _ in stream)
		{
		}

		return handler.LastBody!;
	}

	private static TextContent MakeBlock(bool deferred)
	{
		var text = "path /tmp/文件\nline\t\"quoted\" \\ 全角！©\n" +
			new string('x', Threshold + 16);
		return deferred
			? TextContent.FromUtf8(Encoding.UTF8.GetBytes(text), text.Length)
			: new TextContent { Text = text };
	}
}
