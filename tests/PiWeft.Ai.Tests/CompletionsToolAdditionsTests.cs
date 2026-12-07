using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 只支持追加工具变化的端点（Kimi 等）：顶层工具固定成折叠后的集合，
/// 后面新增的工具以一条带 tools 的 system 消息追加，不再重写请求前缀。
public class CompletionsToolAdditionsTests
{
	private const string Body = """
		data: {"id":"chatcmpl-1","model":"kimi-k3.1-pro","choices":[{"index":0,"delta":{"role":"assistant","content":"ok"},"finish_reason":null}]}

		data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

		data: [DONE]


		""";

	private static HttpResponseMessage Sse() => new(HttpStatusCode.OK)
	{
		Content = new StringContent(Body, Encoding.UTF8, "text/event-stream"),
	};

	private static Model Kimi() => new()
	{
		Id = "kimi-k3.1-pro",
		Provider = "kimi-coding",
		Api = OpenAiCompletionsProvider.ApiId,
		BaseUrl = "https://api.moonshot.cn/v1",
		Reasoning = true,
		ContextWindow = 256_000,
		MaxTokens = 8192,
		Compat = new JsonObject
		{
			["supportsMidConvoSystemMessages"] = true,
			["supportsMidConvoToolAdditions"] = true,
		},
	};

	private static Tool Tool(string name) => new()
	{
		Name = name,
		Description = $"Use {name}.",
		Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
	};

	private static Context Context(bool withRemoval = false) => new()
	{
		Tools = [Tool("read"), Tool("write")],
		Messages =
		[
			new SystemMessage { Content = MessageContent.FromText("BASE"), ToolsAdded = [Tool("read")], Timestamp = 1 },
			new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
			withRemoval
				? new SystemMessage
				{
					Content = MessageContent.Empty,
					Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
					ToolsRemoved = [new ToolReference { Name = "write" }],
					Timestamp = 3,
				}
				: new SystemMessage { Content = MessageContent.Empty, ToolsAdded = [Tool("write")], Timestamp = 3 },
			new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 4 },
		],
	};

	private static async Task<JsonElement> RunAsync(Context context)
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse() };
		var provider = new OpenAiCompletionsProvider(new HttpClient(handler));
		await foreach (var _ in provider.Stream(Kimi(), context, new StreamOptions { ApiKey = "test-key" }))
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		return document.RootElement.Clone();
	}

	[Fact]
	public async Task AppendsAddedToolsAsAToolSystemMessage()
	{
		var root = await RunAsync(Context());

		// 顶层工具固定成折叠后的集合：只有初始的 read。
		var tools = root.GetProperty("tools");
		Assert.Equal(1, tools.GetArrayLength());
		Assert.Equal("read", tools[0].GetProperty("function").GetProperty("name").GetString());

		// 新增的 write 走一条带 tools 的 system 消息。
		var messages = root.GetProperty("messages").EnumerateArray().ToList();
		var appended = messages.Single(static message =>
			message.TryGetProperty("tools", out _) && message.GetProperty("role").GetString() == "system");
		Assert.Equal(
			"write",
			appended.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
	}

	[Fact]
	public async Task FallsBackToTheWholeListWhenAToolIsRemoved()
	{
		var root = await RunAsync(Context(withRemoval: true));

		// 移除无法用追加表达：折叠点移到这条 system 之后，顶层工具就是当前集合。
		var tools = root.GetProperty("tools");
		Assert.Equal(1, tools.GetArrayLength());
		Assert.Equal("read", tools[0].GetProperty("function").GetProperty("name").GetString());
		Assert.DoesNotContain(
			root.GetProperty("messages").EnumerateArray(),
			static message => message.TryGetProperty("tools", out _));
	}
}
